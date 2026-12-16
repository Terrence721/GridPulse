using Confluent.Kafka;
using GridPulse.Billing.Avro;
using Microsoft.Extensions.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace GridPulse.Billing.Tests;

/// <summary>
/// Unit tests for <see cref="UsageAggregatedConsumer"/>.
///
/// Unlike InvoicePaymentConsumer, this class exposes no per-message seam - the poll loop lives
/// entirely inside ExecuteAsync - so the tests drive it as a hosted service: StartAsync, then
/// wait on something the consumer only does after it has really handled a message, then stop.
/// The collaborator under the scope is the real InvoiceGenerator over an in-memory database,
/// because the point of these tests is that the consumer wires the whole path correctly.
/// </summary>
public sealed class UsageAggregatedConsumerTests
{
    // A real ILogger double rather than Mock<ILogger>: ILogger.Log is generic, and a Moq verify
    // expression can only ever describe one Log<TState> instantiation, while LogWarning actually
    // invokes Log<FormattedLogValues>. Capturing the formatted output sidesteps that matching
    // problem and asserts on what was really logged.
    // (Same shape as InvoicePaymentConsumerTests' helper and MeterReadingConsumerTests' helper.)
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }

    /// <summary>
    /// The invoice publisher is the last thing <see cref="InvoiceGenerator.GenerateAsync"/> does,
    /// so a publish is proof the consumer reached the generator - and a completion signal the test
    /// can wait on instead of guessing at a delay. failFirstPublishes makes the generator itself
    /// blow up, which is how a test hands the consumer the failure its catch block is for.
    /// </summary>
    private sealed class RecordingInvoiceGeneratedPublisher : IBillingInvoiceGeneratedPublisher
    {
        private readonly TaskCompletionSource _firstPublish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly int _failFirstPublishes;
        private int _attempts;

        public RecordingInvoiceGeneratedPublisher(int failFirstPublishes = 0) => _failFirstPublishes = failFirstPublishes;

        public List<Invoice> Published { get; } = [];
        public Task FirstPublish => _firstPublish.Task;

        public Task PublishAsync(Invoice invoice, CancellationToken cancellationToken)
        {
            if (++_attempts <= _failFirstPublishes)
            {
                throw new InvalidOperationException("simulated invoice generation failure");
            }

            Published.Add(invoice);
            _firstPublish.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private static BillingDbContext CreateContext(string databaseName)
    {
        var options = new DbContextOptionsBuilder<BillingDbContext>()
            .UseInMemoryDatabase(databaseName)
            .Options;

        return new BillingDbContext(options);
    }

    // The consumer resolves InvoiceGenerator through IServiceScopeFactory, exactly as the
    // registered host does, so the tests wire a real provider rather than mocking the generator
    // (which is sealed and unmockable anyway). InvoiceGenerator needs both options objects the
    // host binds, otherwise scope resolution - not the thing under test - is what fails.
    private static ServiceProvider BuildProvider(string databaseName, IBillingInvoiceGeneratedPublisher publisher)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => CreateContext(databaseName));
        services.AddSingleton(publisher);
        services.AddSingleton(Options.Create(new RatePlanOptions { FlatRatePerKwh = 0.16m }));
        services.AddSingleton(Options.Create(new BillingOptions { DefaultRatePlanType = "Flat", PaymentTermsDays = 30 }));
        // The consumer takes the dead-letter producer directly, not through a scope, so the
        // provider has to be able to resolve it. A mock is enough here: none of these tests
        // feed a poison record, they only need the ctor to get *something*.
        services.AddSingleton(Mock.Of<IDeadLetterProducer>());
        services.AddScoped(sp => new InvoiceGenerator(
            sp.GetRequiredService<BillingDbContext>(),
            sp.GetRequiredService<IOptions<RatePlanOptions>>(),
            sp.GetRequiredService<IOptions<BillingOptions>>(),
            sp.GetRequiredService<IBillingInvoiceGeneratedPublisher>()));

        return services.BuildServiceProvider();
    }

    private static ConsumeResult<string, UsageAggregated> Aggregated(
        string accountId,
        DateTimeOffset periodStart,
        DateTimeOffset periodEnd,
        double totalKwh) =>
        new()
        {
            Message = new Message<string, UsageAggregated>
            {
                Key = accountId,
                Value = new UsageAggregated
                {
                    AccountId = accountId,
                    PeriodStartUnixMilliseconds = periodStart.ToUnixTimeMilliseconds(),
                    PeriodEndUnixMilliseconds = periodEnd.ToUnixTimeMilliseconds(),
                    TotalKwh = totalKwh
                }
            }
        };

    // A mocked Consume returns instantly, so a bare Returns(...) turns the poll loop into a spin
    // that relays the same message thousands of times before the test can stop it. Sequencing a
    // final call that throws OperationCanceledException stands in for the real consumer
    // unblocking on shutdown, which ExecuteAsync reads as "stop polling".
    private static async Task WaitForAsync(Task signal, UsageAggregatedConsumer service)
    {
        var completed = await Task.WhenAny(signal, Task.Delay(TimeSpan.FromSeconds(10)));
        if (completed != signal)
        {
            throw new TimeoutException("UsageAggregatedConsumer never reached the point the test was waiting for.");
        }

        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ExecuteAsync_SubscribesAndGeneratesInvoice_WithFieldsMappedToTheRequest()
    {
        var databaseName = Guid.NewGuid().ToString();
        var publisher = new RecordingInvoiceGeneratedPublisher();
        var provider = BuildProvider(databaseName, publisher);
        var periodStart = new DateTimeOffset(2026, 12, 4, 14, 37, 0, TimeSpan.Zero);

        var consumer = new Mock<IConsumer<string, UsageAggregated>>();
        consumer.Setup(c => c.Subscribe("usage.aggregated"));
        consumer.SetupSequence(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(Aggregated("ACC-1001", periodStart, periodStart.AddHours(1), 42.5))
            .Throws(new OperationCanceledException());

        var logger = new CapturingLogger<UsageAggregatedConsumer>();
        var service = new UsageAggregatedConsumer(consumer.Object, provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<IDeadLetterProducer>(), logger);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await service.StartAsync(cts.Token);
        await WaitForAsync(publisher.FirstPublish, service);

        consumer.Verify(c => c.Subscribe("usage.aggregated"), Times.Once);

        await using var dbContext = CreateContext(databaseName);
        var invoice = Assert.Single(dbContext.Invoices);
        Assert.Equal("ACC-1001", invoice.AccountId);
        Assert.Equal(42.5, invoice.TotalKwh);
        Assert.Equal("Flat", invoice.RatePlanType);

        // The Avro fields are unix-milliseconds longs; the generator takes DateTimeOffset, and
        // InvoiceGenerator's own tests never pass through that conversion. This is where a mix-up
        // between milliseconds and seconds, or between the two periods, would show.
        Assert.Equal(periodStart, invoice.PeriodStart);
        Assert.Equal(periodStart.AddHours(1), invoice.PeriodEnd);

        // 42.5 kWh at the configured flat rate of $0.16.
        Assert.Equal(6.8m, invoice.AmountDue);

        // PaymentTermsDays reaches the invoice through the consumer's wiring of BillingOptions.
        Assert.Equal(invoice.GeneratedAt.AddDays(30), invoice.DueDate);

        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task ExecuteAsync_EmptyPollIsSkipped_AndNextMessageStillBilled()
    {
        var databaseName = Guid.NewGuid().ToString();
        var publisher = new RecordingInvoiceGeneratedPublisher();
        var provider = BuildProvider(databaseName, publisher);
        var periodStart = new DateTimeOffset(2026, 12, 4, 14, 37, 0, TimeSpan.Zero);

        // A ConsumeResult whose Message has no Value models an empty poll. Without the guard
        // the consumer NREs on usage.AccountId outside any catch, faulting the whole
        // BackgroundService. The guard skips it (logging) and the following good message is
        // still billed - proving the loop survived the empty one.
        var emptyResult = new ConsumeResult<string, UsageAggregated>
        {
            Message = new Message<string, UsageAggregated> { Key = "ACC-EMPTY" }
        };

        var consumer = new Mock<IConsumer<string, UsageAggregated>>();
        consumer.Setup(c => c.Subscribe("usage.aggregated"));
        consumer.SetupSequence(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(emptyResult)
            .Returns(Aggregated("ACC-1001", periodStart, periodStart.AddHours(1), 42.5))
            .Throws(new OperationCanceledException());

        var logger = new CapturingLogger<UsageAggregatedConsumer>();
        var service = new UsageAggregatedConsumer(consumer.Object, provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<IDeadLetterProducer>(), logger);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await service.StartAsync(cts.Token);
        await WaitForAsync(publisher.FirstPublish, service);

        // The empty message was skipped, not billed: only the good account reached the generator.
        var invoice = Assert.Single(publisher.Published);
        Assert.Equal("ACC-1001", invoice.AccountId);

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message == "Skipping usage aggregated message with no payload");

        // The empty poll neither faulted the service nor its surrounding catch block.
        Assert.NotNull(service.ExecuteTask);
        Assert.False(service.ExecuteTask!.IsFaulted);
    }

    [Fact]
    public async Task ExecuteAsync_LogsAndKeepsPolling_OnConsumeException()
    {
        var databaseName = Guid.NewGuid().ToString();
        var publisher = new RecordingInvoiceGeneratedPublisher();
        var provider = BuildProvider(databaseName, publisher);

        // The second poll only runs because the first one's ConsumeException was caught and the
        // loop continued - so waiting on it proves both that the failure did not kill the hosted
        // service and that it was logged.
        var secondPollStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var consumer = new Mock<IConsumer<string, UsageAggregated>>();
        consumer.Setup(c => c.Subscribe("usage.aggregated"));
        var polls = 0;
        consumer.Setup(c => c.Consume(It.IsAny<CancellationToken>())).Returns(() =>
        {
            if (++polls == 1)
            {
                throw new ConsumeException(null, new Error(ErrorCode.Local_Fail));
            }

            secondPollStarted.SetResult();
            throw new OperationCanceledException();
        });

        var logger = new CapturingLogger<UsageAggregatedConsumer>();
        var service = new UsageAggregatedConsumer(consumer.Object, provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<IDeadLetterProducer>(), logger);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await service.StartAsync(cts.Token);
        await WaitForAsync(secondPollStarted.Task, service);

        // Nothing reached the generator: there was no message to bill.
        Assert.Empty(publisher.Published);

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message == "Failed to consume a usage aggregated message" &&
            e.Exception is ConsumeException);
    }

    [Fact]
    public async Task ExecuteAsync_GeneratorFailure_LogsAndDoesNotStopTheHostedService()
    {
        var databaseName = Guid.NewGuid().ToString();
        var timestamp = new DateTimeOffset(2026, 12, 4, 14, 37, 0, TimeSpan.Zero);

        // The first publish throws, so InvoiceGenerator.GenerateAsync throws into the consumer.
        // A BackgroundService whose ExecuteAsync faults takes the whole host down
        // (BackgroundServiceExceptionBehavior.StopHost), including InvoicePaymentConsumer, so the
        // guard under test is that one bad usage message neither stops the loop nor faults the
        // service. The second message is only billed because the first failure was contained.
        var publisher = new RecordingInvoiceGeneratedPublisher(failFirstPublishes: 1);
        var provider = BuildProvider(databaseName, publisher);

        var consumer = new Mock<IConsumer<string, UsageAggregated>>();
        consumer.Setup(c => c.Subscribe("usage.aggregated"));
        consumer.SetupSequence(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(Aggregated("ACC-1001", timestamp, timestamp.AddHours(1), 42.5))
            .Returns(Aggregated("ACC-2002", timestamp.AddHours(1), timestamp.AddHours(2), 30.0))
            .Throws(new OperationCanceledException());

        var logger = new CapturingLogger<UsageAggregatedConsumer>();
        var service = new UsageAggregatedConsumer(consumer.Object, provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<IDeadLetterProducer>(), logger);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await service.StartAsync(cts.Token);
        await WaitForAsync(publisher.FirstPublish, service);

        // Only the second account was billed: the failure was swallowed per message.
        var invoice = Assert.Single(publisher.Published);
        Assert.Equal("ACC-2002", invoice.AccountId);

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message == "Failed to generate invoice for account ACC-1001" &&
            e.Exception is InvalidOperationException);

        // The recovery claim in the consumer's catch block, asserted directly: ExecuteAsync did
        // not fault, so the host would have kept consuming.
        Assert.NotNull(service.ExecuteTask);
        Assert.False(service.ExecuteTask!.IsFaulted);
    }

    [Fact]
    public async Task ExecuteAsync_CancellationDuringConsume_StopsPollingWithoutLogging()
    {
        var databaseName = Guid.NewGuid().ToString();
        var publisher = new RecordingInvoiceGeneratedPublisher();
        var provider = BuildProvider(databaseName, publisher);

        var consumer = new Mock<IConsumer<string, UsageAggregated>>();
        consumer.Setup(c => c.Subscribe("usage.aggregated"));
        consumer.Setup(c => c.Consume(It.IsAny<CancellationToken>())).Throws<OperationCanceledException>();

        var logger = new CapturingLogger<UsageAggregatedConsumer>();
        var service = new UsageAggregatedConsumer(consumer.Object, provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<IDeadLetterProducer>(), logger);

        using var cts = new CancellationTokenSource();
        await service.StartAsync(cts.Token);

        // The catch that breaks the loop must end ExecuteAsync on its own - a hosted service that
        // only exits when the host says so would hang shutdown behind a blocking Consume.
        var completed = await Task.WhenAny(service.ExecuteTask!, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Same(service.ExecuteTask, completed);
        await service.StopAsync(CancellationToken.None);

        Assert.False(service.ExecuteTask!.IsFaulted);
        Assert.Empty(publisher.Published);
        Assert.Empty(logger.Entries);
    }

    // The scale-in boundary: the usage-aggregation producer is gone, so every poll is empty for a
    // sustained stretch. The consumer must stay healthy through idle - N skip warnings and nothing
    // billed - and then terminate cleanly when the host stops it, leaving ExecuteTask un-faulted.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_SustainedEmptyPolls_BillsNothingAndStopsCleanly(bool messageIsNull)
    {
        var databaseName = Guid.NewGuid().ToString();
        var publisher = new RecordingInvoiceGeneratedPublisher();
        var provider = BuildProvider(databaseName, publisher);

        var emptyResult = messageIsNull
            ? new ConsumeResult<string, UsageAggregated>()
            : new ConsumeResult<string, UsageAggregated>
            {
                Message = new Message<string, UsageAggregated> { Key = "ACC-EMPTY" }
            };

        var consumer = new Mock<IConsumer<string, UsageAggregated>>();
        consumer.Setup(c => c.Subscribe("usage.aggregated"));
        var pollCount = 0;
        consumer.Setup(c => c.Consume(It.IsAny<CancellationToken>())).Returns(() =>
        {
            // Three sustained empty polls model the idle topic; the fourth is the host's shutdown.
            if (++pollCount <= 3)
            {
                return emptyResult;
            }

            throw new OperationCanceledException();
        });

        var logger = new CapturingLogger<UsageAggregatedConsumer>();
        var service = new UsageAggregatedConsumer(consumer.Object, provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<IDeadLetterProducer>(), logger);

        // Unbounded token: the loop must end because of the shutdown OCE, not a timer.
        using var cts = new CancellationTokenSource();
        await service.StartAsync(cts.Token);

        var completed = await Task.WhenAny(service.ExecuteTask!, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Same(service.ExecuteTask, completed);
        await service.StopAsync(CancellationToken.None);

        // Idle billed nothing: no invoice ever left this consumer.
        Assert.Empty(publisher.Published);

        // Exactly the three idle polls each logged one skip warning - no fault, no other log.
        Assert.Equal(3, logger.Entries.Count(e =>
            e.Level == LogLevel.Warning &&
            e.Message == "Skipping usage aggregated message with no payload"));
        Assert.Equal(3, logger.Entries.Count);

        Assert.False(service.ExecuteTask!.IsFaulted);
    }
}
