using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Metadata;

namespace GridPulse.Billing.Tests;

// What the model declares, read straight off the model: Invoices is keyed by the invoice Guid (the
// one key InvoiceGenerator generates itself, with Guid.NewGuid(), rather than leaving to a database),
// and it carries exactly one index - the composite unique one OnModelCreating declares. That index is
// the whole duplicate-invoice defence, so it is worth pinning as model shape as well as enforcing
// below: the composite has four columns because an invoice is unique per account *and* period *and*
// plan, and dropping any of them from the index changes which re-aggregation is allowed.
public sealed class BillingDbContextModelTests
{
    private static BillingDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<BillingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        return new BillingDbContext(options);
    }

    [Fact]
    public void TheInvoicesPrimaryKey_IsTheGuidId()
    {
        using var dbContext = CreateDbContext();
        var entity = dbContext.Model.FindEntityType(typeof(Invoice));
        Assert.NotNull(entity);

        var primaryKey = entity.FindPrimaryKey();
        Assert.NotNull(primaryKey);
        Assert.Equal("Id", Assert.Single(primaryKey.Properties).Name);
    }

    // Four columns, in declaration order. The order is what InvoiceGenerator's lookup follows
    // (AccountId && PeriodStart && PeriodEnd && RatePlanType), so a drift here is a drift in the
    // find-or-create the generator depends on.
    [Fact]
    public void TheAccountPeriodAndPlanIndex_IsTheOnlyUniqueIndexOnInvoices()
    {
        using var dbContext = CreateDbContext();
        var entity = dbContext.Model.FindEntityType(typeof(Invoice));
        Assert.NotNull(entity);

        var index = Assert.Single(entity.GetIndexes(), i => i.IsUnique);
        Assert.Equal(
            new[] { "AccountId", "PeriodStart", "PeriodEnd", "RatePlanType" },
            index.Properties.Select(p => p.Name));
    }

    // The model has one index, full stop - so the unique one above is not accompanied by a lookup
    // index somebody added later, and nothing else on Invoice constrains a write.
    [Fact]
    public void TheUniqueAccountPeriodAndPlanIndex_IsTheOnlyIndexOnInvoices()
    {
        using var dbContext = CreateDbContext();
        var entity = dbContext.Model.FindEntityType(typeof(Invoice));
        Assert.NotNull(entity);

        Assert.All(entity.GetIndexes(), i => Assert.True(i.IsUnique));
    }

    // Invoice refers to accounts and meters by value only - there is no Account entity in this
    // service at all - so nothing here cascades and no insert has to satisfy a reference. Worth
    // stating: an invoice outlives the account it was billed to, which is what the
    // AccountCustomer/Identity services would otherwise enforce.
    [Fact]
    public void InvoiceDeclaresNoForeignKeys()
    {
        using var dbContext = CreateDbContext();

        Assert.Empty(dbContext.Model.FindEntityType(typeof(Invoice))!.GetForeignKeys());
        Assert.Empty(dbContext.Model.GetEntityTypes().SelectMany(e => e.GetForeignKeys()));
    }
}

// The constraint itself, enforced by a real relational provider. The InMemory provider InvoiceGenerator
// and the endpoint tests use ignores uniqueness completely - it will happily store two invoices for the
// same account-period-plan - so the index is otherwise untested, and it is what keeps a re-aggregated
// period from becoming a second bill. Unlike the Aspire-registered Npgsql database, the point here is
// the model's constraint, not the migration SQL, so the schema comes from EnsureCreated().
public sealed class BillingRelationalConstraintTests
{
    // An in-memory Sqlite database lives and dies with its connection, so the connection is opened
    // here and kept alive by each test. No PRAGMA foreign_keys=ON is needed: Invoice has no foreign
    // keys (see InvoiceDeclaresNoForeignKeys above), and the constraint under test is a unique index,
    // which Sqlite enforces by default.
    private static SqliteConnection CreateOpenConnection()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        return connection;
    }

    private static BillingDbContext CreateContext(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<BillingDbContext>().UseSqlite(connection).Options);

    // Whole seconds and offset zero, matching how the consumers build their instants
    // (DateTimeOffset.FromUnixTimeMilliseconds): Sqlite stores a DateTimeOffset lossily enough that a
    // sub-second or local-offset value could make two periods that are meant to be the same look
    // different, which would test the provider instead of the index.
    private static DateTimeOffset Anchor() =>
        DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    private static Invoice NewInvoice(
        string accountId,
        DateTimeOffset periodStart,
        string ratePlanType,
        decimal amountDue) => new()
    {
        Id = Guid.NewGuid(),
        AccountId = accountId,
        PeriodStart = periodStart,
        PeriodEnd = periodStart.AddHours(1),
        TotalKwh = 10.0,
        AmountDue = amountDue,
        RatePlanType = ratePlanType,
        GeneratedAt = periodStart,
        DueDate = periodStart.AddDays(30)
    };

    // The duplicate the index has to catch: the same account, the same period, the same plan, written
    // twice. Everything else about the two rows differs (different Guid, different total, different
    // amount), so the rejection can only come from the indexed columns.
    [Fact]
    public async Task SavingASecondInvoiceForAnExistingAccountPeriodAndPlan_IsRejectedByTheUniqueIndex()
    {
        await using var connection = CreateOpenConnection();
        await using var dbContext = CreateContext(connection);
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        var periodStart = Anchor();
        var accountId = $"acc-{Guid.NewGuid():N}";
        dbContext.Invoices.Add(NewInvoice(accountId, periodStart, "Flat", 1.60m));
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // A second context, so the rejection can only come from the database: nothing in this one has
        // ever seen the first row, and there is no identity-map conflict to mistake for the constraint.
        await using var secondContext = CreateContext(connection);
        secondContext.Invoices.Add(NewInvoice(accountId, periodStart, "Flat", 9.90m));

        var ex = await Assert.ThrowsAsync<DbUpdateException>(
            () => secondContext.SaveChangesAsync(TestContext.Current.CancellationToken));
        Assert.Contains("UNIQUE constraint failed", ex.InnerException?.Message);

        // And the invoice that was already there is untouched - the rejected write is the new one, not
        // a rewrite of the stored amount.
        Assert.Equal(1.60m, (await dbContext.Invoices.SingleAsync(
            TestContext.Current.CancellationToken)).AmountDue);
    }

    // The index is composite, and each column earns its place. Same period, same plan, different
    // account: two customers billed for the same hour must not block each other.
    [Fact]
    public async Task SavingTheSamePeriodForTwoDifferentAccounts_IsAccepted()
    {
        await using var connection = CreateOpenConnection();
        await using var dbContext = CreateContext(connection);
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        var periodStart = Anchor();
        dbContext.Invoices.Add(NewInvoice($"acc-a-{Guid.NewGuid():N}", periodStart, "Flat", 1.60m));
        dbContext.Invoices.Add(NewInvoice($"acc-b-{Guid.NewGuid():N}", periodStart, "Flat", 2.40m));
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, await dbContext.Invoices.CountAsync(TestContext.Current.CancellationToken));
    }

    // Same account and same period under a different plan - the case the RatePlanType column exists for.
    // An invoice generated under the shipped "Flat" default and one generated after DefaultRatePlanType
    // changed to "Tiered" cover the same period without colliding, which is what keeps a configuration
    // change from making the next run fail on a row that already exists.
    [Fact]
    public async Task SavingTheSameAccountAndPeriodUnderTwoDifferentRatePlans_IsAccepted()
    {
        await using var connection = CreateOpenConnection();
        await using var dbContext = CreateContext(connection);
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        var periodStart = Anchor();
        var accountId = $"acc-{Guid.NewGuid():N}";
        dbContext.Invoices.Add(NewInvoice(accountId, periodStart, "Flat", 1.60m));
        dbContext.Invoices.Add(NewInvoice(accountId, periodStart, "Tiered", 1.40m));
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, await dbContext.Invoices.CountAsync(TestContext.Current.CancellationToken));
    }

    // Symmetrically: one account across several periods is fine, which pins that the uniqueness is per
    // period and not per account.
    [Fact]
    public async Task SavingSeveralPeriodsForOneAccount_IsAccepted()
    {
        await using var connection = CreateOpenConnection();
        await using var dbContext = CreateContext(connection);
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        var anchor = Anchor();
        var accountId = $"acc-{Guid.NewGuid():N}";
        for (var day = 0; day < 3; day++)
        {
            dbContext.Invoices.Add(NewInvoice(accountId, anchor.AddDays(day), "Flat", 1.60m));
        }
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        Assert.Equal(3, await dbContext.Invoices.CountAsync(TestContext.Current.CancellationToken));
    }

    // PeriodEnd is in the index rather than derived from PeriodStart, so two invoices that start the
    // same instant over different-length periods are two rows. The consumers copy both bounds straight
    // out of the Avro record, so nothing guarantees the second is always the first plus an hour.
    [Fact]
    public async Task SavingTheSameStartWithDifferentPeriodEnds_IsAccepted()
    {
        await using var connection = CreateOpenConnection();
        await using var dbContext = CreateContext(connection);
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        var periodStart = Anchor();
        var accountId = $"acc-{Guid.NewGuid():N}";
        dbContext.Invoices.Add(NewInvoice(accountId, periodStart, "Flat", 1.60m));
        dbContext.Invoices.Add(new()
        {
            Id = Guid.NewGuid(),
            AccountId = accountId,
            PeriodStart = periodStart,
            PeriodEnd = periodStart.AddHours(2),
            TotalKwh = 20.0,
            AmountDue = 3.20m,
            RatePlanType = "Flat",
            GeneratedAt = periodStart,
            DueDate = periodStart.AddDays(30)
        });
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, await dbContext.Invoices.CountAsync(TestContext.Current.CancellationToken));
    }

    // The invoice's own Guid is the identity EF stores, so two rows with nothing in common but an id
    // collide - which is what would happen if Guid.NewGuid() were ever replaced by a key that is not
    // unique, or if a re-delivered message were replayed with a regenerated row.
    [Fact]
    public async Task SavingASecondInvoiceWithTheSameId_IsRejectedByThePrimaryKey()
    {
        await using var connection = CreateOpenConnection();
        await using var dbContext = CreateContext(connection);
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        var invoiceId = Guid.NewGuid();
        var periodStart = Anchor();
        dbContext.Invoices.Add(new()
        {
            Id = invoiceId,
            AccountId = $"acc-{Guid.NewGuid():N}",
            PeriodStart = periodStart,
            PeriodEnd = periodStart.AddHours(1),
            TotalKwh = 10.0,
            AmountDue = 1.60m,
            RatePlanType = "Flat",
            GeneratedAt = periodStart,
            DueDate = periodStart.AddDays(30)
        });
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        await using var secondContext = CreateContext(connection);
        secondContext.Invoices.Add(new()
        {
            Id = invoiceId,
            // Different account, period and plan on purpose: the only thing in common is the id, and
            // the id alone is enough to reject the row.
            AccountId = $"acc-{Guid.NewGuid():N}",
            PeriodStart = periodStart.AddDays(1),
            PeriodEnd = periodStart.AddDays(1).AddHours(1),
            TotalKwh = 99.0,
            AmountDue = 15.84m,
            RatePlanType = "Tiered",
            GeneratedAt = periodStart.AddDays(1),
            DueDate = periodStart.AddDays(31)
        });

        var ex = await Assert.ThrowsAsync<DbUpdateException>(
            () => secondContext.SaveChangesAsync(TestContext.Current.CancellationToken));
        Assert.Contains("UNIQUE constraint failed", ex.InnerException?.Message);
    }

    // Status and the two Stripe identifiers are ordinary mutable columns, not constraints: Stripe
    // redelivers webhooks and the handler updates the row in place, so an invoice has to be writable
    // repeatedly with the same account-period-plan key. Asserting that here rather than trusting the
    // handler tests to have caught it if a unique index ever picked up Status.
    [Fact]
    public async Task UpdatingAnExistingInvoicesPaymentFields_IsAccepted()
    {
        await using var connection = CreateOpenConnection();
        await using var dbContext = CreateContext(connection);
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        var periodStart = Anchor();
        var accountId = $"acc-{Guid.NewGuid():N}";
        dbContext.Invoices.Add(NewInvoice(accountId, periodStart, "Flat", 1.60m));
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var stored = await dbContext.Invoices.SingleAsync(TestContext.Current.CancellationToken);
        stored.Status = "Paid";
        stored.PaidAt = Anchor().AddMinutes(2);
        stored.StripeCheckoutSessionId = "cs_test_a1b2c3";
        stored.StripePaymentIntentId = "pi_test_d4e5f6";
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        var reloaded = await dbContext.Invoices.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Paid", reloaded.Status);
        Assert.Equal("cs_test_a1b2c3", reloaded.StripeCheckoutSessionId);
        Assert.Equal("pi_test_d4e5f6", reloaded.StripePaymentIntentId);
        Assert.NotNull(reloaded.PaidAt);
    }
}

// `dotnet ef` reaches for this factory when it needs a DbContext with no running host, so it has to
// wire up the provider and the whole model on its own - and without a live database, since the
// migration tooling builds SQL before anything is connected.
public sealed class BillingDbContextFactoryTests
{
    [Fact]
    public void TheFactoryImplementsTheDesignTimeContract()
    {
        Assert.True(
            typeof(IDesignTimeDbContextFactory<BillingDbContext>).IsAssignableFrom(typeof(BillingDbContextFactory)));
    }

    [Fact]
    public void CreateDbContext_ConfiguresTheNpgsqlProvider()
    {
        var factory = new BillingDbContextFactory();
        using var dbContext = factory.CreateDbContext(Array.Empty<string>());

        Assert.StartsWith("Npgsql", dbContext.Database.ProviderName);

        // No live Postgres needed: the model is fully configured up front, constraint included.
        var entity = dbContext.Model.FindEntityType(typeof(Invoice));
        Assert.NotNull(entity!.FindPrimaryKey());
        Assert.Single(entity.GetIndexes(), i => i.IsUnique);
    }

    // The factory's model is the same model the host builds, so a migration generated from it matches
    // the constraint the running service depends on. Compare the two models rather than trust that
    // both OnModelCreating paths stay in sync by eye.
    [Fact]
    public void CreateDbContext_BuildsTheSameModelTheHostBuilds()
    {
        var factory = new BillingDbContextFactory();
        using var factoryContext = factory.CreateDbContext(Array.Empty<string>());
        using var hostContext = new BillingDbContext(
            new DbContextOptionsBuilder<BillingDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options);

        var factoryIndexes = factoryContext.Model.GetEntityTypes()
            .SelectMany(e => e.GetIndexes())
            .Select(i => $"{i.DeclaringEntityType.Name}:{string.Join(",", i.Properties.Select(p => p.Name))}:{i.IsUnique}")
            .OrderBy(s => s, StringComparer.Ordinal);
        var hostIndexes = hostContext.Model.GetEntityTypes()
            .SelectMany(e => e.GetIndexes())
            .Select(i => $"{i.DeclaringEntityType.Name}:{string.Join(",", i.Properties.Select(p => p.Name))}:{i.IsUnique}")
            .OrderBy(s => s, StringComparer.Ordinal);

        Assert.Equal(hostIndexes, factoryIndexes);

        var factoryKeys = factoryContext.Model.GetEntityTypes()
            .Select(e => $"{e.Name}:{string.Join(",", e.FindPrimaryKey()!.Properties.Select(p => p.Name))}")
            .OrderBy(s => s, StringComparer.Ordinal);
        var hostKeys = hostContext.Model.GetEntityTypes()
            .Select(e => $"{e.Name}:{string.Join(",", e.FindPrimaryKey()!.Properties.Select(p => p.Name))}")
            .OrderBy(s => s, StringComparer.Ordinal);

        Assert.Equal(hostKeys, factoryKeys);
    }
}
