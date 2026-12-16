using Confluent.Kafka;
using GridPulse.GridOperationsGateway.Avro;
using GridPulse.GridOperationsGateway.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace GridPulse.GridOperationsGateway.Tests;

public sealed class AnomalyRelayConsumerTests
{
    private static readonly IServiceProvider provider = CreateProvider();

    private static IServiceProvider CreateProvider()
    {
        var provider = new Mock<IServiceProvider>();
        provider.Setup(p => p.GetService(typeof(IDeadLetterProducer)))
            .Returns(Mock.Of<IDeadLetterProducer>());
        return provider.Object;
    }

    // Concrete IClientProxy that captures SendCoreAsync calls - avoids
    // Moq's inability to mock extension methods (SendAsync). FirstCall lets the
    // test wait for the relay instead of guessing at a delay: StartAsync
    // returns before the polling loop's first iteration finishes, so stopping
    // too early would race the very behavior under test.
    private sealed class CapturingClientProxy : IClientProxy
    {
        private readonly TaskCompletionSource _firstCall = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<(string Method, object? Arg)> Calls { get; } = [];
        public Task FirstCall => _firstCall.Task;

        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            if (args.Length > 0)
                Calls.Add((method, args[0]));
            _firstCall.TrySetResult();
            return Task.CompletedTask;
        }
    }

    // A real ILogger double rather than Mock<ILogger>: ILogger.Log is generic,
    // and a Moq verify expression can only ever describe one Log<TState>
    // instantiation, while LogWarning actually invokes Log<FormattedLogValues>.
    // Capturing the formatted output sidesteps that matching problem - and
    // asserts on what was really logged.
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }

    // A mocked Consume returns instantly, so a bare Returns(...) turns the
    // service's poll loop into a spin that relays the same message thousands of
    // times before the test can stop it. Sequencing a second call that throws
    // OperationCanceledException stands in for the real consumer unblocking on
    // shutdown, which ExecuteAsync reads as "stop polling".
    private static ConsumeResult<string, UsageAnomalyDetected> AnomalyMessage(string meterId, string accountId) =>
        new()
        {
            Message = new Message<string, UsageAnomalyDetected>
            {
                Value = new UsageAnomalyDetected
                {
                    MeterId = meterId,
                    AccountId = accountId,
                    LastSeenAtUnixMilliseconds = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds()
                }
            }
        };

    private static async Task StopAfterAsync(Task signal, AnomalyRelayConsumer service)
    {
        var completed = await Task.WhenAny(signal, Task.Delay(TimeSpan.FromSeconds(5)));
        if (completed != signal)
        {
            throw new TimeoutException("AnomalyRelayConsumer never reached the point the test was waiting for.");
        }

        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ExecuteAsync_RelaysAnomalyToHub()
    {
        var consumeResult = AnomalyMessage("METER-001", "ACC-001");

        var consumer = new Mock<IConsumer<string, UsageAnomalyDetected>>();
        consumer.Setup(c => c.Subscribe("usage.anomaly.detected"));
        consumer.SetupSequence(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(consumeResult)
            .Throws(new OperationCanceledException());

        var proxy = new CapturingClientProxy();
        var hubClientsMock = new Mock<IHubClients>();
        hubClientsMock.SetupGet(c => c.All).Returns(proxy);

        var hubContext = new Mock<IHubContext<AnomalyFeedHub>>();
        hubContext.SetupGet(h => h.Clients).Returns(hubClientsMock.Object);

        var logger = new CapturingLogger<AnomalyRelayConsumer>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var service = new AnomalyRelayConsumer(consumer.Object, hubContext.Object, provider.GetRequiredService<IDeadLetterProducer>(), logger);
        await service.StartAsync(cts.Token);
        await StopAfterAsync(proxy.FirstCall, service);

        consumer.Verify(c => c.Subscribe("usage.anomaly.detected"), Times.Once);

        Assert.Single(proxy.Calls);
        Assert.Equal("AnomalyDetected", proxy.Calls[0].Method);
        Assert.NotNull(proxy.Calls[0].Arg);

        // The relayed payload is an anonymous type (not nameable from here), so
        // read it back through JSON rather than casting.
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(proxy.Calls[0].Arg));
        Assert.Equal("METER-001", payload.RootElement.GetProperty("meterId").GetString());
        Assert.Equal("ACC-001", payload.RootElement.GetProperty("accountId").GetString());
        Assert.True(payload.RootElement.TryGetProperty("lastSeenAt", out _));
        Assert.True(payload.RootElement.TryGetProperty("receivedAt", out _));
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task ExecuteAsync_LogsAndKeepsPolling_OnConsumeException()
    {
        // The second poll only runs because the first one's ConsumeException was
        // caught and the loop continued - so waiting on it proves both that the
        // failure did not kill the hosted service and that it was logged.
        var secondPollStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var consumer = new Mock<IConsumer<string, UsageAnomalyDetected>>();
        consumer.Setup(c => c.Subscribe("usage.anomaly.detected"));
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

        var proxy = new CapturingClientProxy();
        var hubClientsMock = new Mock<IHubClients>();
        hubClientsMock.SetupGet(c => c.All).Returns(proxy);

        var hubContext = new Mock<IHubContext<AnomalyFeedHub>>();
        hubContext.SetupGet(h => h.Clients).Returns(hubClientsMock.Object);

        var logger = new CapturingLogger<AnomalyRelayConsumer>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var service = new AnomalyRelayConsumer(consumer.Object, hubContext.Object, provider.GetRequiredService<IDeadLetterProducer>(), logger);
        await service.StartAsync(cts.Token);
        await StopAfterAsync(secondPollStarted.Task, service);

        // Nothing reached the hub: there was no message to relay.
        Assert.Empty(proxy.Calls);

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message == "Failed to consume an anomaly relay message" &&
            e.Exception is ConsumeException);
    }

    // A topic with no anomalies in flight is the ordinary idle state: Consume returns either a
    // ConsumeResult with a null Message or a Message whose Value is null. Neither must fault the
    // service (which would stop the whole host) - the loop logs one skip warning and keeps polling,
    // and the next real anomaly is still relayed.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_EmptyPollIsSkipped_AndNextAnomalyStillRelayed(bool messageIsNull)
    {
        var emptyResult = messageIsNull
            ? new ConsumeResult<string, UsageAnomalyDetected>()
            : new ConsumeResult<string, UsageAnomalyDetected>
            {
                Message = new Message<string, UsageAnomalyDetected> { Key = "MTR-EMPTY" }
            };

        var consumer = new Mock<IConsumer<string, UsageAnomalyDetected>>();
        consumer.Setup(c => c.Subscribe("usage.anomaly.detected"));
        consumer.SetupSequence(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(emptyResult)
            .Returns(AnomalyMessage("MTR-200-Elm St", "ACC-2"))
            .Throws(new OperationCanceledException());

        var proxy = new CapturingClientProxy();
        var hubClientsMock = new Mock<IHubClients>();
        hubClientsMock.SetupGet(c => c.All).Returns(proxy);

        var hubContext = new Mock<IHubContext<AnomalyFeedHub>>();
        hubContext.SetupGet(h => h.Clients).Returns(hubClientsMock.Object);

        var logger = new CapturingLogger<AnomalyRelayConsumer>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var service = new AnomalyRelayConsumer(consumer.Object, hubContext.Object, provider.GetRequiredService<IDeadLetterProducer>(), logger);
        await service.StartAsync(cts.Token);
        await StopAfterAsync(proxy.FirstCall, service);

        // The empty poll was skipped, not relayed: only the real anomaly reached the hub.
        Assert.Single(proxy.Calls);

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message == "Skipping anomaly relay message with no payload");

        // The empty poll neither faulted the service nor its surrounding catch block.
        Assert.NotNull(service.ExecuteTask);
        Assert.False(service.ExecuteTask!.IsFaulted);
    }

    // The scale-in boundary: the producer for this topic is gone, so every poll is empty for a
    // sustained stretch. The consumer must stay healthy through idle - N skip warnings and nothing
    // relayed - and then terminate cleanly when the host stops it, leaving ExecuteTask un-faulted.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_SustainedEmptyPolls_EndTheLoopWithoutFaulting(bool messageIsNull)
    {
        var emptyResult = messageIsNull
            ? new ConsumeResult<string, UsageAnomalyDetected>()
            : new ConsumeResult<string, UsageAnomalyDetected>
            {
                Message = new Message<string, UsageAnomalyDetected> { Key = "MTR-EMPTY" }
            };

        var consumer = new Mock<IConsumer<string, UsageAnomalyDetected>>();
        consumer.Setup(c => c.Subscribe("usage.anomaly.detected"));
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

        var proxy = new CapturingClientProxy();
        var hubClientsMock = new Mock<IHubClients>();
        hubClientsMock.SetupGet(c => c.All).Returns(proxy);

        var hubContext = new Mock<IHubContext<AnomalyFeedHub>>();
        hubContext.SetupGet(h => h.Clients).Returns(hubClientsMock.Object);

        var logger = new CapturingLogger<AnomalyRelayConsumer>();

        // Unbounded token: the loop must end because of the shutdown OCE, not a timer.
        using var cts = new CancellationTokenSource();
        var service = new AnomalyRelayConsumer(consumer.Object, hubContext.Object, provider.GetRequiredService<IDeadLetterProducer>(), logger);
        await service.StartAsync(cts.Token);

        var completed = await Task.WhenAny(service.ExecuteTask!, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Same(service.ExecuteTask, completed);
        await service.StopAsync(CancellationToken.None);

        // Idle produced nothing: no anomaly was relayed to the hub.
        Assert.Empty(proxy.Calls);

        // Exactly the three idle polls each logged one skip warning - no fault, no other log.
        Assert.Equal(3, logger.Entries.Count(e =>
            e.Level == LogLevel.Warning &&
            e.Message == "Skipping anomaly relay message with no payload"));
        Assert.Equal(3, logger.Entries.Count);

        Assert.False(service.ExecuteTask!.IsFaulted);
    }
}
