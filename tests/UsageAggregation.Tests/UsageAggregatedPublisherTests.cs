using Confluent.Kafka;
using GridPulse.UsageAggregation.Avro;
using Moq;

namespace GridPulse.UsageAggregation.Tests;

/// <summary>
/// The producer is mocked, so what is pinned here is the publisher's own mapping: the topic name,
/// the partition key, and the DateTimeOffset -> unix-milliseconds conversion. A wrong topic sends
/// hourly totals somewhere nobody consumes; a wrong key scatters one account's buckets across
/// partitions, which breaks the per-account ordering the downstream consumer relies on.
///
/// The mocked call is recorded through a Callback (same shape as MeterSimulator's
/// CreateRecordingProducer) so a single setup hands back every argument the publisher passed.
/// ProduceAsync returns Task&lt;DeliveryResult&lt;...&gt;&gt; - DeliveryReport is the type the *handler*
/// receives - so the stub hands back a DeliveryResult or Moq rejects the setup outright.
/// </summary>
public sealed class UsageAggregatedPublisherTests
{
    [Fact]
    public async Task PublishAsync_WritesToUsageAggregatedTopic_KeyedByAccountId()
    {
        var (producer, calls) = CreateRecordingProducer();
        var periodStart = new DateTimeOffset(2026, 9, 12, 17, 0, 0, TimeSpan.Zero);

        await new UsageAggregatedPublisher(producer.Object).PublishAsync(
            new HourlyUsage
            {
                Id = Guid.NewGuid(),
                AccountId = "ACC-1",
                PeriodStart = periodStart,
                PeriodEnd = periodStart.AddHours(1),
                TotalKwh = 4.25
            },
            CancellationToken.None);

        var call = Assert.Single(calls);
        Assert.Equal("usage.aggregated", call.Topic);
        Assert.Equal("ACC-1", call.Message.Key);
    }

    [Fact]
    public async Task PublishAsync_MapsHourlyUsageOntoTheAvroRecord()
    {
        // Values verified independently rather than computed by the code under test: 2026-09-12T17:00:00Z
        // is 1789232400 unix seconds, and the bucket is exactly one hour wider, 3_600_000 ms later.
        var message = await PublishAndCapture(new HourlyUsage
        {
            Id = Guid.NewGuid(),
            AccountId = "ACC-1",
            PeriodStart = new DateTimeOffset(2026, 9, 12, 17, 0, 0, TimeSpan.Zero),
            PeriodEnd = new DateTimeOffset(2026, 9, 12, 18, 0, 0, TimeSpan.Zero),
            TotalKwh = 4.25
        });

        Assert.Equal("ACC-1", message.Value.AccountId);
        Assert.Equal(1_789_232_400_000L, message.Value.PeriodStartUnixMilliseconds);
        Assert.Equal(1_789_236_000_000L, message.Value.PeriodEndUnixMilliseconds);
        Assert.Equal(4.25, message.Value.TotalKwh);
    }

    [Fact]
    public async Task PublishAsync_SendsInstantsNotWallClockTimes_ATimeOffsetArrivesAsTheUtcMillisecond()
    {
        // 22:00 at UTC-5 is 03:00 UTC the next day - ten hours after the 17:00Z reference above, so
        // 1789232400 + 36000. The record carries unix milliseconds, so a reading that arrived with a
        // local offset still lands in the same hour bucket for every consumer.
        var periodStart = new DateTimeOffset(2026, 9, 12, 22, 0, 0, TimeSpan.FromHours(-5));

        var message = await PublishAndCapture(new HourlyUsage
        {
            Id = Guid.NewGuid(),
            AccountId = "ACC-1",
            PeriodStart = periodStart,
            PeriodEnd = periodStart.AddHours(1),
            TotalKwh = 1.0
        });

        Assert.Equal(1_789_268_400_000L, message.Value.PeriodStartUnixMilliseconds);
        Assert.Equal(periodStart.ToUnixTimeMilliseconds(), message.Value.PeriodStartUnixMilliseconds);
    }

    [Fact]
    public async Task PublishAsync_ForwardsTheCallersCancellationTokenToTheProducer()
    {
        var (producer, calls) = CreateRecordingProducer();
        using var cts = new CancellationTokenSource();

        await new UsageAggregatedPublisher(producer.Object).PublishAsync(
            new HourlyUsage { Id = Guid.NewGuid(), AccountId = "ACC-1", TotalKwh = 1.0 },
            cts.Token);

        var call = Assert.Single(calls);
        Assert.Equal(cts.Token, call.CancellationToken);
    }

    [Fact]
    public async Task PublishAsync_ProducerFailurePropagatesToTheCaller()
    {
        // ReadingProcessor publishes after SaveChangesAsync succeeds, so the publisher must not swallow
        // the failure - that is what lets ReadingProcessorTests pin the partially-committed state.
        var producer = new Mock<IProducer<string, UsageAggregated>>();
        producer
            .Setup(p => p.ProduceAsync(It.IsAny<string>(), It.IsAny<Message<string, UsageAggregated>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new KafkaException(new Error(ErrorCode.Local_Fail)));

        await Assert.ThrowsAsync<KafkaException>(() => new UsageAggregatedPublisher(producer.Object).PublishAsync(
            new HourlyUsage { Id = Guid.NewGuid(), AccountId = "ACC-1", TotalKwh = 1.0 },
            CancellationToken.None));
    }

    private static async Task<Message<string, UsageAggregated>> PublishAndCapture(HourlyUsage hourlyUsage)
    {
        var (producer, calls) = CreateRecordingProducer();

        await new UsageAggregatedPublisher(producer.Object).PublishAsync(hourlyUsage, CancellationToken.None);

        return Assert.Single(calls).Message;
    }

    private static (Mock<IProducer<string, UsageAggregated>> Producer, List<CapturedCall> Calls) CreateRecordingProducer()
    {
        var calls = new List<CapturedCall>();
        var producer = new Mock<IProducer<string, UsageAggregated>>();

        producer
            .Setup(p => p.ProduceAsync(It.IsAny<string>(), It.IsAny<Message<string, UsageAggregated>>(), It.IsAny<CancellationToken>()))
            .Callback<string, Message<string, UsageAggregated>, CancellationToken>((topic, message, cancellationToken) =>
                calls.Add(new CapturedCall(topic, message, cancellationToken)))
            .Returns((string _, Message<string, UsageAggregated> _, CancellationToken _) =>
                Task.FromResult(new DeliveryResult<string, UsageAggregated>()));

        return (producer, calls);
    }

    private sealed record CapturedCall(string Topic, Message<string, UsageAggregated> Message, CancellationToken CancellationToken);
}
