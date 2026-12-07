using Confluent.Kafka;
using GridPulse.UsageAggregation.Avro;
using Moq;

namespace GridPulse.UsageAggregation.Tests;

/// <summary>
/// The anomaly half of the same producer mapping pinned in UsageAggregatedPublisherTests. The
/// partition key here is the meter, not the account: an account with a quiet meter should not have
/// its anomaly ordering tied to the other meters' events. The published reading is the last one the
/// detector saw, so the timestamp is the meter's own reading instant - not when the sweep ran - which
/// is what lets a consumer tell a stale meter apart from a freshly-declared one.
/// </summary>
public sealed class UsageAnomalyPublisherTests
{
    [Fact]
    public async Task PublishAsync_WritesToUsageAnomalyDetectedTopic_KeyedByMeterId()
    {
        var (producer, calls) = CreateRecordingProducer();

        await new UsageAnomalyPublisher(producer.Object).PublishAsync(
            CreateReading("MTR-100-Elm St", "ACC-1", new DateTimeOffset(2026, 9, 12, 17, 0, 0, TimeSpan.Zero)),
            CancellationToken.None);

        var call = Assert.Single(calls);
        Assert.Equal("usage.anomaly.detected", call.Topic);
        Assert.Equal("MTR-100-Elm St", call.Message.Key);
    }

    [Fact]
    public async Task PublishAsync_CarriesMeterAccountAndLastSeenInstantOntoTheAvroRecord()
    {
        // 2026-09-12T17:00:00Z is 1789232400 unix seconds, verified independently of the code here.
        var message = await PublishAndCapture(
            CreateReading("MTR-100-Elm St", "ACC-1", new DateTimeOffset(2026, 9, 12, 17, 0, 0, TimeSpan.Zero)));

        Assert.Equal("MTR-100-Elm St", message.Value.MeterId);
        Assert.Equal("ACC-1", message.Value.AccountId);
        Assert.Equal(1_789_232_400_000L, message.Value.LastSeenAtUnixMilliseconds);
    }

    [Fact]
    public async Task PublishAsync_LastSeenAtIsTheReadingsInstant_NotAnyOtherTimeOnTheReading()
    {
        // ProcessedReading also carries ReceivedAt. Publishing the sweep's own clock would make every
        // anomaly look like it happened when the detector woke up, so the value must come from Timestamp.
        var reading = CreateReading("MTR-100-Elm St", "ACC-1", new DateTimeOffset(2026, 9, 12, 17, 0, 0, TimeSpan.Zero));
        reading.ReceivedAt = new DateTimeOffset(2026, 9, 12, 18, 30, 0, TimeSpan.Zero);

        var message = await PublishAndCapture(reading);

        Assert.Equal(1_789_232_400_000L, message.Value.LastSeenAtUnixMilliseconds);
        Assert.NotEqual(reading.ReceivedAt.ToUnixTimeMilliseconds(), message.Value.LastSeenAtUnixMilliseconds);
    }

    [Fact]
    public async Task PublishAsync_SendsInstantsNotWallClockTimes_ATimeOffsetArrivesAsTheUtcMillisecond()
    {
        // 22:00 at UTC-5 is 03:00 UTC the next day - ten hours after the 17:00Z reference above. The
        // record is offset-free, so only the instant survives the trip.
        var reading = CreateReading("MTR-100-Elm St", "ACC-1", new DateTimeOffset(2026, 9, 12, 22, 0, 0, TimeSpan.FromHours(-5)));

        var message = await PublishAndCapture(reading);

        Assert.Equal(1_789_268_400_000L, message.Value.LastSeenAtUnixMilliseconds);
    }

    [Fact]
    public async Task PublishAsync_ForwardsTheCallersCancellationTokenToTheProducer()
    {
        var (producer, calls) = CreateRecordingProducer();
        using var cts = new CancellationTokenSource();

        await new UsageAnomalyPublisher(producer.Object).PublishAsync(
            CreateReading("MTR-100-Elm St", "ACC-1", DateTimeOffset.UtcNow),
            cts.Token);

        Assert.Equal(cts.Token, Assert.Single(calls).CancellationToken);
    }

    [Fact]
    public async Task PublishAsync_ProducerFailurePropagatesToTheCaller()
    {
        // UsageAnomalyProcessor awaits each publish in a loop; the exception reaching it is what
        // UsageAnomalyDetector catches, so the publisher must not swallow it.
        var producer = new Mock<IProducer<string, UsageAnomalyDetected>>();
        producer
            .Setup(p => p.ProduceAsync(It.IsAny<string>(), It.IsAny<Message<string, UsageAnomalyDetected>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new KafkaException(new Error(ErrorCode.Local_Fail)));

        await Assert.ThrowsAsync<KafkaException>(() => new UsageAnomalyPublisher(producer.Object).PublishAsync(
            CreateReading("MTR-100-Elm St", "ACC-1", DateTimeOffset.UtcNow),
            CancellationToken.None));
    }

    private static ProcessedReading CreateReading(string meterId, string accountId, DateTimeOffset timestamp) => new()
    {
        ReadingId = Guid.NewGuid(),
        MeterId = meterId,
        AccountId = accountId,
        Timestamp = timestamp,
        Kwh = 1.0,
        ReceivedAt = timestamp
    };

    private static async Task<Message<string, UsageAnomalyDetected>> PublishAndCapture(ProcessedReading reading)
    {
        var (producer, calls) = CreateRecordingProducer();

        await new UsageAnomalyPublisher(producer.Object).PublishAsync(reading, CancellationToken.None);

        return Assert.Single(calls).Message;
    }

    private static (Mock<IProducer<string, UsageAnomalyDetected>> Producer, List<CapturedCall> Calls) CreateRecordingProducer()
    {
        var calls = new List<CapturedCall>();
        var producer = new Mock<IProducer<string, UsageAnomalyDetected>>();

        producer
            .Setup(p => p.ProduceAsync(It.IsAny<string>(), It.IsAny<Message<string, UsageAnomalyDetected>>(), It.IsAny<CancellationToken>()))
            .Callback<string, Message<string, UsageAnomalyDetected>, CancellationToken>((topic, message, cancellationToken) =>
                calls.Add(new CapturedCall(topic, message, cancellationToken)))
            .Returns((string _, Message<string, UsageAnomalyDetected> _, CancellationToken _) =>
                Task.FromResult(new DeliveryResult<string, UsageAnomalyDetected>()));

        return (producer, calls);
    }

    private sealed record CapturedCall(string Topic, Message<string, UsageAnomalyDetected> Message, CancellationToken CancellationToken);
}
