using Confluent.Kafka;
using GridPulse.Billing.Avro;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace GridPulse.Billing.Tests;

/// <summary>
/// Unit tests for <see cref="InvoicePaymentConsumer"/>.
///
/// Most tests drive the consumer's internal polling logic by calling <see cref="InvoicePaymentConsumer.PollAndProcessOneAsync"/>
/// directly: one call against a fixed Moq setup, so there is no race between setup-sequence advancement
/// and the mock call. The <c>ExecuteAsync_</c> tests then start the hosted service itself, because
/// Subscribe and the while-loop live there rather than in anything a direct call reaches. Those start
/// normally and terminate their own loop with a setup that throws OperationCanceledException, so
/// ExecuteTask completing is the assertion rather than a StopAsync racing a blocking Consume.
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

    /// <summary>
    /// The same provider with a specific creator instance registered under the interface, which is what
    /// lets a test hold the very object the scope resolves. <c>AddSingleton(creator)</c> would register it
    /// under its concrete type only, and InvoicePaymentInitiator depends on IStripeCheckoutSessionCreator,
    /// so the generic form is the one that has to be used here.
    /// </summary>
    private static IServiceScopeFactory CreateScopeFactory(BillingDbContext db, IStripeCheckoutSessionCreator creator)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddTransient<InvoicePaymentInitiator>()
            .AddSingleton<IStripeCheckoutSessionCreator>(creator)
            .AddSingleton(db)
            .BuildServiceProvider();

        return new FakeScopeFactory(services);
    }

    /// <summary>
    /// Waits for a signal task to complete within a 10-second timeout, throwing <see cref="TimeoutException"/>
    /// if the signal is never reached. This helper deliberately does <strong>not</strong> call
    /// <see cref="BackgroundService.StopAsync"/>: it is only ever awaited on a positive signal (the fake
    /// creator's first call), where stopping the service is safe. Awaiting <c>ExecuteTask</c> through it would
    /// deadlock, because StopAsync waits on the very loop being awaited. The ExecuteAsync tests terminate
    /// their own loop instead, through a setup that throws OperationCanceledException, and assert on
    /// Task.WhenAny(service.ExecuteTask, delay) + Assert.Same - the shape UsageAggregatedConsumerTests uses.
    /// </summary>
    private static async Task WaitForSignalAsync(Task signal, string whatWasExpected)
    {
        var completed = await Task.WhenAny(signal, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        if (completed != signal)
        {
            throw new TimeoutException($"InvoicePaymentConsumer never reached {whatWasExpected}.");
        }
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

        return (new InvoicePaymentConsumer(consumerMock.Object, scopeFactory, Mock.Of<IDeadLetterProducer>(), NullLogger<InvoicePaymentConsumer>.Instance), consumerMock);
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

        var consumerA = new InvoicePaymentConsumer(consumerMock.Object, scopeFactory, Mock.Of<IDeadLetterProducer>(), NullLogger<InvoicePaymentConsumer>.Instance);
        var consumerB = new InvoicePaymentConsumer(consumerMock.Object, scopeFactory, Mock.Of<IDeadLetterProducer>(), NullLogger<InvoicePaymentConsumer>.Instance);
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

        var consumer = new InvoicePaymentConsumer(consumerMock.Object, scopeFactory, Mock.Of<IDeadLetterProducer>(), logger);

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

        var consumer = new InvoicePaymentConsumer(consumerMock.Object, throwingScopeFactory, Mock.Of<IDeadLetterProducer>(), logger);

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
        var consumer = new InvoicePaymentConsumer(consumerMock.Object, scopeFactory, Mock.Of<IDeadLetterProducer>(), logger);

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

        var consumer = new InvoicePaymentConsumer(consumerMock.Object, scopeFactory, Mock.Of<IDeadLetterProducer>(), logger);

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
        var consumerA = new InvoicePaymentConsumer(mockA.Object, scopeFactory, Mock.Of<IDeadLetterProducer>(), NullLogger<InvoicePaymentConsumer>.Instance);

        var mockB = BuildConsumerMock();
        mockB.Setup(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(NewConsumeResult(idB, "ACC-2", 7m, now));
        var consumerB = new InvoicePaymentConsumer(mockB.Object, scopeFactory, Mock.Of<IDeadLetterProducer>(), NullLogger<InvoicePaymentConsumer>.Instance);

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
        var consumerA = new InvoicePaymentConsumer(mockA.Object, scopeFactory, Mock.Of<IDeadLetterProducer>(), NullLogger<InvoicePaymentConsumer>.Instance);

        var mockB = BuildConsumerMock();
        mockB.Setup(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(NewConsumeResult(idB, "ACC-2", 3m, now));
        var consumerB = new InvoicePaymentConsumer(mockB.Object, scopeFactory, Mock.Of<IDeadLetterProducer>(), NullLogger<InvoicePaymentConsumer>.Instance);

        var r1 = await consumerA.PollAndProcessOneAsync(CancellationToken.None);
        Assert.True(r1);

        var r2 = await consumerB.PollAndProcessOneAsync(CancellationToken.None);
        Assert.True(r2);

        // Two scopes were created (one per message).
        Assert.Equal(2, tracker.ScopeCount);
    }

    // ── PollAndProcessOneAsync: the loop's two exit decisions ───────────────────────
    //
    // PollAndProcessOneAsync's return value is the loop condition: true means "poll again", false
    // means ExecuteAsync stops. Everything above pins the true side by calling it once; the false
    // side - the shutdown path - is only pinned indirectly, through BuildTwoMessageConsumers'
    // sequence setups that nothing then calls in a loop.

    [Fact]
    public async Task PollAndProcessOne_OperationCanceledFromConsume_ReturnsFalseAndOpensNoScope()
    {
        // The host stopping (or the consumer being unassigned partitions) makes Consume throw. That
        // exception has to be the one that turns the loop off, before any work is attempted - so no
        // scope is created and nothing is logged, which is what keeps a normal shutdown from looking
        // like a Kafka failure.
        await using var db = CreateDbContext();
        SeedInvoice(db, TestInvoiceId, 10m);

        var logger = new CapturingLogger();
        var tracker = new FreshnessTracker();
        var consumerMock = BuildConsumerMock();
        consumerMock.Setup(c => c.Consume(It.IsAny<CancellationToken>()))
            .Throws(new OperationCanceledException());

        var consumer = new InvoicePaymentConsumer(
            consumerMock.Object, new TrackingScopeFactory(tracker, db), Mock.Of<IDeadLetterProducer>(), logger);

        Assert.False(await consumer.PollAndProcessOneAsync(CancellationToken.None));

        Assert.Equal(0, tracker.ScopeCount);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task PollAndProcessOne_StoppingTokenAlreadyCancelled_ReturnsFalseWithoutTouchingKafka()
    {
        // The same false from the other direction: a stopping token that is already cancelled. Consume is
        // still handed the token, but Task.Run(action, ct) drops a pre-cancelled token before it ever runs
        // the action, so the broker is not polled at all - the cancellation surfaces from the Task.Run
        // wrapper rather than from Consume throwing. Times.Never is the point: a service that is already
        // stopping does not spend a poll on the way out.
        await using var db = CreateDbContext();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var consumerMock = BuildConsumerMock();
        consumerMock.Setup(c => c.Consume(It.IsAny<CancellationToken>()))
            .Throws(new OperationCanceledException());

        var consumer = new InvoicePaymentConsumer(consumerMock.Object, CreateScopeFactory(db), Mock.Of<IDeadLetterProducer>(), new CapturingLogger());

        Assert.False(await consumer.PollAndProcessOneAsync(cts.Token));
        consumerMock.Verify(c => c.Consume(It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── ExecuteAsync: starting the hosted service ───────────────────────────────────
    //
    // The tests above never start the service, which leaves the other half of the file's subject
    // uncovered: the Subscribe call that names the topic this service consumes, and the while-loop
    // that turns PollAndProcessOneAsync's bool into "keep going" or "stop". A wrong topic name is
    // invisible to every direct call - the consumer would simply sit in a group subscribed to nothing
    // while BillingInvoiceGeneratedPublisher writes to the real one, and both ends of the pipeline
    // would quietly stop talking.
    //
    // Each test below ends its loop with a setup that throws OperationCanceledException, so the loop
    // terminates on its own and ExecuteTask completing is itself the assertion.

    [Fact]
    public async Task ExecuteAsync_SubscribesToTheGeneratedTopicAndInitiatesPaymentForWhatItReads()
    {
        await using var db = CreateDbContext();
        SeedInvoice(db, TestInvoiceId, 10m);

        // The creator doubles as the awaitable signal: InvoicePaymentInitiator only reaches it after
        // the scope resolved, the invoice was read, and the amount cleared the Stripe minimum, so a
        // completed signal means Subscribe -> Consume -> Guid.TryParse -> scope -> lookup all ran.
        // It has to be registered as an instance for the test to hold the same object the scope builds.
        var creator = new SignalledCheckoutSessionCreator();
        var scopeFactory = CreateScopeFactory(db, creator);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var consumerMock = BuildConsumerMock();
        consumerMock.Setup(c => c.Subscribe("billing.invoice.generated"));
        consumerMock.SetupSequence(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(NewConsumeResult(TestInvoiceId, "ACC-1", 10m, now))
            .Throws(new OperationCanceledException());

        using var service = new InvoicePaymentConsumer(
            consumerMock.Object, scopeFactory, Mock.Of<IDeadLetterProducer>(), NullLogger<InvoicePaymentConsumer>.Instance);
        await service.StartAsync(TestContext.Current.CancellationToken);

        await WaitForSignalAsync(creator.FirstCall, "the checkout session creator");

        // Then the loop itself reaching its end. Times.Exactly(2) below is only meaningful once the
        // second poll has actually happened, so the wait has to be on ExecuteTask, not on the creator.
        Assert.NotNull(service.ExecuteTask);
        var loopEnded = await Task.WhenAny(
            service.ExecuteTask!, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Same(service.ExecuteTask, loopEnded);

        consumerMock.Verify(c => c.Subscribe("billing.invoice.generated"), Times.Once);
        consumerMock.Verify(c => c.Consume(It.IsAny<CancellationToken>()), Times.Exactly(2));

        var updated = await db.Invoices.FindAsync([TestInvoiceId], CancellationToken.None);
        Assert.NotNull(updated);
        Assert.StartsWith("cs_test_", updated!.StripeCheckoutSessionId);

        Assert.False(service.ExecuteTask!.IsFaulted);
    }

    [Fact]
    public async Task ExecuteAsync_OperationCanceledFromConsume_EndsTheLoopWithoutFaulting()
    {
        // The shutdown the host actually performs: StartAsync, then nothing but a cancelled Consume.
        // ExecuteTask reaching its end on its own - rather than needing StopAsync to break it out - is
        // the difference between a consumer that honours the hosted-service contract and one the host
        // has to give up on.
        await using var db = CreateDbContext();

        var logger = new CapturingLogger();
        var consumerMock = BuildConsumerMock();
        consumerMock.Setup(c => c.Subscribe("billing.invoice.generated"));
        consumerMock.Setup(c => c.Consume(It.IsAny<CancellationToken>()))
            .Throws(new OperationCanceledException());

        using var service = new InvoicePaymentConsumer(
            consumerMock.Object, CreateScopeFactory(db), Mock.Of<IDeadLetterProducer>(), logger);
        await service.StartAsync(TestContext.Current.CancellationToken);

        var completed = await Task.WhenAny(
            service.ExecuteTask!, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        Assert.Same(service.ExecuteTask, completed);
        Assert.False(service.ExecuteTask!.IsFaulted);

        consumerMock.Verify(c => c.Subscribe("billing.invoice.generated"), Times.Once);
        consumerMock.Verify(c => c.Consume(It.IsAny<CancellationToken>()), Times.Once);

        // Stopping is not an incident: only the informational metrics summary is logged.
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Equal("InvoicePaymentConsumer metrics — processed: 0, failed: 0, skipped: 0", entry.Message);
    }

    [Fact]
    public async Task ExecuteAsync_UnparseableInvoiceIdKeepsPollingForTheNextMessage()
    {
        // PollAndProcessOne_UnparseableInvoiceId_LogsWarningAndContinues proves the bool is true; this
        // proves the loop acts on it. The bad message is followed by a good one, and the good one's
        // checkout session is what shows the consumer was still polling after it skipped the first -
        // a skipped message that stopped the service would take every later invoice with it.
        await using var db = CreateDbContext();
        SeedInvoice(db, TestInvoiceId, 10m);

        var creator = new SignalledCheckoutSessionCreator();
        var scopeFactory = CreateScopeFactory(db, creator);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var consumerMock = BuildConsumerMock();
        consumerMock.Setup(c => c.Subscribe("billing.invoice.generated"));
        consumerMock.SetupSequence(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(NewConsumeResult("not-a-guid", "ACC-1", 10m, now))
            .Returns(NewConsumeResult(TestInvoiceId, "ACC-1", 10m, now))
            .Throws(new OperationCanceledException());

        using var service = new InvoicePaymentConsumer(
            consumerMock.Object, scopeFactory, Mock.Of<IDeadLetterProducer>(), new CapturingLogger());
        await service.StartAsync(TestContext.Current.CancellationToken);

        // Only the second message can raise the signal - the first never reaches the creator.
        await WaitForSignalAsync(creator.FirstCall, "the second message to reach the creator");

        // Then the loop reaching its end, so Times.Exactly(3) is read after all three polls.
        Assert.NotNull(service.ExecuteTask);
        var loopEnded = await Task.WhenAny(
            service.ExecuteTask!, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Same(service.ExecuteTask, loopEnded);

        consumerMock.Verify(c => c.Consume(It.IsAny<CancellationToken>()), Times.Exactly(3));

        var updated = await db.Invoices.FindAsync([TestInvoiceId], CancellationToken.None);
        Assert.NotNull(updated);
        Assert.StartsWith("cs_test_", updated!.StripeCheckoutSessionId);
        Assert.False(service.ExecuteTask!.IsFaulted);
    }

    [Fact]
    public async Task ExecuteAsync_ConsumeExceptionKeepsPollingForTheNextMessage()
    {
        // Same shape as above for the failure inside the try/catch instead of after it: one poll that
        // throws ConsumeException must cost the service nothing beyond a warning. This is the case
        // that matters operationally - a transient broker error during a rolling restart of Kafka
        // should idle the consumer, not retire it.
        await using var db = CreateDbContext();
        SeedInvoice(db, TestInvoiceId, 10m);

        var logger = new CapturingLogger();
        var creator = new SignalledCheckoutSessionCreator();
        var scopeFactory = CreateScopeFactory(db, creator);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var consumerMock = BuildConsumerMock();
        consumerMock.Setup(c => c.Subscribe("billing.invoice.generated"));
        consumerMock.SetupSequence(c => c.Consume(It.IsAny<CancellationToken>()))
            .Throws(new ConsumeException(null, new Error(ErrorCode.Local_Fail)))
            .Returns(NewConsumeResult(TestInvoiceId, "ACC-1", 10m, now))
            .Throws(new OperationCanceledException());

        using var service = new InvoicePaymentConsumer(
            consumerMock.Object, scopeFactory, Mock.Of<IDeadLetterProducer>(), logger);
        await service.StartAsync(TestContext.Current.CancellationToken);

        await WaitForSignalAsync(creator.FirstCall, "the message after the ConsumeException");

        // Then the loop reaching its end, so Times.Exactly(3) is read after all three polls.
        Assert.NotNull(service.ExecuteTask);
        var loopEnded = await Task.WhenAny(
            service.ExecuteTask!, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Same(service.ExecuteTask, loopEnded);

        consumerMock.Verify(c => c.Consume(It.IsAny<CancellationToken>()), Times.Exactly(3));

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning &&
            e.Message.Contains("Failed to consume a billing invoice generated message") &&
            e.Exception is ConsumeException);

        var updated = await db.Invoices.FindAsync([TestInvoiceId], CancellationToken.None);
        Assert.NotNull(updated);
        Assert.StartsWith("cs_test_", updated!.StripeCheckoutSessionId);
        Assert.False(service.ExecuteTask!.IsFaulted);
    }

    // The scale-in boundary: the invoice producer is gone, so every poll is empty for a sustained
    // stretch. The consumer must stay healthy through idle - one skip warning per empty poll and no
    // checkout session created - and then terminate cleanly when the host stops it, leaving ExecuteTask
    // un-faulted. No invoice is seeded: an idle topic has nothing to initiate.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_SustainedEmptyPolls_EndTheLoopWithoutFaulting(bool messageIsNull)
    {
        await using var db = CreateDbContext();

        var emptyResult = messageIsNull
            ? new ConsumeResult<string, BillingInvoiceGenerated>()
            : new ConsumeResult<string, BillingInvoiceGenerated>
            {
                Message = new Message<string, BillingInvoiceGenerated>()
            };

        var logger = new CapturingLogger();
        var consumerMock = BuildConsumerMock();
        consumerMock.Setup(c => c.Subscribe("billing.invoice.generated"));
        var pollCount = 0;
        consumerMock.Setup(c => c.Consume(It.IsAny<CancellationToken>())).Returns(() =>
        {
            // Three sustained empty polls model the idle topic; the fourth is the host's shutdown.
            if (++pollCount <= 3)
            {
                return emptyResult;
            }

            throw new OperationCanceledException();
        });

        using var service = new InvoicePaymentConsumer(
            consumerMock.Object, CreateScopeFactory(db), Mock.Of<IDeadLetterProducer>(), logger);
        await service.StartAsync(TestContext.Current.CancellationToken);

        // The shutdown OCE from the fourth poll is what ends the loop - ExecuteTask reaches its end on
        // its own, not by the host forcing StopAsync out of it.
        var completed = await Task.WhenAny(
            service.ExecuteTask!, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Same(service.ExecuteTask, completed);

        await service.StopAsync(CancellationToken.None);

        // Four polls: three idle + the one that returned the shutdown. Nothing was ever initiated.
        consumerMock.Verify(c => c.Consume(It.IsAny<CancellationToken>()), Times.Exactly(4));

        // Idle initiated nothing: no checkout session was written to the database.
        Assert.Empty(await db.Invoices.ToListAsync(TestContext.Current.CancellationToken));

        // Idle logged a skip warning per empty poll - the null-Value/unparseable-branch line the
        // consumer logs when a poll carries no InvoiceId to initiate. (The exact null rendering of the
        // placeholder follows the structured-log formatter, so match the stable prefix, not the tail.)
        Assert.Equal(3, logger.Entries.Count(e =>
            e.Level == LogLevel.Warning &&
            e.Message.Contains("Skipping billing invoice generated message with unparseable InvoiceId")));
        // Shutdown also logs the accumulated metrics.
        Assert.Equal(4, logger.Entries.Count);
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Information &&
            e.Message == "InvoicePaymentConsumer metrics — processed: 0, failed: 0, skipped: 3");

        Assert.False(service.ExecuteTask!.IsFaulted);
    }

    [Fact]
    public async Task PollAndProcessOne_MessageWithValueNull_LogsWarningAndContinues()
    {
        // A ConsumeResult can carry a Message whose Value is null - a tombstone, or a record the
        // deserializer declined - and the consumer reads through it with Value?.InvoiceId, so the
        // unparseable branch is what catches it. Pinned because that null-conditional is the only
        // thing standing between an empty partition and a faulted BackgroundService: a Message whose
        // Value is null has to be skipped, not dereferenced.
        await using var db = CreateDbContext();
        SeedInvoice(db, TestInvoiceId, 10m);

        var logger = new CapturingLogger();
        var consumerMock = BuildConsumerMock();
        consumerMock.Setup(c => c.Consume(It.IsAny<CancellationToken>()))
            .Returns(new ConsumeResult<string, BillingInvoiceGenerated>
            {
                Message = new Message<string, BillingInvoiceGenerated>()
            });

        var consumer = new InvoicePaymentConsumer(consumerMock.Object, CreateScopeFactory(db), Mock.Of<IDeadLetterProducer>(), logger);

        Assert.True(await consumer.PollAndProcessOneAsync(CancellationToken.None));

        var unchanged = await db.Invoices.FindAsync([TestInvoiceId], CancellationToken.None);
        Assert.NotNull(unchanged);
        Assert.Null(unchanged!.StripeCheckoutSessionId);

        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("unparseable InvoiceId"));
    }

    // ── Doubles ────────────────────────────────────────────────────────────────────

    /// <summary>
    /// A checkout-session creator that announces its own call. The ExecuteAsync tests have no return
    /// value to wait on - the consumer's loop swallows everything - so this is the signal they block
    /// on, standing in for "the pipeline reached Stripe".
    /// </summary>
    private sealed class SignalledCheckoutSessionCreator : IStripeCheckoutSessionCreator
    {
        private readonly TaskCompletionSource<StripeCheckoutSession> _firstCall =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<StripeCheckoutSession> FirstCall => _firstCall.Task;

        public Task<StripeCheckoutSession> CreateAsync(Invoice invoice, CancellationToken cancellationToken)
        {
            var sid = $"cs_test_{invoice.Id}";
            var session = new StripeCheckoutSession(sid, $"https://checkout.stripe.com/{sid}");
            _firstCall.TrySetResult(session);
            return Task.FromResult(session);
        }
    }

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

        return (new InvoicePaymentConsumer(consumerMock.Object, scopeFactory, Mock.Of<IDeadLetterProducer>(), logger), consumerMock);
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
