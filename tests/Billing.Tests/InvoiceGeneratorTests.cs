using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GridPulse.Billing.Tests;

public sealed class InvoiceGeneratorTests
{
    private static BillingDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<BillingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        return new BillingDbContext(options);
    }

    private static RatePlanOptions RatePlanOptions() => new()
    {
        FlatRatePerKwh = 0.16m,
        Tiers = [new RateTier(500, 0.14m), new RateTier(1000, 0.17m), new RateTier(100000, 0.21m)],
        PeakRatePerKwh = 0.22m,
        OffPeakRatePerKwh = 0.10m,
        PeakStart = new TimeOnly(14, 0),
        PeakEnd = new TimeOnly(19, 0)
    };

    private static InvoiceGenerator CreateGenerator(BillingDbContext dbContext, string defaultRatePlanType = "Flat") =>
        new(
            dbContext,
            Options.Create(RatePlanOptions()),
            Options.Create(new BillingOptions { DefaultRatePlanType = defaultRatePlanType, PaymentTermsDays = 30 }),
            new FakeBillingInvoiceGeneratedPublisher());

    // The overload that hands back the publisher as well, for the tests whose whole subject is the
    // publish: GenerateAsync returns the invoice, so nothing else in the signature shows that
    // SaveChangesAsync was followed by a publish at all.
    private static (InvoiceGenerator Generator, FakeBillingInvoiceGeneratedPublisher Publisher) CreateGeneratorWithPublisher(
        BillingDbContext dbContext,
        string defaultRatePlanType = "Flat")
    {
        var publisher = new FakeBillingInvoiceGeneratedPublisher();
        var generator = new InvoiceGenerator(
            dbContext,
            Options.Create(RatePlanOptions()),
            Options.Create(new BillingOptions { DefaultRatePlanType = defaultRatePlanType, PaymentTermsDays = 30 }),
            publisher);

        return (generator, publisher);
    }

    // 2026-09-12T17:00Z, the hour every rate plan in these tests agrees is peak, so a plan chosen by
    // the switch is distinguishable from the Flat default by its amount alone.
    private static readonly DateTimeOffset PeriodStart = new(2026, 9, 12, 17, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset PeriodEnd = new(2026, 9, 12, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task GenerateAsync_FlatPlan_PersistsInvoiceWithCorrectAmountDue()
    {
        await using var dbContext = CreateDbContext();
        var generator = CreateGenerator(dbContext);

        var invoice = await generator.GenerateAsync("ACC-1", PeriodStart, PeriodEnd, 10.0, CancellationToken.None);

        Assert.Equal(1.6m, invoice.AmountDue);
        Assert.Equal(10.0, invoice.TotalKwh);
        Assert.Equal("ACC-1", invoice.AccountId);
        Assert.Single(dbContext.Invoices);
    }

    // The two CreateRatePlan branches the Flat default never reaches. Each is checked on the amount the
    // *configured* options produce, because the branch is where an options object gets passed to a
    // constructor: "Tiered" that took the flat rate, or "TimeOfUse" that swapped peak for off-peak,
    // would both still save an invoice and only differ in the number.
    //
    // Expected amounts are cents. An attribute argument cannot be a decimal - and a double one would be
    // converted to the decimal parameter by xUnit rather than proven exact - so the theory carries ints
    // and the decimal is built here, where 19200 / 100m is exact.
    [Theory]
    [InlineData("Flat", 1200, 19200)]      // 1200 kWh at the flat 0.16
    [InlineData("Tiered", 1200, 19700)]    // 500 at 0.14, 500 at 0.17, 200 at 0.21
    [InlineData("TimeOfUse", 1200, 26400)] // 1200 kWh inside the configured 14:00-19:00 peak, at 0.22
    public async Task GenerateAsync_EveryRatePlanType_InvoiceCarriesThatTypeAndItsPlansAmount(
        string ratePlanType,
        double totalKwh,
        int expectedAmountDueCents)
    {
        await using var dbContext = CreateDbContext();
        var generator = CreateGenerator(dbContext, defaultRatePlanType: ratePlanType);

        var invoice = await generator.GenerateAsync("ACC-1", PeriodStart, PeriodEnd, totalKwh, CancellationToken.None);

        Assert.Equal(expectedAmountDueCents / 100m, invoice.AmountDue);
        Assert.Equal(ratePlanType, invoice.RatePlanType);
        Assert.Equal(totalKwh, invoice.TotalKwh);
    }

    // TimeOfUse is the branch that has to carry the window, not just the rates: the same 10 kWh billed
    // an hour outside the peak window is the off-peak number, so PeakStart/PeakEnd reached the
    // constructor and not only PeakRatePerKwh/OffPeakRatePerKwh.
    [Theory]
    [InlineData(17, 220)] // 17:00Z, inside the configured 14:00-19:00 peak window: 10 kWh at 0.22
    [InlineData(3, 100)]  // 03:00Z, outside it: 10 kWh at 0.10
    public async Task GenerateAsync_TimeOfUsePlan_ClassifiesThePeriodByTheConfiguredWindow(int hour, int expectedAmountDueCents)
    {
        await using var dbContext = CreateDbContext();
        var generator = CreateGenerator(dbContext, defaultRatePlanType: "TimeOfUse");
        var periodStart = new DateTimeOffset(2026, 9, 12, hour, 0, 0, TimeSpan.Zero);

        var invoice = await generator.GenerateAsync(
            "ACC-1", periodStart, periodStart.AddHours(1), 10.0, CancellationToken.None);

        Assert.Equal(expectedAmountDueCents / 100m, invoice.AmountDue);
    }

    // The lookup that decides update-or-create includes RatePlanType, so re-running a period after
    // DefaultRatePlanType changed does not collide with the invoice already stored under the old plan.
    // It is a second row rather than a rewrite, which is the behaviour the unique composite index in
    // BillingDbContextTests enforces for the same four columns.
    [Fact]
    public async Task GenerateAsync_SamePeriodUnderTwoRatePlans_StoresTwoInvoicesNotOneRewrite()
    {
        await using var dbContext = CreateDbContext();

        var flat = await CreateGenerator(dbContext, defaultRatePlanType: "Flat")
            .GenerateAsync("ACC-1", PeriodStart, PeriodEnd, 10.0, CancellationToken.None);
        var tiered = await CreateGenerator(dbContext, defaultRatePlanType: "Tiered")
            .GenerateAsync("ACC-1", PeriodStart, PeriodEnd, 10.0, CancellationToken.None);

        Assert.Equal(2, await dbContext.Invoices.CountAsync(CancellationToken.None));
        Assert.NotEqual(flat.Id, tiered.Id);
        Assert.Equal(1.6m, flat.AmountDue);
        Assert.Equal(1.4m, tiered.AmountDue); // 10 kWh sits wholly inside the first tier at 0.14
    }

    [Fact]
    public async Task GenerateAsync_UnknownRatePlanType_ThrowsArgumentOutOfRangeException()
    {
        await using var dbContext = CreateDbContext();
        var generator = CreateGenerator(dbContext, defaultRatePlanType: "Unknown");

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => generator.GenerateAsync(
            "ACC-1",
            DateTimeOffset.UtcNow.AddHours(-1),
            DateTimeOffset.UtcNow,
            10.0,
            CancellationToken.None));
    }

    // The failure has to happen before anything is written: CreateRatePlan is the first thing
    // GenerateAsync does, so a misconfigured DefaultRatePlanType - the one setting in this service
    // whose values are a name rather than a number - leaves no half-built invoice behind. A typo in
    // configuration would otherwise look like a period that billed nothing.
    [Fact]
    public async Task GenerateAsync_UnknownRatePlanType_WritesNothing()
    {
        await using var dbContext = CreateDbContext();
        var (generator, publisher) = CreateGeneratorWithPublisher(dbContext, defaultRatePlanType: "Unknown");

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => generator.GenerateAsync(
            "ACC-1", PeriodStart, PeriodEnd, 10.0, CancellationToken.None));

        Assert.Empty(dbContext.Invoices);
        Assert.Empty(publisher.Published);
    }

    [Fact]
    public async Task GenerateAsync_NoUsage_PersistsZeroAmountInvoice()
    {
        await using var dbContext = CreateDbContext();
        var generator = CreateGenerator(dbContext);

        var invoice = await generator.GenerateAsync(
            "ACC-1",
            DateTimeOffset.UtcNow.AddHours(-1),
            DateTimeOffset.UtcNow,
            0.0,
            CancellationToken.None);

        Assert.Equal(0m, invoice.AmountDue);
        Assert.Equal(0.0, invoice.TotalKwh);
    }

    // The InvoicePaymentInitiator gate at line 32 skips Stripe checkout when
    // AmountDue < $0.50. This test confirms that an invoice whose amount due is
    // legitimately below that threshold (e.g. a fractional kWh) persists with the
    // correct low amount and does NOT cause the generator to throw or assert.
    [Fact]
    public async Task GenerateAsync_AmountDueBelowStripeMinimum_PersistsCorrectly()
    {
        await using var dbContext = CreateDbContext();
        var generator = CreateGenerator(dbContext);

        var invoice = await generator.GenerateAsync(
            "ACC-1", PeriodStart, PeriodEnd, 0.3, CancellationToken.None);

        // 0.3 kWh × $0.16/kWh = $0.048, which is below the $0.50 Stripe minimum,
        // so the generator does not refuse — it just records the real amount. The amount is
        // compared at money precision because totalKwh arrives as a double, and 0.3's binary value
        // carries into the decimal (0.04799999999999999822...); the gate InvoicePaymentInitiator
        // applies is stated directly rather than inferred from the exact figure.
        Assert.Equal(0.048m, Math.Round(invoice.AmountDue, 3));
        Assert.True(invoice.AmountDue < 0.50m);
        Assert.Equal(0.3, invoice.TotalKwh);
        Assert.Equal("ACC-1", invoice.AccountId);
        Assert.Single(dbContext.Invoices);
    }

    // DueDate is GeneratedAt plus PaymentTermsDays, computed on the freshly-assigned GeneratedAt rather
    // than on the period - so re-aggregating a period moves the deadline with the regeneration, and the
    // distance between the two is the only invariant. BillingOptions' Range(1, ...) gate is what keeps
    // the term positive; the assertion here is that the configured 30 is what lands on the row.
    [Fact]
    public async Task GenerateAsync_AssignsGeneratedAtNowAndDueDateThatManyPaymentTermsDaysLater()
    {
        await using var dbContext = CreateDbContext();
        var generator = CreateGenerator(dbContext, defaultRatePlanType: "Flat");
        var before = DateTimeOffset.UtcNow;

        var invoice = await generator.GenerateAsync("ACC-1", PeriodStart, PeriodEnd, 10.0, CancellationToken.None);

        Assert.Equal(TimeSpan.FromDays(30), invoice.DueDate - invoice.GeneratedAt);
        Assert.True(invoice.GeneratedAt >= before.AddSeconds(-5));
        Assert.True(invoice.GeneratedAt <= DateTimeOffset.UtcNow);
    }

    // A brand-new invoice is Open: that is Invoice's own initialiser, and InvoiceGenerator never
    // touches Status on either path. It matters because "Open" is the state the payment side looks for -
    // InvoicePaymentInitiator and StripeWebhookHandler both move a row out of it, and a generator that
    // reset it would hand a paid invoice back to the payment pipeline.
    [Fact]
    public async Task GenerateAsync_NewInvoice_StartsOpen()
    {
        await using var dbContext = CreateDbContext();
        var generator = CreateGenerator(dbContext);

        var invoice = await generator.GenerateAsync("ACC-1", PeriodStart, PeriodEnd, 10.0, CancellationToken.None);

        Assert.Equal("Open", invoice.Status);
        Assert.Null(invoice.PaidAt);
        Assert.Null(invoice.StripeCheckoutSessionId);
        Assert.Null(invoice.StripePaymentIntentId);
    }

    // Re-aggregating a period that has already been paid. InvoiceGenerator's lookup matches on
    // account, period and plan only, finds the row, and updates TotalKwh, AmountDue, GeneratedAt and
    // DueDate - never Status, PaidAt or the two Stripe identifiers. So the invoice stays Paid while its
    // amount changes underneath it, which is the state a late meter correction produces. Pinned because
    // nothing else in this service puts a Paid row back through the generator.
    [Fact]
    public async Task GenerateAsync_PeriodAlreadyPaid_KeepsPaymentStateAndUpdatesTheAmount()
    {
        await using var dbContext = CreateDbContext();
        var generator = CreateGenerator(dbContext);
        var paidAt = DateTimeOffset.UtcNow;

        var first = await generator.GenerateAsync("ACC-1", PeriodStart, PeriodEnd, 10.0, CancellationToken.None);
        first.Status = "Paid";
        first.PaidAt = paidAt;
        first.StripeCheckoutSessionId = "cs_test_a1b2c3";
        first.StripePaymentIntentId = "pi_test_d4e5f6";
        await dbContext.SaveChangesAsync(CancellationToken.None);

        var reAggregated = await generator.GenerateAsync("ACC-1", PeriodStart, PeriodEnd, 25.0, CancellationToken.None);

        Assert.Single(dbContext.Invoices);
        Assert.Equal(first.Id, reAggregated.Id);
        Assert.Equal(25.0, reAggregated.TotalKwh);
        Assert.Equal(4.0m, reAggregated.AmountDue);

        Assert.Equal("Paid", reAggregated.Status);
        Assert.Equal(paidAt, reAggregated.PaidAt);
        Assert.Equal("cs_test_a1b2c3", reAggregated.StripeCheckoutSessionId);
        Assert.Equal("pi_test_d4e5f6", reAggregated.StripePaymentIntentId);
    }

    [Fact]
    public async Task GenerateAsync_CalledTwiceForSamePeriod_UpsertsInsteadOfDuplicating()
    {
        await using var dbContext = CreateDbContext();
        var (generator, publisher) = CreateGeneratorWithPublisher(dbContext);

        await generator.GenerateAsync("ACC-1", PeriodStart, PeriodEnd, 10.0, CancellationToken.None);
        var invoice = await generator.GenerateAsync("ACC-1", PeriodStart, PeriodEnd, 25.0, CancellationToken.None);

        Assert.Single(dbContext.Invoices);
        Assert.Equal(25.0, invoice.TotalKwh);
        Assert.Equal(4.0m, invoice.AmountDue);

        // Both paths publish - the create branch and the update branch each reach the publish at the end
        // of GenerateAsync - so a re-aggregated period reaches InvoicePaymentConsumer exactly as a new
        // one does. A publish only on create would leave the corrected amount unpaid.
        Assert.Equal(2, publisher.Published.Count);

        // And both entries are the same object. The second GenerateAsync finds the row the first one
        // added through the same context, so EF hands back the instance it is already tracking rather
        // than a second one, and FakeBillingInvoiceGeneratedPublisher stores the reference it was passed
        // rather than a copy - so the amount the first entry shows is the amount the update wrote.
        // Worth pinning because the natural reading of "published twice" is that the entries hold the two
        // amounts in order, which they do not. On the wire the distinction disappears: the real publisher
        // serializes at the moment of the call, so the two messages carry 1.60 and 4.00, which
        // BillingInvoiceGeneratedPublisherTests pins against a mocked producer.
        Assert.Same(publisher.Published[0], publisher.Published[1]);
        Assert.Same(invoice, publisher.Published[1]);
        Assert.Equal(4.0m, publisher.Published[0].AmountDue);
    }

    // The published invoice is the same object the generator committed, read after SaveChangesAsync -
    // which is why its Id is the row's Id and its AmountDue is the stored amount rather than whatever
    // the plan computed before the write. InvoicePaymentConsumer looks the invoice up by that Id.
    [Fact]
    public async Task GenerateAsync_PublishesTheCommittedInvoiceOncePerGeneration()
    {
        await using var dbContext = CreateDbContext();
        var (generator, publisher) = CreateGeneratorWithPublisher(dbContext);

        var invoice = await generator.GenerateAsync("ACC-1", PeriodStart, PeriodEnd, 10.0, CancellationToken.None);

        var published = Assert.Single(publisher.Published);
        Assert.Same(invoice, published);
        Assert.Equal(invoice.Id, published.Id);
        Assert.Equal(invoice.AccountId, published.AccountId);
        Assert.Equal(invoice.AmountDue, published.AmountDue);
        Assert.Equal(invoice.DueDate, published.DueDate);
        Assert.Equal(invoice.RatePlanType, published.RatePlanType);

        // And the row the publisher will be read back from agrees, not just the in-memory object.
        var stored = await dbContext.Invoices.SingleAsync(CancellationToken.None);
        Assert.Equal(invoice.Id, stored.Id);
        Assert.Equal(1.6m, stored.AmountDue);
    }
}
