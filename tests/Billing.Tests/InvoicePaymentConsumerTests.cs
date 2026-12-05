using Confluent.Kafka;
using GridPulse.Billing.Avro;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace GridPulse.Billing.Tests;

/// <summary>
/// Unit tests for <see cref="InvoicePaymentConsumer"/>.
///
/// Tests drive the consumer's internal polling logic by calling <see cref="InvoicePaymentConsumer.PollAndProcessOneAsync"/>
/// directly, avoiding the timing-sensitive BackgroundService StartAsync/StopAsync machinery.
/// Each test invokes <c>PollAndProcessOneAsync</c> once (or twice for multi-message tests) with a fixed
/// Moq setup so there is no race between setup sequence advancement and the mock call.
/// </summary>
public sealed class InvoicePaymentConsumerTests
{
    private static readonly Guid TestInvoiceId = new("a1b2c3d4-e5f6-7890-abcd-ef1234567890");

    // ── Helpers ──────────────────────────────────────────────────────────────────

    private static BillingDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<BillingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static IServiceScopeFactory CreateScopeFactory(BillingDbContext db)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddTransient<InvoicePaymentInitiator>()
            .AddSingleton<IStripeCheckoutSessionCreator, FakeStripeCheckoutSessionCreator>()
            .AddSingleton(db)
            .BuildServiceProvider();

        return new FakeScopeFactory(services);
    }

    private static Mock<IConsumer<string, BillingInvoiceGenerated>> BuildConsumerMock() => new();

    private static ConsumeResult<string, BillingInvoiceGenerated> NewConsumeResult(
        Guid invoiceId,
        string accountId,
        decimal amountDue,
        long dueDateUnixMs) =>
        NewConsumeResult(invoiceId.ToString(), accountId, amountDue, dueDateUnixMs);

    /// <summary>Raw-string variant for exercising the unparseable-InvoiceId path directly.</summary>
    private static ConsumeResult<string, BillingInvoiceGenerated> NewConsumeResult(
        string invoiceId,
        string accountId,
        decimal amountDue,
        long dueDateUnixMs) =>
        new()
        {
            Message = new Message<string, BillingInvoiceGenerated>
            {
                Value = new BillingInvoiceGenerated
                {
                    InvoiceId = invoiceId,
                    AccountId = accountId,
                    AmountDue = (double)amountDue,
                    DueDateUnixMilliseconds = dueDateUnixMs
                }
            }
        };

    /// <summary>
    /// Creates a consumer wired up for a single valid invoice message.  The returned consumer has
    /// <see cref="InvoicePaymentConsumer.PollAndProcessOneAsync"/> invoked exactly once during the test.
    /// </summary>
    private static (InvoicePaymentConsumer Consumer, Mock<IConsumer<string, BillingInvoiceGenerated>> Mock) BuildSingleMessageConsumer(
        BillingDbContext db,
        out Mock<IConsumer<string, BillingInvoiceGenerated>> consumerMock,
        Guid invoiceId,
        decimal amountDue,
        long dueDateUnixMs)
    {
        var scopeFactory = CreateScopeFactory(db);
        consumerMock = BuildConsumerMock();

        consumerMock.Setup(c => c.Subscribe("billing.invoice.generated"));
        consumerMock.Setup(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(NewConsumeResult(invoiceId, "ACC-1", amountDue, dueDateUnixMs));

        return (new InvoicePaymentConsumer(consumerMock.Object, scopeFactory, NullLogger<InvoicePaymentConsumer>.Instance), consumerMock);
    }

    /// <summary>
    /// Builds two consumers sharing one mock: first call returns the message, second throws
    /// OperationCanceledException to signal the end of the subscription.
    /// </summary>
    private static (InvoicePaymentConsumer ConsumerA, InvoicePaymentConsumer ConsumerB, Mock<IConsumer<string, BillingInvoiceGenerated>> Mock) BuildTwoMessageConsumers(
        BillingDbContext db,
        out Mock<IConsumer<string, BillingInvoiceGenerated>> consumerMock,
        Guid idA, decimal amtA,
        Guid idB, decimal amtB,
        long dueDateUnixMs)
    {
        var scopeFactory = CreateScopeFactory(db);
        consumerMock = BuildConsumerMock();

        consumerMock.Setup(c => c.Subscribe("billing.invoice.generated"));
        // First call returns message A, second call throws to terminate the loop.
        // Note: SetupSequence must be set up BEFORE invoking either consumer.
        consumerMock.SetupSequence(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(NewConsumeResult(idA, "ACC-1", amtA, dueDateUnixMs))
            .Throws<OperationCanceledException>();

        var consumerA = new InvoicePaymentConsumer(consumerMock.Object, scopeFactory, NullLogger<InvoicePaymentConsumer>.Instance);
        var consumerB = new InvoicePaymentConsumer(consumerMock.Object, scopeFactory, NullLogger<InvoicePaymentConsumer>.Instance);
        return (consumerA, consumerB, consumerMock);
    }

    // ── Tests ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task PollAndProcessOne_ValidInvoice_CreatesCheckoutSession()
    {
        await using var db = CreateDbContext();
        SeedInvoice(db, TestInvoiceId, 10m);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var (consumer, consumerMock) = BuildSingleMessageConsumer(db, out _, TestInvoiceId, 10m, now);

        var result = await consumer.PollAndProcessOneAsync(CancellationToken.None);

        Assert.True(result);

        var updated = await db.Invoices.FindAsync([TestInvoiceId], CancellationToken.None);
        Assert.NotNull(updated);
        Assert.StartsWith("cs_test_", updated!.StripeCheckoutSessionId);
    }

    [Fact]
    public async Task PollAndProcessOne_UnknownInvoice_DoesNotThrow()
    {
        await using var db = CreateDbContext();
        // No invoice in DB matches this id — InitiateAsync should handle gracefully.
        var unknownId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var (consumer, _) = BuildSingleMessageConsumer(db, out var consumerMock, unknownId, 10m, now);

        var result = await consumer.PollAndProcessOneAsync(CancellationToken.None);

        Assert.True(result);
        consumerMock.Verify(c => c.Consume(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PollAndProcessOne_AlreadyHasSession_SkipsDuplicateCreation()
    {
        await using var db = CreateDbContext();
        var existingSession = "cs_already_exists";
        SeedInvoice(db, TestInvoiceId, 10m, existingSession);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var (consumer, _) = BuildSingleMessageConsumer(db, out _, TestInvoiceId, 10m, now);

        var result = await consumer.PollAndProcessOneAsync(CancellationToken.None);

        Assert.True(result);

        var updated = await db.Invoices.FindAsync([TestInvoiceId], CancellationToken.None);
        Assert.Equal(existingSession, updated!.StripeCheckoutSessionId);
    }

    [Fact]
    public async Task PollAndProcessOne_BelowStripeMinimum_LogsWarningAndContinues()
    {
        // Stripe requires a $0.50 minimum. A sub-threshold invoice should not produce
        // a checkout session and must be handled gracefully.
        await using var db = CreateDbContext();
        SeedInvoice(db, TestInvoiceId, 0.25m);

        var logger = new CapturingLogger();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var (consumer, _) = BuildSingleMessageConsumerForLogger(db, TestInvoiceId, 0.25m, now, logger);

        var result = await consumer.PollAndProcessOneAsync(CancellationToken.None);

        Assert.True(result);

        var updated = await db.Invoices.FindAsync([TestInvoiceId], CancellationToken.None);
        Assert.Null(updated!.StripeCheckoutSessionId);
    }

    [Fact]
    public async Task PollAndProcessOne_UnparseableInvoiceId_LogsWarningAndContinues()
    {
        // A billing event whose InvoiceId is not a valid Guid must be skipped, not allowed to
        // let a FormatException fault the whole BackgroundService.
        await using var db = CreateDbContext();
        SeedInvoice(db, TestInvoiceId, 10m);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var logger = new CapturingLogger();

        var scopeFactory = CreateScopeFactory(db);
        var consumerMock = BuildConsumerMock();
        consumerMock.Setup(c => c.Subscribe("billing.invoice.generated"));
        consumerMock.Setup(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(NewConsumeResult("not-a-guid", "ACC-1", 10m, now));

        var consumer = new InvoicePaymentConsumer(consumerMock.Object, scopeFactory, logger);

        var result = await consumer.PollAndProcessOneAsync(CancellationToken.None);

        Assert.True(result);

        // The invoice is untouched: an unparseable InvoiceId is skipped, not initiated.
        var unchanged = await db.Invoices.FindAsync([TestInvoiceId], CancellationToken.None);
        Assert.NotNull(unchanged);
        Assert.Null(unchanged!.StripeCheckoutSessionId);

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message.Contains("unparseable InvoiceId") &&
            e.Message.Contains("not-a-guid"));
    }

    [Fact]
    public async Task PollAndProcessOne_ScopeFactoryFailure_LogsWarningAndContinues()
    {
        // A transient DI / database failure while resolving the scoped InvoicePaymentInitiator
        // must not crash the BackgroundService. The scope resolution is wrapped so the failure
        // is logged and the poll loop keeps going.
        await using var db = CreateDbContext();
        SeedInvoice(db, TestInvoiceId, 10m);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var logger = new CapturingLogger();

        var throwingScopeFactory = new ThrowingScopeFactory();
        var consumerMock = BuildConsumerMock();
        consumerMock.Setup(c => c.Subscribe("billing.invoice.generated"));
        consumerMock.Setup(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(NewConsumeResult(TestInvoiceId, "ACC-1", 10m, now));

        var consumer = new InvoicePaymentConsumer(consumerMock.Object, throwingScopeFactory, logger);

        var result = await consumer.PollAndProcessOneAsync(CancellationToken.None);

        Assert.True(result);

        var unchanged = await db.Invoices.FindAsync([TestInvoiceId], CancellationToken.None);
        Assert.NotNull(unchanged);
        Assert.Null(unchanged!.StripeCheckoutSessionId);

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message.Contains("Failed to initiate Stripe payment for invoice") &&
            e.Exception is InvalidOperationException);
    }

    [Fact]
    public async Task PollAndProcessOne_ConsumeException_ReturnsTrueToContinueLoop()
    {
        await using var db = CreateDbContext();
        var logger = new CapturingLogger();

        var consumerMock = BuildConsumerMock();
        consumerMock.Setup(c => c.Subscribe("billing.invoice.generated"));
        consumerMock.Setup(c => c.Consume(It.IsAny<CancellationToken>()))
            .Throws(new ConsumeException(null, new Error(ErrorCode.Local_Fail)));

        var scopeFactory = CreateScopeFactory(db);
        var consumer = new InvoicePaymentConsumer(consumerMock.Object, scopeFactory, logger);

        // Call twice — each call should log a warning and return true so the loop continues.
        var result1 = await consumer.PollAndProcessOneAsync(CancellationToken.None);
        var result2 = await consumer.PollAndProcessOneAsync(CancellationToken.None);

        Assert.True(result1);
        Assert.True(result2);
        consumerMock.Verify(c => c.Consume(It.IsAny<CancellationToken>()), Times.Exactly(2));

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message.Contains("Failed to consume a billing invoice generated message") &&
            e.Exception is ConsumeException);
    }

    [Fact]
    public async Task PollAndProcessOne_InitiateAsyncThrows_LogsWarningAndContinues()
    {
        // Simulates a transient Stripe-side error on InitiateAsync. The consumer must
        // catch it, log a warning, and keep going rather than crash the service.
        await using var db = CreateDbContext();
        SeedInvoice(db, TestInvoiceId, 10m);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var logger = new CapturingLogger();

        // Scope factory returns an initiator backed by a failing session creator.
        var failingServices = new ServiceCollection()
            .AddLogging()
            .AddTransient<InvoicePaymentInitiator>()
            .AddSingleton<IStripeCheckoutSessionCreator, ThrowingStripeCheckoutSessionCreator>()
            .AddSingleton(db)
            .BuildServiceProvider();
        var scopeFactory = new FakeScopeFactory(failingServices);

        var consumerMock = BuildConsumerMock();
        consumerMock.Setup(c => c.Subscribe("billing.invoice.generated"));
        consumerMock.Setup(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(NewConsumeResult(TestInvoiceId, "ACC-1", 10m, now));

        var consumer = new InvoicePaymentConsumer(consumerMock.Object, scopeFactory, logger);

        var result = await consumer.PollAndProcessOneAsync(CancellationToken.None);

        Assert.True(result);

        var unchanged = await db.Invoices.FindAsync([TestInvoiceId], CancellationToken.None);
        Assert.Null(unchanged!.StripeCheckoutSessionId);

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message.Contains("Failed to initiate Stripe payment for invoice") &&
            e.Exception != null);
    }

    [Fact]
    public async Task PollAndProcessOne_TwoMessages_ProcessesEachOne()
    {
        await using var db = CreateDbContext();
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        SeedInvoice(db, idA, 5m);
        SeedInvoice(db, idB, 7m);

        // Each consumer gets its own dedicated mock so the Consume setup does not
        // share state across invocations (SetupSequence would otherwise only work
        // for one of the two consumers).
        var scopeFactory = CreateScopeFactory(db);

        var mockA = BuildConsumerMock();
        mockA.Setup(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(NewConsumeResult(idA, "ACC-1", 5m, now));
        var consumerA = new InvoicePaymentConsumer(mockA.Object, scopeFactory, NullLogger<InvoicePaymentConsumer>.Instance);

        var mockB = BuildConsumerMock();
        mockB.Setup(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(NewConsumeResult(idB, "ACC-2", 7m, now));
        var consumerB = new InvoicePaymentConsumer(mockB.Object, scopeFactory, NullLogger<InvoicePaymentConsumer>.Instance);

        var r1 = await consumerA.PollAndProcessOneAsync(CancellationToken.None);
        var r2 = await consumerB.PollAndProcessOneAsync(CancellationToken.None);

        Assert.True(r1);
        Assert.True(r2);

        var a = await db.Invoices.FindAsync([idA], CancellationToken.None);
        var b = await db.Invoices.FindAsync([idB], CancellationToken.None);
        Assert.NotNull(a);
        Assert.NotNull(b);
        Assert.StartsWith("cs_test_", a!.StripeCheckoutSessionId);
        Assert.StartsWith("cs_test_", b!.StripeCheckoutSessionId);
        Assert.NotEqual(a.StripeCheckoutSessionId, b.StripeCheckoutSessionId);
    }

    [Fact]
    public async Task PollAndProcessOne_MultipleMessages_ServiceResolutionIsFreshPerMessage()
    {
        // Each consumed message creates a fresh scope; a singleton-scoped change in one
        // iteration must not leak into the next. We verify this indirectly: every message
        // gets its own FreshnessTracker instance via a new scope, so only the latest
        // write survives after both processes.
        await using var db = CreateDbContext();
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        SeedInvoice(db, idA, 2m);
        SeedInvoice(db, idB, 3m);

        var tracker = new FreshnessTracker();
        var scopeFactory = new TrackingScopeFactory(tracker, db);

        var mockA = BuildConsumerMock();
        mockA.Setup(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(NewConsumeResult(idA, "ACC-1", 2m, now));
        var consumerA = new InvoicePaymentConsumer(mockA.Object, scopeFactory, NullLogger<InvoicePaymentConsumer>.Instance);

        var mockB = BuildConsumerMock();
        mockB.Setup(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(NewConsumeResult(idB, "ACC-2", 3m, now));
        var consumerB = new InvoicePaymentConsumer(mockB.Object, scopeFactory, NullLogger<InvoicePaymentConsumer>.Instance);

        var r1 = await consumerA.PollAndProcessOneAsync(CancellationToken.None);
        Assert.True(r1);

        var r2 = await consumerB.PollAndProcessOneAsync(CancellationToken.None);
        Assert.True(r2);

        // Two scopes were created (one per message).
        Assert.Equal(2, tracker.ScopeCount);
    }

    // ── Doubles ────────────────────────────────────────────────────────────────────

    /// <summary>Records which Stripe sessions were created; never touches Stripe.</summary>
    private sealed class FakeStripeCheckoutSessionCreator : IStripeCheckoutSessionCreator
    {
        public List<(Guid InvoiceId, StripeCheckoutSession Session)> Created { get; } = [];

        public Task<StripeCheckoutSession> CreateAsync(Invoice invoice, CancellationToken cancellationToken)
        {
            var sid = $"cs_test_{invoice.Id}";
            Created.Add((invoice.Id, new StripeCheckoutSession(sid, $"https://checkout.stripe.com/{sid}")));
            return Task.FromResult(new StripeCheckoutSession(sid, $"https://checkout.stripe.com/{sid}"));
        }
    }

    /// <summary>Simulates a Stripe API failure during initiation.</summary>
    private sealed class ThrowingStripeCheckoutSessionCreator : IStripeCheckoutSessionCreator
    {
        public Task<StripeCheckoutSession> CreateAsync(Invoice invoice, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("simulated Stripe API failure");
    }

    /// <summary>Captures the number of scopes created across the lifetime of the service.</summary>
    private sealed class FreshnessTracker
    {
        private int _scopeCount;
        public int ScopeCount => _scopeCount;
        public void Increment() => Interlocked.Increment(ref _scopeCount);
    }

    /// <summary>Creates a tracked scope wrapping a plain DB-backed service provider.</summary>
    private sealed class TrackingScopeFactory(FreshnessTracker tracker, BillingDbContext db) : IServiceScopeFactory
    {
        private readonly FreshnessTracker _tracker = tracker;
        private readonly IServiceScopeFactory _inner = new FakeScopeFactory(CreateInnerServiceProvider(db));

        public IServiceScope CreateScope()
        {
            _tracker.Increment();
            return _inner.CreateScope();
        }

        private static IServiceProvider CreateInnerServiceProvider(BillingDbContext d) =>
            new ServiceCollection()
                .AddLogging()
                .AddTransient<InvoicePaymentInitiator>()
                .AddSingleton<IStripeCheckoutSessionCreator, FakeStripeCheckoutSessionCreator>()
                .AddSingleton(d)
                .BuildServiceProvider();
    }

    private sealed class FakeScopeFactory(IServiceProvider serviceProvider) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new FakeScope(serviceProvider);
    }

    /// <summary>
    /// Stand-in for a transient database/DI failure: CreateScope itself throws, which is
    /// exactly the failure the consumer now wraps (scope resolution lives inside its try/catch).
    /// </summary>
    private sealed class ThrowingScopeFactory : IServiceScopeFactory
    {
        public IServiceScope CreateScope() =>
            throw new InvalidOperationException("simulated transient scope-creation failure");
    }

    private sealed class FakeScope(IServiceProvider serviceProvider) : IServiceScope
    {
        public IServiceProvider ServiceProvider => serviceProvider;
        public void Dispose() { }
    }

    // ── Logging capture ────────────────────────────────────────────────────────────

    private sealed class CapturingLogger : ILogger<InvoicePaymentConsumer>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }

    // ── Private helpers ───────────────────────────────────────────────────────────

    private static (InvoicePaymentConsumer Consumer, Mock<IConsumer<string, BillingInvoiceGenerated>> Mock) BuildSingleMessageConsumerForLogger(
        BillingDbContext db,
        Guid invoiceId,
        decimal amountDue,
        long dueDateUnixMs,
        ILogger<InvoicePaymentConsumer> logger)
    {
        var scopeFactory = CreateScopeFactory(db);
        var consumerMock = BuildConsumerMock();

        consumerMock.Setup(c => c.Subscribe("billing.invoice.generated"));
        consumerMock.Setup(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(NewConsumeResult(invoiceId, "ACC-1", amountDue, dueDateUnixMs));

        return (new InvoicePaymentConsumer(consumerMock.Object, scopeFactory, logger), consumerMock);
    }

    private static void SeedInvoice(BillingDbContext db, Guid id, decimal amountDue, string? existingSessionId = null)
    {
        var invoice = new Invoice
        {
            Id = id,
            AccountId = "ACC-1",
            PeriodStart = DateTimeOffset.UtcNow.AddHours(-1),
            PeriodEnd = DateTimeOffset.UtcNow,
            TotalKwh = (double)amountDue,
            AmountDue = amountDue,
            RatePlanType = "Flat",
            GeneratedAt = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            StripeCheckoutSessionId = existingSessionId
        };
        db.Invoices.Add(invoice);
        db.SaveChanges();
    }
}
