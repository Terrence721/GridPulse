using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Metrics;

// Same namespace as the rest of ServiceDefaults (Extensions.cs, M2MClientCredentialsHandler.cs):
// every consumer project already sees this type with no extra using.
namespace Microsoft.Extensions.Hosting;

/// <summary>
/// Dead-letter producer for routing undecodable ("poison") Kafka records to a
/// <c>&lt;topic&gt;.dlq</c> topic. One long-lived <see cref="IProducer{TK,TV}"/> of raw
/// bytes is shared per service - librdkafka producers hold broker connections, so
/// building one per poison message (the pattern this replaced) leaks a connection
/// for every undecodable record.
/// </summary>
public interface IDeadLetterProducer
{
    /// <summary>
    /// Writes the raw record bytes to <c>&lt;originalTopic&gt;.dlq</c> with headers
    /// recording the source topic, partition and offset. Never throws: a DLQ write
    /// that fails is logged, not propagated into the consumer loop that called it.
    /// </summary>
    Task WriteAsync(string originalTopic, Partition partition, Offset offset, byte[]? payload, CancellationToken ct = default);
}

/// <summary>
/// Implementation over an injected <see cref="IProducer{TK,TV}"/> of raw bytes, registered
/// per service by <see cref="AddGridPulseDeadLetterProducer"/>.
/// </summary>
public sealed class DeadLetterProducer : IDeadLetterProducer
{
    public const string DlqSuffix = ".dlq";

    private readonly IProducer<Null, byte[]> _producer;
    private readonly ILogger<DeadLetterProducer> _logger;
    private static readonly Meter _meter = new Meter("gridpulse-dead-letter-producer");
    private static readonly Counter<long> _routedCounter = _meter.CreateCounter<long>("gridpulse_deadletter_routed_total", description: "Total records routed to dead-letter queue");

    private readonly IProducer<Null, byte[]> _producer;
    private readonly ILogger<DeadLetterProducer> _logger;

    public DeadLetterProducer(IProducer<Null, byte[]> producer, ILogger<DeadLetterProducer> logger)
    {
        _producer = producer;
        _logger = logger;
    }

    public async Task WriteAsync(string originalTopic, Partition partition, Offset offset, byte[]? payload, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(originalTopic))
        {
            _logger.LogWarning("Dead-letter record has no source topic; skipping.");
            return;
        }

        if (payload is null)
        {
            _logger.LogWarning("Dead-letter record from topic {OriginalTopic} has no payload; skipping.", originalTopic);
            return;
        }

        var dlqTopic = originalTopic + DlqSuffix;

        try
        {
            var headers = new Headers
            {
                new Header("x-original-topic", System.Text.Encoding.UTF8.GetBytes(originalTopic)),
                new Header("x-original-partition", System.Text.Encoding.UTF8.GetBytes(partition.ToString())),
                new Header("x-original-offset", System.Text.Encoding.UTF8.GetBytes(offset.ToString()))
            };

            // Key stays unset: Confluent.Kafka writes a null (tombstone-style) key, which is
            // what Serializers.Null is for - a `Key = null` initializer would be a null literal
            // assigned to the non-nullable Null type.
            await _producer.ProduceAsync(dlqTopic, new Message<Null, byte[]> { Value = payload, Headers = headers }, ct);
            _routedCounter.Add(1);
            _logger.LogInformation("Routed undecodable record from {OriginalTopic} {Partition}@{Offset} to {DlqTopic}",
                originalTopic, partition, offset, dlqTopic);
        }
        catch (Exception ex)
        {
            // A DLQ write is the last line of defence - failing here must not throw back
            // into the consumer loop, which would fault the BackgroundService (default
            // BackgroundServiceExceptionBehavior is StopHost) over an already-bad message.
            _logger.LogError(ex, "Failed to route undecodable record from {OriginalTopic} {Partition}@{Offset} to {DlqTopic}",
                originalTopic, partition, offset, dlqTopic);
        }
    }
}

public static class DeadLetterProducerServiceCollectionExtensions
{
    /// <summary>
    /// Registers the service's raw-byte dead-letter producer (<see cref="IProducer{TK,TV}"/>
    /// of <see cref="Null"/> key / <see cref="byte"/> payload over the <paramref name="connectionName"/>
    /// Kafka connection) plus the <see cref="IDeadLetterProducer"/> wrapper that consumers take.
    ///
    /// Serializers are set explicitly: Aspire's defaults would JSON-encode the poison bytes,
    /// and the whole point of the DLQ is that the payload stays exactly as the broker sent it.
    /// Health checks are disabled so a DLQ topic that has not been created yet (topics are
    /// auto-created on first produce) cannot fail the service's readiness probe.
    /// </summary>
    public static IHostApplicationBuilder AddGridPulseDeadLetterProducer(
        this IHostApplicationBuilder builder,
        string connectionName = "kafka")
    {
        builder.AddKafkaProducer<Null, byte[]>(connectionName,
            settings => settings.DisableHealthChecks = true,
            producerBuilder => producerBuilder
                .SetKeySerializer(Serializers.Null)
                .SetValueSerializer(Serializers.ByteArray));

        builder.Services.AddSingleton<IDeadLetterProducer, DeadLetterProducer>();

        return builder;
    }
}