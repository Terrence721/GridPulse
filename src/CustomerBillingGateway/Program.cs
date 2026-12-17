using Confluent.Kafka;
using Confluent.Kafka.SyncOverAsync;
using Confluent.SchemaRegistry;
using Confluent.SchemaRegistry.Serdes;
using GridPulse.CustomerBillingGateway;
using GridPulse.CustomerBillingGateway.Avro;
using GridPulse.CustomerBillingGateway.Contracts;
using GridPulse.CustomerBillingGateway.Hubs;
using System.Security.Claims;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.AddValidatedOptions<CustomerBillingGatewayOptions>(CustomerBillingGatewayOptions.SectionName);

// Read directly from config here, not from the validated options service -
// that's only available after Build(), but CORS policy setup needs to
// happen on the builder, before Build() is called.
var allowedCorsOrigins = builder.Configuration
    .GetSection($"{CustomerBillingGatewayOptions.SectionName}:AllowedCorsOrigins")
    .Get<string[]>() ?? [];
builder.AddGatewayCors("CustomerBillingConsole", allowedCorsOrigins);
builder.AddGatewayAuthentication(audience: "billing-api");

// Three typed HttpClients, one per backend. Each gets the shared M2M handler attached
// the way MeterSimulator and GridOperations do: it mints and caches the grid-ops-m2m
// client-credentials token from Identity and attaches it to every outgoing request.
// All three backends protect their read endpoints with AddApiAuthentication on the
// same "grid-ops-api" audience, so one handler covers all of them. When
// M2MClient:Secret (or the injected Identity endpoint) is absent - the test hosts
// and standalone launches - the handler is a pure pass-through and nothing changes.
var m2mAuthority = builder.Configuration["services:identity:https:0"] ?? builder.Configuration["services:identity:http:0"];
builder.Services.AddHttpClient("billing", client => client.BaseAddress = new Uri("http://billing"))
    .ConfigurePrimaryHttpMessageHandler(() => new M2MClientCredentialsHandler(
        authority: m2mAuthority,
        clientId: "grid-ops-m2m",
        clientSecret: builder.Configuration["M2MClient:Secret"]));
builder.Services.AddHttpClient("usage-aggregation", client => client.BaseAddress = new Uri("http://usage-aggregation"))
    .ConfigurePrimaryHttpMessageHandler(() => new M2MClientCredentialsHandler(
        authority: m2mAuthority,
        clientId: "grid-ops-m2m",
        clientSecret: builder.Configuration["M2MClient:Secret"]));
builder.Services.AddHttpClient("account-customer", client => client.BaseAddress = new Uri("http://account-customer"))
    .ConfigurePrimaryHttpMessageHandler(() => new M2MClientCredentialsHandler(
        authority: m2mAuthority,
        clientId: "grid-ops-m2m",
        clientSecret: builder.Configuration["M2MClient:Secret"]));
builder.Services.AddScoped<BillingClient>();
builder.Services.AddScoped<UsageClient>();
builder.Services.AddScoped<AccountClient>();

builder.Services.AddSignalR();

builder.Services.AddSingleton<ISchemaRegistryClient>(_ =>
{
    var schemaRegistryUrl = builder.Configuration["services:schema-registry:http:0"]
        ?? throw new InvalidOperationException("Schema registry endpoint not configured.");
    return new CachedSchemaRegistryClient(new SchemaRegistryConfig { Url = schemaRegistryUrl });
});

// Own consumer group ("customer-billing-gateway"), independent of
// grid-operations-gateway's and GridOperations' own groups - each group gets
// its own full copy of the topic. Latest, not Earliest, for the same reason as
// the other consumers: no "meter came back online" event exists on this topic,
// so replaying history would flood a newly-connected customer session with
// stale "just went quiet" events.
builder.AddKafkaConsumer<string, UsageAnomalyDetected>("kafka", settings =>
{
    settings.Config.GroupId = "customer-billing-gateway";
    settings.Config.AutoOffsetReset = AutoOffsetReset.Latest;
    settings.DisableHealthChecks = true;
}, (sp, consumerBuilder) =>
{
    var schemaRegistry = sp.GetRequiredService<ISchemaRegistryClient>();
    consumerBuilder.SetValueDeserializer(new AvroDeserializer<UsageAnomalyDetected>(schemaRegistry).AsSyncOverAsync());
});
// Raw-byte dead-letter producer for UsageAnomalyRelayConsumer's poison-pill handling.
builder.AddGridPulseDeadLetterProducer();
builder.Services.AddHostedService<UsageAnomalyRelayConsumer>();

var app = builder.Build();
if (!app.Services.TryValidateStartupOptions<CustomerBillingGatewayOptions>())
{
    return 1;
}

if (app.Environment.IsProduction())
{
    app.UseHttpsRedirection();
    app.UseHsts();
}

app.UseCors("CustomerBillingConsole");
app.UseAuthentication();
app.UseAuthorization();

app.MapDefaultEndpoints();
app.MapHub<UsageFeedHub>("/hubs/usage-feed").RequireCors("CustomerBillingConsole");

// Customer-facing endpoints: gated on the "customer" role the new customer-billing-console
// OIDC client mints (its access token carries the roles claim from IdentityResources'
// "roles" resource). Anything else on the SPA (dispatcher/admin) gets a 403 here.
var customer = app.MapGroup("/api/customer").RequireAuthorization(policy => policy.RequireRole("customer"));

var accounts = customer.MapGroup("accounts");
accounts.MapGet("", async (AccountClient c, CancellationToken ct) => await c.GetAccountsAsync(ct));
accounts.MapGet("/{id:guid}", async (Guid id, AccountClient c, CancellationToken ct) =>
    await c.GetAccountAsync(id, ct) is { } a ? Results.Ok(a) : Results.NotFound());
accounts.MapPut("/{id:guid}", async (Guid id, UpdateAccountWebhookRequest r, AccountClient c, HttpContext ctx, CancellationToken ct) =>
{
    var resp = await c.UpdateAccountWebhookAsync(id, r, ct);
    ctx.Response.StatusCode = (int)resp.StatusCode;
    ctx.Response.ContentType = resp.Content.Headers.ContentType?.ToString() ?? "application/json";
    await resp.Content.CopyToAsync(ctx.Response.Body, ct);
});

var meters = customer.MapGroup("meters");
meters.MapGet("", async (AccountClient c, CancellationToken ct) => await c.GetMetersAsync(ct));
meters.MapGet("/{meterId}", async (string meterId, AccountClient c, CancellationToken ct) =>
    await c.GetMeterAsync(meterId, ct) is { } m ? Results.Ok(m) : Results.NotFound());

var invoices = customer.MapGroup("invoices");
invoices.MapGet("/{accountId}", async (string accountId, BillingClient c, CancellationToken ct) =>
    await c.GetInvoicesAsync(accountId, ct) is { } list ? Results.Ok(list) : Results.NotFound());
invoices.MapGet("/{accountId}/{id:guid}", async (string accountId, Guid id, BillingClient c, CancellationToken ct) =>
    await c.GetInvoiceAsync(accountId, id, ct) is { } i ? Results.Ok(i) : Results.NotFound());

var usage = customer.MapGroup("usage");
usage.MapGet("/{accountId}", async (string accountId, DateTimeOffset? from, DateTimeOffset? to, UsageClient c, CancellationToken ct) =>
    Results.Ok(await c.GetUsageSeriesAsync(accountId, from, to, ct)));
usage.MapGet("/{accountId}/summary", async (string accountId, UsageClient c, CancellationToken ct) =>
    Results.Ok(await c.GetUsageSummaryAsync(accountId, ct)));

app.MapGet("/api/me", (ClaimsPrincipal user) =>
    Results.Ok(new { name = user.Identity?.Name, claims = user.Claims.Select(c => new { c.Type, c.Value }) }))
    .RequireAuthorization();

app.Run();
return 0;

public partial class Program; // required for WebApplicationFactory<Program> in tests
