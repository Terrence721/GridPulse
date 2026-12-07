namespace GridPulse.UsageAggregation.Tests;

/// <summary>
/// For the tests that need the publish to fail. SaveChangesAsync and PublishAsync are two separate
/// commits - the row is durable before the message is attempted - so the only way to see what the
/// processor does with a producer failure is a double that raises one on purpose.
/// </summary>
internal sealed class ThrowingUsageAggregatedPublisher(Exception failure) : IUsageAggregatedPublisher
{
    public int Attempts { get; private set; }

    public Task PublishAsync(HourlyUsage hourlyUsage, CancellationToken cancellationToken)
    {
        Attempts++;
        throw failure;
    }
}
