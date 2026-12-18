using GridPulse.AccountCustomer;
using GridPulse.Shared;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.AddNpgsqlDbContext<AccountCustomerDbContext>("accountsdb", settings => settings.DisableHealthChecks = true);
builder.AddValidatedOptions<AccountSeedOptions>(AccountSeedOptions.SectionName);
builder.Services.AddSingleton<CityBlockMeterIdFactory>();
builder.Services.AddScoped<AccountSeeder>();
// JWT validation for the bearer tokens the gateway (and M2M callers) hand these endpoints.
// Tolerant on purpose: a launch without an injected Identity endpoint still builds, and its
// protected endpoints fail closed with 401.
builder.AddApiAuthentication(audience: "grid-ops-api");

var app = builder.Build();

if (app.Environment.IsProduction())
{
    app.UseHttpsRedirection();
    app.UseHsts();
}

app.UseAuthentication();
app.UseAuthorization();
app.MapDefaultEndpoints();

if (!app.Services.TryValidateStartupOptions<AccountSeedOptions>())
{
    return 1;
}

using (var scope = app.Services.CreateScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<AccountCustomerDbContext>();
    // Migrate() is relational-only; test hosts swap the provider to EF InMemory
    // (no migrations), so guard on the provider before calling it.
    if (dbContext.Database.IsRelational())
    {
        dbContext.Database.Migrate();
    }

    var seeder = scope.ServiceProvider.GetRequiredService<AccountSeeder>();
    await seeder.SeedAsync(CancellationToken.None);
}

// The data endpoints are protected by RequireAuthorization(): a valid bearer token (the
// gateway's tokens, or the grid-ops-m2m client-credentials token) is required. The auth
// middleware above is what turns a missing token into a 401.
var accounts = app.MapGroup("/accounts").RequireAuthorization();
var meters = app.MapGroup("/meters").RequireAuthorization();

accounts.MapPost("", async (CreateAccountRequest request, AccountCustomerDbContext db, CancellationToken cancellationToken) =>
{
    var account = new Account { Id = Guid.NewGuid(), ContactWebhookUrl = request.ContactWebhookUrl };
    db.Accounts.Add(account);
    await db.SaveChangesAsync(cancellationToken);
    return Results.Created($"/accounts/{account.Id}", account);
});

accounts.MapGet("", async (AccountCustomerDbContext db, CancellationToken cancellationToken) =>
    await db.Accounts.ToListAsync(cancellationToken));

accounts.MapGet("/{id:guid}", async (Guid id, AccountCustomerDbContext db, CancellationToken cancellationToken) =>
    await db.Accounts.FindAsync([id], cancellationToken) is { } account ? Results.Ok(account) : Results.NotFound());

accounts.MapPut("/{id:guid}", async (Guid id, CreateAccountRequest request, AccountCustomerDbContext db, CancellationToken cancellationToken) =>
{
    var account = await db.Accounts.FindAsync([id], cancellationToken);
    if (account is null)
    {
        return Results.NotFound();
    }

    account.ContactWebhookUrl = request.ContactWebhookUrl;
    await db.SaveChangesAsync(cancellationToken);
    return Results.Ok(account);
});

accounts.MapDelete("/{id:guid}", async (Guid id, AccountCustomerDbContext db, CancellationToken cancellationToken) =>
{
    var account = await db.Accounts.FindAsync([id], cancellationToken);
    if (account is null)
    {
        return Results.NotFound();
    }

    db.Accounts.Remove(account);
    await db.SaveChangesAsync(cancellationToken);
    return Results.NoContent();
});

meters.MapPost("", async (RegisterMeterRequest request, AccountCustomerDbContext db, CancellationToken cancellationToken) =>
{
    var accountExists = await db.Accounts.AnyAsync(a => a.Id == request.AccountId, cancellationToken);
    if (!accountExists)
    {
        return Results.BadRequest($"No account with id '{request.AccountId}' exists.");
    }

    // MeterId is the primary key of Meters. Check before inserting so a collision is answered
    // with a real client error instead of an unhandled duplicate-key exception at SaveChanges
    // (which, on the real host, surfaces as a misleading 200 to a request that wrote nothing).
    var meterExists = await db.Meters.AnyAsync(m => m.MeterId == request.MeterId, cancellationToken);
    if (meterExists)
    {
        return Results.Conflict($"A meter with id '{request.MeterId}' is already registered.");
    }

    var meter = new Meter { MeterId = request.MeterId, AccountId = request.AccountId, StreetName = request.StreetName, StreetNumber = request.StreetNumber };
    db.Meters.Add(meter);
    await db.SaveChangesAsync(cancellationToken);
    return Results.Created($"/meters/{meter.MeterId}", meter);
});

meters.MapGet("", async (AccountCustomerDbContext db, CancellationToken cancellationToken) =>
    await db.Meters.ToListAsync(cancellationToken));

meters.MapGet("/{meterId}", async (string meterId, AccountCustomerDbContext db, CancellationToken cancellationToken) =>
    await db.Meters.FindAsync([meterId], cancellationToken) is { } meter ? Results.Ok(meter) : Results.NotFound());

meters.MapDelete("/{meterId}", async (string meterId, AccountCustomerDbContext db, CancellationToken cancellationToken) =>
{
    var meter = await db.Meters.FindAsync([meterId], cancellationToken);
    if (meter is null)
    {
        return Results.NotFound();
    }

    db.Meters.Remove(meter);
    await db.SaveChangesAsync(cancellationToken);
    return Results.NoContent();
});

app.Run();
return 0;

// Required so WebApplicationFactory<Program> can host the app in tests: top-level statements
// only generate an internal Program class, which the test project cannot reference without this.
public partial class Program;
