using Microsoft.Extensions.Options;
using Moq;
using Stripe;
using Stripe.Checkout;

namespace GridPulse.Billing.Tests;

public sealed class StripeCheckoutSessionCreatorTests
{
    private const string SuccessUrl = "https://billing.gridpulse.local/success";
    private const string CancelUrl = "https://billing.gridpulse.local/cancel";

    // IStripeClient is faked with Moq rather than a hand-rolled double: its RequestAsync<T>
    // carries a non-obvious generic constraint that a manual implementation must copy
    // exactly, and Moq's runtime proxy satisfies it for free.
    private sealed class CapturedRequest
    {
        public SessionCreateOptions? Options { get; set; }
        public RequestOptions? Request { get; set; }
    }

    private static Mock<IStripeClient> NewClient(CapturedRequest capture, string sessionId, string sessionUrl)
    {
        var client = new Mock<IStripeClient>();
        client
            .Setup(c => c.RequestAsync<Session>(
                It.IsAny<HttpMethod>(),
                It.IsAny<string>(),
                It.IsAny<BaseOptions>(),
                It.IsAny<RequestOptions>(),
                It.IsAny<CancellationToken>()))
            .Callback<HttpMethod, string, BaseOptions, RequestOptions, CancellationToken>(
                (_, _, options, request, _) =>
                {
                    capture.Options = options as SessionCreateOptions;
                    capture.Request = request;
                })
            .ReturnsAsync(new Session { Id = sessionId, Url = sessionUrl });

        return client;
    }

    private static IOptions<StripeOptions> NewOptions() =>
        Options.Create(new StripeOptions
        {
            SuccessUrl = SuccessUrl,
            CancelUrl = CancelUrl,
            Currency = "usd"
        });

    private static Invoice NewInvoice(decimal amountDue, string accountId = "ACC-1") =>
        new()
        {
            Id = Guid.NewGuid(),
            AccountId = accountId,
            PeriodStart = DateTimeOffset.UtcNow.AddHours(-1),
            PeriodEnd = DateTimeOffset.UtcNow,
            TotalKwh = 10,
            AmountDue = amountDue,
            RatePlanType = "Flat",
            GeneratedAt = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30)
        };

    [Fact]
    public async Task CreateAsync_MapsInvoiceAndConfigurationIntoSessionCreateOptions()
    {
        var capture = new CapturedRequest();
        var client = NewClient(capture, "cs_map_1", "https://checkout.stripe.com/pay/cs_map_1");
        var creator = new StripeCheckoutSessionCreator(client.Object, NewOptions());
        var invoice = NewInvoice(4.2m, accountId: "ACC-77");

        var session = await creator.CreateAsync(invoice, TestContext.Current.CancellationToken);

        Assert.NotNull(capture.Options);
        var options = capture.Options!;
        Assert.Equal("payment", options.Mode);
        Assert.Equal("ACC-77", options.ClientReferenceId);
        Assert.Equal(SuccessUrl, options.SuccessUrl);
        Assert.Equal(CancelUrl, options.CancelUrl);
        Assert.Equal(invoice.Id.ToString(), options.Metadata["invoiceId"]);
        Assert.Equal(invoice.Id.ToString(), options.PaymentIntentData.Metadata["invoiceId"]);

        var lineItem = Assert.Single(options.LineItems);
        Assert.Equal(1L, lineItem.Quantity);
        // 4.20 USD expressed in cents.
        Assert.Equal(420L, lineItem.PriceData.UnitAmount!.Value);
        Assert.Equal("usd", lineItem.PriceData.Currency);
        Assert.Equal($"GridPulse invoice {invoice.Id}", lineItem.PriceData.ProductData.Name);

        // The idempotency key is the invoice id, so a retried consumer can never
        // double-create a session for the same invoice.
        Assert.Equal(invoice.Id.ToString(), capture.Request!.IdempotencyKey);

        // The response's Id/Url pass straight through to the record the initiator persists.
        Assert.Equal("cs_map_1", session.SessionId);
        Assert.Equal("https://checkout.stripe.com/pay/cs_map_1", session.Url);
    }

    [Fact]
    public async Task CreateAsync_AmountJustBelowHalfCent_RoundsDown() =>
        await AssertRoundedCents(1.004m, 100L);

    [Fact]
    public async Task CreateAsync_ExactHalfCent_RoundsAwayFromZero() =>
        await AssertRoundedCents(1.005m, 101L);

    [Fact]
    public async Task CreateAsync_AmountJustAboveHalfCent_RoundsUp() =>
        await AssertRoundedCents(1.006m, 101L);

    // 1.005 is the only one of the three that actually tests the MidpointRounding.AwayFromZero
    // half-case (the neighbors just confirm which side of it the midpoint lands on).
    private async Task AssertRoundedCents(decimal amountDue, long expectedCents)
    {
        var capture = new CapturedRequest();
        var client = NewClient(capture, "cs_round", "https://checkout.stripe.com/pay/cs_round");
        var creator = new StripeCheckoutSessionCreator(client.Object, NewOptions());

        _ = await creator.CreateAsync(NewInvoice(amountDue), TestContext.Current.CancellationToken);

        Assert.NotNull(capture.Options);
        var options = capture.Options!;
        var lineItem = Assert.Single(options.LineItems);
        Assert.Equal(expectedCents, lineItem.PriceData.UnitAmount!.Value);
    }
}
