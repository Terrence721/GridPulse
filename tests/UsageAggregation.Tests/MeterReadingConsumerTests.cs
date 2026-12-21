using Confluent.Kafka;
using GridPulse.UsageAggregation.Avro;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using Moq;

namespace GridPulse.UsageAggregation.Tests;

public sealed class MeterReadingConsumerTests
{
    // A real ILogger double rather than Mock<ILogger>: ILogger.Log is generic, and a
    // Moq verify expression can only ever describe one Log<TState> instantiation, while
    // LogWarning actually invokes Log<FormattedLogValues>. Capturing the formatted output
    // sidesteps that matching problem and asserts on what was really logged.
    // (Same shape as AnomalyRelayConsumerTests' helper.)
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }

    // ReadingProcessor publishes after SaveChanges, so a publisher that records (and can
    // be made to fail) both proves the consumer reached the processor and gives the test a
    // completion signal to wait on instead of guessing at a delay. StartAsync returns
    // before the poll loop's first iteration finishes, so stopping too early would race
    // the very behavior under test.
    private sealed class RecordingUsageAggregatedPublisher : IUsageAggregatedPublisher
    {
        private readonly TaskCompletionSource _firstPublish = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<HourlyUsage> Published { get; } = [];
        public Task FirstPublish => _firstPublish.Task;

        public Task PublishAsync(HourlyUsage hourlyUsage, CancellationToken cancellationToken)
        {
            Published.Add(hourlyUsage);
            _firstPublish.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private static UsageAggregationDbContext CreateContext(string databaseName)
    {
        var options = new DbContextOptionsBuilder<UsageAggregationDbContext>()
            .UseInMemoryDatabase(databaseName)
            .Options;

        return new UsageAggregationDbContext(options);
    }

    // The consumer resolves ReadingProcessor through IServiceScopeFactory, exactly as the
    // registered host does, so the tests wire a real provider rather than mocking the
    // processor (which is sealed and unmockable anyway). contextFactory lets a test fail
    // scope resolution to stand in for a transient database failure.
    private static ServiceProvider BuildProvider(
        string databaseName,
        IUsageAggregatedPublisher publisher,
        Func<UsageAggregationDbContext>? contextFactory = null)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => contextFactory is null ? CreateContext(databaseName) : contextFactory());
        services.AddSingleton(publisher);
        // Resolved by the consumer itself (not inside a scope); a mock stands in because these
        // tests exercise the happy path and the processor-failure path, not the DLQ write.
        services.AddSingleton(Mock.Of<IDeadLetterProducer>());
        services.AddScoped(sp => new ReadingProcessor(
            sp.GetRequiredService<UsageAggregationDbContext>(),
            sp.GetRequiredService<IUsageAggregatedPublisher>()));

        return services.BuildServiceProvider();
    }

    private static ConsumeResult<string, MeterReadingRaw> Reading(
        string meterId,
        string accountId,
        DateTimeOffset timestamp,
        double kwh,
        string readingId) =>
        new()
        {
            Message = new Message<string, MeterReadingRaw>
            {
                Key = meterId,
                Value = new MeterReadingRaw
                {
                    MeterId = meterId,
                    AccountId = accountId,
                    TimestampUnixMilliseconds = timestamp.ToUnixTimeMilliseconds(),
                    Kwh = kwh,
                    ReadingId = readingId
                }
            }
        };

    // Every wait here is condition-driven, so this deadline only bounds how long a regression hangs before
    // it reports. 60s rather than 10s: with a mocked Consume the loop costs nothing but thread-pool
    // scheduling, and 10s was calibrated on an idle machine - running the whole solution alongside the live
    // AppHost stack, the consumer can be starved long enough to miss it.
    private static readonly TimeSpan WaitDeadline = TimeSpan.FromSeconds(60);

    // A mocked Consume returns instantly, so a bare Returns(...) turns the poll loop into
    // a spin that processes the same message thousands of times before the test can stop
    // it. Sequencing a final call that throws OperationCanceledException stands in for the
    // real consumer unblocking on shutdown, which ExecuteAsync reads as "stop polling" - so every test
    // starts its consumer with an unbounded token, for the same reason SustainedEmptyPolls writes one. A
    // token that expires on its own always beats the deadline below: it starts counting before StartAsync,
    // the deadline only after it returns, so it cancels the loop before the signal can ever be set, and a
    // healthy consumer fails with "never reached the point the test was waiting for".
    private static async Task WaitForAsync(Task signal, MeterReadingConsumer service)
    {
        var completed = await Task.WhenAny(signal, Task.Delay(WaitDeadline, TestContext.Current.CancellationToken));
        if (completed != signal)
        {
            throw new TimeoutException("MeterReadingConsumer never reached the point the test was waiting for.");
        }

        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ExecuteAsync_SubscribesAndProcessesReading_WithFieldsMappedToTheRequest()
    {
        var databaseName = Guid.NewGuid().ToString();
        var publisher = new RecordingUsageAggregatedPublisher();
        var provider = BuildProvider(databaseName, publisher);
        var readingId = Guid.NewGuid();
        var timestamp = new DateTimeOffset(2026, 12, 4, 14, 37, 0, TimeSpan.Zero);

        var consumer = new Mock<IConsumer<string, MeterReadingRaw>>();
        consumer.Setup(c => c.Subscribe("meter.readings.raw"));
        consumer.SetupSequence(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(Reading("MTR-100-Elm St", "ACC-1", timestamp, 2.5, readingId.ToString()))
            .Throws(new OperationCanceledException());

        var logger = new CapturingLogger<MeterReadingConsumer>();
        var service = new MeterReadingConsumer(consumer.Object, provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<IDeadLetterProducer>(), logger);

        using var cts = new CancellationTokenSource();
        await service.StartAsync(cts.Token);
        await WaitForAsync(publisher.FirstPublish, service);

        consumer.Verify(c => c.Subscribe("meter.readings.raw"), Times.Once);

        await using var dbContext = CreateContext(databaseName);
        var processed = Assert.Single(dbContext.ProcessedReadings);
        Assert.Equal(readingId, processed.ReadingId);
        Assert.Equal("MTR-100-Elm St", processed.MeterId);
        Assert.Equal("ACC-1", processed.AccountId);
        Assert.Equal(2.5, processed.Kwh);
        // The Avro field is a unix-milliseconds long; the request carries a DateTimeOffset.
        Assert.Equal(timestamp, processed.Timestamp);

        // The rollup row is ReadingProcessor's own contract, but its presence proves the
        // consumer wired the whole path rather than just swallowing the message.
        var hourlyUsage = Assert.Single(dbContext.HourlyUsages);
        Assert.Equal(2.5, hourlyUsage.TotalKwh);
        Assert.Empty(logger.Entries);
    }

    // AccountId is declared non-nullable on the record, yet the schema gives it a "" default - which is
    // exactly how a writer on an older schema gets away without the field, and how a future
    // ["null","string"] union would deliver nothing. string.IsNullOrEmpty is the guard that covers both
    // shapes, so both are pinned: "" from the default, null from a union or a hand-built message.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task ExecuteAsync_SkipsReading_WithMissingAccountId_AndKeepsPolling(string? accountId)
    {
        var databaseName = Guid.NewGuid().ToString();
        var publisher = new RecordingUsageAggregatedPublisher();
        var provider = BuildProvider(databaseName, publisher);
        var timestamp = new DateTimeOffset(2026, 12, 4, 14, 37, 0, TimeSpan.Zero);
        var skippedReadingId = Guid.NewGuid();
        var goodReadingId = Guid.NewGuid();

        // The second message only gets processed because the first was skipped without
        // killing the loop - so waiting on its publish proves both halves at once.
        var consumer = new Mock<IConsumer<string, MeterReadingRaw>>();
        consumer.Setup(c => c.Subscribe("meter.readings.raw"));
        consumer.SetupSequence(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(Reading("MTR-100-Elm St", accountId!, timestamp, 2.5, skippedReadingId.ToString()))
            .Returns(Reading("MTR-200-Elm St", "ACC-1", timestamp, 1.75, goodReadingId.ToString()))
            .Throws(new OperationCanceledException());

        var logger = new CapturingLogger<MeterReadingConsumer>();
        var service = new MeterReadingConsumer(consumer.Object, provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<IDeadLetterProducer>(), logger);

        using var cts = new CancellationTokenSource();
        await service.StartAsync(cts.Token);
        await WaitForAsync(publisher.FirstPublish, service);

        await using var dbContext = CreateContext(databaseName);
        var processed = Assert.Single(dbContext.ProcessedReadings);
        Assert.Equal(goodReadingId, processed.ReadingId);

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message == $"Skipping meter reading {skippedReadingId} from MTR-100-Elm St with no AccountId");
    }

    // An idle topic is the normal case for a poll loop, and Confluent's Consume signals it two ways: a
    // result whose Message is null outright (what a real empty poll returns - ConsumeResult.Message is null
    // by default) and a Message that carries a key but no Value. Both arrive outside the try/catch that
    // guards Consume, so reading .Value straight off Message is a NullReferenceException no catch sees -
    // which faults the BackgroundService and, under the default StopHost behavior, ends meter-reading
    // processing for the life of the process. The following good reading is the proof the loop survived.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_EmptyPollIsSkipped_AndNextReadingStillProcessed(bool messageIsNull)
    {
        var databaseName = Guid.NewGuid().ToString();
        var publisher = new RecordingUsageAggregatedPublisher();
        var provider = BuildProvider(databaseName, publisher);
        var timestamp = new DateTimeOffset(2026, 12, 4, 14, 37, 0, TimeSpan.Zero);
        var goodReadingId = Guid.NewGuid();

        var emptyResult = messageIsNull
            ? new ConsumeResult<string, MeterReadingRaw>()
            : new ConsumeResult<string, MeterReadingRaw>
            {
                Message = new Message<string, MeterReadingRaw> { Key = "MTR-EMPTY" }
            };

        var consumer = new Mock<IConsumer<string, MeterReadingRaw>>();
        consumer.Setup(c => c.Subscribe("meter.readings.raw"));
        consumer.SetupSequence(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(emptyResult)
            .Returns(Reading("MTR-200-Elm St", "ACC-1", timestamp, 1.75, goodReadingId.ToString()))
            .Throws(new OperationCanceledException());

        var logger = new CapturingLogger<MeterReadingConsumer>();
        var service = new MeterReadingConsumer(consumer.Object, provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<IDeadLetterProducer>(), logger);

        using var cts = new CancellationTokenSource();
        await service.StartAsync(cts.Token);
        await WaitForAsync(publisher.FirstPublish, service);

        // The empty message was skipped, not processed: only the good reading reached the processor.
        await using var dbContext = CreateContext(databaseName);
        var processed = Assert.Single(dbContext.ProcessedReadings);
        Assert.Equal(goodReadingId, processed.ReadingId);

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message == "Skipping meter reading message with no payload");

        // The empty poll neither faulted the service nor its surrounding catch block.
        Assert.NotNull(service.ExecuteTask);
        Assert.False(service.ExecuteTask!.IsFaulted);
    }

    // The scale-in boundary: the meter-reading producer is gone, so every poll is empty for a
    // sustained stretch. The consumer must stay healthy through idle - N skip warnings and nothing
    // published - and then terminate cleanly when the host stops it, leaving ExecuteTask un-faulted.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_SustainedEmptyPolls_PublishesNothingAndStopsCleanly(bool messageIsNull)
    {
        var databaseName = Guid.NewGuid().ToString();
        var publisher = new RecordingUsageAggregatedPublisher();
        var provider = BuildProvider(databaseName, publisher);

        var emptyResult = messageIsNull
            ? new ConsumeResult<string, MeterReadingRaw>()
            : new ConsumeResult<string, MeterReadingRaw>
            {
                Message = new Message<string, MeterReadingRaw> { Key = "MTR-EMPTY" }
            };

        var consumer = new Mock<IConsumer<string, MeterReadingRaw>>();
        consumer.Setup(c => c.Subscribe("meter.readings.raw"));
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

        var logger = new CapturingLogger<MeterReadingConsumer>();
        var service = new MeterReadingConsumer(consumer.Object, provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<IDeadLetterProducer>(), logger);

        // Unbounded token: the loop must end because of the shutdown OCE, not a timer.
        using var cts = new CancellationTokenSource();
        await service.StartAsync(cts.Token);

        var completed = await Task.WhenAny(service.ExecuteTask!, Task.Delay(WaitDeadline, TestContext.Current.CancellationToken));
        Assert.Same(service.ExecuteTask, completed);
        await service.StopAsync(CancellationToken.None);

        // Idle published nothing: no aggregated usage ever left this consumer.
        Assert.Empty(publisher.Published);

        // Exactly the three idle polls each logged one skip warning - no fault, no other log.
        Assert.Equal(3, logger.Entries.Count(e =>
            e.Level == LogLevel.Warning &&
            e.Message == "Skipping meter reading message with no payload"));
        Assert.Equal(3, logger.Entries.Count);

        // The idle stretch neither faulted the service nor its surrounding catch block.
        Assert.False(service.ExecuteTask!.IsFaulted);
    }

    // Guid.TryParse rejects all three shapes: garbage, "" and a null ReadingId. The first two are what a
    // loose producer really sends (the schema has no pattern on the field), and the null is what a hand-built
    // record or a future ["null","string"] union would deliver - the one TryParse guard covers it either way.
    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("")]
    [InlineData(null)]
    public async Task ExecuteAsync_SkipsReading_WithUnparseableReadingId_AndKeepsPolling(string? readingId)
    {
        var databaseName = Guid.NewGuid().ToString();
        var publisher = new RecordingUsageAggregatedPublisher();
        var provider = BuildProvider(databaseName, publisher);
        var timestamp = new DateTimeOffset(2026, 12, 4, 14, 37, 0, TimeSpan.Zero);
        var goodReadingId = Guid.NewGuid();

        var consumer = new Mock<IConsumer<string, MeterReadingRaw>>();
        consumer.Setup(c => c.Subscribe("meter.readings.raw"));
        consumer.SetupSequence(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(Reading("MTR-100-Elm St", "ACC-1", timestamp, 2.5, readingId!))
            .Returns(Reading("MTR-200-Elm St", "ACC-1", timestamp, 1.75, goodReadingId.ToString()))
            .Throws(new OperationCanceledException());

        var logger = new CapturingLogger<MeterReadingConsumer>();
        var service = new MeterReadingConsumer(consumer.Object, provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<IDeadLetterProducer>(), logger);

        using var cts = new CancellationTokenSource();
        await service.StartAsync(cts.Token);
        await WaitForAsync(publisher.FirstPublish, service);

        await using var dbContext = CreateContext(databaseName);
        var processed = Assert.Single(dbContext.ProcessedReadings);
        Assert.Equal(goodReadingId, processed.ReadingId);
        Assert.Empty(dbContext.HourlyUsages.Where(u => u.TotalKwh == 2.5));

        // The structured-log formatter renders a null placeholder as "(null)" while an empty string stays
        // empty, so the expected line follows the formatter, not C# interpolation - this is literally what
        // an operator sees when a producer sends the field missing.
        var displayedReadingId = readingId ?? "(null)";
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message == $"Skipping meter reading from MTR-100-Elm St with invalid ReadingId '{displayedReadingId}'");
    }

    [Fact]
    public async Task ExecuteAsync_LogsAndKeepsPolling_OnConsumeException()
    {
        var databaseName = Guid.NewGuid().ToString();
        var publisher = new RecordingUsageAggregatedPublisher();
        var provider = BuildProvider(databaseName, publisher);

        // The second poll only runs because the first one's ConsumeException was caught and
        // the loop continued - so waiting on it proves both that the failure did not kill
        // the hosted service and that it was logged.
        var secondPollStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var consumer = new Mock<IConsumer<string, MeterReadingRaw>>();
        consumer.Setup(c => c.Subscribe("meter.readings.raw"));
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

        var logger = new CapturingLogger<MeterReadingConsumer>();
        var service = new MeterReadingConsumer(consumer.Object, provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<IDeadLetterProducer>(), logger);

        using var cts = new CancellationTokenSource();
        await service.StartAsync(cts.Token);
        await WaitForAsync(secondPollStarted.Task, service);

        // Nothing reached the processor: there was no message to process.
        Assert.Empty(publisher.Published);

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message == "Failed to consume a meter reading message" &&
            e.Exception is ConsumeException);
    }

    [Fact]
    public async Task ExecuteAsync_ProcessorFailure_LogsAndDoesNotStopTheHostedService()
    {
        var databaseName = Guid.NewGuid().ToString();
        var publisher = new RecordingUsageAggregatedPublisher();
        var timestamp = new DateTimeOffset(2026, 12, 4, 14, 37, 0, TimeSpan.Zero);
        var failedReadingId = Guid.NewGuid();
        var goodReadingId = Guid.NewGuid();

        // The first reading's scope resolution throws, standing in for a transient database
        // error. A BackgroundService whose ExecuteAsync faults would take the whole host
        // down (BackgroundServiceExceptionBehavior.StopHost), so the guard under test is
        // that one bad reading neither stops the loop nor faults the service.
        var scopeAttempts = 0;
        var provider = BuildProvider(databaseName, publisher, () =>
        {
            if (++scopeAttempts == 1)
            {
                throw new InvalidOperationException("simulated transient database failure");
            }

            return CreateContext(databaseName);
        });

        var consumer = new Mock<IConsumer<string, MeterReadingRaw>>();
        consumer.Setup(c => c.Subscribe("meter.readings.raw"));
        consumer.SetupSequence(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(Reading("MTR-100-Elm St", "ACC-1", timestamp, 2.5, failedReadingId.ToString()))
            .Returns(Reading("MTR-200-Elm St", "ACC-1", timestamp, 1.75, goodReadingId.ToString()))
            .Throws(new OperationCanceledException());

        var logger = new CapturingLogger<MeterReadingConsumer>();
        var service = new MeterReadingConsumer(consumer.Object, provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<IDeadLetterProducer>(), logger);

        using var cts = new CancellationTokenSource();
        await service.StartAsync(cts.Token);
        await WaitForAsync(publisher.FirstPublish, service);

        await using var dbContext = CreateContext(databaseName);
        var processed = Assert.Single(dbContext.ProcessedReadings);
        Assert.Equal(goodReadingId, processed.ReadingId);

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message == $"Failed to process meter reading {failedReadingId} from MTR-100-Elm St" &&
            e.Exception is InvalidOperationException);

        // The recovery claim in MeterReadingConsumer's catch block, asserted directly:
        // ExecuteAsync did not fault, so the host would have kept consuming.
        Assert.NotNull(service.ExecuteTask);
        Assert.False(service.ExecuteTask!.IsFaulted);
    }

    // The catch around the poll has an OperationCanceledException arm that breaks the loop, and a separate
    // catch (Exception) arm around the processing. ReadingProcessor forwards stoppingToken and SaveChanges
    // can throw OCE on its own - so an OCE arriving from the processing side must land in the general arm,
    // not be mistaken for shutdown, or one cancelled unit of work would silently end meter-reading
    // processing for the life of the process. stoppingToken itself is never cancelled here, which is what
    // makes the next reading's publish the proof that the loop is still polling.
    [Fact]
    public async Task ExecuteAsync_ProcessorThrowsOperationCanceled_LogsIt_AndKeepsPolling()
    {
        var databaseName = Guid.NewGuid().ToString();
        var publisher = new RecordingUsageAggregatedPublisher();
        var timestamp = new DateTimeOffset(2026, 12, 4, 14, 37, 0, TimeSpan.Zero);
        var cancelledReadingId = Guid.NewGuid();
        var goodReadingId = Guid.NewGuid();

        var scopeAttempts = 0;
        var provider = BuildProvider(databaseName, publisher, () =>
        {
            if (++scopeAttempts == 1)
            {
                throw new OperationCanceledException("simulated cancellation inside reading processing");
            }

            return CreateContext(databaseName);
        });

        var consumer = new Mock<IConsumer<string, MeterReadingRaw>>();
        consumer.Setup(c => c.Subscribe("meter.readings.raw"));
        consumer.SetupSequence(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(Reading("MTR-100-Elm St", "ACC-1", timestamp, 2.5, cancelledReadingId.ToString()))
            .Returns(Reading("MTR-200-Elm St", "ACC-1", timestamp, 1.75, goodReadingId.ToString()))
            .Throws(new OperationCanceledException());

        var logger = new CapturingLogger<MeterReadingConsumer>();
        var service = new MeterReadingConsumer(consumer.Object, provider.GetRequiredService<IServiceScopeFactory>(), provider.GetRequiredService<IDeadLetterProducer>(), logger);

        using var cts = new CancellationTokenSource();
        await service.StartAsync(cts.Token);
        await WaitForAsync(publisher.FirstPublish, service);

        await using var dbContext = CreateContext(databaseName);
        var processed = Assert.Single(dbContext.ProcessedReadings);
        Assert.Equal(goodReadingId, processed.ReadingId);

        // Logged as a processing failure, which is the general arm's message - the loop-terminating
        // OCE arm logs nothing at all.
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message == $"Failed to process meter reading {cancelledReadingId} from MTR-100-Elm St" &&
            e.Exception is OperationCanceledException);

        Assert.NotNull(service.ExecuteTask);
        Assert.False(service.ExecuteTask!.IsFaulted);
    }
}
