using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace GridPulse.AccountCustomer.Tests;

// The model shape both the InMemory tests and the relational migrations build from:
// primary keys and the Account<-Meter foreign key with its cascade delete.
public sealed class AccountCustomerDbContextModelTests
{
    private static AccountCustomerDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<AccountCustomerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        return new AccountCustomerDbContext(options);
    }

    [Fact]
    public void TheAccountsPrimaryKey_IsTheGuidId()
    {
        using var dbContext = CreateDbContext();
        var accountEntity = dbContext.Model.FindEntityType(typeof(Account));

        Assert.NotNull(accountEntity);
        var primaryKey = accountEntity.FindPrimaryKey();
        Assert.NotNull(primaryKey);
        Assert.Equal("Id", Assert.Single(primaryKey.Properties).Name);
    }

    [Fact]
    public void TheMetersPrimaryKey_IsTheMeterId()
    {
        using var dbContext = CreateDbContext();
        var meterEntity = dbContext.Model.FindEntityType(typeof(Meter));
        Assert.NotNull(meterEntity);

        var primaryKey = meterEntity.FindPrimaryKey();
        Assert.NotNull(primaryKey);
        Assert.Equal("MeterId", Assert.Single(primaryKey.Properties).Name);
    }

    [Fact]
    public void TheMeterForeignKeyToAccount_IsRequiredAndCascadesOnDelete()
    {
        using var dbContext = CreateDbContext();
        var meterEntity = dbContext.Model.FindEntityType(typeof(Meter));
        var accountEntity = dbContext.Model.FindEntityType(typeof(Account));
        Assert.NotNull(meterEntity);
        Assert.NotNull(accountEntity);
        var foreignKey = Assert.Single(meterEntity.GetForeignKeys());

        Assert.Same(accountEntity, foreignKey.PrincipalEntityType);
        Assert.Equal("AccountId", Assert.Single(foreignKey.Properties).Name);
        Assert.True(foreignKey.IsRequired);
        Assert.Equal(DeleteBehavior.Cascade, foreignKey.DeleteBehavior);
    }
}

// A real relational provider (Sqlite), proving the two behaviors the InMemory provider
// cannot: referential integrity on insert, and the cascade delete the migrations declare
// on FK_Meters_Accounts_AccountId. The second migration's raw SQL is Postgres-only
// (split_part / regexp), so the schema comes from EnsureCreated() on the model instead
// of Migrate().
public sealed class AccountCustomerRelationalConstraintTests
{
    // Sqlite ships each connection with FK enforcement off; "PRAGMA foreign_keys=ON"
    // (not a connection-string keyword) keeps the schema's ON DELETE CASCADE and the
    // NOT NULL FK live, mirroring what Postgres enforces in production.
    private static SqliteConnection CreateOpenConnection()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys=ON;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    private static AccountCustomerDbContext CreateContext(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<AccountCustomerDbContext>().UseSqlite(connection).Options);

    [Fact]
    public async Task DeletingAnAccount_CascadesToDeleteItsMeters()
    {
        await using var connection = CreateOpenConnection();
        await using var dbContext = CreateContext(connection);
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        var account = new Account { Id = Guid.NewGuid(), ContactWebhookUrl = "https://example.com/webhook" };
        dbContext.Accounts.Add(account);
        dbContext.Meters.Add(new Meter { MeterId = "MTR-10-Elm St", AccountId = account.Id, StreetName = "Elm St", StreetNumber = 10 });
        dbContext.Meters.Add(new Meter { MeterId = "MTR-11-Elm St", AccountId = account.Id, StreetName = "Elm St", StreetNumber = 11 });
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, await dbContext.Meters.CountAsync(TestContext.Current.CancellationToken));

        // The meters are not tracked on the delete path, so the database's ON DELETE
        // CASCADE - not EF's client-side deletion - is what removes them.
        var reloaded = await dbContext.Accounts.FindAsync(new object[] { account.Id }, TestContext.Current.CancellationToken);
        Assert.NotNull(reloaded);
        dbContext.Accounts.Remove(reloaded!);
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, await dbContext.Meters.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RegisteringAMeterForAnUnknownAccount_IsRejectedByTheForeignKey()
    {
        await using var connection = CreateOpenConnection();
        await using var dbContext = CreateContext(connection);
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        dbContext.Meters.Add(new Meter { MeterId = "MTR-99-Nowhere St", AccountId = Guid.NewGuid(), StreetName = "Nowhere St", StreetNumber = 99 });

        // The InMemory provider would happily persist this orphan row; a relational
        // provider enforces the FK_Meters_Accounts_AccountId constraint.
        await Assert.ThrowsAsync<DbUpdateException>(() => dbContext.SaveChangesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RegisteringAMeterWithAnExistingMeterId_IsRejectedByThePrimaryKey()
    {
        await using var connection = CreateOpenConnection();
        await using var dbContext = CreateContext(connection);
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        var account = new Account { Id = Guid.NewGuid(), ContactWebhookUrl = "https://example.com/webhook" };
        dbContext.Accounts.Add(account);
        dbContext.Meters.Add(new Meter { MeterId = "MTR-10-Elm St", AccountId = account.Id, StreetName = "Elm St", StreetNumber = 10 });
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Drop the tracked rows so the second add is not an in-memory identity-map
        // conflict; the database (not the tracker) is what enforces PK_Meters.
        dbContext.ChangeTracker.Clear();

        // PK_Meters: a second meter with the same MeterId violates the primary key.
        dbContext.Meters.Add(new Meter { MeterId = "MTR-10-Elm St", AccountId = account.Id, StreetName = "Elm St", StreetNumber = 11 });
        await Assert.ThrowsAsync<DbUpdateException>(() => dbContext.SaveChangesAsync(TestContext.Current.CancellationToken));
    }
}

// The design-time factory is what `dotnet ef` reaches for when it needs a
// DbContext without a running host: it must wire up the Npgsql provider and the
// full model without touching a live connection.
public sealed class AccountCustomerDbContextFactoryTests
{
    [Fact]
    public void TheFactoryImplementsTheDesignTimeContract()
    {
        Assert.True(
            typeof(IDesignTimeDbContextFactory<AccountCustomerDbContext>).IsAssignableFrom(typeof(AccountCustomerDbContextFactory)));
    }

    [Fact]
    public void CreateDbContext_ConfiguresTheNpgsqlProvider()
    {
        var factory = new AccountCustomerDbContextFactory();
        using var dbContext = factory.CreateDbContext(Array.Empty<string>());

        Assert.StartsWith("Npgsql", dbContext.Database.ProviderName);

        // No live Postgres needed: the model is fully configured up front.
        var meterEntity = dbContext.Model.FindEntityType(typeof(Meter));
        Assert.NotNull(meterEntity!.FindPrimaryKey());
        Assert.Single(meterEntity.GetForeignKeys());
    }
}
