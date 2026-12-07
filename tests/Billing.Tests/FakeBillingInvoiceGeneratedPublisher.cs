namespace GridPulse.Billing.Tests;

/// <summary>
/// The no-op publisher the generator tests inject, kept as a test double rather than a mock so it can
/// also record: <see cref="InvoiceGenerator.GenerateAsync"/> ends with
/// <c>await publisher.PublishAsync(invoice, cancellationToken)</c> and returns the invoice, so without
/// something that remembers the call, "it published" is simply not observable anywhere. What is asserted
/// from the recording is that the publish happened at all, once per call, and with the same row the
/// generator just committed - not the wire mapping, which BillingInvoiceGeneratedPublisherTests covers
/// against the real producer.
///
/// PublishAsync throws nothing, so it is never the source of a generator failure; the consumer tests
/// use their own variant that can fail on purpose.
/// </summary>
internal sealed class FakeBillingInvoiceGeneratedPublisher : IBillingInvoiceGeneratedPublisher
{
    public List<Invoice> Published { get; } = [];

    public Task PublishAsync(Invoice invoice, CancellationToken cancellationToken)
    {
        Published.Add(invoice);
        return Task.CompletedTask;
    }
}
