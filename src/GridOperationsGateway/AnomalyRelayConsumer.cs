using System.Diagnostics.Metrics;
using Confluent.Kafka;
using GridPulse.GridOperationsGateway.Avro;
using GridPulse.GridOperationsGateway.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;

namespace GridPulse.GridOperationsGateway;

public sealed class AnomalyRelayConsumer(
    IConsumer<string, UsageAnomalyDetected> consumer,
    IHubContext<AnomalyFeedHub> hub,
    IDeadLetterProducer deadLetterProducer,
    ILogger<AnomalyRelayConsumer> logger) : BackgroundService
{
    private static readonly Meter _meter = new Meter("gridpulse-anomaly-relay-consumer");
    private static readonly Counter<long> _messagesProcessedCounter = _meter.CreateCounter<long>("gridpulse_anomaly_relay_messages_processed_total", description: "Total anomaly relay messages successfully relayed");
    private static readonly Counter<long> _messagesFailedCounter = _meter.CreateCounter<long>("gridpulse_anomaly_relay_messages_failed_total", description: "Total anomaly relay messages failed to relay");
    private static readonly Counter<long> _messagesSkippedCounter = _meter.CreateCounter<long>("gridpulse_anomaly_relay_messages_skipped_total", description: "Total anomaly relay messages skipped (no payload, etc.)");
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        consumer.Subscribe("usage.anomaly.detected");

        while (!stoppingToken.IsCancellationRequested)
        {
            ConsumeResult<string, UsageAnomalyDetected> result;

            try
            {
                result = await Task.Run(() => consumer.Consume(stoppingToken), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ConsumeException ex)
            {
                // If the failure was a value or key deserialization error, route the
                // raw record bytes to the dead-letter queue so the consumer group stays
                // healthy and poison pills don't block other messages.
                if (ex.Error.Code == ErrorCode.Local_ValueDeserialization ||
                    ex.Error.Code == ErrorCode.Local_KeyDeserialization)
                {
                    // ex.ConsumerRecord carries the raw bytes the deserializer was working on.
                    // Guard against null/zero as tests construct ConsumeException(null, …) and
                    // new ConsumeResult<byte[],byte[]>().
                    if (ex.ConsumerRecord?.Topic != null &&
                        ex.ConsumerRecord.Message?.Value is byte[] rawBytes)
                    {
                        await deadLetterProducer.WriteAsync(
                            originalTopic: ex.ConsumerRecord.Topic,
                            partition: ex.ConsumerRecord.Partition,
                            offset: ex.ConsumerRecord.Offset,
                            payload: rawBytes,
                            ct: stoppingToken);
                    }
                }

                logger.LogWarning(ex, "Failed to consume an anomaly relay message");
                continue;
            }

            // Guard against null Message.Value — tests construct ConsumeException(null, …)
            // and new ConsumeResult<byte[],byte[]>() where Message is null.
            var anomaly = result.Message?.Value;

            if (anomaly is null)
            {
                _messagesSkippedCounter.Add(1);
                logger.LogWarning("Skipping anomaly relay message with no payload");
                continue;
            }

            try
            {
                await hub.Clients.All.SendAsync("AnomalyDetected", new
                {
                    meterId = anomaly.MeterId,
                    accountId = anomaly.AccountId,
                    lastSeenAt = DateTimeOffset.FromUnixTimeMilliseconds(anomaly.LastSeenAtUnixMilliseconds),
                    receivedAt = DateTimeOffset.UtcNow
                }, stoppingToken);
                _messagesProcessedCounter.Add(1);
            }
            catch (Exception ex)
            {
                _messagesFailedCounter.Add(1);
                logger.LogWarning(ex, "Failed to relay usage anomaly for meter {MeterId}", anomaly.MeterId);
            }
        }
    }
}
