using Confluent.Kafka;
using Confluent.Kafka.SyncOverAsync;
using Confluent.SchemaRegistry;
using Confluent.SchemaRegistry.Serdes;
using GridPulse.Billing;
using GridPulse.Billing.Avro;
using GridPulse.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Stripe;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.AddNpgsqlDbContext<BillingDbContext>("gridpulsedb", settings => settings.DisableHealthChecks = true);
builder.Services.Configure<RatePlanOptions>(
    builder.Configuration.GetSection(RatePlanOptions.SectionName));
builder.AddValidatedOptions<BillingOptions>(BillingOptions.SectionName);
builder.AddValidatedOptions<StripeOptions>(StripeOptions.SectionName);
builder.AddApiAuthentication(audience: "grid-ops-api");
builder.Services.AddScoped<InvoiceGenerator>();

builder.Services.AddSingleton<ISchemaRegistryClient>(_ =>
{
    var schemaRegistryUrl = builder.Configuration["services:schema-registry:http:0"]
        ?? throw new InvalidOperationException("Schema registry endpoint not configured.");
    return new CachedSchemaRegistryClient(new SchemaRegistryConfig { Url = schemaRegistryUrl });
});

builder.AddKafkaConsumer<string, UsageAggregated>("kafka", settings =>
{
    settings.Config.GroupId = "billing";
    settings.Config.AutoOffsetReset = AutoOffsetReset.Earliest;
    settings.DisableHealthChecks = true;
}, (sp, consumerBuilder) =>
{
    var schemaRegistry = sp.GetRequiredService<ISchemaRegistryClient>();
    consumerBuilder.SetValueDeserializer(new AvroDeserializer<UsageAggregated>(schemaRegistry).AsSyncOverAsync());
});

builder.AddKafkaProducer<string, BillingInvoiceGenerated>("kafka", settings => settings.DisableHealthChecks = true, (sp, producerBuilder) =>
{
    var schemaRegistry = sp.GetRequiredService<ISchemaRegistryClient>();
    producerBuilder.SetValueSerializer(new AvroSerializer<BillingInvoiceGenerated>(schemaRegistry).AsSyncOverAsync());
});
builder.Services.AddSingleton<IBillingInvoiceGeneratedPublisher, BillingInvoiceGeneratedPublisher>();

// Raw-byte dead-letter producer shared by both of Billing's consumers, so an undecodable
// record lands on <topic>.dlq instead of just being logged and skipped.
builder.AddGridPulseDeadLetterProducer();

builder.Services.AddHostedService<UsageAggregatedConsumer>();

// A new, independent consumer of the existing billing.invoice.generated topic - Latest, not
// Earliest, because this topic has real history since Phase 2 and Earliest would fire a real
// Stripe API call for every historical invoice on first startup (unlike
// UsageAggregatedConsumer's Earliest, which only ever re-runs free, idempotent Postgres
// upserts against internal data).
builder.AddKafkaConsumer<string, BillingInvoiceGenerated>("kafka", settings =>
{
    settings.Config.GroupId = "billing-payments";
    settings.Config.AutoOffsetReset = AutoOffsetReset.Latest;
    settings.DisableHealthChecks = true;
}, (sp, consumerBuilder) =>
{
    var schemaRegistry = sp.GetRequiredService<ISchemaRegistryClient>();
    consumerBuilder.SetValueDeserializer(new AvroDeserializer<BillingInvoiceGenerated>(schemaRegistry).AsSyncOverAsync());
});
builder.Services.AddHostedService<InvoicePaymentConsumer>();

builder.Services.AddHttpClient("stripe");
builder.Services.AddSingleton<IStripeClient>(sp =>
{
    var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient("stripe");
    var stripeOptions = sp.GetRequiredService<IOptions<StripeOptions>>().Value;
    // maxNetworkRetries: 0 - ServiceDefaults' AddStandardResilienceHandler() already wraps
    // this named HttpClient with its own retry policy; letting Stripe.net retry too would
    // stack two retry layers on the same failure.
    var stripeHttpClient = new SystemNetHttpClient(httpClient, maxNetworkRetries: 0);
    return new StripeClient(apiKey: stripeOptions.SecretKey, httpClient: stripeHttpClient);
});
builder.Services.AddScoped<IStripeCheckoutSessionCreator, StripeCheckoutSessionCreator>();
builder.Services.AddScoped<InvoicePaymentInitiator>();
builder.Services.AddScoped<StripeWebhookHandler>();

var app = builder.Build();

if (app.Environment.IsProduction())
{
    app.UseHttpsRedirection();
    app.UseHsts();
}

app.UseAuthentication();
app.UseAuthorization();
app.MapDefaultEndpoints();

if (!app.Services.TryValidateStartupOptions<BillingOptions>())
{
    return 1;
}

if (!app.Services.TryValidateStartupOptions<StripeOptions>())
{
    return 1;
}

if (!builder.Environment.IsDevelopment())
{
    // The gate above proved the Stripe values are present; this one proves they are not still
    // the placeholders the AppHost's `AddParameter(..., secret: true)` defaults fall back to —
    // single-sourced in GridPulse.Shared.SecretPlaceholders. Those defaults exist so an
    // unconfigured *development* run can still start; outside Development, reaching this point
    // with them means the operator never overrode them (user-secrets or --params-file locally,
    // a vault or platform secret store in a deployment), and a service that would sign Stripe
    // webhook events with a value committed in the repo must not start.
    var stripe = app.Services.TryGetValidatedStartupOptions<StripeOptions>();
    if (stripe is not null
        && (string.Equals(stripe.SecretKey, SecretPlaceholders.StripeSecretKey, StringComparison.Ordinal)
            || string.Equals(stripe.WebhookSigningSecret, SecretPlaceholders.StripeWebhookSigningSecret, StringComparison.Ordinal)))
    {
        Console.Error.WriteLine(
            "Startup refused: Billing is running on the committed Stripe placeholder values. " +
            "Override the AppHost's stripe-secret-key / stripe-webhook-secret (user-secrets or " +
            "--params-file locally; a vault or platform secret store in a deployment) so " +
            "Stripe:SecretKey and Stripe:WebhookSigningSecret carry real secrets, then restart.");
        return 1;
    }
}

using (var scope = app.Services.CreateScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<BillingDbContext>();
    // Migrate() is relational-only; test hosts swap the provider to EF InMemory
    // (no migrations), so guard on the provider before calling it.
    if (dbContext.Database.IsRelational())
    {
        dbContext.Database.Migrate();
    }
}

// Invoice history endpoints (Phase 4b): protected by the same auth middleware added above.
var invoices = app.MapGroup("/api/invoices").RequireAuthorization();
invoices.MapGet("/{accountId}", async (string accountId, BillingDbContext db) =>
{
    var invoices = await db.Invoices
        .Where(i => i.AccountId == accountId)
        .OrderByDescending(i => i.PeriodStart)
        .Select(i => new
        {
            Id = i.Id,
            AccountId = i.AccountId,
            PeriodStart = i.PeriodStart,
            PeriodEnd = i.PeriodEnd,
            TotalKwh = i.TotalKwh,
            AmountDue = i.AmountDue,
            RatePlanType = i.RatePlanType,
            GeneratedAt = i.GeneratedAt,
            DueDate = i.DueDate,
            Status = i.Status
        })
        .ToListAsync();
    return Results.Ok(invoices);
});

invoices.MapGet("/{accountId}/{id:guid}", async (string accountId, Guid id, BillingDbContext db) =>
{
    var invoice = await db.Invoices
        .Where(i => i.AccountId == accountId && i.Id == id)
        .Select(i => new
        {
            Id = i.Id,
            AccountId = i.AccountId,
            PeriodStart = i.PeriodStart,
            PeriodEnd = i.PeriodEnd,
            TotalKwh = i.TotalKwh,
            AmountDue = i.AmountDue,
            RatePlanType = i.RatePlanType,
            GeneratedAt = i.GeneratedAt,
            DueDate = i.DueDate,
            Status = i.Status,
            PaidAt = i.PaidAt,
            StripeCheckoutSessionId = i.StripeCheckoutSessionId,
            StripePaymentIntentId = i.StripePaymentIntentId
        })
        .FirstOrDefaultAsync();

    if (invoice is null) { return Results.NotFound(); }
    return Results.Ok(invoice);
});

app.MapPost("/webhooks/stripe", async (HttpRequest request, StripeWebhookHandler handler, CancellationToken cancellationToken) =>
{
    using var reader = new StreamReader(request.Body);
    var json = await reader.ReadToEndAsync(cancellationToken);
    var signatureHeader = request.Headers["Stripe-Signature"].ToString();

    var verified = await handler.HandleAsync(json, signatureHeader, cancellationToken);
    return verified ? Results.Ok() : Results.BadRequest();
});

app.MapGet("/checkout/success", () => Results.Content("Payment received - thank you.", "text/plain"));
app.MapGet("/checkout/cancelled", () => Results.Content("Payment cancelled.", "text/plain"));

app.Run();
return 0;
