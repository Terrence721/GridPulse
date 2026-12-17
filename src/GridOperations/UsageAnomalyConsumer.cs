using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using Confluent.Kafka;
using GridPulse.GridOperations.Avro;
using Microsoft.Extensions.Hosting;

namespace GridPulse.GridOperations;

public sealed class UsageAnomalyConsumer(
    IConsumer<string, UsageAnomalyDetected> consumer,
    IServiceScopeFactory scopeFactory,
    IHttpClientFactory httpClientFactory,
    IDeadLetterProducer deadLetterProducer,
    ILogger<UsageAnomalyConsumer> logger) : BackgroundService
{
    private static readonly Meter _meter = new Meter("gridpulse-usage-anomaly-consumer");
    private static readonly Counter<long> _messagesProcessedCounter = _meter.CreateCounter<long>("gridpulse_usage_anomaly_messages_processed_total", description: "Total usage anomaly messages successfully processed");
    private static readonly Counter<long> _messagesFailedCounter = _meter.CreateCounter<long>("gridpulse_usage_anomaly_messages_failed_total", description: "Total usage anomaly messages failed to process after retries");
    private static readonly Counter<long> _messagesSkippedCounter = _meter.CreateCounter<long>("gridpulse_usage_anomaly_messages_skipped_total", description: "Total usage anomaly messages skipped (no payload, unknown meter, etc.)");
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

                logger.LogWarning(ex, "Failed to consume a usage anomaly message");
                continue;
            }

            // Consume returns a result with a null Message when nothing arrived before the poll timeout,
            // so the null check has to reach through Message, not just Value - dereferencing here would
            // throw outside every catch below and take the hosted service (and with it the API) down over
            // an ordinary idle poll. Same defect MeterReadingConsumer had; see 549ef21.
            var anomaly = result.Message?.Value;

            if (anomaly is null)
            {
                logger.LogWarning("Skipping usage anomaly message with no payload");
                _messagesSkippedCounter.Add(1);
                continue;
            }

            try
            {
                _messagesProcessedCounter.Add(1);
                var httpClient = httpClientFactory.CreateClient("account-customer");
                MeterLookupResponse? meter;

                try
                {
                    meter = await httpClient.GetFromJsonAsync<MeterLookupResponse>(
                        $"/meters/{Uri.EscapeDataString(anomaly.MeterId)}", stoppingToken);
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    meter = null;
                }
                catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    // A 401/403 from the lookup is not a bad meter - it is the M2M credential the
                    // handler mints (or does not: unconfigured, or rotated out under us) being
                    // rejected by account-customer. Every later message would hit the same wall,
                    // so do not fall through the meter = null "unknown meter" path below; skip
                    // just this message and keep the consumer alive to self-heal once the
                    // credential is fixed.
                    logger.LogWarning(
                        "account-customer rejected the M2M meter lookup ({Status}) - the M2M client credentials are probably unconfigured; skipping the usage anomaly for meter {MeterId}.",
                        ex.StatusCode, anomaly.MeterId);
                    continue;
                }

                if (meter is null)
                {
                    logger.LogWarning("Usage anomaly for unknown meter {MeterId} - skipping", anomaly.MeterId);
                    continue;
                }

                var detectedAnomaly = new DetectedAnomaly(
                    anomaly.MeterId,
                    anomaly.AccountId,
                    meter.StreetName,
                    meter.StreetNumber,
                    DateTimeOffset.FromUnixTimeMilliseconds(anomaly.LastSeenAtUnixMilliseconds));

                using var scope = scopeFactory.CreateScope();
                var processor = scope.ServiceProvider.GetRequiredService<WorkOrderCorrelationProcessor>();
                await processor.ProcessAsync(detectedAnomaly, stoppingToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to process usage anomaly for meter {MeterId}", anomaly.MeterId);
            }
        }
    }

    private sealed record MeterLookupResponse(string StreetName, int StreetNumber);
}
