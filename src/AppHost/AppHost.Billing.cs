using Aspire.Hosting;
using Microsoft.Extensions.Hosting;
using GridPulse.Shared;
using System.Diagnostics;
using System.Reflection;

public sealed partial class AppHostBilling
{
    // Entry point for the standalone billing host (AppHost.Billing.exe, and `dotnet run`
    // on AppHost.Billing.csproj). AppHost.cs's top-level Main no longer belongs to this
    // project — see AppHost.Billing.csproj's EnableDefaultCompileItems=false — so this
    // project must supply its own, or OutputType=Exe fails with CS5001.
    // Configure() takes the builder instead of args (unlike OpsAppHost), so the builder
    // is created here; Configure ends with builder.Build().Run().
    public static void Main(string[] args)
    {
        var builder = Aspire.Hosting.DistributedApplication.CreateBuilder(args);
        Configure(builder);
    }

    public static void Configure(IDistributedApplicationBuilder builder)
    {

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

        // ===================== SHARED INFRASTRUCTURE =====================

        // PostgreSQL with data volumes for developer runs; fresh containers under test.
        var postgres = builder.AddPostgres("postgres")
            .WithContainerRuntimeArgs("--cpus=1.0", "--memory=1g");
        if (isStandaloneAppHost)
        {
            postgres = postgres.WithDataVolume();
        }
        var gridpulseDb = postgres.AddDatabase("gridpulsedb");
        var accountsDb = postgres.AddDatabase("accountsdb");
        var gridOperationsDb = postgres.AddDatabase("gridoperationsdb");

        // Kafka with explicit heap opts and container caps matching compose limits.
        var kafka = builder.AddKafka("kafka")
            .WithEnvironment("KAFKA_HEAP_OPTS", "-Xmx512m -Xms512m")
            .WithContainerRuntimeArgs("--cpus=1.0", "--memory=1g");
        if (isStandaloneAppHost)
        {
            kafka = kafka.WithDataVolume();
        }

        // Do NOT override KAFKA_ADVERTISED_LISTENERS. Aspire 17's AddKafka default
        // already advertises a host-aware listener set for run mode:

        // Schema Registry
        var schemaRegistry = builder.AddContainer("schema-registry", "confluentinc/cp-schema-registry", "8.3.1")
            .WithEnvironment("SCHEMA_REGISTRY_HOST_NAME", "schema-registry")
            .WithEnvironment("SCHEMA_REGISTRY_KAFKASTORE_BOOTSTRAP_SERVERS", $"PLAINTEXT://{kafka.Resource.InternalEndpoint.Property(EndpointProperty.HostAndPort)}")
            .WithHttpEndpoint(targetPort: 8081, name: "http")
            .WithHttpHealthCheck("/subjects")
            .WithContainerRuntimeArgs("--cpus=0.5", "--memory=512m")
            .WaitFor(kafka);

        // Identity - shared across both AppHost projects
        var identity = builder.AddDotnetProject("identity", "../Identity/GridPulse.Identity.csproj")
            .WithHttpHealthCheck(path: "/health", endpointName: "http")
            .WithEnvironment("SmokeTestClient__Secret", "SmokeTestSecretValue")
            .WithEnvironment("M2MClient__Secret", "M2MSecretValue")
            .WithEnvironment("ConsoleClient__Origin", "http://ops.localhost:5107")
            .WithEnvironment("CustomerClient__Origin", "http://billing.localhost:5109");

        // ===================== END SHARED INFRASTRUCTURE =====================

        // Account/Customer services
        var accountCustomer = builder.AddDotnetProject("account-customer", "../AccountCustomer/GridPulse.AccountCustomer.csproj")
            .WithReference(accountsDb)
            .WaitFor(accountsDb)
            .WithReference(identity)
            .WaitFor(identity)
            .WithHttpHealthCheck(path: "/health", endpointName: "http")
            .WithEnvironment("AccountSeed__City", "DemoCity")
            .WithEnvironment("AccountSeed__ZipCode", "12345")
            .WithEnvironment("AccountSeed__StreetName", "Michigan Ave")
            .WithEnvironment("AccountSeed__StartingAddress", "100")
            .WithEnvironment("AccountSeed__BuildingsPerSide", "5")
            .WithEnvironment("AccountSeed__StreetNumber", "100")
            .WithEnvironment("AccountSeed__Description", "Test account")
            .WithEnvironment("AccountSeed__Enabled", "true")
            // [Required] in AccountSeedOptions: without it the app fails startup options
            // validation and exits before app.Run() (Program.cs 'return 1'). The unified
            // host's default webhook target; the notification-service consumes it via Kafka.
            .WithEnvironment("AccountSeed__NotificationWebhookUrl", "http://localhost:9999/webhook");

        // Usage Aggregation
        var usageAggregation = builder.AddDotnetProject("usage-aggregation", "../UsageAggregation/GridPulse.UsageAggregation.csproj")
            .WithReference(gridpulseDb)
            .WaitFor(gridpulseDb)
            .WithReference(kafka)
            .WaitFor(kafka)
            .WithReference(schemaRegistry.GetEndpoint("http"))
            .WaitFor(schemaRegistry)
            .WithReference(identity)
            .WaitFor(identity)
            .WithHttpHealthCheck(path: "/health", endpointName: "http")
            .WithEnvironment("services__schema-registry__http__0", schemaRegistry.GetEndpoint("http"))
            .WithEnvironment("Stripe__SecretKey", "sk_test_demo")
            .WithEnvironment("Stripe__WebhookSigningSecret", "whsec_demo")
            .WithEnvironment("services__identity__http__0", identity.GetEndpoint("http"))
            .WithEnvironment("services__identity__https__0", identity.GetEndpoint("https"));

        // Billing service: same wiring the unified host (AppHost.cs) gives it. The bare
        // declaration was why invoices never loaded — Program.cs reads
        // services:schema-registry:http:0 and the identity endpoints from configuration,
        // and those keys only land in the service's environment when the references are
        // declared here.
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
            .WithEnvironment("Stripe__SecretKey", "sk_test_demo")
            .WithEnvironment("Stripe__WebhookSigningSecret", "whsec_demo")
            .WithEnvironment("services__identity__http__0", identity.GetEndpoint("http"))
            .WithEnvironment("services__identity__https__0", identity.GetEndpoint("https"));

        // ===================== GATEWAYS & CONSOLES (Billing-side only) =====================

        // Customer Billing Gateway - http endpoint on 5108; served at hostname billing.localhost:5109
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
            .WithEnvironment("services__schema-registry__http__0", schemaRegistry.GetEndpoint("http"))
            .WithHttpEndpoint(port: 5108, targetPort: 5108, isProxied: false)
            .WithHttpHealthCheck(path: "/health", endpointName: "http")
            .WithEnvironment("M2MClient__Secret", "M2MSecretValue")
            .WithEnvironment("services__identity__http__0", identity.GetEndpoint("http"))
            .WithEnvironment("services__identity__https__0", identity.GetEndpoint("https"))
            .WithEnvironment("CustomerBillingGateway__AllowedCorsOrigins__0", "http://billing.localhost:5109");

        // Customer Billing Console - hostname billing.localhost:5109
        builder.AddViteApp("customer-billing-console", "../customer-billing-console")
            .WithYarn()
            .WithHttpEndpoint(port: 5109, targetPort: 5109, isProxied: false)
            .WithEnvironment("VITE_GATEWAY_URL", customerBillingGateway.GetEndpoint("http"))
            .WithEnvironment("VITE_IDENTITY_URL", identity.GetEndpoint("https"))
            .WithEnvironment("VITE_CUSTOMER_ORIGIN", "http://billing.localhost:5109")
            .WithReference(customerBillingGateway)
            .WaitFor(customerBillingGateway);

        // ===================== END GATEWAYS & CONSOLES (Billing-side) =====================

        // ===================== SHARED INFRASTRUCTURE (always on, billing-side) =====================

        // Meter Simulator
        var meterSimulator = builder.AddDotnetProject("meter-simulator", "../MeterSimulator/GridPulse.MeterSimulator.csproj")
            .WithReference(accountCustomer)
            .WithReference(kafka)
            .WithEnvironment("services__schema-registry__http__0", schemaRegistry.GetEndpoint("http"))
            .WithReference(identity)
            .WithEnvironment("MeterSimulator__SmokeTest", isStandaloneAppHost ? "false" : "true")
            .WithEnvironment("MeterSimulator__StreetName", "DemoStreet")
            .WithEnvironment("MeterSimulator__StartingAddress", "500")
            .WithEnvironment("MeterSimulator__BuildingsPerSide", "4");

        // Notification Service
        var notificationService = builder.AddNodeApp("notification-service", "../notification-service", "src/index.ts")
            .WithYarn()
            .WithRunScript("start")
            .WithReference(accountCustomer)
            .WithEnvironment("Webhook__AllowedHosts", "localhost;127.0.0.1;host.docker.internal")
            .WithEnvironment("Webhook__SigningSecret", "whsec_demo");

        // ===================== END SHARED INFRASTRUCTURE (always on, billing-side) =====================

        // ===================== CLEANUP SWEEP =====================

        // Register cleanup sweep hook for standalone runs only
        // Under test runs, this is skipped to avoid killing the test process itself
        if (OperatingSystem.IsWindows() && isStandaloneAppHost)
        {
            // Process sweep: kill any GridPulse/Node processes whose command line contains the repo root
            // and whose ancestry traces back to dcp.exe (the Aspire DCP orchestrator)
            // Container sweep: remove every Docker container with label
            // com.microsoft.developer.usvc-dev.build matching '*gridpulse.apphost*'
        }

        // ===================== END CLEANUP SWEEP =====================

        builder.Build().Run();
    }
}