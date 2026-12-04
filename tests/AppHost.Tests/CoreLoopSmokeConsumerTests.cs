using Confluent.Kafka;
using GridPulse.AppHost.Tests.Avro;

namespace GridPulse.AppHost.Tests;

public sealed class CoreLoopSmokeConsumerTests
{
    [Fact]
    public void ConsumeInvoice_RetriesAfterUnknownTopic()
    {
        var expected = new ConsumeResult<string, BillingInvoiceGenerated>();
        var polls = 0;

        ConsumeResult<string, BillingInvoiceGenerated>? Consume()
        {
            if (polls++ == 0)
            {
                throw new ConsumeException(null, new Error(ErrorCode.UnknownTopicOrPart));
            }

            return expected;
        }

        Assert.Null(CoreLoopSmokeTests.ConsumeInvoice(Consume));
        Assert.Same(expected, CoreLoopSmokeTests.ConsumeInvoice(Consume));
    }

    [Fact]
    public void ConsumeInvoice_PropagatesOtherErrors()
    {
        var error = new ConsumeException(null, new Error(ErrorCode.Local_Fail));

        var actual = Assert.Throws<ConsumeException>(() => CoreLoopSmokeTests.ConsumeInvoice(() => throw error));

        Assert.Same(error, actual);
    }
}
