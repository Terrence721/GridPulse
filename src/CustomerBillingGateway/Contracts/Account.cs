namespace GridPulse.CustomerBillingGateway.Contracts;

// Mirrors AccountCustomer's Account entity (src/AccountCustomer/Account.cs).
public sealed record Account
{
    public Guid Id { get; init; }
    public required string ContactWebhookUrl { get; init; }
}
