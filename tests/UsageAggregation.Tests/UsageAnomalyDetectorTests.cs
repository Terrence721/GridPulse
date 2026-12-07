using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GridPulse.UsageAggregation.Tests;

/// <summary>
/// UsageAnomalyDetector is the loop that makes anomaly detection happen at all: a PeriodicTimer, a
/// fresh DI scope per sweep, an inner catch so one failed sweep does not end detection, and an outer
/// catch for shutdown. None of that is visible from UsageAnomalyProcessorTests, which call the
/// processor directly and never touch the timer.
///
/// UsageAnomalyProcessor is sealed, so the tests wire a real ServiceProvider (same shape as
/// MeterReadingConsumerTests.BuildProvider) with an InMemory context and a publisher that records.
/// A stale reading seeded in the context makes every sweep publish, which turns "a sweep ran" into a
/// waitable signal instead of a guessed delay.
/// </summary>
public sealed class UsageAnomalyDetectorTests
{
    // With the standard options, a meter is stale when its last reading is older than
    // ExpectedReadingIntervalSeconds(5) * MissedIntervalMultiplier(6) = 30s, and MaxAnomalyLookbackSeconds(300)
    // ignores anything older than 5 minutes. Seeding 60s back sits inside that window for the whole run,
    // so every sweep is expected to report it.
    private const int StaleReadingAgeSeconds = 60;

    private static UsageAnomalyOptions SweepOptions(int sweepIntervalSeconds) => new()
    {
        ExpectedReadingIntervalSeconds = 5,
        MissedIntervalMultiplier = 6,
        MaxAnomalyLookbackSeconds = 300,
        SweepIntervalSeconds = sweepIntervalSeconds
    };

    private static UsageAggregationDbContext CreateContext(string databaseName)
    {
        var options = new DbContextOptionsBuilder<UsageAggregationDbContext>()
            .UseInMemoryDatabase(databaseName)
            .Options;

        return new UsageAggregationDbContext(options);
    }

    private static ServiceProvider BuildProvider(
        string databaseName,
        IUsageAnomalyPublisher publisher,
        UsageAnomalyOptions options,
        Func<UsageAggregationDbContext>? contextFactory = null)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => contextFactory is null ? CreateContext(databaseName) : contextFactory());
        services.AddSingleton(publisher);
        services.AddSingleton(Options.Create(options));
        services.AddScoped(sp => new UsageAnomalyProcessor(
            sp.GetRequiredService<UsageAggregationDbContext>(),
            sp.GetRequiredService<IUsageAnomalyPublisher>(),
            sp.GetRequiredService<IOptions<UsageAnomalyOptions>>()));

        return services.BuildServiceProvider();
    }

    private static async Task SeedStaleReadingAsync(string databaseName)
    {
        var timestamp = DateTimeOffset.UtcNow.AddSeconds(-StaleReadingAgeSeconds);

        await using var dbContext = CreateContext(databaseName);
        dbContext.ProcessedReadings.Add(new ProcessedReading
        {
            ReadingId = Guid.NewGuid(),
            MeterId = "MTR-100-Elm St",
            AccountId = "ACC-1",
            Timestamp = timestamp,
            Kwh = 1.0,
            ReceivedAt = timestamp
        });
        await dbContext.SaveChangesAsync();
    }

    // ILogger.Log is generic and a Moq verify can only describe one Log<TState> instantiation, so the
    // logger is a hand-written double that keeps what was really formatted (as in MeterReadingConsumerTests).
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }

    // The processor has no "already reported" state, so each sweep re-reports the same stale meter and
    // the Nth publish is the Nth sweep. ElapsedAt records when each sweep ran, so the timing claim is
    // read off a publish that actually happened rather than off a wait that might have stopped the
    // service before the next one.
    private sealed class CountingUsageAnomalyPublisher(Stopwatch stopwatch) : IUsageAnomalyPublisher
    {
        private readonly TaskCompletionSource _firstPublish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _secondPublish = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<ProcessedReading> Published { get; } = [];
        public List<TimeSpan> ElapsedAt { get; } = [];
        public Task FirstPublish => _firstPublish.Task;
        public Task SecondPublish => _secondPublish.Task;

        public Task PublishAsync(ProcessedReading lastReading, CancellationToken cancellationToken)
        {
            Published.Add(lastReading);
            ElapsedAt.Add(stopwatch.Elapsed);

            if (Published.Count == 1)
            {
                _firstPublish.TrySetResult();
            }
            else if (Published.Count == 2)
            {
                _secondPublish.TrySetResult();
            }

            return Task.CompletedTask;
        }
    }

    // Stands in for a sweep interrupted mid-flight: the processor awaits each publish, so a cancellation
    // raised here reaches the detector from inside DetectAsync.
    private sealed class CancellingUsageAnomalyPublisher : IUsageAnomalyPublisher
    {
        private readonly TaskCompletionSource _attempted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Attempts { get; private set; }
        public Task Attempted => _attempted.Task;

        public Task PublishAsync(ProcessedReading lastReading, CancellationToken cancellationToken)
        {
            Attempts++;
            _attempted.TrySetResult();

            throw new OperationCanceledException(cancellationToken);
        }
    }

    // The sweeps themselves return instantly, so the only real time a test waits is the PeriodicTimer's
    // own period. The delay is a guard against a hang, not the thing being asserted.
    private static async Task WaitForAsync(Task signal, UsageAnomalyDetector service, string whatWeWereWaitingFor)
    {
        var completed = await Task.WhenAny(signal, Task.Delay(TimeSpan.FromSeconds(15)));
        if (completed != signal)
        {
            await service.StopAsync(CancellationToken.None);
            throw new TimeoutException($"UsageAnomalyDetector never did {whatWeWereWaitingFor}.");
        }
    }

    [Fact]
    public async Task ExecuteAsync_WaitsAFullConfiguredIntervalBeforeTheFirstSweep_ThenKeepsSweeping()
    {
        var databaseName = Guid.NewGuid().ToString();
        await SeedStaleReadingAsync(databaseName);

        var stopwatch = Stopwatch.StartNew();
        var publisher = new CountingUsageAnomalyPublisher(stopwatch);
        var provider = BuildProvider(databaseName, publisher, SweepOptions(sweepIntervalSeconds: 1));
        var service = new UsageAnomalyDetector(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<UsageAnomalyOptions>>(),
            new CapturingLogger<UsageAnomalyDetector>());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await service.StartAsync(cts.Token);

        // Waiting for the second publish is what proves recurrence; waiting here for the first and then
        // stopping the service would make the second sweep impossible.
        await WaitForAsync(publisher.SecondPublish, service, "a second sweep");
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(2, publisher.Published.Count);

        // A lower bound only. PeriodicTimer's first tick cannot arrive before the period, and a bound on
        // the other side would fail on a loaded CI runner rather than catch a real bug.
        Assert.True(
            publisher.ElapsedAt[0] >= TimeSpan.FromSeconds(1),
            $"The first sweep ran after {publisher.ElapsedAt[0].TotalMilliseconds:F0}ms, but SweepIntervalSeconds is 1s.");

        // Both sweeps reported the same meter: the detector is a recurring check, not a one-shot run at
        // startup, and it re-reads the store each time instead of caching what it already saw.
        Assert.Equal("MTR-100-Elm St", publisher.Published[0].MeterId);
        Assert.Equal("MTR-100-Elm St", publisher.Published[1].MeterId);
        Assert.True(publisher.ElapsedAt[1] >= publisher.ElapsedAt[0]);
    }

    [Fact]
    public async Task ExecuteAsync_LogsAWarningAndKeepsSweeping_WhenOneSweepThrows()
    {
        var databaseName = Guid.NewGuid().ToString();
        await SeedStaleReadingAsync(databaseName);

        // The first sweep's scope fails, the second succeeds - which also shows each sweep gets its own
        // DI scope, because a context shared with the failed sweep would carry the failure forward.
        var failure = new InvalidOperationException("simulated database outage");
        var scopeAttempts = 0;
        var publisher = new CountingUsageAnomalyPublisher(Stopwatch.StartNew());
        var provider = BuildProvider(
            databaseName,
            publisher,
            SweepOptions(sweepIntervalSeconds: 1),
            contextFactory: () =>
            {
                scopeAttempts++;
                return scopeAttempts == 1 ? throw failure : CreateContext(databaseName);
            });

        var logger = new CapturingLogger<UsageAnomalyDetector>();
        var service = new UsageAnomalyDetector(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<UsageAnomalyOptions>>(),
            logger);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await service.StartAsync(cts.Token);
        await WaitForAsync(publisher.FirstPublish, service, "a sweep after the failed one");
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(2, scopeAttempts);
        Assert.Single(publisher.Published);

        var logged = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, logged.Level);
        Assert.Equal("Failed to run a usage anomaly detection sweep", logged.Message);
        Assert.Same(failure, logged.Exception);

        // The difference between "one sweep failed" and "detection stopped working": ExecuteTask is not
        // faulted, so the hosted service is still live for the next interval.
        Assert.NotNull(service.ExecuteTask);
        Assert.False(service.ExecuteTask!.IsFaulted);
    }

    [Fact]
    public async Task ExecuteAsync_LogsACancellationRaisedInsideASweep_AndStillEndsCleanly()
    {
        // A cancellation raised inside DetectAsync reaches the inner catch, not the shutdown catch: it is
        // logged like any other sweep failure, and the loop then exits through the timer.
        var databaseName = Guid.NewGuid().ToString();
        await SeedStaleReadingAsync(databaseName);

        var publisher = new CancellingUsageAnomalyPublisher();
        var provider = BuildProvider(databaseName, publisher, SweepOptions(sweepIntervalSeconds: 1));
        var logger = new CapturingLogger<UsageAnomalyDetector>();
        var service = new UsageAnomalyDetector(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<UsageAnomalyOptions>>(),
            logger);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await service.StartAsync(cts.Token);
        await WaitForAsync(publisher.Attempted, service, "a sweep");
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(1, publisher.Attempts);

        var logged = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, logged.Level);
        Assert.Equal("Failed to run a usage anomaly detection sweep", logged.Message);
        Assert.IsType<OperationCanceledException>(logged.Exception);

        Assert.NotNull(service.ExecuteTask);
        Assert.False(service.ExecuteTask!.IsFaulted);
    }

    [Fact]
    public async Task ExecuteAsync_StopsWhileTheTimerIsIdle_RunningNoSweepAndNotFaulting()
    {
        var databaseName = Guid.NewGuid().ToString();
        await SeedStaleReadingAsync(databaseName);

        var publisher = new CountingUsageAnomalyPublisher(Stopwatch.StartNew());
        var provider = BuildProvider(databaseName, publisher, SweepOptions(sweepIntervalSeconds: 30));
        var logger = new CapturingLogger<UsageAnomalyDetector>();
        var service = new UsageAnomalyDetector(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<UsageAnomalyOptions>>(),
            logger);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await service.StartAsync(cts.Token);

        // Nothing to wait for: the claim is that shutting down between ticks is a clean exit, so the
        // hosted service stops without leaving an unobserved fault behind it.
        await service.StopAsync(CancellationToken.None);

        Assert.Empty(publisher.Published);
        Assert.Empty(logger.Entries);

        Assert.NotNull(service.ExecuteTask);
        Assert.False(service.ExecuteTask!.IsFaulted);
        Assert.True(service.ExecuteTask!.IsCompleted);
    }
}
