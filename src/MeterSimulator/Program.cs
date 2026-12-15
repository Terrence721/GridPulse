using Confluent.Kafka;
using Confluent.Kafka.SyncOverAsync;
using Confluent.SchemaRegistry;
using Confluent.SchemaRegistry.Serdes;
using GridPulse.MeterSimulator;
using GridPulse.MeterSimulator.Avro;
using GridPulse.Shared;
using Polly.Timeout;

var builder = Host.CreateApplicationBuilder(args);
builder.AddServiceDefaults();
builder.AddValidatedOptions<MeterSimulatorOptions>(MeterSimulatorOptions.SectionName);
builder.Services.AddSingleton<MeterReadingGenerator>();
builder.Services.AddSingleton<CityBlockMeterIdFactory>();
builder.Services.AddSingleton<CensusAddressValidator>();
builder.Services.AddSingleton<AccountResolver>();
builder.Services.AddSingleton<AccountLookupCache>();
builder.Services.AddSingleton<HouseholdPowerDataset>();
builder.Services.AddSingleton<ISchemaRegistryClient>(_ =>
{
    var schemaRegistryUrl = builder.Configuration["services:schema-registry:http:0"]
        ?? throw new InvalidOperationException("Schema registry endpoint not configured.");
    return new CachedSchemaRegistryClient(new SchemaRegistryConfig { Url = schemaRegistryUrl });
});
builder.AddKafkaProducer<string, MeterReadingRaw>("kafka", settings => settings.DisableHealthChecks = true, (sp, producerBuilder) =>
{
    var schemaRegistry = sp.GetRequiredService<ISchemaRegistryClient>();
    producerBuilder.SetValueSerializer(new AvroSerializer<MeterReadingRaw>(schemaRegistry).AsSyncOverAsync());
});
var censusGeocoderBaseUrl = builder.Configuration[$"{MeterSimulatorOptions.SectionName}:CensusGeocoderBaseUrl"];
if (string.IsNullOrWhiteSpace(censusGeocoderBaseUrl))
{
    // The Census geocoder is a real external dependency; an unconfigured deployment keeps working
    // against the public endpoint instead of pointing at nothing.
    censusGeocoderBaseUrl = "https://geocoding.geo.census.gov/geocoder/";
}
builder.Services.AddHttpClient("census-geocoder", client =>
{
    client.BaseAddress = new Uri(censusGeocoderBaseUrl);
});
builder.Services.AddHttpClient("account-customer", client =>
{
    client.BaseAddress = new Uri("http://account-customer");
})
// account-customer's /meters now requires a bearer token. The handler mints and caches the
// grid-ops-m2m client-credentials token from Identity and attaches it to every outgoing
// request. When M2MClient:Secret (or the injected Identity endpoint) is absent - the test
// hosts and standalone launches - it is a pure pass-through and nothing changes.
.ConfigurePrimaryHttpMessageHandler(() => new M2MClientCredentialsHandler(
    authority: builder.Configuration["services:identity:https:0"] ?? builder.Configuration["services:identity:http:0"],
    clientId: "grid-ops-m2m",
    clientSecret: builder.Configuration["M2MClient:Secret"]));
builder.Services.AddHostedService<Worker>();

var host = builder.Build();

var options = host.Services.TryGetValidatedStartupOptions<MeterSimulatorOptions>();
if (options is null)
{
    return 1;
}

var meterIdFactory = host.Services.GetRequiredService<CityBlockMeterIdFactory>();
var meterIds = meterIdFactory.Create(options.StreetName, options.StartingAddress, options.BuildingsPerSide).Select(m => m.MeterId).ToList();
AccountResolver? accountResolver = null;
AccountLookupCache? accountLookupCache = null;

if (!options.SmokeTest)
{
    var addressValidator = host.Services.GetRequiredService<CensusAddressValidator>();
    var configuredAddress = $"{options.StartingAddress} {options.StreetName}, {options.City}, MI {options.ZipCode}";

    bool isRealAddress;
    try
    {
        isRealAddress = await addressValidator.IsRealAddressAsync(options, CancellationToken.None);
    }
    catch (HttpRequestException ex)
    {
        Console.Error.WriteLine($"Could not verify '{configuredAddress}' against the Census geocoding API: {ex.Message}");
        return 0;
    }
    catch (TimeoutRejectedException ex)
    {
        // AddServiceDefaults puts the standard resilience handler on the census client, so a
        // refused/unreachable endpoint is retried until the total-request timeout fires. Polly then
        // throws TimeoutRejectedException, which is not an HttpRequestException - catching only the
        // latter let the failure escape top-level statements and crash the process with the CLR's
        // unhandled-exception code instead of the degrade-and-continue this startup intends.
        Console.Error.WriteLine($"Could not verify '{configuredAddress}' against the Census geocoding API: {ex.Message}");
        return 0;
    }

    if (!isRealAddress)
    {
        Console.Error.WriteLine($"'{configuredAddress}' is not a recognized real-world address. Check StreetName/StartingAddress/City/ZipCode for this deployment.");
        return 0;
    }

    accountResolver = host.Services.GetRequiredService<AccountResolver>();
    accountLookupCache = host.Services.GetRequiredService<AccountLookupCache>();

    try
    {
        var accountIdsByMeterId = await accountResolver.ResolveAccountIdsAsync(meterIds, CancellationToken.None);
        accountLookupCache.Populate(accountIdsByMeterId);
    }
    catch (HttpRequestException ex)
    {
        Console.Error.WriteLine($"Could not resolve accountId for a configured meter via Account/Customer Service: {ex.Message}");
        return 0;
    }
    catch (TimeoutRejectedException ex)
    {
        // Same reason as the census catch above: the account-customer client carries the standard
        // resilience handler, so an unreachable service surfaces as a timeout rejection rather than
        // an HttpRequestException.
        Console.Error.WriteLine($"Could not resolve accountId for a configured meter via Account/Customer Service: {ex.Message}");
        return 0;
    }
}

await host.RunAsync();
return 0;
