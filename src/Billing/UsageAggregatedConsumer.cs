using System.Diagnostics.Metrics;
using Confluent.Kafka;
using GridPulse.Billing.Avro;
using Microsoft.Extensions.Hosting;

namespace GridPulse.Billing;

public sealed class UsageAggregatedConsumer(
    IConsumer<string, UsageAggregated> consumer,
    IServiceScopeFactory scopeFactory,
    IDeadLetterProducer deadLetterProducer,
    ILogger<UsageAggregatedConsumer> logger) : BackgroundService
{
    private static readonly Meter _meter = new Meter("gridpulse-usage-aggregated-consumer");
    private static readonly Counter<long> _messagesProcessedCounter = _meter.CreateCounter<long>("gridpulse_usage_aggregated_messages_processed_total", description: "Total usage aggregated messages successfully processed");
    private static readonly Counter<long> _messagesFailedCounter = _meter.CreateCounter<long>("gridpulse_usage_aggregated_messages_failed_total", description: "Total usage aggregated messages failed to process after retries");
    private static readonly Counter<long> _messagesSkippedCounter = _meter.CreateCounter<long>("gridpulse_usage_aggregated_messages_skipped_total", description: "Total usage aggregated messages skipped (no payload, etc.)");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        consumer.Subscribe("usage.aggregated");

        while (!stoppingToken.IsCancellationRequested)
        {
            ConsumeResult<string, UsageAggregated> result;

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

                logger.LogWarning(ex, "Failed to consume a usage aggregated message");
                continue;
            }

            var usage = result.Message?.Value;

            if (usage is null)
            {
                // An empty poll returns a ConsumeResult with no Message (or a Message with no
                // Value). Skipping it here keeps the loop alive instead of faulting the whole
                // BackgroundService - and its catch block - over an empty message.
                _messagesSkippedCounter.Add(1);
                logger.LogWarning("Skipping usage aggregated message with no payload");
                continue;
            }

            using var scope = scopeFactory.CreateScope();
            var generator = scope.ServiceProvider.GetRequiredService<InvoiceGenerator>();

            try
            {
                await generator.GenerateAsync(
                    usage.AccountId,
                    DateTimeOffset.FromUnixTimeMilliseconds(usage.PeriodStartUnixMilliseconds),
                    DateTimeOffset.FromUnixTimeMilliseconds(usage.PeriodEndUnixMilliseconds),
                    usage.TotalKwh,
                    stoppingToken);
                _messagesProcessedCounter.Add(1);
            }
            catch (Exception ex)
            {
                // A failure here (transient DB error, bad config, etc.) must never crash this
                // BackgroundService - .NET's default BackgroundServiceExceptionBehavior is
                // StopHost, which would take down the entire Billing process (including
                // InvoicePaymentConsumer) as collateral damage over one bad usage message.
                _messagesFailedCounter.Add(1);
                logger.LogWarning(ex, "Failed to generate invoice for account {AccountId}", usage.AccountId);
            }
        }
    }
}