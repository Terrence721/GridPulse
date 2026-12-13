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
    private readonly IDeadLetterProducer _deadLetterProducer = deadLetterProducer;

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
                        await _deadLetterProducer.WriteAsync(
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
            }
            catch (Exception ex)
            {
                // A failure here (transient DB error, bad config, etc.) must never crash this
                // BackgroundService - .NET's default BackgroundServiceExceptionBehavior is
                // StopHost, which would take down the entire Billing process (including
                // InvoicePaymentConsumer) as collateral damage over one bad usage message.
                logger.LogWarning(ex, "Failed to generate invoice for account {AccountId}", usage.AccountId);
            }
        }
    }
}