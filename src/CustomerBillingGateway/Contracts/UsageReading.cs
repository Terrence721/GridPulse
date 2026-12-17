namespace GridPulse.CustomerBillingGateway.Contracts;

// Mirrors the anonymous projection UsageAggregation's GET /api/usage/{accountId} returns
// (src/UsageAggregation/Program.cs) - one chart point of the kWh series.
public sealed record UsageReading
{
    public required string AccountId { get; init; }
    public DateTimeOffset PeriodStart { get; init; }
    public DateTimeOffset PeriodEnd { get; init; }
    public double TotalKwh { get; init; }
}
