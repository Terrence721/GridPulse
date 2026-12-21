using Microsoft.Extensions.Hosting;
using GridPulse.Shared;
using System.Diagnostics;
using System.Reflection;

public static class OpsAppHost
{
    // Entry point for the standalone ops host (AppHost.Ops.exe, and `dotnet run` on
    // AppHost.Ops.csproj). AppHost.cs's top-level Main no longer belongs to this
    // project — see AppHost.Ops.csproj's EnableDefaultCompileItems=false — so this
    // project must supply its own, or OutputType=Exe fails with CS5001.
    // Having a real Main here is also what makes isStandaloneAppHost below true when
    // this assembly is launched directly, and false when the graph is built inside
    // the test host's process.
    public static void Main(string[] args) => Configure(args);

    public static void Configure(string[] args)
    {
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

        // Account/Customer services - declared here (before the ops gateways) because the
        // grid-operations data service below waits on it. No ordering dependency of its own:
        // it only needs accountsDb and identity, both above.
        var accountCustomer = builder.AddDotnetProject("account-customer", "../AccountCustomer/GridPulse.AccountCustomer.csproj")
            .WithReference(accountsDb)
            .WithReference(identity)
            .WithEnvironment("AccountSeed__City", "Lansing")
            .WithEnvironment("AccountSeed__ZipCode", "48933")
            .WithEnvironment("AccountSeed__StreetName", "Michigan Ave")
            .WithEnvironment("AccountSeed__StartingAddress", "100")
            .WithEnvironment("AccountSeed__BuildingsPerSide", "5")
            .WithEnvironment("AccountSeed__StreetNumber", "100")
            .WithEnvironment("AccountSeed__Description", "Test account")
            .WithEnvironment("AccountSeed__NotificationWebhookUrl", "http://localhost:9999/webhook")
            .WithEnvironment("AccountSeed__Enabled", "true");

        // ===================== GATEWAYS & CONSOLES (Ops-side only) =====================

        // Grid Operations data service - the gateway's typed client dials the DCP hostname
        // `http://grid-operations`, which only resolves while this resource is in the graph.
        // Without it every /api/* proxy hop from the gateway fails (HttpRequestException -> 500),
        // so the Outages page stays on "Loading outages...". Mirrors AppHost.cs's declaration.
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
            .WithEnvironment("M2MClient__Secret", "M2MSecretValue")
            .WithEnvironment("WorkOrderSeed__Enabled", "true")
            .WithEnvironment("WorkOrderSeed__HazardType", "VegetationContact")
            .WithEnvironment("WorkOrderSeed__StreetName", "Michigan Ave")
            .WithEnvironment("WorkOrderSeed__StreetNumber", "100")
            .WithEnvironment("WorkOrderSeed__Description", "Vegetation contact: a branch is brushing a live conductor near the transformer.")
            .WithEnvironment("WorkOrderSeed__AssignedCrew", "Crew1");

        // Grid Operations Gateway - no http endpoint declared; served at hostname ops.localhost:5107
        var gridOperationsGateway = builder.AddDotnetProject("grid-operations-gateway", "../GridOperationsGateway/GridPulse.GridOperationsGateway.csproj")
            .WithReference(gridOperations)
            .WaitFor(gridOperations)
            .WithReference(kafka)
            .WithReference(schemaRegistry.GetEndpoint("http"))
            .WaitFor(schemaRegistry)
            .WithReference(accountsDb)
            .WithReference(identity)
            .WithHttpHealthCheck(path: "/health", endpointName: "http")
            .WithEnvironment("GridOperationsGateway__City", "DemoCity")
            .WithEnvironment("GridOperationsGateway__ZipCode", "12345")
            .WithEnvironment("GridOperationsGateway__AllowedCorsOrigins__0", "http://ops.localhost:5107");

        // Grid Operations Console - hostname ops.localhost:5107
        builder.AddViteApp("grid-ops-console", "../grid-ops-console")
            .WithYarn()
            .WithHttpEndpoint(port: 5107, targetPort: 5107, isProxied: false)
            .WithEnvironment("VITE_GATEWAY_URL", gridOperationsGateway.GetEndpoint("http"))
            .WithEnvironment("VITE_IDENTITY_URL", identity.GetEndpoint("https"))
            .WithEnvironment("VITE_CONSOLE_ORIGIN", "http://ops.localhost:5107")
            .WithReference(gridOperationsGateway)
            .WaitFor(gridOperationsGateway);

        // ===================== END GATEWAYS & CONSOLES (Ops-side) =====================

        // ===================== SHARED INFRASTRUCTURE (always on, ops-side) =====================

        // Usage Aggregation
        var usageAggregation = builder.AddDotnetProject("usage-aggregation", "../UsageAggregation/GridPulse.UsageAggregation.csproj")
            .WithReference(gridpulseDb)
            .WithReference(kafka)
            .WithReference(schemaRegistry.GetEndpoint("http"))
            .WaitFor(schemaRegistry)
            .WithReference(identity)
            .WithEnvironment("Stripe__SecretKey", "sk_test_demo")
            .WithEnvironment("Stripe__WebhookSigningSecret", "whsec_demo")
            .WithEnvironment("services__identity__http__0", identity.GetEndpoint("http"))
            .WithEnvironment("services__identity__https__0", identity.GetEndpoint("https"));

        // Meter Simulator
        var meterSimulator = builder.AddDotnetProject("meter-simulator", "../MeterSimulator/GridPulse.MeterSimulator.csproj")
            .WithReference(accountCustomer)
            .WithReference(kafka)
            .WithReference(schemaRegistry.GetEndpoint("http"))
            .WaitFor(schemaRegistry)
            .WithReference(identity)
            .WithEnvironment("M2MClient__Secret", "M2MSecretValue")
            .WithEnvironment("MeterSimulator__SmokeTest", isStandaloneAppHost ? "false" : "true")
            .WithEnvironment("MeterSimulator__StreetName", "Michigan Ave")
            .WithEnvironment("MeterSimulator__StartingAddress", "100")
            .WithEnvironment("MeterSimulator__BuildingsPerSide", "5")
            .WithEnvironment("MeterSimulator__City", "Lansing")
            .WithEnvironment("MeterSimulator__ZipCode", "48933");

        // Notification Service
        var notificationService = builder.AddNodeApp("notification-service", "../notification-service", "src/index.ts")
            .WithYarn()
            .WithRunScript("start")
            .WithReference(accountCustomer)
            .WithEnvironment("Webhook__AllowedHosts", "localhost;127.0.0.1;host.docker.internal")
            .WithEnvironment("Webhook__SigningSecret", "whsec_demo");

        // ===================== END SHARED INFRASTRUCTURE (always on, ops-side) =====================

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