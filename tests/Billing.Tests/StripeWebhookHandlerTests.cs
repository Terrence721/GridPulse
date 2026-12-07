using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Stripe;

namespace GridPulse.Billing.Tests;

public sealed class StripeWebhookHandlerTests
{
    private const string WebhookSecret = "whsec_test_secret";

    // Stripe.net's own ApiVersion.Current holds this value but the class is internal to the
    // SDK, so it can't be referenced here. EventUtility.ConstructEvent throws on a mismatch
    // between this and the pinned Stripe.net version's compiled-in version - keep this
    // literal in sync with whatever version is pinned in GridPulse.Billing.csproj.
    private const string StripeApiVersion = "2026-08-26.dahlia";

    private static BillingDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<BillingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        return new BillingDbContext(options);
    }

    private static StripeWebhookHandler CreateHandler(BillingDbContext dbContext) =>
        CreateHandler(dbContext, NullLogger<StripeWebhookHandler>.Instance);

    // The overload that lets a test read what the handler logged. Every exit from HandleAsync other than
    // the invoice-status guard logs something, and the messages are the only trace a rejected or ignored
    // webhook leaves in the service - so the ones whose whole subject is "why did nothing happen" have to
    // assert on the wording too. ILogger.Log is generic and a Moq verify can only describe one Log<TState>
    // instantiation, so this is a hand-written double, as in InvoicePaymentConsumerTests.
    private static StripeWebhookHandler CreateHandler(BillingDbContext dbContext, ILogger<StripeWebhookHandler> logger) =>
        new(
            dbContext,
            Options.Create(new StripeOptions
            {
                SecretKey = "sk_test_unused",
                WebhookSigningSecret = WebhookSecret,
                SuccessUrl = "http://localhost/checkout/success",
                CancelUrl = "http://localhost/checkout/cancelled",
                Currency = "usd"
            }),
            logger);

    private static async Task<Invoice> SeedInvoiceAsync(BillingDbContext dbContext, string status = "Open")
    {
        var invoice = new Invoice
        {
            Id = Guid.NewGuid(),
            AccountId = "ACC-1",
            PeriodStart = DateTimeOffset.UtcNow.AddHours(-1),
            PeriodEnd = DateTimeOffset.UtcNow,
            TotalKwh = 10,
            AmountDue = 1.6m,
            RatePlanType = "Flat",
            GeneratedAt = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            Status = status
        };
        dbContext.Invoices.Add(invoice);
        await dbContext.SaveChangesAsync();
        return invoice;
    }

    private static string CheckoutSessionCompletedPayload(Guid invoiceId) => $$"""
        {
          "id": "evt_test_1",
          "object": "event",
          "api_version": "{{StripeApiVersion}}",
          "type": "checkout.session.completed",
          "data": {
            "object": {
              "id": "cs_test_1",
              "object": "checkout.session",
              "payment_intent": "pi_test_1",
              "metadata": { "invoiceId": "{{invoiceId}}" }
            }
          }
        }
        """;

    // The same checkout.session.completed event with the metadata block left out - what a Session looks
    // like when nothing in this service created it, e.g. one opened from the Stripe dashboard. ExtractInvoiceId
    // reads Metadata only, so an event that carries the invoice's identity nowhere is ignored rather than
    // guessed at from some other field.
    private static string CheckoutSessionPayloadWithoutMetadata() => $$"""
        {
          "id": "evt_test_3",
          "object": "event",
          "api_version": "{{StripeApiVersion}}",
          "type": "checkout.session.completed",
          "data": {
            "object": {
              "id": "cs_test_3",
              "object": "checkout.session",
              "payment_intent": "pi_test_3"
            }
          }
        }
        """;

    // Metadata present, but the value under invoiceId is not a Guid: a session created by something that
    // put its own kind of reference there. Guid.TryParse is the second gate in ExtractInvoiceId, and it is
    // the one that decides whether a malformed value reaches the database lookup as a Guid at all.
    private static string CheckoutSessionPayloadWithNonGuidInvoiceId() => $$"""
        {
          "id": "evt_test_4",
          "object": "event",
          "api_version": "{{StripeApiVersion}}",
          "type": "checkout.session.completed",
          "data": {
            "object": {
              "id": "cs_test_4",
              "object": "checkout.session",
              "payment_intent": "pi_test_4",
              "metadata": { "invoiceId": "cs_test_4" }
            }
          }
        }
        """;

    // An event type the switch has no case for, whose object ExtractInvoiceId does read - so the handler
    // gets as far as finding a real invoice and then falls through to default. charge.succeeded cannot
    // reach that branch: its Charge object is not one of the two types the extractor reads metadata from,
    // so it exits earlier as "no invoiceId".
    private static string PaymentIntentSucceededPayload(Guid invoiceId) => $$"""
        {
          "id": "evt_test_5",
          "object": "event",
          "api_version": "{{StripeApiVersion}}",
          "type": "payment_intent.succeeded",
          "data": {
            "object": {
              "id": "pi_test_5",
              "object": "payment_intent",
              "metadata": { "invoiceId": "{{invoiceId}}" }
            }
          }
        }
        """;

    private static string PaymentFailedPayload(Guid invoiceId) => $$"""
        {
          "id": "evt_test_2",
          "object": "event",
          "api_version": "{{StripeApiVersion}}",
          "type": "payment_intent.payment_failed",
          "data": {
            "object": {
              "id": "pi_test_2",
              "object": "payment_intent",
              "metadata": { "invoiceId": "{{invoiceId}}" }
            }
          }
        }
        """;

    [Fact]
    public async Task HandleAsync_ValidCheckoutSessionCompleted_MarksInvoicePaidWithPaymentIntentId()
    {
        await using var dbContext = CreateDbContext();
        var invoice = await SeedInvoiceAsync(dbContext);
        var handler = CreateHandler(dbContext);
        var json = CheckoutSessionCompletedPayload(invoice.Id);
        var signature = EventUtility.GenerateSignatureHeader(json, WebhookSecret);

        var result = await handler.HandleAsync(json, signature, TestContext.Current.CancellationToken);

        Assert.True(result);
        var updated = await dbContext.Invoices.FindAsync([invoice.Id], TestContext.Current.CancellationToken);
        Assert.Equal("Paid", updated!.Status);
        Assert.Equal("pi_test_1", updated.StripePaymentIntentId);
        Assert.NotNull(updated.PaidAt);
    }

    [Fact]
    public async Task HandleAsync_PaymentFailed_MarksInvoicePaymentFailed()
    {
        await using var dbContext = CreateDbContext();
        var invoice = await SeedInvoiceAsync(dbContext);
        var handler = CreateHandler(dbContext);
        var json = PaymentFailedPayload(invoice.Id);
        var signature = EventUtility.GenerateSignatureHeader(json, WebhookSecret);

        var result = await handler.HandleAsync(json, signature, TestContext.Current.CancellationToken);

        Assert.True(result);
        var updated = await dbContext.Invoices.FindAsync([invoice.Id], TestContext.Current.CancellationToken);
        Assert.Equal("PaymentFailed", updated!.Status);
    }

    [Fact]
    public async Task HandleAsync_InvalidSignature_ReturnsFalseAndDoesNotModifyInvoice()
    {
        await using var dbContext = CreateDbContext();
        var invoice = await SeedInvoiceAsync(dbContext);
        var handler = CreateHandler(dbContext);
        var json = CheckoutSessionCompletedPayload(invoice.Id);

        var result = await handler.HandleAsync(json, "t=1,v1=deadbeef", TestContext.Current.CancellationToken);

        Assert.False(result);
        var updated = await dbContext.Invoices.FindAsync([invoice.Id], TestContext.Current.CancellationToken);
        Assert.Equal("Open", updated!.Status);
    }

    [Fact]
    public async Task HandleAsync_AlreadyPaidInvoice_IgnoresLateArrivingPaymentFailedEvent()
    {
        await using var dbContext = CreateDbContext();
        var invoice = await SeedInvoiceAsync(dbContext, status: "Paid");
        var handler = CreateHandler(dbContext);
        var json = PaymentFailedPayload(invoice.Id);
        var signature = EventUtility.GenerateSignatureHeader(json, WebhookSecret);

        var result = await handler.HandleAsync(json, signature, TestContext.Current.CancellationToken);

        Assert.True(result);
        var updated = await dbContext.Invoices.FindAsync([invoice.Id], TestContext.Current.CancellationToken);
        Assert.Equal("Paid", updated!.Status);
    }

    [Fact]
    public async Task HandleAsync_UnknownInvoiceId_ReturnsTrueWithoutThrowing()
    {
        await using var dbContext = CreateDbContext();
        var handler = CreateHandler(dbContext);
        var json = CheckoutSessionCompletedPayload(Guid.NewGuid());
        var signature = EventUtility.GenerateSignatureHeader(json, WebhookSecret);

        var result = await handler.HandleAsync(json, signature, TestContext.Current.CancellationToken);

        Assert.True(result);
    }

    // The return value is the HTTP status Program.cs turns around: false is Results.BadRequest(), which
    // tells Stripe the delivery failed and it should retry; true is Results.Ok(), which retires the event.
    // So "true but nothing changed" is a deliberate decision to drop the event for good, and every branch
    // below that returns true is choosing that - which is why each one also asserts the warning that
    // explains the drop, since the invoice itself shows nothing happened.
    [Fact]
    public async Task HandleAsync_MissingSignature_ReturnsFalseSoStripeRetries()
    {
        await using var dbContext = CreateDbContext();
        var invoice = await SeedInvoiceAsync(dbContext);
        var logger = new CapturingLogger();
        var handler = CreateHandler(dbContext, logger);
        var json = CheckoutSessionCompletedPayload(invoice.Id);

        // An empty header is the shape of a request that never carried one: request.Headers["Stripe-Signature"]
        // is an empty StringValues, and ConstructEvent rejects it as malformed rather than treating a
        // missing signature as an unsigned-but-accepted event.
        var result = await handler.HandleAsync(json, "", TestContext.Current.CancellationToken);

        Assert.False(result);
        var unchanged = await dbContext.Invoices.FindAsync([invoice.Id], TestContext.Current.CancellationToken);
        Assert.Equal("Open", unchanged!.Status);
        Assert.Null(unchanged!.PaidAt);

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message == "Rejected a Stripe webhook with an invalid signature" &&
            e.Exception is StripeException);
    }

    // The payload is signed correctly here - the secret matches, so the signature check is not what fails.
    // Only the invoice's identity is missing. That separation is the point: an event Stripe genuinely sent
    // is accepted as authentic and then dropped for having no invoice to act on, so the false/true split
    // tracks "did the delivery fail", not "was the event useful".
    [Fact]
    public async Task HandleAsync_EventCarriesNoInvoiceIdMetadata_LogsAndReturnsTrueWithoutTouchingAnything()
    {
        await using var dbContext = CreateDbContext();
        var invoice = await SeedInvoiceAsync(dbContext);
        var logger = new CapturingLogger();
        var handler = CreateHandler(dbContext, logger);
        var json = CheckoutSessionPayloadWithoutMetadata();
        var signature = EventUtility.GenerateSignatureHeader(json, WebhookSecret);

        var result = await handler.HandleAsync(json, signature, TestContext.Current.CancellationToken);

        Assert.True(result);
        // Assert.Single over the one invoice in the context, so "nothing changed" is read from the row
        // rather than from the absence of a second one.
        var untouched = Assert.Single(dbContext.Invoices);
        Assert.Equal(invoice.Id, untouched.Id);
        Assert.Equal("Open", untouched.Status);
        Assert.Null(untouched.PaidAt);
        Assert.Null(untouched.StripePaymentIntentId);

        // The event's own type and id appear in the message, which is what makes an ignored event traceable
        // back to Stripe's dashboard.
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message == "Stripe event checkout.session.completed (evt_test_3) had no invoiceId in its metadata - ignoring");
    }

    [Fact]
    public async Task HandleAsync_InvoiceIdMetadataIsNotAGuid_LogsAndReturnsTrueWithoutTouchingAnything()
    {
        await using var dbContext = CreateDbContext();
        var invoice = await SeedInvoiceAsync(dbContext);
        var logger = new CapturingLogger();
        var handler = CreateHandler(dbContext, logger);
        var json = CheckoutSessionPayloadWithNonGuidInvoiceId();
        var signature = EventUtility.GenerateSignatureHeader(json, WebhookSecret);

        var result = await handler.HandleAsync(json, signature, TestContext.Current.CancellationToken);

        Assert.True(result);
        var untouched = Assert.Single(dbContext.Invoices);
        Assert.Equal("Open", untouched.Status);
        Assert.Null(untouched.StripePaymentIntentId);

        // The same "no invoiceId" warning as the missing-metadata case: Guid.TryParse declining the value
        // funnels into the same exit, so an unparseable id and an absent one are indistinguishable in the
        // log - only the event id tells them apart.
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message == "Stripe event checkout.session.completed (evt_test_4) had no invoiceId in its metadata - ignoring");
    }

    [Fact]
    public async Task HandleAsync_UnknownInvoiceId_LogsThatTheEventReferencedNoStoredInvoice()
    {
        await using var dbContext = CreateDbContext();
        var logger = new CapturingLogger();
        var handler = CreateHandler(dbContext, logger);
        var json = CheckoutSessionCompletedPayload(Guid.NewGuid());
        var signature = EventUtility.GenerateSignatureHeader(json, WebhookSecret);

        var result = await handler.HandleAsync(json, signature, TestContext.Current.CancellationToken);

        Assert.True(result);
        Assert.Empty(dbContext.Invoices);

        // The third distinct warning - the event was authentic and well-formed, and the id simply does not
        // match a row. Worth its own message because this is the case that shows a webhook arriving for an
        // invoice that was deleted, or one this service never generated.
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message.StartsWith("Stripe event checkout.session.completed (evt_test_1) referenced unknown invoice "));
    }

    // A well-formed event for a real invoice that the switch has no case for. default: returns before
    // SaveChangesAsync, so the invoice keeps its status - the handler recognises the invoice and still
    // declines to act on an event type it does not understand, rather than treating "we got a Stripe
    // event about this invoice" as grounds to mark anything.
    [Fact]
    public async Task HandleAsync_EventTypeTheSwitchDoesNotHandle_ReturnsTrueAndLeavesStatusOpen()
    {
        await using var dbContext = CreateDbContext();
        var invoice = await SeedInvoiceAsync(dbContext);
        var handler = CreateHandler(dbContext);
        var json = PaymentIntentSucceededPayload(invoice.Id);
        var signature = EventUtility.GenerateSignatureHeader(json, WebhookSecret);

        var result = await handler.HandleAsync(json, signature, TestContext.Current.CancellationToken);

        Assert.True(result);
        var unchanged = await dbContext.Invoices.FindAsync([invoice.Id], TestContext.Current.CancellationToken);
        Assert.Equal("Open", unchanged!.Status);
        Assert.Null(unchanged!.PaidAt);
        Assert.Null(unchanged!.StripePaymentIntentId);
    }

    // Stripe redelivers at-least-once, so the same checkout.session.completed can arrive twice. The
    // Status == "Paid" guard sits before the switch, so the second delivery exits there: PaidAt keeps the
    // value the first delivery stamped rather than being rewritten with a fresh UtcNow. Without that guard
    // the same payment would appear to have happened later each time, and the invoice's own record of when
    // it was paid would drift with Stripe's retries.
    [Fact]
    public async Task HandleAsync_DuplicateCheckoutSessionCompleted_DoesNotRestampPaidAtOrPaymentIntentId()
    {
        await using var dbContext = CreateDbContext();
        var invoice = await SeedInvoiceAsync(dbContext);
        var handler = CreateHandler(dbContext);
        var json = CheckoutSessionCompletedPayload(invoice.Id);
        var signature = EventUtility.GenerateSignatureHeader(json, WebhookSecret);

        Assert.True(await handler.HandleAsync(json, signature, TestContext.Current.CancellationToken));

        var firstDelivery = await dbContext.Invoices.FindAsync([invoice.Id], TestContext.Current.CancellationToken);
        var paidAt = firstDelivery!.PaidAt;
        Assert.Equal("pi_test_1", firstDelivery.StripePaymentIntentId);
        Assert.NotNull(paidAt);

        // The second delivery is byte-for-byte the same event, which is exactly what a redelivery is.
        Assert.True(await handler.HandleAsync(json, signature, TestContext.Current.CancellationToken));

        var afterRedelivery = await dbContext.Invoices.FindAsync([invoice.Id], TestContext.Current.CancellationToken);
        Assert.Equal("Paid", afterRedelivery!.Status);
        Assert.Equal(paidAt, afterRedelivery.PaidAt);
        Assert.Equal("pi_test_1", afterRedelivery.StripePaymentIntentId);
    }

    // The guard is on the *current* status, not on the event type, so a failure event arrives too late to
    // undo a payment (pinned by HandleAsync_AlreadyPaidInvoice_IgnoresLateArrivingPaymentFailedEvent) but a
    // success event can still recover an invoice a failure event moved first. This is the ordinary order
    // for a payment method that fails on the first attempt and succeeds on a retry: the invoice goes
    // PaymentFailed, then Paid, and nothing in between has to be undone.
    [Fact]
    public async Task HandleAsync_PaymentFailedThenCheckoutSessionCompleted_RecoversToPaid()
    {
        await using var dbContext = CreateDbContext();
        var invoice = await SeedInvoiceAsync(dbContext);
        var handler = CreateHandler(dbContext);

        var failedJson = PaymentFailedPayload(invoice.Id);
        Assert.True(await handler.HandleAsync(
            failedJson, EventUtility.GenerateSignatureHeader(failedJson, WebhookSecret), TestContext.Current.CancellationToken));

        var afterFailure = await dbContext.Invoices.FindAsync([invoice.Id], TestContext.Current.CancellationToken);
        Assert.Equal("PaymentFailed", afterFailure!.Status);
        Assert.Null(afterFailure.PaidAt);

        var completedJson = CheckoutSessionCompletedPayload(invoice.Id);
        Assert.True(await handler.HandleAsync(
            completedJson, EventUtility.GenerateSignatureHeader(completedJson, WebhookSecret), TestContext.Current.CancellationToken));

        var afterPayment = await dbContext.Invoices.FindAsync([invoice.Id], TestContext.Current.CancellationToken);
        Assert.Equal("Paid", afterPayment!.Status);
        Assert.NotNull(afterPayment.PaidAt);
        Assert.Equal("pi_test_1", afterPayment.StripePaymentIntentId);
    }

    // The handler calls the three-argument ConstructEvent, so the timestamp tolerance is Stripe.net's own
    // default - 300 seconds, measured against DateTime.UtcNow inside ValidateSignature. A correctly-signed
    // but old event is therefore rejected as a StripeException and reaches the same false as a bad
    // signature: an invoice is not paid by a webhook replayed from a log months later. The timestamp here
    // is written as unix seconds because that is the unit the third parameter takes, and it is held a whole
    // 10 minutes back - double the tolerance - so a slow test host cannot turn the check into a flake.
    [Fact]
    public async Task HandleAsync_EventSignedTenMinutesAgo_ReturnsFalseAndDoesNotPayTheInvoice()
    {
        await using var dbContext = CreateDbContext();
        var invoice = await SeedInvoiceAsync(dbContext);
        var handler = CreateHandler(dbContext);
        var json = CheckoutSessionCompletedPayload(invoice.Id);
        var tenMinutesAgo = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds();
        var signature = EventUtility.GenerateSignatureHeader(json, WebhookSecret, tenMinutesAgo);

        var result = await handler.HandleAsync(json, signature, TestContext.Current.CancellationToken);

        Assert.False(result);
        var unchanged = await dbContext.Invoices.FindAsync([invoice.Id], TestContext.Current.CancellationToken);
        Assert.Equal("Open", unchanged!.Status);
        Assert.Null(unchanged!.PaidAt);
    }

    // ILogger.Log is generic and a Moq verify can only describe one Log<TState> instantiation, so the
    // logger is a hand-written double that keeps what was really formatted (as in InvoicePaymentConsumerTests).
    private sealed class CapturingLogger : ILogger<StripeWebhookHandler>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }
}
