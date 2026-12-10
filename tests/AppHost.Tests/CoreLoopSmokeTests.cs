using Confluent.Kafka;
using GridPulse.AppHost.Tests.Avro;

namespace GridPulse.AppHost.Tests;

/// <summary>
/// Holds the Kafka-consumer helper the core-loop tests share, so the retry behaviour is
/// written once and unit-tested without a broker.
///
/// The full-stack version of this test — produce a meter reading, watch it traverse
/// usage-aggregation → billing, and assert the billed invoice arrives — stood up the real
/// Aspire graph through <see cref="AppHostAppFixture"/> (DCP plus Docker for Kafka,
/// Postgres and schema-registry). That bring-up is the only thing this project ever
/// needed the fixture for, and it is what made every test in the collection fail on a
/// machine that cannot run the stack. The end-to-end integration flows now live in the
/// Playwright suite under <c>e2e/</c>, which drives the same services through the
/// console. What remains here is the broker-independent piece, covered by
/// <see cref="CoreLoopSmokeConsumerTests"/>.
///
/// Deliberately NOT in the "AppHost" collection: with no fact in this class, the
/// collection attribute would only construct the fixture for the sake of it — and any
/// class that carries it pays for the whole DCP bring-up.
/// </summary>
public sealed class CoreLoopSmokeTests
{
    /// <summary>
    /// Polls one <c>billing.invoice.generated</c> message, tolerating the window where the
    /// topic does not exist yet: the billing consumer creates it on first publish, so a
    /// consumer that subscribed just after the group was created can poll before the
    /// broker's metadata is complete and get <see cref="ErrorCode.UnknownTopicOrPart"/>.
    /// Returning null lets the caller poll again instead of treating "not yet" as a
    /// failure; every other error propagates, so a real deserialization or auth fault
    /// still fails the test.
    /// </summary>
    internal static ConsumeResult<string, BillingInvoiceGenerated>? ConsumeInvoice(
        Func<ConsumeResult<string, BillingInvoiceGenerated>?> consume)
    {
        try
        {
            return consume();
        }
        catch (ConsumeException ex) when (ex.Error.Code == ErrorCode.UnknownTopicOrPart)
        {
            return null;
        }
    }
}
