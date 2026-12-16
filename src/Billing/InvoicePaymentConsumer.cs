using Confluent.Kafka;
using GridPulse.Billing.Avro;
using Microsoft.Extensions.Hosting;

namespace GridPulse.Billing;

/// <summary>
/// Background service that polls Kafka for <c>billing.invoice.generated</c> events and
/// drives Stripe checkout-session creation per invoice via <see cref="InvoicePaymentInitiator"/>.
/// </summary>
public sealed class InvoicePaymentConsumer(
    IConsumer<string, BillingInvoiceGenerated> consumer,
    IServiceScopeFactory scopeFactory,
    IDeadLetterProducer deadLetterProducer,
    ILogger<InvoicePaymentConsumer> logger) : BackgroundService
{
    private readonly IDeadLetterProducer _deadLetterProducer = deadLetterProducer;

    // Metrics: count processed/failed/skipped messages for observability
    private int _processedCount;
    private int _failedCount;
    private int _skippedCount;

    /// <summary>
    /// Polls one Kafka message and processes it (or logs/ignores errors).
    /// Returns true when the loop should continue, false when cancellation is requested.
    /// Internal for direct invocation from unit tests.
    /// </summary>
    internal async Task<bool> PollAndProcessOneAsync(CancellationToken ct)
    {
        ConsumeResult<string, BillingInvoiceGenerated> result;

        try
        {
            result = await Task.Run(() => consumer.Consume(ct), ct);
        }
        catch (OperationCanceledException)
        {
            return false;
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
                        ct: ct);
                }
            }

            logger.LogWarning(ex, "Failed to consume a billing invoice generated message");
            _failedCount++;
            return true;
        }

        var messageValue = result.Message?.Value;
        if (messageValue is null || string.IsNullOrEmpty(messageValue.InvoiceId))
        {
            // A message with no payload or an unparseable InvoiceId cannot be initiated.
            // Log and keep polling instead of letting a FormatException (or a null payload)
            // fault the whole BackgroundService.
            logger.LogWarning(
                "Skipping billing invoice generated message with unparseable InvoiceId '{InvoiceId}'",
                messageValue?.InvoiceId);
            _skippedCount++;
            return true;
        }

        if (!Guid.TryParse(messageValue.InvoiceId, out var invoiceId))
        {
            // A non-Guid InvoiceId would throw FormatException out of Parse, which faults
            // the BackgroundService (StopHost). Log it and keep polling.
            logger.LogWarning(
                "Skipping billing invoice generated message with unparseable InvoiceId '{InvoiceId}'",
                messageValue.InvoiceId);
            _skippedCount++;
            return true;
        }

        try
        {
            using var scope = scopeFactory.CreateScope();
            var initiator = scope.ServiceProvider.GetRequiredService<InvoicePaymentInitiator>();
            await initiator.InitiateAsync(invoiceId, ct);
        }
        catch (Exception ex)
        {
            // A failure here (Stripe API error, transient network issue, etc.) must never
            // crash this BackgroundService - .NET's default BackgroundServiceExceptionBehavior
            // is StopHost, which would take down the entire Billing process (including
            // UsageAggregatedConsumer) as collateral damage over one bad invoice.
            _failedCount++;
            logger.LogWarning(ex, "Failed to initiate Stripe payment for invoice {InvoiceId}", invoiceId);
        }

        _processedCount++;
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        consumer.Subscribe("billing.invoice.generated");

        while (await PollAndProcessOneAsync(stoppingToken))
        {
            // Loop until PollAndProcessOneAsync returns false (cancellation).
        }

        // Surface consumed-message metrics for observability dashboards.
        logger.LogInformation(
            "InvoicePaymentConsumer metrics — processed: {Processed}, failed: {Failed}, skipped: {Skipped}",
            _processedCount, _failedCount, _skippedCount);
    }
}