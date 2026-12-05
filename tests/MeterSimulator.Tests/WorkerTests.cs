using Confluent.Kafka;
using GridPulse.MeterSimulator.Avro;
using GridPulse.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace GridPulse.MeterSimulator.Tests;

public sealed class WorkerTests
{
    // A real ILogger double rather than Mock<ILogger>: ILogger.Log is generic, and a
    // Moq verify expression can only ever describe one Log<TState> instantiation, while
    // LogInformation actually invokes Log<FormattedLogValues>. Capturing the formatted
    // output sidesteps that matching problem and asserts on what was really logged.
    // (Same shape as MeterReadingConsumerTests' helper in UsageAggregation.Tests.)
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }

    // BuildingsPerSide = 1 makes the factory emit exactly two meters, MTR-100 and MTR-101,
    // so "the second recorded message" is a precise, fast signal for one finished cycle.
    // (The Worker's IntervalSeconds is 1s; waiting for the signal instead of a delay keeps
    // the tests deterministic and sub-second.)
    //
    // failFirstMeter stands in for a transient Kafka failure: only MTR-100's produce call
    // throws ProduceException, so the second meter's successful send proves the Worker's
    // catch kept the loop alive. The callback still records the failed attempt, so the
    // recorded list holds every message the loop *tried* to send.
    //
    // ProduceException only has (Error, DeliveryResult) and (Error, DeliveryResult,
    // Exception) constructors - there is no (Error, string) overload - so the simulated
    // failure must carry a real DeliveryResult instance.
    private static (Mock<IProducer<string, MeterReadingRaw>> Producer,
        List<Message<string, MeterReadingRaw>> Produced,
        Task SecondMessage)
        CreateRecordingProducer(bool failFirstMeter)
    {
        var produced = new List<Message<string, MeterReadingRaw>>();
        var secondMessage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var producer = new Mock<IProducer<string, MeterReadingRaw>>();

        producer
            .Setup(p => p.ProduceAsync("meter.readings.raw", It.IsAny<Message<string, MeterReadingRaw>>(), It.IsAny<CancellationToken>()))
            .Callback<string, Message<string, MeterReadingRaw>, CancellationToken>((_, message, _) =>
            {
                produced.Add(message);
                if (produced.Count == 2)
                {
                    secondMessage.TrySetResult();
                }
            })
            .Returns((string _, Message<string, MeterReadingRaw> message, CancellationToken _) =>
                failFirstMeter && message.Value!.MeterId == "MTR-100-Elm St"
                    ? throw new ProduceException<string, MeterReadingRaw>(
                        new Error(ErrorCode.Local_Fail),
                        new DeliveryResult<string, MeterReadingRaw>())
                    : Task.FromResult(new DeliveryResult<string, MeterReadingRaw>()));

        return (producer, produced, secondMessage.Task);
    }

    private static MeterSimulatorOptions StandardOptions() => new()
    {
        StreetName = "Elm St",
        StartingAddress = 100,
        BuildingsPerSide = 1,
        City = "Lansing",
        ZipCode = "48933",
        IntervalSeconds = 1
    };

    private static AccountLookupCache PopulatedCache()
    {
        var accountId = Guid.NewGuid();
        var cache = new AccountLookupCache();
        cache.Populate(new Dictionary<string, Guid>
        {
            ["MTR-100-Elm St"] = accountId,
            ["MTR-101-Elm St"] = accountId
        });
        return cache;
    }

    // The mocked producer returns instantly, so a bare start would let the loop spin
    // thousands of cycles before the test could stop it. Waiting on the signal fires the
    // moment the test's interesting point is reached, then StopAsync is the only way the
    // loop is ever exited.
    private static async Task WaitForAsync(Task signal, Worker service)
    {
        var completed = await Task.WhenAny(signal, Task.Delay(TimeSpan.FromSeconds(10)));
        if (completed != signal)
        {
            throw new TimeoutException("Worker never produced the second reading the test was waiting for.");
        }

        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ExecuteAsync_EmptyCache_IdlesWithoutProducing()
    {
        var logger = new CapturingLogger<Worker>();
        var (producer, _, _) = CreateRecordingProducer(failFirstMeter: false);
        var worker = new Worker(
            logger,
            new MeterReadingGenerator(new HouseholdPowerDataset()),
            new CityBlockMeterIdFactory(),
            Options.Create(StandardOptions()),
            producer.Object,
            new AccountLookupCache());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(cts.Token);
        await worker.StopAsync(CancellationToken.None);

        // The smoke-test path: with no accounts there are none to attach to readings, so
        // the producer loop is skipped entirely and the process just idles.
        producer.Verify(
            p => p.ProduceAsync("meter.readings.raw", It.IsAny<Message<string, MeterReadingRaw>>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.Empty(logger.Entries);
        Assert.NotNull(worker.ExecuteTask);
    }

    [Fact]
    public async Task ExecuteAsync_PopulatedCache_ProducesOneReadingPerMeterWithMappedFields()
    {
        var logger = new CapturingLogger<Worker>();
        var (producer, produced, secondMessage) = CreateRecordingProducer(failFirstMeter: false);
        var cache = PopulatedCache();
        var worker = new Worker(
            logger,
            new MeterReadingGenerator(new HouseholdPowerDataset()),
            new CityBlockMeterIdFactory(),
            Options.Create(StandardOptions()),
            producer.Object,
            cache);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(cts.Token);
        await WaitForAsync(secondMessage, worker);

        // StopAsync awaits the execute task, so the loop has fully exited: exactly one
        // cycle ran, one message per meter, in the factory's even-then-odd order.
        Assert.Equal(2, produced.Count);
        Assert.Equal("MTR-100-Elm St", produced[0].Key);
        Assert.Equal("MTR-101-Elm St", produced[1].Key);
        foreach (var message in produced)
        {
            Assert.Equal(message.Key, message.Value!.MeterId);
            Assert.Equal(cache.GetAccountId(message.Key), Guid.Parse(message.Value!.AccountId));
            Assert.True(double.IsFinite(message.Value!.Kwh));
            Assert.True(Guid.TryParse(message.Value!.ReadingId, out _));
        }

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Information &&
            e.Message.Contains("MTR-100-Elm St") &&
            e.Message.StartsWith("Sent reading"));
    }

    [Fact]
    public async Task ExecuteAsync_ProduceFailure_LogsWarningAndKeepsProducing()
    {
        var logger = new CapturingLogger<Worker>();
        var (producer, produced, secondMessage) = CreateRecordingProducer(failFirstMeter: true);
        var worker = new Worker(
            logger,
            new MeterReadingGenerator(new HouseholdPowerDataset()),
            new CityBlockMeterIdFactory(),
            Options.Create(StandardOptions()),
            producer.Object,
            PopulatedCache());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(cts.Token);
        await WaitForAsync(secondMessage, worker);

        // The second meter only gets a message because the first meter's failure was
        // caught - so reaching it proves both halves at once.
        Assert.Equal(2, produced.Count);
        Assert.Equal("MTR-100-Elm St", produced[0].Key);
        Assert.Equal("MTR-101-Elm St", produced[1].Key);

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message.StartsWith("Failed to send reading") &&
            e.Message.Contains("MTR-100-Elm St") &&
            e.Exception is ProduceException<string, MeterReadingRaw>);
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Information &&
            e.Message.Contains("MTR-101-Elm St") &&
            e.Message.StartsWith("Sent reading"));
    }

    [Fact]
    public async Task StartAsync_WithExpiringToken_StopsAfterTheRunningCycle()
    {
        var (producer, produced, secondMessage) = CreateRecordingProducer(failFirstMeter: false);
        var worker = new Worker(
            new CapturingLogger<Worker>(),
            new MeterReadingGenerator(new HouseholdPowerDataset()),
            new CityBlockMeterIdFactory(),
            Options.Create(StandardOptions()),
            producer.Object,
            PopulatedCache());

        // The start token doubles as a lifetime cap: when it expires the linked token
        // inside BackgroundService cancels the loop's Task.Delay, so the service stops
        // on its own after the cycle in flight.
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await worker.StartAsync(cts.Token);
        await WaitForAsync(secondMessage, worker);

        // One cycle produced exactly one message per meter; the cancelled interval delay
        // ended the loop before a second cycle could start.
        Assert.Equal(2, produced.Count);
        Assert.NotNull(worker.ExecuteTask);
        Assert.True(worker.ExecuteTask!.IsCompleted);
    }
}
