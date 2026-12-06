using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using GridPulse.Shared;

namespace GridPulse.AccountCustomer.Tests;

public sealed class AccountSeederTests
{
    private static AccountCustomerDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<AccountCustomerDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        return new AccountCustomerDbContext(options);
    }

    private static AccountSeedOptions CreateSeedOptions() => new()
    {
        StreetName = "Elm St",
        StartingAddress = 10,
        BuildingsPerSide = 2,
        NotificationWebhookUrl = "http://localhost:9999/webhook"
    };

    [Fact]
    public async Task SeedAsync_CreatesOneAccountAndMeterPerConfiguredMeter()
    {
        await using var dbContext = CreateDbContext();
        var seeder = new AccountSeeder(dbContext, Options.Create(CreateSeedOptions()), new CityBlockMeterIdFactory());

        await seeder.SeedAsync(TestContext.Current.CancellationToken);

        Assert.Equal(4, dbContext.Meters.Count());
        Assert.Equal(4, dbContext.Accounts.Count());
    }

    [Fact]
    public async Task SeedAsync_SetsContactWebhookUrlFromOptions()
    {
        await using var dbContext = CreateDbContext();
        var seeder = new AccountSeeder(dbContext, Options.Create(CreateSeedOptions()), new CityBlockMeterIdFactory());

        await seeder.SeedAsync(TestContext.Current.CancellationToken);

        Assert.All(dbContext.Accounts, account => Assert.Equal("http://localhost:9999/webhook", account.ContactWebhookUrl));
    }

    [Fact]
    public async Task SeedAsync_CalledTwice_DoesNotDuplicate()
    {
        await using var dbContext = CreateDbContext();
        var seeder = new AccountSeeder(dbContext, Options.Create(CreateSeedOptions()), new CityBlockMeterIdFactory());

        await seeder.SeedAsync(TestContext.Current.CancellationToken);
        await seeder.SeedAsync(TestContext.Current.CancellationToken);

        Assert.Equal(4, dbContext.Meters.Count());
        Assert.Equal(4, dbContext.Accounts.Count());
    }

    [Fact]
    public async Task SeedAsync_EachMeterMapsToARealAccount()
    {
        await using var dbContext = CreateDbContext();
        var seeder = new AccountSeeder(dbContext, Options.Create(CreateSeedOptions()), new CityBlockMeterIdFactory());

        await seeder.SeedAsync(TestContext.Current.CancellationToken);

        var accountIds = dbContext.Accounts.Select(a => a.Id).ToHashSet();
        Assert.All(dbContext.Meters, meter => Assert.Contains(meter.AccountId, accountIds));
    }

    [Fact]
    public async Task SeedAsync_SkipsMetersThatAlreadyExist_AndSeedsTheRest()
    {
        // Simulate a partially seeded database: one of the four configured meters was
        // already registered, so the seeder must not touch it - no new account for the
        // existing MeterId, no duplicate row - and only add the three missing ones.
        var factory = new CityBlockMeterIdFactory();
        var allMeters = factory.Create("Elm St", 10, 2);
        var preExisting = allMeters[0];
        var preExistingAccount = new Account { Id = Guid.NewGuid(), ContactWebhookUrl = "https://pre-existing.example.com/webhook" };

        await using var dbContext = CreateDbContext();
        dbContext.Accounts.Add(preExistingAccount);
        dbContext.Meters.Add(new Meter
        {
            MeterId = preExisting.MeterId,
            AccountId = preExistingAccount.Id,
            StreetName = preExisting.StreetName,
            StreetNumber = preExisting.StreetNumber
        });
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        var meterCountBefore = dbContext.Meters.Count();
        var accountCountBefore = dbContext.Accounts.Count();

        var seeder = new AccountSeeder(dbContext, Options.Create(CreateSeedOptions()), factory);
        await seeder.SeedAsync(TestContext.Current.CancellationToken);

        // The three missing meters (MTR-11, MTR-12, MTR-13 with this configuration) are
        // added; the pre-existing meter and account are left exactly as they were.
        Assert.Equal(meterCountBefore + 3, dbContext.Meters.Count());
        Assert.Equal(accountCountBefore + 3, dbContext.Accounts.Count());

        var preExistingAfter = dbContext.Meters.Single(m => m.MeterId == preExisting.MeterId);
        Assert.Equal(preExistingAccount.Id, preExistingAfter.AccountId);
        Assert.Single(dbContext.Meters, m => m.MeterId == preExisting.MeterId);
    }

    [Fact]
    public async Task SeedAsync_PersistsEachMeterStreetNameAndStreetNumber()
    {
        await using var dbContext = CreateDbContext();
        var seeder = new AccountSeeder(dbContext, Options.Create(CreateSeedOptions()), new CityBlockMeterIdFactory());

        await seeder.SeedAsync(TestContext.Current.CancellationToken);

        // Elm St, starting address 10, two buildings per side -> 10, 11, 12, 13 on both sides.
        Assert.Equal(
            new[] { 10, 11, 12, 13 },
            dbContext.Meters.Select(m => m.StreetNumber).OrderBy(n => n).ToArray());
        Assert.All(dbContext.Meters, meter => Assert.Equal("Elm St", meter.StreetName));
    }

    [Fact]
    public async Task SeedAsync_WithACancelledToken_ThrowsAndPersistsNothing()
    {
        await using var dbContext = CreateDbContext();
        var seeder = new AccountSeeder(dbContext, Options.Create(CreateSeedOptions()), new CityBlockMeterIdFactory());

        using var cancellationTokenSource = new CancellationTokenSource();
        cancellationTokenSource.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => seeder.SeedAsync(cancellationTokenSource.Token));

        // The first AnyAsync query honors the token before any seeding happens.
        Assert.Equal(0, dbContext.Meters.Count());
        Assert.Equal(0, dbContext.Accounts.Count());
    }
}
