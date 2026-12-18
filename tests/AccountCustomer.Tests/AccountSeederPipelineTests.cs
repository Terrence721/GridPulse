using GridPulse.Shared;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting; // OptionsValidationExtensions lives in this namespace, as Program.cs sees it.
using Microsoft.Extensions.Options;

namespace GridPulse.AccountCustomer.Tests;

// The MeterReadingConsumerTests harness, applied to the component this service actually has.
//
// AccountCustomer consumes nothing from Kafka - src/AccountCustomer contains no consumer, no
// hosted service and no producer (the kafka connection string it carries is never resolved by
// any code path). Its one consume-and-persist component is the startup AccountSeeder, which
// Program.cs drives in a DI scope before any endpoint is mapped. So these tests build a real
// ServiceProvider carrying the same registrations Program.cs uses (verified from reading
// Program.cs itself: AddValidatedOptions, AddSingleton<CityBlockMeterIdFactory>,
// AddScoped<AccountSeeder>, AddDbContext<AccountCustomerDbContext> with InMemory).
//
// Each test builds its own uniquely named InMemory database, so unlike the endpoint and
// startup-validation classes these do not share the fixed-name "AccountCustomerTestDb" and
// need no [Collection("AccountCustomerHosts")] serialization.
public sealed class AccountSeederPipelineTests
{
    private const string WebhookUrl = "https://notifications.example.com/webhook";

    // The four keys Program.cs binds via AddValidatedOptions<AccountSeedOptions>(
    // AccountSeedOptions.SectionName).
    private static Dictionary<string, string?> SeedSettings(
        string streetName = "Pine St",
        int startingAddress = 100,
        int buildingsPerSide = 2) =>
        new()
        {
            [$"{AccountSeedOptions.SectionName}:StreetName"] = streetName,
            [$"{AccountSeedOptions.SectionName}:StartingAddress"] = startingAddress.ToString(),
            [$"{AccountSeedOptions.SectionName}:BuildingsPerSide"] = buildingsPerSide.ToString(),
            [$"{AccountSeedOptions.SectionName}:NotificationWebhookUrl"] = WebhookUrl,
        };

    // Build the same ServiceProvider shape Program.cs uses at startup, minus the
    // AddServiceDefaults / AddNpgsql / AddApiAuthentication scaffolding that needs the real host.
    // The registrations that matter are the ones the seeding pipeline reads: the DbContext (with
    // InMemory standing in for Npgsql), the meter id factory, the seeder, and the validated
    // options Program.cs's gate checks.
    private static ServiceProvider BuildProvider(string databaseName, Dictionary<string, string?> seedSettings)
    {
        // A bare ConfigurationManager, so the block comes only from seedSettings - no
        // appsettings.json, and no Aspire-injected AccountSeed__* variables that a host-launched
        // run would inherit.
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(seedSettings);

        var services = new ServiceCollection();

        services.AddDbContext<AccountCustomerDbContext>(options =>
            options.UseInMemoryDatabase(databaseName));

        // The body of ServiceDefaults' AddValidatedOptions<AccountSeedOptions>(SectionName),
        // called against a ServiceCollection instead of an IHostApplicationBuilder. Keeping the
        // section binding and ValidateDataAnnotations identical is what makes the tests below
        // worth having: they can only pass if the block really is read through the section
        // Program.cs names.
        services.Configure<AccountSeedOptions>(configuration.GetSection(AccountSeedOptions.SectionName));
        services.AddOptions<AccountSeedOptions>().ValidateDataAnnotations();

        services.AddSingleton<CityBlockMeterIdFactory>();
        services.AddScoped<AccountSeeder>();

        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Seeder_ResolvesFromTheRegistrationsTheHostUsesAndSeedsTheConfiguredBlock()
    {
        using var provider = BuildProvider(Guid.NewGuid().ToString(), SeedSettings());

        // The same gate Program.cs consults before it opens the seeding scope: ServiceDefaults'
        // own extension method, not a test-local reimplementation of it.
        Assert.True(provider.TryValidateStartupOptions<AccountSeedOptions>());

        await using var scope = provider.CreateAsyncScope();
        var seeder = scope.ServiceProvider.GetRequiredService<AccountSeeder>();
        var dbContext = scope.ServiceProvider.GetRequiredService<AccountCustomerDbContext>();

        await seeder.SeedAsync(TestContext.Current.CancellationToken);

        // Pine St, starting address 100, two buildings per side -> the four ids the factory
        // generates for that block, each with its own account.
        Assert.Equal(
            ["MTR-100-Pine St", "MTR-101-Pine St", "MTR-102-Pine St", "MTR-103-Pine St"],
            await dbContext.Meters.Select(m => m.MeterId).ToListAsync(TestContext.Current.CancellationToken));
        Assert.Equal(4, await dbContext.Accounts.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Seeder_ReadsItsBlockFromTheAccountSeedConfigurationSection()
    {
        // A field engineer re-points the deployment at a different block: same code, different
        // configuration. If the section name were wrong, or the options were read from a
        // different source, the seeded ids would still be the defaults above.
        using var provider = BuildProvider(Guid.NewGuid().ToString(), SeedSettings("Maple Ave", 420, 1));

        await using var scope = provider.CreateAsyncScope();
        var seeder = scope.ServiceProvider.GetRequiredService<AccountSeeder>();
        var dbContext = scope.ServiceProvider.GetRequiredService<AccountCustomerDbContext>();

        await seeder.SeedAsync(TestContext.Current.CancellationToken);

        Assert.Equal(
            ["MTR-420-Maple Ave", "MTR-421-Maple Ave"],
            await dbContext.Meters.Select(m => m.MeterId).ToListAsync(TestContext.Current.CancellationToken));
        Assert.All(
            await dbContext.Accounts.ToListAsync(TestContext.Current.CancellationToken),
            account => Assert.Equal(WebhookUrl, account.ContactWebhookUrl));
    }

    [Fact]
    public async Task SeederAndDbContext_AreScopedToEachScopeTheHostOpens()
    {
        var databaseName = Guid.NewGuid().ToString();
        using var provider = BuildProvider(databaseName, SeedSettings());

        await using var firstScope = provider.CreateAsyncScope();
        var firstSeeder = firstScope.ServiceProvider.GetRequiredService<AccountSeeder>();
        var firstContext = firstScope.ServiceProvider.GetRequiredService<AccountCustomerDbContext>();

        await using var secondScope = provider.CreateAsyncScope();
        var secondSeeder = secondScope.ServiceProvider.GetRequiredService<AccountSeeder>();
        var secondContext = secondScope.ServiceProvider.GetRequiredService<AccountCustomerDbContext>();

        // AddScoped<AccountSeeder> over a scoped DbContext: a seeder must never carry a context
        // belonging to another scope (or a captured root-scope context, which AddSingleton would
        // hand it). Both scopes read the same database, so the scoped pair is the only shape
        // that keeps them independent without isolating their data.
        Assert.NotSame(firstSeeder, secondSeeder);
        Assert.NotSame(firstContext, secondContext);

        await firstSeeder.SeedAsync(TestContext.Current.CancellationToken);

        // The second scope's seeder sees the first scope's rows and adds nothing: the skip
        // check runs against the shared database, not against instance state.
        await secondSeeder.SeedAsync(TestContext.Current.CancellationToken);

        Assert.Equal(4, await firstContext.Meters.CountAsync(TestContext.Current.CancellationToken));
        Assert.Equal(4, await secondContext.Meters.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Seeder_IsNotReachedWhenTheSeedOptionsAreIncomplete()
    {
        var settings = SeedSettings();
        settings[$"{AccountSeedOptions.SectionName}:BuildingsPerSide"] = "0";
        using var provider = BuildProvider(Guid.NewGuid().ToString(), settings);

        // Program.cs's gate: this is the exact call whose false makes the app return 1 (the
        // process-level exit code is pinned in ProgramStartupTests).
        Assert.False(provider.TryValidateStartupOptions<AccountSeedOptions>());
        Assert.Null(provider.TryGetValidatedStartupOptions<AccountSeedOptions>());

        // The seeder itself is still resolvable - it only touches seedOptions.Value inside
        // SeedAsync - which is why the gate has to sit ahead of the seeding scope. Without it,
        // BuildingsPerSide=0 would not throw: the factory would hand back an empty block, the
        // service would start, and it would serve a city with no meters registered at all.
        await using var scope = provider.CreateAsyncScope();
        var seeder = scope.ServiceProvider.GetRequiredService<AccountSeeder>();
        var dbContext = scope.ServiceProvider.GetRequiredService<AccountCustomerDbContext>();

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(
            () => seeder.SeedAsync(TestContext.Current.CancellationToken));
        Assert.Contains("BuildingsPerSide must be set by the field engineer", string.Join("\n", exception.Failures));

        Assert.Equal(0, await dbContext.Meters.CountAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, await dbContext.Accounts.CountAsync(TestContext.Current.CancellationToken));
    }
}

// The same seeding pipeline against a relational provider. AccountSeederTests runs on EF
// InMemory, which neither enforces FK_Meters_Accounts_AccountId nor fails a duplicate primary
// key the way Postgres does - so the one guard standing between Program.cs and a failed
// startup is invisible there. Aspire persists the accountsdb volume across restarts, and
// Program.cs re-runs SeedAsync on every start, so the skip check is a production behavior, not
// a test convenience. Schema comes from EnsureCreated() rather than Migrate() for the same
// reason AccountCustomerRelationalConstraintTests gives it: the second migration's raw SQL is
// Postgres-only.
public sealed class AccountSeederRelationalPipelineTests
{
    private static AccountSeedOptions CreateSeedOptions() => new()
    {
        StreetName = "Elm St",
        StartingAddress = 10,
        BuildingsPerSide = 2,
        NotificationWebhookUrl = "http://localhost:9999/webhook",
    };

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

    private static async Task<Dictionary<string, Guid>> OwnersByMeterIdAsync(AccountCustomerDbContext dbContext) =>
        await dbContext.Meters.ToDictionaryAsync(
            m => m.MeterId, m => m.AccountId, TestContext.Current.CancellationToken);

    [Fact]
    public async Task SeedAsync_SatisfiesTheRealPrimaryKeyAndForeignKeyConstraints()
    {
        await using var connection = CreateOpenConnection();
        await using var dbContext = CreateContext(connection);
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        var seeder = new AccountSeeder(dbContext, Options.Create(CreateSeedOptions()), new CityBlockMeterIdFactory());

        // The InMemory provider would persist an orphan meter or a duplicate id without
        // complaint; here the insert either honors both constraints or throws.
        await seeder.SeedAsync(TestContext.Current.CancellationToken);

        var meters = await dbContext.Meters.ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(4, meters.Count);
        var accountIds = (await dbContext.Accounts.Select(a => a.Id).ToListAsync(TestContext.Current.CancellationToken)).ToHashSet();
        Assert.Equal(4, accountIds.Count);
        Assert.All(meters, meter => Assert.Contains(meter.AccountId, accountIds));
    }

    [Fact]
    public async Task SeedAsync_OnASecondStartup_DoesNotViolateThePrimaryKey()
    {
        await using var connection = CreateOpenConnection();
        await using var dbContext = CreateContext(connection);
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        var factory = new CityBlockMeterIdFactory();

        var firstStart = new AccountSeeder(dbContext, Options.Create(CreateSeedOptions()), factory);
        await firstStart.SeedAsync(TestContext.Current.CancellationToken);
        var ownersAfterFirstStart = await OwnersByMeterIdAsync(dbContext);

        // A container restart: the volume already holds the block, Program.cs runs SeedAsync
        // again, and the tracked rows from the first pass are gone. Every configured meter now
        // has to be found by the AnyAsync check - if it were not, this SaveChanges would raise
        // the PK_Meters DbUpdateException that keeps the service from starting.
        dbContext.ChangeTracker.Clear();
        var secondStart = new AccountSeeder(dbContext, Options.Create(CreateSeedOptions()), factory);
        await secondStart.SeedAsync(TestContext.Current.CancellationToken);

        var ownersAfterSecondStart = await OwnersByMeterIdAsync(dbContext);
        Assert.Equal(4, ownersAfterSecondStart.Count);

        // Not merely "still four rows": the restart left each meter with the account it already
        // had, so no seeded account was orphaned by a re-registered block.
        Assert.Equal(ownersAfterFirstStart, ownersAfterSecondStart);
    }

    [Fact]
    public async Task SeedAsync_RestoresAMeterThatWasCascadedAway_WithoutTouchingTheOthers()
    {
        await using var connection = CreateOpenConnection();
        await using var dbContext = CreateContext(connection);
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        var factory = new CityBlockMeterIdFactory();

        var seeder = new AccountSeeder(dbContext, Options.Create(CreateSeedOptions()), factory);
        await seeder.SeedAsync(TestContext.Current.CancellationToken);
        var ownersBefore = await OwnersByMeterIdAsync(dbContext);

        // An account is deleted through the API, and ON DELETE CASCADE takes its meter with it
        // (proven in AccountCustomerRelationalConstraintTests). The next startup has to notice
        // the gap: the meter id is free again, so the block is complete once more.
        const string cascadedMeterId = "MTR-11-Elm St";
        var lostOwnerId = ownersBefore[cascadedMeterId];
        var lostAccount = await dbContext.Accounts.SingleAsync(a => a.Id == lostOwnerId, TestContext.Current.CancellationToken);
        dbContext.Accounts.Remove(lostAccount);
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, await dbContext.Meters.CountAsync(TestContext.Current.CancellationToken));

        dbContext.ChangeTracker.Clear();
        await new AccountSeeder(dbContext, Options.Create(CreateSeedOptions()), factory).SeedAsync(TestContext.Current.CancellationToken);

        var ownersAfter = await OwnersByMeterIdAsync(dbContext);
        Assert.Equal(4, ownersAfter.Count);
        Assert.NotEqual(lostOwnerId, ownersAfter[cascadedMeterId]);
        foreach (var meterId in new[] { "MTR-10-Elm St", "MTR-12-Elm St", "MTR-13-Elm St" })
        {
            Assert.Equal(ownersBefore[meterId], ownersAfter[meterId]);
        }
    }

    [Fact]
    public async Task SeedAsync_LeavesAMeterAlreadyRegisteredUnderItsOwnAccount()
    {
        await using var connection = CreateOpenConnection();
        await using var dbContext = CreateContext(connection);
        await dbContext.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        // A meter on the configured block was registered by hand through POST /meters before the
        // seeder ever ran (the order a restarted service actually sees). The skip check is on
        // MeterId alone, so the seeder must not re-home it or add a second row for the address.
        var customerId = Guid.NewGuid();
        dbContext.Accounts.Add(new Account { Id = customerId, ContactWebhookUrl = "https://customer.example.com/webhook" });
        dbContext.Meters.Add(new Meter { MeterId = "MTR-12-Elm St", AccountId = customerId, StreetName = "Elm St", StreetNumber = 12 });
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

        await new AccountSeeder(dbContext, Options.Create(CreateSeedOptions()), new CityBlockMeterIdFactory())
            .SeedAsync(TestContext.Current.CancellationToken);

        Assert.Equal(4, await dbContext.Meters.CountAsync(TestContext.Current.CancellationToken));
        Assert.Equal(4, await dbContext.Accounts.CountAsync(TestContext.Current.CancellationToken));

        // The only meter belonging to that customer id is the one it registered itself.
        Assert.Equal(1, await dbContext.Meters.CountAsync(m => m.AccountId == customerId, TestContext.Current.CancellationToken));
    }
}
