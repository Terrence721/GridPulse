using Confluent.Kafka;
using GridPulse.Billing.Avro;
using Moq;

namespace GridPulse.Billing.Tests;

/// <summary>
/// The producer is mocked, so what is pinned here is the publisher's own mapping: the topic name, the
/// partition key, the Guid-to-string conversion of the invoice id, and the decimal-to-double cast the
/// Avro schema forces on AmountDue. A wrong topic sends generated invoices to a service that is not
/// listening - InvoicePaymentConsumer subscribes to exactly this name, so the two ends of one pipeline
/// would simply stop talking. A wrong key scatters one account's invoices across partitions, which
/// breaks the per-account ordering the downstream consumer relies on.
///
/// The mocked call is recorded through a Callback (same shape as UsageAggregatedPublisherTests and
/// MeterSimulator's CreateRecordingProducer) so a single setup hands back every argument the publisher
/// passed. ProduceAsync returns Task&lt;DeliveryResult&lt;...&gt;&gt; - DeliveryReport is the type the
/// *handler* receives - so the stub hands back a DeliveryResult or Moq rejects the setup outright.
/// </summary>
public sealed class BillingInvoiceGeneratedPublisherTests
{
    [Fact]
    public async Task PublishAsync_WritesToBillingInvoiceGeneratedTopic_KeyedByAccountId()
    {
        var (producer, calls) = CreateRecordingProducer();

        await new BillingInvoiceGeneratedPublisher(producer.Object).PublishAsync(
            NewInvoice(accountId: "ACC-1", dueDate: Due()),
            CancellationToken.None);

        var call = Assert.Single(calls);
        Assert.Equal("billing.invoice.generated", call.Topic);

        // The account, not the invoice: the key is what groups one customer's invoices onto one
        // partition, so it has to stay the stable value rather than the per-row Guid.
        Assert.Equal("ACC-1", call.Message.Key);
    }

    [Fact]
    public async Task PublishAsync_MapsInvoiceOntoTheAvroRecord()
    {
        // Values verified independently rather than computed by the code under test: 2026-09-12T17:00:00Z
        // is 1789232400 unix seconds.
        var invoiceId = Guid.Parse("3f2c6a10-9b1e-4a1b-8b1f-6d1c2e3f4a5b");
        var message = await PublishAndCapture(new Invoice
        {
            Id = invoiceId,
            AccountId = "ACC-1",
            PeriodStart = Due(),
            PeriodEnd = Due().AddHours(1),
            TotalKwh = 10.0,
            AmountDue = 1.60m,
            RatePlanType = "Flat",
            GeneratedAt = Due(),
            DueDate = Due()
        });

        // The Guid crosses the wire as its string form - the only form it can take in an Avro string
        // field - and InvoicePaymentConsumer reads it back with Guid.TryParse.
        Assert.Equal("3f2c6a10-9b1e-4a1b-8b1f-6d1c2e3f4a5b", message.Value.InvoiceId);
        Assert.Equal(invoiceId.ToString(), message.Value.InvoiceId);
        Assert.Equal("ACC-1", message.Value.AccountId);
        Assert.Equal(1.6, message.Value.AmountDue);
        Assert.Equal(1_789_232_400_000L, message.Value.DueDateUnixMilliseconds);
    }

    // The cast is the one place the mapping can quietly cost money: Invoice.AmountDue is a decimal and
    // the Avro field is a double. Every amount this service bills is a whole number of cents well
    // inside double's exact range, so the round trip is exact for real amounts - including the
    // tiered-scale totals TieredRatePlan produces - and that is worth pinning rather than assuming.
    //
    // The amounts are built from cents here (cents / 100m is exact decimal arithmetic) rather than
    // written as decimal literals in the attribute: C# will not carry a decimal through an attribute
    // argument at all, so an InlineData of 197.00 would arrive as a double and prove nothing about the
    // decimal side of the cast.
    [Theory]
    [InlineData(0, 0.0)]                 // a zero-kWh period still publishes
    [InlineData(16, 0.16)]               // one flat-rate kWh at the shipped 0.16
    [InlineData(160, 1.60)]              // ten kWh, the amount InvoiceGeneratorTests asserts on
    [InlineData(19700, 197.0)]          // 1200 kWh through the tiered plan
    [InlineData(2094500, 20945.0)]      // 100 000 kWh: every tier full, the largest tiered bill
    public async Task PublishAsync_ConvertsTheDecimalAmountDueToTheAvroDoubleWithoutLosingCents(
        int cents, double expected)
    {
        var amountDue = cents / 100m;
        var message = await PublishAndCapture(NewInvoice(accountId: "ACC-1", dueDate: Due(), amountDue: amountDue));

        Assert.Equal(expected, message.Value.AmountDue);
    }

    [Fact]
    public async Task PublishAsync_SendsInstantsNotWallClockTimes_ANonUtcDueDateArrivesAsTheUtcMillisecond()
    {
        // 22:00 at UTC-5 is 03:00 UTC the next day - ten hours after the 17:00Z reference above, so
        // 1789232400 + 36000. DueDate comes from GeneratedAt.AddDays(...), which keeps whatever offset
        // GeneratedAt had, so the conversion to unix milliseconds is what makes the deadline mean the
        // same instant to every reader.
        var dueDate = new DateTimeOffset(2026, 9, 12, 22, 0, 0, TimeSpan.FromHours(-5));

        var message = await PublishAndCapture(NewInvoice(accountId: "ACC-1", dueDate: dueDate));

        Assert.Equal(1_789_268_400_000L, message.Value.DueDateUnixMilliseconds);
        Assert.Equal(dueDate.ToUnixTimeMilliseconds(), message.Value.DueDateUnixMilliseconds);
    }

    [Fact]
    public async Task PublishAsync_ForwardsTheCallersCancellationTokenToTheProducer()
    {
        var (producer, calls) = CreateRecordingProducer();
        using var cts = new CancellationTokenSource();

        await new BillingInvoiceGeneratedPublisher(producer.Object).PublishAsync(
            NewInvoice(accountId: "ACC-1", dueDate: Due()),
            cts.Token);

        var call = Assert.Single(calls);
        Assert.Equal(cts.Token, call.CancellationToken);
    }

    // InvoiceGenerator awaits PublishAsync straight after SaveChangesAsync, so the failure has to reach
    // the caller. Nothing in InvoiceGenerator catches it, which means it propagates further: up to
    // UsageAggregatedConsumer, where the surrounding catch logs it and keeps the consumer alive. The
    // row is already committed at that point - so a swallowed failure would leave an invoice in the
    // database that no downstream service ever hears about, and this is the boundary that keeps that
    // state observable.
    [Fact]
    public async Task PublishAsync_ProducerFailurePropagatesToTheCaller()
    {
        var producer = new Mock<IProducer<string, BillingInvoiceGenerated>>();
        producer
            .Setup(p => p.ProduceAsync(It.IsAny<string>(), It.IsAny<Message<string, BillingInvoiceGenerated>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new KafkaException(new Error(ErrorCode.Local_Fail)));

        await Assert.ThrowsAsync<KafkaException>(() => new BillingInvoiceGeneratedPublisher(producer.Object).PublishAsync(
            NewInvoice(accountId: "ACC-1", dueDate: Due()),
            CancellationToken.None));
    }

    // One publish per call: InvoiceGenerator calls PublishAsync on both the create and the update
    // path, and a re-aggregated period publishes once more. A publisher that batched, deduplicated, or
    // returned early would change what InvoicePaymentConsumer sees for the same invoice.
    [Fact]
    public async Task PublishAsync_CalledTwiceForTheSameInvoice_ProducesTwice()
    {
        var (producer, calls) = CreateRecordingProducer();
        var invoice = NewInvoice(accountId: "ACC-1", dueDate: Due());
        var publisher = new BillingInvoiceGeneratedPublisher(producer.Object);

        await publisher.PublishAsync(invoice, CancellationToken.None);
        await publisher.PublishAsync(invoice, CancellationToken.None);

        Assert.Equal(2, calls.Count);
        Assert.Equal(calls[0].Message.Value.InvoiceId, calls[1].Message.Value.InvoiceId);
    }

    private static DateTimeOffset Due() => new(2026, 9, 12, 17, 0, 0, TimeSpan.Zero);

    private static Invoice NewInvoice(string accountId, DateTimeOffset dueDate, decimal amountDue = 1.60m) => new()
    {
        Id = Guid.NewGuid(),
        AccountId = accountId,
        PeriodStart = dueDate.AddDays(-30),
        PeriodEnd = dueDate.AddDays(-30).AddHours(1),
        TotalKwh = 10.0,
        AmountDue = amountDue,
        RatePlanType = "Flat",
        GeneratedAt = dueDate.AddDays(-30),
        DueDate = dueDate
    };

    private static async Task<Message<string, BillingInvoiceGenerated>> PublishAndCapture(Invoice invoice)
    {
        var (producer, calls) = CreateRecordingProducer();

        await new BillingInvoiceGeneratedPublisher(producer.Object).PublishAsync(invoice, CancellationToken.None);

        return Assert.Single(calls).Message;
    }

    private static (Mock<IProducer<string, BillingInvoiceGenerated>> Producer, List<CapturedCall> Calls) CreateRecordingProducer()
    {
        var calls = new List<CapturedCall>();
        var producer = new Mock<IProducer<string, BillingInvoiceGenerated>>();

        producer
            .Setup(p => p.ProduceAsync(It.IsAny<string>(), It.IsAny<Message<string, BillingInvoiceGenerated>>(), It.IsAny<CancellationToken>()))
            .Callback<string, Message<string, BillingInvoiceGenerated>, CancellationToken>((topic, message, cancellationToken) =>
                calls.Add(new CapturedCall(topic, message, cancellationToken)))
            .Returns((string _, Message<string, BillingInvoiceGenerated> _, CancellationToken _) =>
                Task.FromResult(new DeliveryResult<string, BillingInvoiceGenerated>()));

        return (producer, calls);
    }

    private sealed record CapturedCall(string Topic, Message<string, BillingInvoiceGenerated> Message, CancellationToken CancellationToken);
}
