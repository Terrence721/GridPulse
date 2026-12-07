namespace GridPulse.UsageAggregation.Tests;

/// <summary>
/// Records what the processor published. Whether a call happened at all is its own claim - publishing
/// twice for one reading double-counts it downstream, and publishing nothing leaves the committed
/// HourlyUsage row invisible to every consumer of usage.aggregated.
///
/// The values are snapshotted rather than kept as references: HourlyUsage is the tracked entity, so a
/// plain list of it would show every publish carrying the total the row had at the end of the test,
/// not the total the consumer was handed at that moment.
/// </summary>
internal sealed class FakeUsageAggregatedPublisher : IUsageAggregatedPublisher
{
    public List<PublishedBucket> Published { get; } = [];

    public Task PublishAsync(HourlyUsage hourlyUsage, CancellationToken cancellationToken)
    {
        Published.Add(new PublishedBucket(
            hourlyUsage.AccountId, hourlyUsage.PeriodStart, hourlyUsage.TotalKwh, cancellationToken));

        return Task.CompletedTask;
    }

    public sealed record PublishedBucket(
        string AccountId, DateTimeOffset PeriodStart, double TotalKwh, CancellationToken CancellationToken);
}
