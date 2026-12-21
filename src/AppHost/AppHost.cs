using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using GridPulse.Shared;
using System.Diagnostics;
using System.Reflection;

var builder = DistributedApplication.CreateBuilder(args);

// The AppHost is a plain Microsoft.NET.Sdk project (Aspire 17), so services are added by
// path via Aspire.Hosting.Dotnet rather than by generated type. DistributedApplicationTestingBuilder.CreateAsync
// in the test project still invokes this entry point inside the test host's own process, so
// the AppHost's launch-time choices have to tell the two modes apart. Aspire 17 has no
// IsTestRunMode flag (ExecutionContext only distinguishes Run from Publish), so the
// reliable signal is the process identity: a standalone AppHost starts from this
// assembly's Main, while under AppHost.Tests the entry assembly is the test one.
// This matters for more than tidiness - the cleanup sweep below matches processes by
// "<repo path> in the command line", and the test host matches that exactly, so running it
// under a test run kills the very process reporting the test result.
var entryAssemblyName = Assembly.GetEntryAssembly()?.GetName().Name;
var isStandaloneAppHost = entryAssemblyName == Assembly.GetExecutingAssembly().GetName().Name;

Console.WriteLine($"[AppHost] entry assembly '{entryAssemblyName}' -> {(isStandaloneAppHost ? "standalone (volumes + cleanup sweep ON)" : "test host (volumes + sweep skipped)")}");

// Data volumes are for developer runs: they keep tables and topic logs across restarts.
// Under a test run they do the opposite of what's wanted - the smoke test's own consumer
// group and the topics it reads carry whatever previous runs left behind, so an
// AutoOffsetReset.Earliest consumer replays old invoices (and old-schema messages, which
// the Avro deserializer throws on) instead of reading only the one this run produced.
// Fresh containers with no volume are the clean slate a test needs.
// Resource caps for the infrastructure containers. Aspire 17 has no WithResourceLimits
// API — the only limit-shaped extension in 17.0.1 is WithContainerRuntimeArgs, whose
// string[] goes to the container runtime's own run command (docker's --cpus/--memory)
// rather than to the container's process, which is what a cap needs. They are applied
// unconditionally because a test run is exactly the graph that hit the 16 GB host wall.
var postgres = builder.AddPostgres("postgres")
    .WithContainerRuntimeArgs("--cpus=1.0", "--memory=1g");
if (isStandaloneAppHost)
{
    postgres = postgres.WithDataVolume();
}
var gridpulseDb = postgres.AddDatabase("gridpulsedb");
var accountsDb = postgres.AddDatabase("accountsdb");
var gridOperationsDb = postgres.AddDatabase("gridoperationsdb");

// The 1g cap mirrors compose's limit, but the heap is stated explicitly here instead of
// inheriting the JVM default: with no container limit the default max heap is a quarter of
// the host (about 4 GB on a 16 GB machine), and a quarter of the limit is only 256m. Naming
// it keeps the broker the same size in both stacks and leaves half the cap for metaspace,
// direct buffers and page cache. A broker that gets OOM-killed parks kafka and every
// downstream resource, which is the failure mode described below, so the headroom is
// deliberate rather than spare.
var kafka = builder.AddKafka("kafka")
    .WithEnvironment("KAFKA_HEAP_OPTS", "-Xmx512m -Xms512m")
    .WithContainerRuntimeArgs("--cpus=1.0", "--memory=1g");
if (isStandaloneAppHost)
{
    kafka = kafka.WithDataVolume();
}
// Do NOT override KAFKA_ADVERTISED_LISTENERS. Aspire 17's AddKafka default
// already advertises a host-aware listener set for run mode:
//   PLAINTEXT://localhost:29092,PLAINTEXT_HOST://localhost:{mappedPort},PLAINTEXT_INTERNAL://{kafka.dev.internal}:9093
// The PLAINTEXT_HOST entry is what the DCP-injected "kafka" connection string
// (host-mapped port) resolves to, so host-side .NET consumers/producers and
// Aspire's own KafkaHealthCheck can reach the broker. An earlier override
// (commit 4e9e3e5) collapsed this to PLAINTEXT://kafka.dev.internal:9093,
// which is only a Docker-network alias under DCP 17 and is unreachable from
// the host, parking kafka and every downstream resource.
// kafka-ui is the one infra container without a --memory cap: WithKafkaUI leaves it
// bounded only by the WSL VM, so Docker reports it against ~8 GB and it reads as ~4%.
// Cap it like the others so the app stays bounded on any host.
kafka = kafka.WithKafkaUI()
    .WithContainerRuntimeArgs("--cpus=0.5", "--memory=768m");

var schemaRegistry = builder.AddContainer("schema-registry", "confluentinc/cp-schema-registry", "8.3.1")
    .WithEnvironment("SCHEMA_REGISTRY_HOST_NAME", "schema-registry")
    .WithEnvironment("SCHEMA_REGISTRY_KAFKASTORE_BOOTSTRAP_SERVERS", $"PLAINTEXT://{kafka.Resource.InternalEndpoint.Property(EndpointProperty.HostAndPort)}")
    .WithHttpEndpoint(targetPort: 8081, name: "http")
    .WithHttpHealthCheck("/subjects")
    .WithContainerRuntimeArgs("--cpus=0.5", "--memory=512m")
    .WaitFor(kafka);

// The demo address is a development default, not deployment configuration: 100–109
// Michigan Ave, Lansing, MI 48933 geocodes for every house number on the block, so a
// default local run seeds meters that also geocode on the console's work-order map and
// that the simulator's Census address validation accepts. Field deployments supply a
// different block through the AppHost's own configuration (user-secrets), which overrides
// these defaults — no code change required.
var demoBlock = DemoCityBlock.Default;
var streetName = builder.AddParameter("meter-simulator-street-name", () => demoBlock.StreetName);
var startingAddress = builder.AddParameter("meter-simulator-starting-address", () => demoBlock.StartingAddress.ToString());
var buildingsPerSide = builder.AddParameter("meter-simulator-buildings-per-side", () => demoBlock.BuildingsPerSide.ToString());
var city = builder.AddParameter("meter-simulator-city", () => demoBlock.City);
var zipCode = builder.AddParameter("meter-simulator-zip-code", () => demoBlock.ZipCode);
var notificationWebhookUrl = builder.AddParameter("notification-webhook-url", () => "http://localhost:9999/webhook");
// The secret parameters below ship *placeholder* fallbacks so an unconfigured local run
// still starts. They are marked secret: true, so the committed values are dev-only and every
// override path — user-secrets on the machine running the AppHost
// (`dotnet user-secrets set "Parameters:stripe-secret-key" … --id <AppHost UserSecretsId>`),
// `--params-file`, or environment variables — wins without a code change; in a deployment a
// vault or platform secret store fills those environment variables instead. The consuming
// services refuse to start on these exact values outside Development (Billing/Identity
// Program.cs, against GridPulse.Shared.SecretPlaceholders), so a non-Development run that
// forgets to override them fails fast at startup rather than running on committed secrets.
var stripeSecretKey = builder.AddParameter("stripe-secret-key", () => SecretPlaceholders.StripeSecretKey, secret: true);
var stripeWebhookSecret = builder.AddParameter("stripe-webhook-secret", () => SecretPlaceholders.StripeWebhookSigningSecret, secret: true);
var identitySmokeTestClientSecret = builder.AddParameter("identity-smoke-test-client-secret", () => SecretPlaceholders.IdentitySmokeTestClientSecret, secret: true);
var m2mClientSecret = builder.AddParameter("m2m-client-secret", () => SecretPlaceholders.IdentityM2MClientSecret, secret: true);
// The console's host-visible origin (what the browser uses). Overridable via
// `--params-file` or the CONSOLE_ORIGIN env var. Defaults to the hostname form so it
// lines up with the standalone hosts and the e2e baseURL (ops.localhost); a plain
// `localhost` origin would not be in Identity's CORS allow-list when the browser is
// on ops.localhost, so the OIDC discovery fetch gets no Access-Control-Allow-Origin.
var consoleOrigin = builder.AddParameter("console-origin", () => "http://ops.localhost:5107");
// The customer console's host-visible origin, same pattern as consoleOrigin: overridable
// via --params-file or the CUSTOMER_ORIGIN env var; defaults to the hostname form
// (billing.localhost) so it matches the standalone hosts and the e2e customer URL.
// Both the Identity customer client's registered origins and the BFF's CORS allow-list come
// from this one parameter, so the pair can't drift apart.
var customerOrigin = builder.AddParameter("customer-origin", () => "http://billing.localhost:5109");
// Webhook hardening (audit item 8a). The signing secret follows the same placeholder pattern as
// the four above: a committed dev-only fallback, overridable through user-secrets/--params-file/an
// environment variable, that the service itself refuses outside Development. The allowlist is the
// SSRF control on the account-supplied webhook URL — only these hosts may be POSTed to. It covers
// the AppHost dev listener (localhost/127.0.0.1) and host.docker.internal, which is how the
// AppHost.Tests webhook capture reaches the host machine from inside the container.
var notificationWebhookSigningSecret = builder.AddParameter("notification-webhook-signing-secret", () => SecretPlaceholders.WebhookSigningSecret, secret: true);
var notificationWebhookAllowedHosts = builder.AddParameter("notification-webhook-allowed-hosts", () => "localhost;127.0.0.1;host.docker.internal");

// Declared before account-customer so it can wait on Identity (account-customer's
// endpoints now require the bearer token that only Identity can mint).
var identity = builder.AddDotnetProject("identity", "../Identity/GridPulse.Identity.csproj")
    .WithHttpHealthCheck(path: "/health", endpointName: "http")
    .WithEnvironment("SmokeTestClient__Secret", identitySmokeTestClientSecret)
    .WithEnvironment("M2MClient__Secret", m2mClientSecret)
    // The console client's redirect/logout/CORS origins are config-driven in
    // Identity (Config.Clients reads ConsoleClient:Origin), so Aspire keeps the
    // Identity side aligned with the origin the browser actually loads the
    // console from instead of the committed http://localhost:5107 literal.
    .WithEnvironment("ConsoleClient__Origin", consoleOrigin)
    // The customer-billing-console OIDC client's registered RedirectUris/PostLogoutRedirectUris
    // and CORS origins follow the same pattern from CustomerClient:Origin (Config.Customers).
    .WithEnvironment("CustomerClient__Origin", customerOrigin);

var accountCustomer = builder.AddDotnetProject("account-customer", "../AccountCustomer/GridPulse.AccountCustomer.csproj")
    .WithReference(accountsDb)
    .WaitFor(accountsDb)
    .WithReference(identity)
    .WaitFor(identity)
    .WithHttpHealthCheck(path: "/health", endpointName: "http")
    .WithEnvironment("AccountSeed__StreetName", streetName)
    .WithEnvironment("AccountSeed__StartingAddress", startingAddress)
    .WithEnvironment("AccountSeed__BuildingsPerSide", buildingsPerSide)
    .WithEnvironment("AccountSeed__NotificationWebhookUrl", notificationWebhookUrl);

// Dotnet project resources are launched as processes, not containers, so Aspire's
// container-only resource-limit API is not valid for this project.
var usageAggregation = builder.AddDotnetProject("usage-aggregation", "../UsageAggregation/GridPulse.UsageAggregation.csproj")
    .WithReference(gridpulseDb)
    .WaitFor(gridpulseDb)
    .WithReference(kafka)
    .WaitFor(kafka)
    .WithReference(schemaRegistry.GetEndpoint("http"))
    .WaitFor(schemaRegistry)
    .WithReference(identity)
    .WaitFor(identity)
    .WithHttpHealthCheck(path: "/health", endpointName: "http");

var billing = builder.AddDotnetProject("billing", "../Billing/GridPulse.Billing.csproj")
    .WithReference(gridpulseDb)
    .WaitFor(gridpulseDb)
    .WithReference(kafka)
    .WaitFor(kafka)
    .WithReference(schemaRegistry.GetEndpoint("http"))
    .WaitFor(schemaRegistry)
    .WithReference(identity)
    .WaitFor(identity)
    .WithHttpHealthCheck(path: "/health", endpointName: "http")
    .WithEnvironment("Stripe__SecretKey", stripeSecretKey)
    .WithEnvironment("Stripe__WebhookSigningSecret", stripeWebhookSecret)
    // Identity's live endpoints, taken from the resource itself instead of a literal.
    // AddApiAuthentication derives Authority and ValidIssuers from these keys, and Identity's
    // token `iss` follows the request base URL that minted it, so a literal dev-port pair that
    // nothing actually listens on (5000/5001 here) makes every token fail issuer validation —
    // the gateway answers 401 `The issuer 'http://localhost:5105' is invalid`.
    .WithEnvironment("services__identity__http__0", identity.GetEndpoint("http"))
    .WithEnvironment("services__identity__https__0", identity.GetEndpoint("https"));

var gridOperations = builder.AddDotnetProject("grid-operations", "../GridOperations/GridPulse.GridOperations.csproj")
    .WithReference(gridOperationsDb)
    .WaitFor(gridOperationsDb)
    .WithReference(kafka)
    .WaitFor(kafka)
    .WithReference(schemaRegistry.GetEndpoint("http"))
    .WaitFor(schemaRegistry)
    .WithReference(accountCustomer)
    .WaitFor(accountCustomer)
    .WithReference(identity)
    .WaitFor(identity)
    .WithHttpHealthCheck(path: "/health", endpointName: "http")
    // The M2M client-credentials token GridOperations' account-customer meter lookups use;
    // the handler treats a missing value as disabled and passes requests through.
    .WithEnvironment("M2MClient__Secret", m2mClientSecret)
    // Seed one geocodable work order on the demo block at startup so the console's
    // work-order map button always has a row to drive. The seeder is idempotent, and
    // the hazard type is a non-SuspectedOutage field report, which the correlation
    // processor's draft filter never touches.
    .WithEnvironment("WorkOrderSeed__Enabled", "true")
    .WithEnvironment("WorkOrderSeed__HazardType", "VegetationContact")
    .WithEnvironment("WorkOrderSeed__StreetName", streetName)
    .WithEnvironment("WorkOrderSeed__StreetNumber", startingAddress)
    .WithEnvironment("WorkOrderSeed__Description", "Vegetation contact: a branch is brushing a live conductor near the transformer.")
    // Assign a roster crew to the seeded row so the console's assigned-crew column and the
    // expanded-row crew view have a real value to show from the first launch.
    .WithEnvironment("WorkOrderSeed__AssignedCrew", "Crew1");

var gridOperationsGateway = builder.AddDotnetProject("grid-operations-gateway", "../GridOperationsGateway/GridPulse.GridOperationsGateway.csproj")
    .WithReference(gridOperations)
    .WaitFor(gridOperations)
    .WithReference(identity)
    .WaitFor(identity)
    .WithReference(kafka)
    .WaitFor(kafka)
    .WithReference(schemaRegistry.GetEndpoint("http"))
    .WaitFor(schemaRegistry)
    .WithHttpHealthCheck(path: "/health", endpointName: "http")
    .WithEnvironment("GridOperationsGateway__City", city)
    .WithEnvironment("GridOperationsGateway__ZipCode", zipCode)
    // The gateway's CORS allow-list is the same console origin Identity trusts, injected
    // here instead of relying on the committed appsettings.json entry: a deployment that
    // serves the console from another origin configures it once, at the AppHost.
    .WithEnvironment("GridOperationsGateway__AllowedCorsOrigins__0", consoleOrigin);

// Phase 4b: the customer billing gateway fronts Billing, UsageAggregation and
// AccountCustomer for the customer-billing-console, the way grid-operations-gateway
// fronts GridOperations. Its typed HttpClients resolve the DCP resource host names
// (http://billing, ...) the same way the other gateway's do, so the references above
// (a) start the backends first and (b) keep the DCP network aliases in place.
var customerBillingGateway = builder.AddDotnetProject("customer-billing-gateway", "../CustomerBillingGateway/GridPulse.CustomerBillingGateway.csproj")
    .WithReference(billing)
    .WaitFor(billing)
    .WithReference(usageAggregation)
    .WaitFor(usageAggregation)
    .WithReference(accountCustomer)
    .WaitFor(accountCustomer)
    .WithReference(identity)
    .WaitFor(identity)
    .WithReference(kafka)
    .WaitFor(kafka)
    .WithReference(schemaRegistry.GetEndpoint("http"))
    .WaitFor(schemaRegistry)
    .WithHttpEndpoint(port: 5108, targetPort: 5108, isProxied: false)
    .WithHttpHealthCheck(path: "/health", endpointName: "http")
    .WithEnvironment("M2MClient__Secret", m2mClientSecret)
    // Same sourcing as billing above. This BFF both validates the console's browser token
    // (aud `billing-api`) and mints its own M2M token against `services:identity:https:0` for
    // the backend hops, so both Identity endpoints have to be the live ones and both have to
    // land in ValidIssuers.
    .WithEnvironment("services__identity__http__0", identity.GetEndpoint("http"))
    .WithEnvironment("services__identity__https__0", identity.GetEndpoint("https"))
    // The gateway's CORS allow-list is the same customer origin Identity trusts,
    // injected here instead of relying on the committed appsettings.json entry.
    .WithEnvironment("CustomerBillingGateway__AllowedCorsOrigins__0", customerOrigin);

builder.AddDotnetProject("meter-simulator", "../MeterSimulator/GridPulse.MeterSimulator.csproj")
    .WithReference(kafka)
    .WaitFor(kafka)
    .WithReference(schemaRegistry.GetEndpoint("http"))
    .WaitFor(schemaRegistry)
    .WithReference(accountCustomer)
    .WaitFor(accountCustomer)
    .WithReference(identity)
    .WaitFor(identity)
    // The M2M client-credentials token MeterSimulator's account-customer lookups use;
    // the handler treats a missing value as disabled and passes requests through.
    .WithEnvironment("M2MClient__Secret", m2mClientSecret)
    .WithEnvironment("MeterSimulator__StreetName", streetName)
    .WithEnvironment("MeterSimulator__StartingAddress", startingAddress)
    .WithEnvironment("MeterSimulator__BuildingsPerSide", buildingsPerSide)
    .WithEnvironment("MeterSimulator__City", city)
    .WithEnvironment("MeterSimulator__ZipCode", zipCode)
    // Under test hosting (AppHost.Tests) the simulator must stay parked: its consumer
    // group and the topics it reads would otherwise replay whatever state the test
    // environment left behind, and the test drives Kafka directly through its own
    // ProduceAsync. The address defaults above are a real, Census-geocodable block, so a
    // standalone run can turn SmokeTest off — the simulator validates its address and
    // resolves the seeded account IDs, then produces meter.readings.raw on its 5s cadence.
    .WithEnvironment("MeterSimulator__SmokeTest", isStandaloneAppHost ? "false" : "true");

builder.AddNodeApp("notification-service", "../notification-service", "src/index.ts")
    .WithYarn()
    .WithRunScript("start")
    .WithReference(kafka)
    .WaitFor(kafka)
    .WithReference(schemaRegistry.GetEndpoint("http"))
    .WaitFor(schemaRegistry)
    .WithReference(accountCustomer)
    .WaitFor(accountCustomer)
    // Both are required by the service's loadConfig(): without them it exits 1 during startup
    // retries, which is exactly how a missing webhook policy should fail — loudly, at startup,
    // rather than delivering to whatever URL an account record happens to contain.
    .WithEnvironment("Webhook__AllowedHosts", notificationWebhookAllowedHosts)
    .WithEnvironment("Webhook__SigningSecret", notificationWebhookSigningSecret);

builder.AddViteApp("grid-ops-console", "../grid-ops-console")
    .WithYarn()
    .WithHttpEndpoint(port: 5107, targetPort: 5107, isProxied: false)
    .WithEnvironment("VITE_GATEWAY_URL", gridOperationsGateway.GetEndpoint("http"))
    .WithEnvironment("VITE_IDENTITY_URL", identity.GetEndpoint("https"))
    // The SPA builds its own redirect_uri/post_logout_redirect_uri from this, so it and the
    // Identity client's registered RedirectUris come from the same consoleOrigin parameter
    // instead of each hardcoding http://localhost:5107 and drifting apart.
    .WithEnvironment("VITE_CONSOLE_ORIGIN", consoleOrigin)
    .WithReference(gridOperationsGateway)
    .WaitFor(gridOperationsGateway);

// Phase 4b: the customer console, the same pair as grid-ops-console but for the
// billing side. It loads against the customer billing gateway on 5108 and signs in
// to the same Identity instance with its own OIDC client.
builder.AddViteApp("customer-billing-console", "../customer-billing-console")
    .WithYarn()
    .WithHttpEndpoint(port: 5109, targetPort: 5109, isProxied: false)
    .WithEnvironment("VITE_GATEWAY_URL", customerBillingGateway.GetEndpoint("http"))
    .WithEnvironment("VITE_IDENTITY_URL", identity.GetEndpoint("https"))
    // Same single-parameter sourcing as VITE_CONSOLE_ORIGIN above, so the SPA's own
    // redirect_uri and the Identity customer client's registered origins agree.
    .WithEnvironment("VITE_CUSTOMER_ORIGIN", customerOrigin)
    .WithReference(customerBillingGateway)
    .WaitFor(customerBillingGateway);

var appHostDirectory = builder.AppHostDirectory;
var app = builder.Build();

if (OperatingSystem.IsWindows() && isStandaloneAppHost)
{
    var stopScriptPath = Path.GetFullPath(Path.Combine(appHostDirectory, "..", "..", "scripts", "stop-app.ps1"));

    app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(() =>
    {
        if (!File.Exists(stopScriptPath))
        {
            return;
        }

        // Runs on a graceful stop no matter how this AppHost was started (Visual
        // Studio, `dotnet run`, `aspire run`, or scripts/run-app.ps1) — not just
        // when stopped via the script, which only covers its own invocation.
        // A forceful kill (Task Manager, taskkill /F, a crash) bypasses this
        // entirely, the same as it would bypass any other in-process hook —
        // scripts/stop-app.ps1 remains available to run manually for that case.
        try
        {
            using var cleanup = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell",
                ArgumentList = { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", stopScriptPath },
                UseShellExecute = false,
                CreateNoWindow = true
            });
            cleanup?.WaitForExit(20_000);
        }
        catch (Exception ex)
        {
            // Best-effort cleanup — a failure here (e.g. powershell isn't
            // resolvable) shouldn't turn into an unhandled exception during
            // the host's own shutdown sequence.
            Console.Error.WriteLine($"GridPulse cleanup sweep failed to run: {ex.Message}");
        }
    });
}

app.Run();
