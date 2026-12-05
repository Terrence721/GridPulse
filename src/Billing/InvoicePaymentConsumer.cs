using Confluent.Kafka;
using GridPulse.Billing.Avro;

namespace GridPulse.Billing;

/// <summary>
/// Background service that polls Kafka for <c>billing.invoice.generated</c> events and
/// drives Stripe checkout-session creation per invoice via <see cref="InvoicePaymentInitiator"/>.
/// </summary>
public class InvoicePaymentConsumer(
    IConsumer<string, BillingInvoiceGenerated> consumer,
    IServiceScopeFactory scopeFactory,
    ILogger<InvoicePaymentConsumer> logger) : BackgroundService
{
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
            logger.LogWarning(ex, "Failed to consume a billing invoice generated message");
            return true;
        }

        if (!Guid.TryParse(result.Message.Value?.InvoiceId, out var invoiceId))
        {
            // A message with no payload or an unparseable InvoiceId cannot be initiated.
            // Log and keep polling instead of letting a FormatException (or a null payload)
            // fault the whole BackgroundService.
            logger.LogWarning(
                "Skipping billing invoice generated message with unparseable InvoiceId '{InvoiceId}'",
                result.Message.Value?.InvoiceId);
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
            logger.LogWarning(ex, "Failed to initiate Stripe payment for invoice {InvoiceId}", invoiceId);
        }

        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        consumer.Subscribe("billing.invoice.generated");

        while (await PollAndProcessOneAsync(stoppingToken))
        {
            // Loop until PollAndProcessOneAsync returns false (cancellation).
        }
    }
}
