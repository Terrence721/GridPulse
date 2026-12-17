using System.Diagnostics.Metrics;
using Confluent.Kafka;
using GridPulse.UsageAggregation.Avro;
using Microsoft.Extensions.Hosting;

namespace GridPulse.UsageAggregation;

public sealed class MeterReadingConsumer(
    IConsumer<string, MeterReadingRaw> consumer,
    IServiceScopeFactory scopeFactory,
    IDeadLetterProducer deadLetterProducer,
    ILogger<MeterReadingConsumer> logger) : BackgroundService
{
    private static readonly Meter _meter = new Meter("gridpulse-meter-reading-consumer");
    private static readonly Counter<long> _messagesProcessedCounter = _meter.CreateCounter<long>("gridpulse_meter_reading_messages_processed_total", description: "Total meter reading messages successfully processed");
    private static readonly Counter<long> _messagesSkippedCounter = _meter.CreateCounter<long>("gridpulse_meter_reading_messages_skipped_total", description: "Total meter reading messages skipped (no payload, no AccountId, invalid ReadingId)");
    private static readonly Counter<long> _messagesFailedCounter = _meter.CreateCounter<long>("gridpulse_meter_reading_messages_failed_total", description: "Total meter reading messages failed to process after retries");
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        consumer.Subscribe("meter.readings.raw");

        while (!stoppingToken.IsCancellationRequested)
        {
            ConsumeResult<string, MeterReadingRaw> result;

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

                logger.LogWarning(ex, "Failed to consume a meter reading message");
                continue;
            }

            // Consume returns a result with a null Message when there is nothing to read, so the
            // null check has to reach through Message, not just Value - dereferencing here would throw
            // outside both catch blocks below and fault this service over an ordinary empty poll.
            var raw = result.Message?.Value;

            if (raw is null)
            {
                // A ConsumeResult with no Message (or a Message with no Value) carries nothing
                // to process. Skipping it here keeps the loop alive instead of faulting the
                // whole BackgroundService over an empty poll.
                _messagesSkippedCounter.Add(1);
                logger.LogWarning("Skipping meter reading message with no payload");
                continue;
            }

            if (string.IsNullOrEmpty(raw.AccountId))
            {
                _messagesSkippedCounter.Add(1);
                logger.LogWarning("Skipping meter reading {ReadingId} from {MeterId} with no AccountId", raw.ReadingId, raw.MeterId);
                continue;
            }

            if (!Guid.TryParse(raw.ReadingId, out var readingId))
            {
                _messagesSkippedCounter.Add(1);
                logger.LogWarning("Skipping meter reading from {MeterId} with invalid ReadingId '{ReadingId}'", raw.MeterId, raw.ReadingId);
                continue;
            }

            var request = new MeterReadingRequest(
                raw.MeterId,
                raw.AccountId,
                DateTimeOffset.FromUnixTimeMilliseconds(raw.TimestampUnixMilliseconds),
                raw.Kwh,
                readingId);

            try
            {
                using var scope = scopeFactory.CreateScope();
                var processor = scope.ServiceProvider.GetRequiredService<ReadingProcessor>();
                await processor.ProcessAsync(request, stoppingToken);
                _messagesProcessedCounter.Add(1);
            }
            catch (Exception ex)
            {
                // A failure here (transient DB error, etc.) must never crash this
                // BackgroundService - .NET's default BackgroundServiceExceptionBehavior is
                // StopHost, which would permanently stop meter-reading processing for the
                // rest of the process's lifetime over one bad/transient failure.
                _messagesFailedCounter.Add(1);
                logger.LogWarning(ex, "Failed to process meter reading {ReadingId} from {MeterId}", raw.ReadingId, raw.MeterId);
            }
        }
    }
}
