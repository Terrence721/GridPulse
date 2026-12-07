using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Metadata;

namespace GridPulse.UsageAggregation.Tests;

// What the model declares, read straight off the model: the ProcessedReadings primary key is the
// reading id (declared with HasKey, because ProcessedReading has no Id property for the convention
// to find), HourlyUsages keeps its Guid Id key, and the two indexes differ in whether they are
// unique - a difference that only matters once a relational provider enforces it.
public sealed class UsageAggregationDbContextModelTests
{
    private static UsageAggregationDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<UsageAggregationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        return new UsageAggregationDbContext(options);
    }

    [Fact]
    public void TheProcessedReadingsPrimaryKey_IsTheReadingId()
    {
        using var dbContext = CreateDbContext();
        var entity = dbContext.Model.FindEntityType(typeof(ProcessedReading));
        Assert.NotNull(entity);

        var primaryKey = entity.FindPrimaryKey();
        Assert.NotNull(primaryKey);
        Assert.Equal("ReadingId", Assert.Single(primaryKey.Properties).Name);

        // ProcessedReading has no Id property: if the key ever stops being the reading id, it is
        // because something reconfigured it, not because the convention quietly took over.
        Assert.Null(entity.FindProperty("Id"));
    }

    [Fact]
    public void TheHourlyUsagesPrimaryKey_IsTheGuidId()
    {
        using var dbContext = CreateDbContext();
        var entity = dbContext.Model.FindEntityType(typeof(HourlyUsage));
        Assert.NotNull(entity);

        var primaryKey = entity.FindPrimaryKey();
        Assert.NotNull(primaryKey);
        Assert.Equal("Id", Assert.Single(primaryKey.Properties).Name);
    }

    [Fact]
    public void TheAccountAndPeriodStartIndex_IsTheOnlyUniqueIndexOnHourlyUsages()
    {
        using var dbContext = CreateDbContext();
        var entity = dbContext.Model.FindEntityType(typeof(HourlyUsage));
        Assert.NotNull(entity);

        var uniqueIndexes = entity.GetIndexes().Where(i => i.IsUnique).ToList();
        var index = Assert.Single(uniqueIndexes);
        Assert.Equal(new[] { "AccountId", "PeriodStart" }, index.Properties.Select(p => p.Name));
    }

    // The meter/timestamp index exists to make lookups cheap, not to constrain writes: the same meter
    // reporting at the same instant under two different reading ids has to stay storable, which is why
    // this one carries no IsUnique.
    [Fact]
    public void TheMeterIdAndTimestampIndex_IsNotUnique()
    {
        using var dbContext = CreateDbContext();
        var entity = dbContext.Model.FindEntityType(typeof(ProcessedReading));
        Assert.NotNull(entity);

        var index = Assert.Single(entity.GetIndexes(), i => !i.IsUnique);
        Assert.Equal(new[] { "MeterId", "Timestamp" }, index.Properties.Select(p => p.Name));

        // Nothing else on this entity is unique beyond the key itself.
        Assert.DoesNotContain(entity.GetIndexes(), i => i.IsUnique);
    }

    // Neither entity declares a foreign key: ProcessedReadings and HourlyUsages are joined by value
    // (the account id, the hour), and ReadingProcessor dedups by reading id rather than by a
    // reference. Nothing cascades here, so a deleted hour row would leave its readings behind.
    [Fact]
    public void NoEntityDeclaresAForeignKey()
    {
        using var dbContext = CreateDbContext();

        foreach (var entity in new[] { typeof(ProcessedReading), typeof(HourlyUsage) })
        {
            Assert.Empty(dbContext.Model.FindEntityType(entity)!.GetForeignKeys());
        }

        Assert.Empty(dbContext.Model.GetEntityTypes().SelectMany(e => e.GetForeignKeys()));
    }
}

// The constraints themselves, enforced by a real relational provider. The InMemory provider used by
// the endpoint and processor tests ignores uniqueness completely - it will persist two rows for the
// same account-hour without complaint - so the unique index is otherwise untested, and it is the one
// piece of the model that ReadingProcessor depends on: it finds-or-creates a single row per
// account-hour and then mutates TotalKwh, so a second row for that hour is not merely untidy, it
// silently splits the hour's total in two.
public sealed class UsageAggregationRelationalConstraintTests
{
    // An in-memory Sqlite database lives and dies with its connection, so the connection is opened
    // here and kept alive by each test. Unlike AccountCustomer, this model has no foreign keys, so
    // there is no PRAGMA foreign_keys=ON to switch on; the constraints under test are a primary key
    // and a unique index, both enforced by Sqlite by default.
    //
    // The schema comes from EnsureCreated() rather than Migrate(): this service's migrations are
    // Postgres-only, and the point of the exercise is the model's constraints, not the migration SQL.
    private static SqliteConnection CreateOpenConnection()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        return connection;
    }

    private static UsageAggregationDbContext CreateContext(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<UsageAggregationDbContext>().UseSqlite(connection).Options);

    // Whole seconds and offset zero, matching how the endpoints build their timestamps: Sqlite stores
    // a DateTimeOffset lossily enough that a sub-second or local-offset value could make two rows that
    // are meant to be the same hour look different, which would test the provider instead of the index.
    private static DateTimeOffset Anchor() =>
        DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    private static HourlyUsage NewHour(string accountId, DateTimeOffset periodStart, double totalKwh) => new()
    {
        Id = Guid.NewGuid(),
        AccountId = accountId,
        PeriodStart = periodStart,
        PeriodEnd = periodStart.AddHours(1),
        TotalKwh = totalKwh
    };

    // The duplicate this service has to survive is the one its own dedup does not catch. ReadingProcessor
    // refuses a reading id it has already seen, so a plain Kafka redelivery is harmless - but a redelivered
    // reading whose timestamp differs (a meter that re-reports a corrected sample, say) carries a fresh
    // reading id, passes the dedup, and lands on an account-hour that already exists. The unique index is
    // what turns that into a rejected write rather than two half-total rows for the same hour.
    [Fact]
    public async Task SavingASecondRowForAnExistingAccountHour_IsRejectedByTheUniqueIndex()
    {
        await using var connection = CreateOpenConnection();
        await using var dbContext = CreateContext(connection);
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        var periodStart = Anchor();
        var accountId = $"acc-{Guid.NewGuid():N}";
        dbContext.HourlyUsages.Add(NewHour(accountId, periodStart, 1.5));
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // A second context, so the rejection can only come from the database: nothing in this one has
        // ever seen the first row, and there is no identity-map conflict to mistake for the constraint.
        await using var secondContext = CreateContext(connection);
        secondContext.HourlyUsages.Add(NewHour(accountId, periodStart, 2.5));

        var ex = await Assert.ThrowsAsync<DbUpdateException>(
            () => secondContext.SaveChangesAsync(TestContext.Current.CancellationToken));
        Assert.Contains("UNIQUE constraint failed", ex.InnerException?.Message);

        // And the row that was already there is untouched - the rejected write is the new one, not a
        // rewrite of the stored total.
        Assert.Equal(1.5, (await dbContext.HourlyUsages.SingleAsync(
            TestContext.Current.CancellationToken)).TotalKwh);
    }

    // The index is composite, which is the whole point: several accounts covering the same hour each get
    // their own row. An index on PeriodStart alone would reject the second account outright.
    [Fact]
    public async Task SavingTheSameHourForTwoDifferentAccounts_IsAccepted()
    {
        await using var connection = CreateOpenConnection();
        await using var dbContext = CreateContext(connection);
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        var periodStart = Anchor();
        dbContext.HourlyUsages.Add(NewHour($"acc-a-{Guid.NewGuid():N}", periodStart, 1.0));
        dbContext.HourlyUsages.Add(NewHour($"acc-b-{Guid.NewGuid():N}", periodStart, 2.0));
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, await dbContext.HourlyUsages.CountAsync(TestContext.Current.CancellationToken));
    }

    // Symmetrically: one account across several hours is fine, which pins that the uniqueness is per
    // hour and not per account - ReadingProcessor writes a new row for every hour an account is seen in.
    [Fact]
    public async Task SavingSeveralHoursForOneAccount_IsAccepted()
    {
        await using var connection = CreateOpenConnection();
        await using var dbContext = CreateContext(connection);
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        var anchor = Anchor();
        var accountId = $"acc-{Guid.NewGuid():N}";
        for (var hour = 0; hour < 3; hour++)
        {
            dbContext.HourlyUsages.Add(NewHour(accountId, anchor.AddHours(hour), hour + 1));
        }
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        Assert.Equal(3, await dbContext.HourlyUsages.CountAsync(TestContext.Current.CancellationToken));
    }

    // The ProcessedReadings key is what makes dedup durable: the reading id is the identity EF stores,
    // so a second write under the same id is rejected even though every other column differs. That is
    // the safety net under ReadingProcessor's AnyAsync(ReadingId == ...) check, which is only as good as
    // the transaction that follows it.
    [Fact]
    public async Task SavingASecondProcessedReadingWithTheSameReadingId_IsRejectedByThePrimaryKey()
    {
        await using var connection = CreateOpenConnection();
        await using var dbContext = CreateContext(connection);
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        var readingId = Guid.NewGuid();
        var anchor = Anchor();
        dbContext.ProcessedReadings.Add(new ProcessedReading
        {
            ReadingId = readingId,
            MeterId = "MTR-10-Elm St",
            AccountId = $"acc-{Guid.NewGuid():N}",
            Timestamp = anchor,
            Kwh = 1.25,
            ReceivedAt = anchor
        });
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        await using var secondContext = CreateContext(connection);
        secondContext.ProcessedReadings.Add(new ProcessedReading
        {
            ReadingId = readingId,
            // Different meter, account, timestamp and kWh on purpose: the only thing in common is the id,
            // and the id alone is enough to reject the row.
            MeterId = "MTR-11-Elm St",
            AccountId = $"acc-{Guid.NewGuid():N}",
            Timestamp = anchor.AddHours(1),
            Kwh = 9.5,
            ReceivedAt = anchor.AddHours(1)
        });

        var ex = await Assert.ThrowsAsync<DbUpdateException>(
            () => secondContext.SaveChangesAsync(TestContext.Current.CancellationToken));
        Assert.Contains("UNIQUE constraint failed", ex.InnerException?.Message);
    }

    // The { MeterId, Timestamp } index is an index, not a constraint: two readings from the same meter
    // at the same instant, distinguished only by reading id, have to persist side by side. If this index
    // ever picks up an IsUnique, a meter that reports twice in one timestamp would fail the write - and
    // that would be a model change nobody asked for.
    [Fact]
    public async Task SavingTwoReadingsFromTheSameMeterAtTheSameInstant_IsAccepted()
    {
        await using var connection = CreateOpenConnection();
        await using var dbContext = CreateContext(connection);
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        var anchor = Anchor();
        var accountId = $"acc-{Guid.NewGuid():N}";
        dbContext.ProcessedReadings.Add(new ProcessedReading
        {
            ReadingId = Guid.NewGuid(),
            MeterId = "MTR-10-Elm St",
            AccountId = accountId,
            Timestamp = anchor,
            Kwh = 1.0,
            ReceivedAt = anchor
        });
        dbContext.ProcessedReadings.Add(new ProcessedReading
        {
            ReadingId = Guid.NewGuid(),
            MeterId = "MTR-10-Elm St",
            AccountId = accountId,
            Timestamp = anchor,
            Kwh = 2.0,
            ReceivedAt = anchor
        });
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, await dbContext.ProcessedReadings.CountAsync(TestContext.Current.CancellationToken));
    }
}

// `dotnet ef` reaches for this factory when it needs a DbContext with no running host, so it has to
// wire up the provider and the whole model on its own - and it has to do that without a live database,
// since the migration tooling builds SQL before anything is connected.
public sealed class UsageAggregationDbContextFactoryTests
{
    [Fact]
    public void TheFactoryImplementsTheDesignTimeContract()
    {
        Assert.True(
            typeof(IDesignTimeDbContextFactory<UsageAggregationDbContext>).IsAssignableFrom(typeof(UsageAggregationDbContextFactory)));
    }

    [Fact]
    public void CreateDbContext_ConfiguresTheNpgsqlProvider()
    {
        var factory = new UsageAggregationDbContextFactory();
        using var dbContext = factory.CreateDbContext(Array.Empty<string>());

        Assert.StartsWith("Npgsql", dbContext.Database.ProviderName);

        // No live Postgres needed: the model is fully configured up front, constraints included.
        var processedEntity = dbContext.Model.FindEntityType(typeof(ProcessedReading));
        var hourlyEntity = dbContext.Model.FindEntityType(typeof(HourlyUsage));
        Assert.NotNull(processedEntity!.FindPrimaryKey());
        Assert.NotNull(hourlyEntity!.FindPrimaryKey());
        Assert.Single(hourlyEntity.GetIndexes(), i => i.IsUnique);
    }

    // The factory's model is the same model the host builds, so a migration generated from it matches
    // the constraints the running service depends on. Compare the two models rather than trust that
    // both OnModelCreating paths stay in sync by eye.
    [Fact]
    public void CreateDbContext_BuildsTheSameModelTheHostBuilds()
    {
        var factory = new UsageAggregationDbContextFactory();
        using var factoryContext = factory.CreateDbContext(Array.Empty<string>());
        using var hostContext = new UsageAggregationDbContext(
            new DbContextOptionsBuilder<UsageAggregationDbContext>()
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
