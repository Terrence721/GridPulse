using System.Globalization;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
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
        CreateInitiator(dbContext, creator ?? new FakeStripeCheckoutSessionCreator(), NullLogger<InvoicePaymentInitiator>.Instance);

    // The overload that lets a test read what the initiator logged. The two skip branches are invisible in
    // the database - an invoice left with a null session id looks exactly like an invoice whose payment was
    // never attempted at all - so the warning is the only thing distinguishing "skipped on purpose" from
    // "never got here". ILogger.Log is generic and a Moq verify can only describe one Log<TState>
    // instantiation, so this pairs with the CapturingLogger doubles in InvoicePaymentConsumerTests.
    private static InvoicePaymentInitiator CreateInitiator(
        BillingDbContext dbContext, IStripeCheckoutSessionCreator creator, ILogger<InvoicePaymentInitiator> logger) =>
        new(dbContext, creator, logger);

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

    private sealed class CapturingLogger : ILogger<InvoicePaymentInitiator>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }

    [Fact]
    public async Task InitiateAsync_NewInvoice_CreatesCheckoutSessionAndPersistsSessionId()
    {
        await using var dbContext = CreateDbContext();
        var invoice = SeedInvoice(dbContext);
        var creator = new RecordingCheckoutSessionCreator();
        var logger = new CapturingLogger();
        var initiator = CreateInitiator(dbContext, creator, logger);

        await initiator.InitiateAsync(invoice.Id, TestContext.Current.CancellationToken);

        var updated = await dbContext.Invoices.FindAsync([invoice.Id], TestContext.Current.CancellationToken);
        Assert.Equal($"cs_rec_{invoice.Id}", updated!.StripeCheckoutSessionId);
        Assert.Equal(1, creator.Calls);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information &&
            e.Message == $"Created Stripe checkout session cs_rec_{invoice.Id} for invoice {invoice.Id}: https://checkout.stripe.com/pay/cs_rec_{invoice.Id}");
    }

    [Fact]
    public async Task InitiateAsync_InvoiceAlreadyHasSession_DoesNotOverwriteIt()
    {
        await using var dbContext = CreateDbContext();
        var invoice = SeedInvoice(dbContext, existingSessionId: "cs_existing");
        var creator = new RecordingCheckoutSessionCreator();
        var logger = new CapturingLogger();
        var initiator = CreateInitiator(dbContext, creator, logger);

        await initiator.InitiateAsync(invoice.Id, TestContext.Current.CancellationToken);

        var updated = await dbContext.Invoices.FindAsync([invoice.Id], TestContext.Current.CancellationToken);
        Assert.Equal("cs_existing", updated!.StripeCheckoutSessionId);
        Assert.Equal(0, creator.Calls);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task InitiateAsync_UnknownInvoiceId_DoesNotThrow()
    {
        await using var dbContext = CreateDbContext();
        var creator = new RecordingCheckoutSessionCreator();
        var logger = new CapturingLogger();
        var initiator = CreateInitiator(dbContext, creator, logger);

        var invoiceId = Guid.NewGuid();

        await initiator.InitiateAsync(invoiceId, TestContext.Current.CancellationToken);

        // FindAsync on an unknown key returns null rather than throwing, and the initiator turns that into
        // a warning plus a clean return - so the assertion is the warning itself, not the absence of one.
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning &&
            e.Message == $"No Invoice found for {invoiceId} - skipping Stripe checkout session creation");
        Assert.Equal(0, creator.Calls);
    }

    [Fact]
    public async Task InitiateAsync_AmountBelowStripeMinimum_SkipsSessionCreation()
    {
        await using var dbContext = CreateDbContext();
        var invoice = SeedInvoice(dbContext, amountDue: 0.49m);
        var creator = new RecordingCheckoutSessionCreator();
        var logger = new CapturingLogger();
        var initiator = CreateInitiator(dbContext, creator, logger);

        await initiator.InitiateAsync(invoice.Id, TestContext.Current.CancellationToken);

        // Stripe rejects checkout sessions under $0.50, so the initiator refuses to even
        // attempt one - the session id stays null and the creator was never reached.
        var updated = await dbContext.Invoices.FindAsync([invoice.Id], TestContext.Current.CancellationToken);
        Assert.Null(updated!.StripeCheckoutSessionId);
        Assert.Equal(0, creator.Calls);
        // {AmountDue:C} is rendered by Microsoft.Extensions.Logging through the *invariant* culture, whose
        // currency symbol is "¤" rather than this machine's "$" - so the amount in the log line is "¤0.49"
        // whatever the OS locale is. The expected text is built through that same culture rather than
        // spelled as $0.49, which is what the literal "$0.50 minimum" later in the message looks like but
        // the formatted placeholder is not.
        var invariantAmount = ((0.49m).ToString("C", CultureInfo.InvariantCulture));
        Assert.Equal($"Invoice {invoice.Id} amount {invariantAmount} is below Stripe's $0.50 minimum - skipping checkout session creation",
            Assert.Single(logger.Entries).Message);
    }

    [Fact]
    public async Task InitiateAsync_AmountExactlyAtMinimum_CreatesSession()
    {
        await using var dbContext = CreateDbContext();
        var invoice = SeedInvoice(dbContext, amountDue: 0.50m);
        var creator = new RecordingCheckoutSessionCreator();
        var logger = new CapturingLogger();
        var initiator = CreateInitiator(dbContext, creator, logger);

        await initiator.InitiateAsync(invoice.Id, TestContext.Current.CancellationToken);

        // 0.50 is the floor, not below it: the guard is a strict less-than.
        var updated = await dbContext.Invoices.FindAsync([invoice.Id], TestContext.Current.CancellationToken);
        Assert.Equal($"cs_rec_{invoice.Id}", updated!.StripeCheckoutSessionId);
        Assert.Equal(1, creator.Calls);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information &&
            e.Message == $"Created Stripe checkout session cs_rec_{invoice.Id} for invoice {invoice.Id}: https://checkout.stripe.com/pay/cs_rec_{invoice.Id}");
    }
}