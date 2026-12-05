using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GridPulse.Billing.Tests;

public sealed class InvoicePaymentInitiatorTests
{
    private static BillingDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<BillingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        return new BillingDbContext(options);
    }

    private static InvoicePaymentInitiator CreateInitiator(BillingDbContext dbContext, IStripeCheckoutSessionCreator? creator = null) =>
        new(dbContext, creator ?? new FakeStripeCheckoutSessionCreator(), NullLogger<InvoicePaymentInitiator>.Instance);

    // Records whether CreateAsync was called at all - the assertion under the minimum-amount
    // tests is that the creator was never even reached, not just that the session id stayed null.
    private sealed class RecordingCheckoutSessionCreator : IStripeCheckoutSessionCreator
    {
        public int Calls { get; private set; }

        public Task<StripeCheckoutSession> CreateAsync(Invoice invoice, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new StripeCheckoutSession($"cs_rec_{invoice.Id}", $"https://checkout.stripe.com/pay/cs_rec_{invoice.Id}"));
        }
    }

    private static Invoice SeedInvoice(BillingDbContext dbContext, string? existingSessionId = null, decimal amountDue = 1.6m)
    {
        var invoice = new Invoice
        {
            Id = Guid.NewGuid(),
            AccountId = "ACC-1",
            PeriodStart = DateTimeOffset.UtcNow.AddHours(-1),
            PeriodEnd = DateTimeOffset.UtcNow,
            TotalKwh = 10,
            AmountDue = amountDue,
            RatePlanType = "Flat",
            GeneratedAt = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            StripeCheckoutSessionId = existingSessionId
        };
        dbContext.Invoices.Add(invoice);
        dbContext.SaveChanges();
        return invoice;
    }

    [Fact]
    public async Task InitiateAsync_NewInvoice_CreatesCheckoutSessionAndPersistsSessionId()
    {
        await using var dbContext = CreateDbContext();
        var invoice = SeedInvoice(dbContext);
        var initiator = CreateInitiator(dbContext);

        await initiator.InitiateAsync(invoice.Id, TestContext.Current.CancellationToken);

        var updated = await dbContext.Invoices.FindAsync([invoice.Id], TestContext.Current.CancellationToken);
        Assert.Equal($"cs_test_{invoice.Id}", updated!.StripeCheckoutSessionId);
    }

    [Fact]
    public async Task InitiateAsync_InvoiceAlreadyHasSession_DoesNotOverwriteIt()
    {
        await using var dbContext = CreateDbContext();
        var invoice = SeedInvoice(dbContext, existingSessionId: "cs_existing");
        var initiator = CreateInitiator(dbContext);

        await initiator.InitiateAsync(invoice.Id, TestContext.Current.CancellationToken);

        var updated = await dbContext.Invoices.FindAsync([invoice.Id], TestContext.Current.CancellationToken);
        Assert.Equal("cs_existing", updated!.StripeCheckoutSessionId);
    }

    [Fact]
    public async Task InitiateAsync_UnknownInvoiceId_DoesNotThrow()
    {
        await using var dbContext = CreateDbContext();
        var initiator = CreateInitiator(dbContext);

        await initiator.InitiateAsync(Guid.NewGuid(), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task InitiateAsync_AmountBelowStripeMinimum_SkipsSessionCreation()
    {
        await using var dbContext = CreateDbContext();
        var invoice = SeedInvoice(dbContext, amountDue: 0.49m);
        var creator = new RecordingCheckoutSessionCreator();
        var initiator = CreateInitiator(dbContext, creator);

        await initiator.InitiateAsync(invoice.Id, TestContext.Current.CancellationToken);

        // Stripe rejects checkout sessions under $0.50, so the initiator refuses to even
        // attempt one - the session id stays null and the creator was never reached.
        var updated = await dbContext.Invoices.FindAsync([invoice.Id], TestContext.Current.CancellationToken);
        Assert.Null(updated!.StripeCheckoutSessionId);
        Assert.Equal(0, creator.Calls);
    }

    [Fact]
    public async Task InitiateAsync_AmountExactlyAtMinimum_CreatesSession()
    {
        await using var dbContext = CreateDbContext();
        var invoice = SeedInvoice(dbContext, amountDue: 0.50m);
        var creator = new RecordingCheckoutSessionCreator();
        var initiator = CreateInitiator(dbContext, creator);

        await initiator.InitiateAsync(invoice.Id, TestContext.Current.CancellationToken);

        // 0.50 is the floor, not below it: the guard is a strict less-than.
        var updated = await dbContext.Invoices.FindAsync([invoice.Id], TestContext.Current.CancellationToken);
        Assert.Equal($"cs_rec_{invoice.Id}", updated!.StripeCheckoutSessionId);
        Assert.Equal(1, creator.Calls);
    }
}
