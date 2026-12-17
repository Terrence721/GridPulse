namespace GridPulse.CustomerBillingGateway.Contracts;

// Mirrors AccountCustomer's Meter entity (src/AccountCustomer/Meter.cs).
public sealed record Meter
{
    public required string MeterId { get; init; }
    public Guid AccountId { get; init; }
    public required string StreetName { get; init; }
    public int StreetNumber { get; init; }
}
