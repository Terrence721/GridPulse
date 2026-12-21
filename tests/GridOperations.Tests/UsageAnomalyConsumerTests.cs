using Confluent.Kafka;
using GridPulse.GridOperations.Avro;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;

namespace GridPulse.GridOperations.Tests;

// UsageAnomalyConsumer is the only hosted service in GridOperations, and until now the only production
// class in the service with no test at all. It is covered here the way MeterReadingConsumer and
// InvoicePaymentConsumer are (see MeterReadingConsumerTests): the loop is driven through StartAsync with
// a mocked IConsumer, and the wait is on something the consumer only does once it has actually handled a
// message - never on a guessed delay, because StartAsync returns before the first loop iteration finishes.
//
// The seam that proves "it handled it" differs from UsageAggregation's, though. UsageAggregation publishes
// a follow-up message, so its tests wait on a TaskCompletionSource handed to a fake publisher. GridOperations
// publishes nothing: it looks the meter up over HTTP and then hands the anomaly to WorkOrderCorrelationProcessor.
// Both of those are the seams here - the HttpClient through IHttpClientFactory, and the processor through a
// real ServiceProvider - and the processor is the one the loop waits on, so the signal is the row it writes
// into an InMemory database named by the test.
public sealed class UsageAnomalyConsumerTests
{
    // Anomaly whose meter is 97 on Maple Ave, five numbers below a draft seeded at 102, inside the
    // correlator's 10-number window. That combination is what makes the processor create an Outage rather
    // than a second draft, so the assertion below reads one row and knows the whole chain ran.
    private const string MeterId = "MTR-97-Maple Ave";
    private const string StreetName = "Maple Ave";

    // 2023-11-14T22:13:45.000Z. The consumer converts this to DateTimeOffset.FromUnixTimeMilliseconds,
    // so a fixed value here is what lets a test assert the conversion rather than compare two UtcNow calls.
    private const long LastSeenAtUnixMs = 1700000025000L;

    private static UsageAnomalyDetected CreateAnomaly(string meterId = MeterId, string accountId = "acct-7", long lastSeenAtUnixMs = LastSeenAtUnixMs) =>
        new()
        {
            MeterId = meterId,
            AccountId = accountId,
            LastSeenAtUnixMilliseconds = lastSeenAtUnixMs
        };

    private static ConsumeResult<string, UsageAnomalyDetected> Poll(UsageAnomalyDetected anomaly) =>
        new() { Message = new Message<string, UsageAnomalyDetected> { Value = anomaly } };

    // GET /meters/{meterId} answered from a delegate, so no port is listening and no Aspire orchestration
    // is needed. The body is camelCase because that is what minimal APIs write - AccountCustomer's
    // MapGet("/meters/{meterId}") returns Results.Ok(meter) through the default JSON options - and
    // GetFromJsonAsync matches property names case-insensitively against the consumer's private
    // MeterLookupResponse record.
    private static FakeHttpClientFactory MeterClient(string streetName, int streetNumber) =>
        new(new Dictionary<string, HttpMessageHandler>
        {
            ["account-customer"] = new FakeHttpMessageHandler((_, _) => Task.FromResult(
                new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $"{{\"streetName\":\"{streetName}\",\"streetNumber\":{streetNumber}}}",
                        Encoding.UTF8,
                        "application/json")
                }))
        });

    // 404 rather than an empty body or a 500: AccountCustomer answers an unknown meter id with
    // Results.NotFound(), and the consumer's inner catch is selective - it only treats a 404 as "no such
    // meter", so the status code here is the thing under test as much as the skip is.
    private static FakeHttpClientFactory NotFoundMeterClient() =>
        new(new Dictionary<string, HttpMessageHandler>
        {
            ["account-customer"] = new FakeHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)))
        });

    // A 401 is a misconfiguration, not a data gap: the M2M credential the account-customer handler
    // mints is missing or rotated, so every later lookup hits the same wall. The consumer must not
    // treat it as the 404 "no such meter" path (that would log the wrong reason and hide the real
    // cause); it logs a credential-specific warning and skips just this message, keeping the loop
    // alive to self-heal once the credential is fixed.
    private static FakeHttpClientFactory UnauthorizedMeterClient() =>
        new(new Dictionary<string, HttpMessageHandler>
        {
            ["account-customer"] = new FakeHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized)))
        });

    // The consumer builds WorkOrderCorrelationProcessor through GetRequiredService on a scope, and that
    // processor is sealed with a concrete constructor (DbContext, OutageCorrelator,
    // WorkOrderStatusTransitioner), so it cannot be replaced by a mock - the container has to build it for
    // real. Same shape as UsageAggregation's BuildProvider, plus the two singletons the processor needs.
    private static ServiceProvider BuildProvider(string databaseName)
    {
        var services = new ServiceCollection();

        services.AddDbContext<GridOperationsDbContext>(options => options.UseInMemoryDatabase(databaseName));
        services.AddSingleton(new OutageCorrelator(Microsoft.Extensions.Options.Options.Create(new GridOperationsOptions
        {
            CorrelationAddressWindow = 10,
            CorrelationTimeWindowSeconds = 60
        })));
        services.AddSingleton<WorkOrderStatusTransitioner>();
        services.AddScoped<WorkOrderCorrelationProcessor>();
        // The consumer takes the dead-letter producer directly, so the provider has to resolve it.
        // Mocked because no test here feeds a poison record - the ctor only needs a non-null instance.
        services.AddSingleton(Mock.Of<IDeadLetterProducer>());

        return services.BuildServiceProvider();
    }

    // Seeded 30 seconds before the anomaly: OutageCorrelator only counts a draft as nearby when
    // |draft.CreatedAt - anomaly.LastSeenAt| is within CorrelationTimeWindowSeconds (60 in BuildProvider),
    // so this is the closest whole-minute-friendly value that leaves it in range while still being earlier
    // than the anomaly - which is what makes CreateOutage keep it as the one surviving draft (earliest
    // CreatedAt) and remove none.
    private static async Task SeedDraftAsync(string databaseName)
    {
        using var context = new GridOperationsDbContext(
            new DbContextOptionsBuilder<GridOperationsDbContext>().UseInMemoryDatabase(databaseName).Options);

        context.WorkOrders.Add(new WorkOrder
        {
            Id = Guid.NewGuid(),
            HazardType = WorkOrderHazardTypes.SuspectedOutage,
            MeterId = "MTR-102-Maple Ave",
            AccountId = "acct-102",
            StreetName = StreetName,
            StreetNumber = 102,
            Description = "Auto-detected",
            Status = "Reported",
            CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(LastSeenAtUnixMs).AddSeconds(-30),
            UpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(LastSeenAtUnixMs).AddSeconds(-30)
        });

        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    // A context of the test's own, pointed at the same InMemory store the processor wrote to. Nothing here
    // may assert against the instance the processor used - an InMemory context hands back whatever its own
    // change tracker is holding - and it cannot be resolved from the consumer's provider either: AddDbContext
    // registers the context as scoped, so the scope that handed it out disposes it the moment it is disposed,
    // which is before any assertion runs against it.
    private static GridOperationsDbContext ReadContext(string databaseName) =>
        new(new DbContextOptionsBuilder<GridOperationsDbContext>().UseInMemoryDatabase(databaseName).Options);

    // The whole path, end to end: subscribe, poll, look the meter up, build the anomaly, correlate it,
    // persist. Asserted on the row the processor writes, because the consumer has no publisher to spy on.
    [Fact]
    public async Task ExecuteAsync_SubscribesLooksUpTheMeterAndCorrelatesTheAnomaly()
    {
        var databaseName = Guid.NewGuid().ToString();
        await SeedDraftAsync(databaseName);

        var consumer = new Mock<IConsumer<string, UsageAnomalyDetected>>();
        consumer.SetupSequence(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(Poll(CreateAnomaly()))
            .Throws(new OperationCanceledException());

        var logger = new CapturingLogger<UsageAnomalyConsumer>();
        using var provider = BuildProvider(databaseName);
        using var service = new UsageAnomalyConsumer(
            consumer.Object,
            provider.GetRequiredService<IServiceScopeFactory>(),
            MeterClient(StreetName, 97),
            provider.GetRequiredService<IDeadLetterProducer>(),
            logger);

        await RunUntilAsync(service, async () =>
        {
            using var context = ReadContext(databaseName);
            return await context.Outages.AsNoTracking().CountAsync(TestContext.Current.CancellationToken) == 1;
        });

        consumer.Verify(c => c.Subscribe("usage.anomaly.detected"), Times.Once);

        // The meter id drives the lookup path, and the street name and number come from the meter service -
        // not from the Avro message, which carries neither. The anomaly's own last-seen timestamp is what
        // the correlator's time window is measured against, so it is checked on the outage's range.
        using (var context = ReadContext(databaseName))
        {
            var outage = Assert.Single(await context.Outages.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));
            Assert.Equal(StreetName, outage.StreetName);

            // 97 (this anomaly) through 102 (the seeded draft five numbers away, inside the 10-number
            // window): CreateOutage takes the min and max across both.
            Assert.Equal(97, outage.StreetNumberRangeStart);
            Assert.Equal(102, outage.StreetNumberRangeEnd);
            Assert.Equal("Suspected", outage.Status);

            var draft = Assert.Single(await context.WorkOrders.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));
            Assert.Equal("MTR-102-Maple Ave", draft.MeterId);
            Assert.Equal(outage.Id, draft.OutageId);
        }

        Assert.Empty(logger.Entries);
    }

    // The lookup is made against the client Program.cs names "account-customer", with the meter id escaped
    // into the path - a meter id containing a space or a slash has to arrive as one path segment.
    [Fact]
    public async Task ExecuteAsync_LooksTheMeterUpByNameOnTheAccountCustomerClient()
    {
        var databaseName = Guid.NewGuid().ToString();
        var requestedPaths = new List<string>();

        var handlers = new Dictionary<string, HttpMessageHandler>
        {
            ["account-customer"] = new FakeHttpMessageHandler((request, _) =>
            {
                requestedPaths.Add(request.RequestUri!.PathAndQuery);
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
            })
        };

        var consumer = new Mock<IConsumer<string, UsageAnomalyDetected>>();
        consumer.SetupSequence(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(Poll(CreateAnomaly(meterId: "MTR 100/Elm St")))
            .Throws(new OperationCanceledException());

        var logger = new CapturingLogger<UsageAnomalyConsumer>();
        using var provider = BuildProvider(databaseName);
        using var service = new UsageAnomalyConsumer(
            consumer.Object,
            provider.GetRequiredService<IServiceScopeFactory>(),
            new FakeHttpClientFactory(handlers),
            provider.GetRequiredService<IDeadLetterProducer>(),
            logger);

        // The unknown-meter warning is the last thing the loop does before polling again, so seeing it in
        // the log means the request was already made.
        await RunUntilAsync(service, () => Task.FromResult(
            logger.Entries.Any(e => e.Message.StartsWith("Usage anomaly for unknown meter", StringComparison.Ordinal))));

        Assert.Equal("/meters/MTR%20100%2FElm%20St", Assert.Single(requestedPaths));
    }

    // A meter the account service does not know about cannot be correlated: without a street name and
    // number there is nothing to match against outages and drafts. The consumer skips it and keeps the
    // loop alive rather than creating a work order with a null address.
    [Fact]
    public async Task ExecuteAsync_UnknownMeter_LogsAndSkipsCorrelation()
    {
        var databaseName = Guid.NewGuid().ToString();

        var consumer = new Mock<IConsumer<string, UsageAnomalyDetected>>();
        consumer.SetupSequence(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(Poll(CreateAnomaly(meterId: "MTR-DOES-NOT-EXIST")))
            .Throws(new OperationCanceledException());

        var logger = new CapturingLogger<UsageAnomalyConsumer>();
        using var provider = BuildProvider(databaseName);
        using var service = new UsageAnomalyConsumer(
            consumer.Object,
            provider.GetRequiredService<IServiceScopeFactory>(),
            NotFoundMeterClient(),
            provider.GetRequiredService<IDeadLetterProducer>(),
            logger);

        // The skip is the only thing this loop does for an unknown meter, so the warning is the signal - and
        // the loop has nothing left to do after it, which is why waiting here does not risk cutting the
        // second poll short the way the failure tests have to.
        await RunUntilAsync(service, () => Task.FromResult(logger.Entries.Count == 1));

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Exception is null &&
            e.Message == $"Usage anomaly for unknown meter MTR-DOES-NOT-EXIST - skipping");

        using var context = ReadContext(databaseName);
        Assert.Empty(await context.WorkOrders.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));
        Assert.Empty(await context.Outages.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));

        // One entry, and it is the skip rather than a fault: the null came from the 404 being caught, not
        // from GetFromJsonAsync throwing on a status the consumer does not recognise.
        var entry = Assert.Single(logger.Entries);
        Assert.Null(entry.Exception);
    }

    // The 401 branch of the meter lookup. The 404 path above is a data gap - "no such meter" -
    // and falls through to the meter = null skip. A 401 is a credential wall: every later
    // message hits the same rejection, so the consumer skips just this message with a warning
    // that names the M2M credential, and the loop keeps polling so it self-heals once the
    // credential is fixed rather than burying the cause under "unknown meter".
    [Fact]
    public async Task ExecuteAsync_UnauthorizedMeterLookup_LogsTheM2MWarningAndSkips()
    {
        var databaseName = Guid.NewGuid().ToString();

        var consumer = new Mock<IConsumer<string, UsageAnomalyDetected>>();
        consumer.SetupSequence(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(Poll(CreateAnomaly(meterId: "MTR-DOES-NOT-EXIST")))
            .Throws(new OperationCanceledException());

        var logger = new CapturingLogger<UsageAnomalyConsumer>();
        using var provider = BuildProvider(databaseName);
        using var service = new UsageAnomalyConsumer(
            consumer.Object,
            provider.GetRequiredService<IServiceScopeFactory>(),
            UnauthorizedMeterClient(),
            provider.GetRequiredService<IDeadLetterProducer>(),
            logger);

        // The skip is the only thing this loop does for a rejected lookup, so the warning is
        // the signal - and the loop has nothing left to do after it, which is why waiting here
        // does not risk cutting the second poll short the way the failure tests have to.
        await RunUntilAsync(service, () => Task.FromResult(logger.Entries.Count == 1));

        // The template's {Status} renders as the status code's name and {MeterId} as the raw id.
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Exception is null &&
            e.Message == "account-customer rejected the M2M meter lookup (Unauthorized) - the M2M client " +
                "credentials are probably unconfigured; skipping the usage anomaly for meter MTR-DOES-NOT-EXIST.");

        // The lookup was rejected, not merely empty: nothing reached the correlator.
        using var context = ReadContext(databaseName);
        Assert.Empty(await context.WorkOrders.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));
        Assert.Empty(await context.Outages.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));
    }

    // The processor is where the database work happens, and its failure is caught by a catch-all rather
    // than by a handler for a specific exception. A hosted service whose ExecuteAsync faults stops the
    // whole process (BackgroundServiceExceptionBehavior.StopHost), which for this consumer would mean one
    // bad anomaly taking the API down with it - so "logged, loop still polling" is the behaviour worth
    // holding in place. Asserted by giving the next poll a real anomaly and watching that one get
    // processed.
    [Fact]
    public async Task ExecuteAsync_ProcessorFailure_LogsAndKeepsPolling()
    {
        var databaseName = Guid.NewGuid().ToString();
        const string failingMeterId = "MTR-FAILING-Maple Ave";
        const string survivingMeterId = "MTR-102-Maple Ave";

        // The processor is sealed with a concrete constructor, so nothing here can hand it a fake - the
        // failure has to come from inside the save it performs. Same container as every other test in this
        // class, with an interceptor on the save step. It shares this test's database name so the second
        // poll's row lands where the read-back below looks for it.
        using var provider = BuildFailingProvider(databaseName, failingMeterId);

        var consumer = new Mock<IConsumer<string, UsageAnomalyDetected>>();
        consumer.SetupSequence(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(Poll(CreateAnomaly(meterId: failingMeterId)))
            .Returns(Poll(CreateAnomaly(meterId: survivingMeterId)))
            .Throws(new OperationCanceledException());

        var logger = new CapturingLogger<UsageAnomalyConsumer>();
        using var service = new UsageAnomalyConsumer(
            consumer.Object,
            provider.GetRequiredService<IServiceScopeFactory>(),
            MeterClient(StreetName, 97),
            provider.GetRequiredService<IDeadLetterProducer>(),
            logger);

        // Waiting on the second poll's row, not on the failure log. If the wait were on the log, StopAsync
        // could cancel the loop between the failure and the next Consume - the loop re-checks
        // stoppingToken at the top, so the second poll would never be read and the test would report a
        // consumer that stopped polling when in fact it was only stopped by the test.
        await RunUntilAsync(service, async () =>
        {
            using var context = new GridOperationsDbContext(
                new DbContextOptionsBuilder<GridOperationsDbContext>().UseInMemoryDatabase(databaseName).Options);

            return await context.WorkOrders.AsNoTracking().AnyAsync(
                w => w.MeterId == survivingMeterId, TestContext.Current.CancellationToken);
        });

        var failure = Assert.Single(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message == $"Failed to process usage anomaly for meter {failingMeterId}");
        Assert.IsType<InvalidOperationException>(failure.Exception);

        // Still polling, and polling well: the second anomaly went through the same container without
        // producing a failure entry, so the write above was refused by the database step, not by a
        // container that could not build the processor at all.
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(survivingMeterId, StringComparison.Ordinal));

        using (var context = new GridOperationsDbContext(
                   new DbContextOptionsBuilder<GridOperationsDbContext>().UseInMemoryDatabase(databaseName).Options))
        {
            var draft = Assert.Single(await context.WorkOrders.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));
            Assert.Equal(survivingMeterId, draft.MeterId);
        }
    }

    // A poll that throws ConsumeException - a deserialization failure, a broker error - is caught where it
    // happens, before any message value exists, so it cannot reach the meter lookup or the processor at all.
    // The consumer logs it and polls again. Proved the same way every other test here proves it: a second,
    // successful poll whose row is read back, rather than the log alone, because a loop that logged and then
    // exited would produce that log too.
    [Fact]
    public async Task ExecuteAsync_ConsumeException_LogsAndKeepsPolling()
    {
        var databaseName = Guid.NewGuid().ToString();
        const string survivingMeterId = "MTR-102-Maple Ave";

        var consumer = new Mock<IConsumer<string, UsageAnomalyDetected>>();
        consumer.SetupSequence(c => c.Consume(It.IsAny<CancellationToken>()))
            // ConsumeException takes the raw byte[] result the deserializer was working on, not the typed
            // one this consumer asks for - that is the shape the librdkafka error surfaces in.
            .Throws(new ConsumeException(new ConsumeResult<byte[], byte[]>(), new Error(ErrorCode.Local_Fail)))
            .Returns(Poll(CreateAnomaly(meterId: survivingMeterId)))
            .Throws(new OperationCanceledException());

        var logger = new CapturingLogger<UsageAnomalyConsumer>();
        using var provider = BuildProvider(databaseName);
        using var service = new UsageAnomalyConsumer(
            consumer.Object,
            provider.GetRequiredService<IServiceScopeFactory>(),
            MeterClient(StreetName, 97),
            provider.GetRequiredService<IDeadLetterProducer>(),
            logger);

        // The row is the signal, not the warning: waiting on the warning would let StopAsync cancel the loop
        // between the failure and the next Consume, which would leave "kept polling" unproved.
        await RunUntilAsync(service, async () =>
        {
            using var context = new GridOperationsDbContext(
                new DbContextOptionsBuilder<GridOperationsDbContext>().UseInMemoryDatabase(databaseName).Options);

            return await context.WorkOrders.AsNoTracking().AnyAsync(
                w => w.MeterId == survivingMeterId, TestContext.Current.CancellationToken);
        });

        var entry = Assert.Single(logger.Entries, e =>
            e.Level == LogLevel.Warning && e.Message == "Failed to consume a usage anomaly message");
        Assert.IsType<ConsumeException>(entry.Exception);

        using (var context = new GridOperationsDbContext(
                   new DbContextOptionsBuilder<GridOperationsDbContext>().UseInMemoryDatabase(databaseName).Options))
        {
            var draft = Assert.Single(await context.WorkOrders.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));
            Assert.Equal(survivingMeterId, draft.MeterId);
        }

        Assert.NotNull(service.ExecuteTask);
        Assert.False(service.ExecuteTask!.IsFaulted);
    }

    // An idle poll. ConsumeResult.Message is null when nothing arrived before the broker's poll timeout -
    // which is the normal state of a queue with no anomalies - and the consumer used to read
    // result.Message.Value here. That throw landed outside every catch in ExecuteAsync, so the
    // BackgroundService faulted and StopHost took the process down; the second poll below, which does
    // carry a message, is what shows the loop survived the first.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_EmptyPoll_LogsAndKeepsPolling(bool messageIsNull)
    {
        var databaseName = Guid.NewGuid().ToString();

        var emptyPoll = new ConsumeResult<string, UsageAnomalyDetected>
        {
            Message = messageIsNull
                ? null
                : new Message<string, UsageAnomalyDetected> { Value = null! }
        };

        var consumer = new Mock<IConsumer<string, UsageAnomalyDetected>>();
        consumer.SetupSequence(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(emptyPoll)
            .Returns(Poll(CreateAnomaly(meterId: "MTR-102-Maple Ave")))
            .Throws(new OperationCanceledException());

        var logger = new CapturingLogger<UsageAnomalyConsumer>();
        using var provider = BuildProvider(databaseName);
        using var service = new UsageAnomalyConsumer(
            consumer.Object,
            provider.GetRequiredService<IServiceScopeFactory>(),
            MeterClient(StreetName, 97),
            provider.GetRequiredService<IDeadLetterProducer>(),
            logger);

        // Waiting on the second poll's row rather than on the skip warning. The warning arrives before the
        // loop's next iteration, so the moment RunUntilAsync saw it it called StopAsync, and BackgroundService
        // cancels the token the loop re-checks at its top - the follow-up poll then never ran, and "the loop
        // survived" was proved by a race instead of by the second message being handled.
        await RunUntilAsync(service, async () =>
        {
            using var context = ReadContext(databaseName);
            return await context.WorkOrders.AsNoTracking().AnyAsync(
                w => w.MeterId == "MTR-102-Maple Ave", TestContext.Current.CancellationToken);
        });

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Exception is null &&
            e.Message == "Skipping usage anomaly message with no payload");

        // The poll after the empty one was handled, so skipping did not end the loop.
        using (var context = new GridOperationsDbContext(
                   new DbContextOptionsBuilder<GridOperationsDbContext>().UseInMemoryDatabase(databaseName).Options))
        {
            var draft = Assert.Single(await context.WorkOrders.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));
            Assert.Equal("MTR-102-Maple Ave", draft.MeterId);
        }

        Assert.NotNull(service.ExecuteTask);
        Assert.False(service.ExecuteTask!.IsFaulted);
    }

    // The scale-in boundary: the anomaly producer is gone, so every poll stays empty for a sustained
    // stretch. The consumer must stay healthy through idle - one skip warning per poll and no work
    // order created - and then terminate cleanly when the host stops it, leaving ExecuteTask un-faulted.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_SustainedEmptyPolls_CreatesNoWorkOrderAndStopsCleanly(bool messageIsNull)
    {
        var databaseName = Guid.NewGuid().ToString();

        var emptyPoll = new ConsumeResult<string, UsageAnomalyDetected>
        {
            Message = messageIsNull
                ? null
                : new Message<string, UsageAnomalyDetected> { Value = null! }
        };

        var consumer = new Mock<IConsumer<string, UsageAnomalyDetected>>();
        var pollCount = 0;
        consumer.Setup(c => c.Consume(It.IsAny<CancellationToken>())).Returns(() =>
        {
            // Three sustained empty polls model the idle topic; the fourth is the host's shutdown.
            if (++pollCount <= 3)
            {
                return emptyPoll;
            }

            throw new OperationCanceledException();
        });

        var logger = new CapturingLogger<UsageAnomalyConsumer>();
        using var provider = BuildProvider(databaseName);
        using var service = new UsageAnomalyConsumer(
            consumer.Object,
            provider.GetRequiredService<IServiceScopeFactory>(),
            MeterClient(StreetName, 97),
            provider.GetRequiredService<IDeadLetterProducer>(),
            logger);

        // Unbounded token: the loop must end because of the shutdown OCE, not a timer.
        using var cts = new CancellationTokenSource();
        await service.StartAsync(cts.Token);

        var completed = await Task.WhenAny(service.ExecuteTask!, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Same(service.ExecuteTask, completed);
        await service.StopAsync(CancellationToken.None);

        // Idle correlated nothing: no work order was ever created.
        using var context = ReadContext(databaseName);
        Assert.Empty(await context.WorkOrders.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));

        // Exactly the three idle polls each logged one skip warning - no fault, no other log.
        Assert.Equal(3, logger.Entries.Count(e =>
            e.Level == LogLevel.Warning &&
            e.Message == "Skipping usage anomaly message with no payload"));
        Assert.Equal(3, logger.Entries.Count);

        Assert.False(service.ExecuteTask!.IsFaulted);
    }


    // Every wait in this file is condition-driven, so this deadline only bounds how long a regression hangs
    // before it reports. 60s rather than 10s: with a mocked Consume the loop costs nothing but thread-pool
    // scheduling, and 10s was calibrated on an idle machine - running the whole solution alongside the live
    // AppHost stack, the consumer can be starved long enough to miss it.
    private static readonly TimeSpan WaitDeadline = TimeSpan.FromSeconds(60);

    // Polling until the consumer has visibly done the thing under test, then stopping it. The predicate is
    // re-read on a short interval; the outer timeout is what turns a consumer that never got there into a
    // test failure with a useful message instead of a hang.
    private static async Task RunUntilAsync(UsageAnomalyConsumer service, Func<Task<bool>> condition)
    {
        // Unbounded token, for the same reason SustainedEmptyPollsAbove writes one: the mocked Consume sequence
        // ends with a deliberate OperationCanceledException, and that is what has to end the loop. A token that
        // expires on its own always beats the polling deadline below - it starts counting before StartAsync,
        // the deadline only after it returns - so it cancels the loop before the test's condition can ever be
        // read, and a healthy consumer fails with "never reached the point the test was waiting for".
        using var cts = new CancellationTokenSource();

        await service.StartAsync(cts.Token);

        var deadline = DateTimeOffset.UtcNow + WaitDeadline;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await condition())
            {
                await service.StopAsync(CancellationToken.None);
                return;
            }

            await Task.Delay(50, CancellationToken.None);
        }

        await service.StopAsync(CancellationToken.None);
        throw new TimeoutException("UsageAnomalyConsumer never reached the point the test was waiting for.");
    }

    // Same reason MeterReadingConsumerTests writes its own logger rather than mocking ILogger<T>:
    // ILogger.Log is generic over TState, so Moq can only match one instantiation of it.
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }

    // BuildProvider again, but with the write step rigged to refuse one meter. GridOperationsDbContext is
    // sealed, so the refusal cannot come from overriding SaveChangesAsync on a derived context; an EF
    // interceptor registered through AddDbContext sits at the same point in the save pipeline without
    // subclassing. Selective rather than absolute: the test proves the loop survives by letting the *next*
    // message through the same container, so an interceptor that failed every write would prove the loop
    // died for a reason it did not.
    private static ServiceProvider BuildFailingProvider(string databaseName, string failingMeterId)
    {
        var services = new ServiceCollection();

        services.AddDbContext<GridOperationsDbContext>(options =>
        {
            options.UseInMemoryDatabase(databaseName);
            options.AddInterceptors(new FailingSaveInterceptor(failingMeterId));
        });
        services.AddSingleton(new OutageCorrelator(Microsoft.Extensions.Options.Options.Create(new GridOperationsOptions
        {
            CorrelationAddressWindow = 10,
            CorrelationTimeWindowSeconds = 60
        })));
        services.AddSingleton<WorkOrderStatusTransitioner>();
        services.AddScoped<WorkOrderCorrelationProcessor>();
        // Same reason as in BuildProvider: the consumer resolves the dead-letter producer itself,
        // so this container has to supply one too. A processor failure is not a poison message,
        // which is exactly what the tests built from this provider go on to assert - the mock's
        // WriteAsync is never expected to run.
        services.AddSingleton(Mock.Of<IDeadLetterProducer>());

        return services.BuildServiceProvider();
    }

    private sealed class FailingSaveInterceptor(string failingMeterId) : SaveChangesInterceptor
    {
        // Throwing here rather than returning InterceptionResult<int>.Throttle() is the point: the processor
        // has to see a failed write, not a skipped one, and an exception raised from SavingChangesAsync
        // reaches SaveChangesAsync's caller directly. The meter test is on the entries the processor just
        // staged, so only the anomaly this test is about is refused.
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> interceptionResult,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context is not null
                && eventData.Context.ChangeTracker.Entries<WorkOrder>().Any(e => e.Entity.MeterId == failingMeterId))
            {
                throw new InvalidOperationException("Simulated database failure.");
            }

            // The default InterceptionResult<int> carries no result and is not suppressed, which is EF's
            // "carry on and save" answer - the next poll goes through this same interceptor untouched.
            return new ValueTask<InterceptionResult<int>>();
        }
    }
}
