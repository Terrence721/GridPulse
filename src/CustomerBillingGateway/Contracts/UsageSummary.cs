namespace GridPulse.CustomerBillingGateway.Contracts;

// Mirrors the anonymous projection UsageAggregation's GET /api/usage/{accountId}/summary
// returns (src/UsageAggregation/Program.cs).
public sealed record UsageSummary
{
    public required string AccountId { get; init; }
    public int ReadingCount { get; init; }
    public double TotalKwh { get; init; }
}
