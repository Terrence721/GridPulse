namespace GridPulse.CustomerBillingGateway.Contracts;

// Mirrors the anonymous projection Billing's GET /api/invoices/{accountId}/{id} returns
// (src/Billing/Program.cs) - the list row plus the Stripe payment fields.
public sealed record InvoiceDetail
{
    public Guid Id { get; init; }
    public required string AccountId { get; init; }
    public DateTimeOffset PeriodStart { get; init; }
    public DateTimeOffset PeriodEnd { get; init; }
    public double TotalKwh { get; init; }
    public decimal AmountDue { get; init; }
    public required string RatePlanType { get; init; }
    public DateTimeOffset GeneratedAt { get; init; }
    public DateTimeOffset DueDate { get; init; }
    public string? Status { get; init; }
    public DateTimeOffset? PaidAt { get; init; }
    public string? StripeCheckoutSessionId { get; init; }
    public string? StripePaymentIntentId { get; init; }
}
