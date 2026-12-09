using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;

namespace GridPulse.AppHost.Tests;

/// <summary>
/// One shared Aspire app per "AppHost" collection. xunit v3 (no runner.json in this repo →
/// default parallelization is on, but facts within a single collection run serially), so every
/// fact that needs the full distributed app lives in this collection and gets the fixture
/// constructor-injected. The fixture boots the app once and tears it down once.
/// </summary>
[CollectionDefinition("AppHost")]
public sealed class AppHostCollection : ICollectionFixture<AppHostAppFixture>
{
}

/// <summary>
/// Shared fixture that boots the entire GridPulse Aspire distributed app for E2E integration tests.
/// - Creates, starts, and awaits healthy/ready state on all resources.
/// - Exposes helper properties for each downstream client (HTTP, Kafka, schema registry, identity, gateway).
/// - Fetches a client-credentials token for the pre-provisioned "grid-ops-console-smoke-test" client
///   so every test can exercise the identity → grid-ops-api flow without duplicating the token dance.
/// </summary>
public sealed class AppHostAppFixture : IAsyncLifetime, IAsyncDisposable
{
    private static readonly int HealthCheckTimeoutSeconds = 180;

    private static CancellationTokenSource CreateTimeoutCts()
    {
        var cts = new CancellationTokenSource();
        var timeoutTask = Task.Delay(TimeSpan.FromSeconds(HealthCheckTimeoutSeconds)).ContinueWith(_ => cts.Cancel());
        return cts;
    }

    private static readonly string SmokeTestClientId = "grid-ops-console-smoke-test";
    private static readonly string SmokeTestApiScope = "grid-ops-api";

    private DistributedApplication? _app;
    private HttpClient? _accountCustomerClient;

    // ── Public surface for test authors ──────────────────────────────────────────
    public DistributedApplication App => _app ?? throw new InvalidOperationException("App host not started.");
    public HttpClient AccountCustomerClient => _accountCustomerClient ?? throw new InvalidOperationException("App host not started.");
    public string KafkaBootstrapServers { get; private set; } = default!;
    public string SchemaRegistryUrl { get; private set; } = default!;
    public string IdentityEndpoint { get; private set; } = default!;
    public string GatewayEndpoint { get; private set; } = default!;

    /// <summary>
    /// The registered resource builders, exposed so tests can assert how the AppHost's
    /// test-host vs. standalone branch configured them (e.g. the meter-simulator SmokeTest
    /// flag, the absence of data volumes under test hosting).
    /// </summary>
    public IResourceCollection Resources { get; private set; } = default!;

    /// <summary>
    /// The execution context the fixture's app host was built under (IsTestMode), needed to
    /// evaluate the resource environment callbacks that the AppHost attached to its resources.
    /// </summary>
    public DistributedApplicationExecutionContext ExecutionContext { get; private set; } = default!;

    /// <summary>
    /// Bearer token from the smoke-test client-credentials client. The token carries
    /// <c>client_id</c> but no <c>role</c> claim, so on the gateway <c>/api/outages</c> and
    /// <c>/api/me</c> return 200 while <c>/api/work-orders</c> (dispatcher role) returns 403.
    /// </summary>
    public string SmokeToken { get; private set; } = default!;

    // ── IAsyncLifetime / IAsyncDisposable (xunit v3) ────────────────────────────

    public async ValueTask InitializeAsync()
    {
        var appHostBuilder = await DistributedApplicationTestingBuilder
            .CreateAsync<Projects.GridPulse_AppHost>(CancellationToken.None);

        _app = await appHostBuilder.BuildAsync(CancellationToken.None);
        Resources = appHostBuilder.Resources;
        ExecutionContext = appHostBuilder.ExecutionContext;
        await _app.StartAsync(CancellationToken.None);

        // ── Wait healthy on the dotnet services that expose /health ──────────────
        foreach (var resource in new[]
        {
            "schema-registry",
            "account-customer",
            "identity",
            "usage-aggregation",
            "billing",
            "grid-operations",
            "grid-operations-gateway"
        })
        {
            var cts = CreateTimeoutCts();
            var waitTask = _app.ResourceNotifications
                .WaitForResourceHealthyAsync(resource, cts.Token);
            var completed = await Task.WhenAny(waitTask, Task.Delay(TimeSpan.FromSeconds(HealthCheckTimeoutSeconds)));
            if (completed == waitTask)
            {
                await waitTask; // propagate success/failure
            }
        }

        // ── Wait Ready on services without health checks ────────────────────────
        // meter-simulator, notification-service, grid-ops-console have no /health,
        // so we wait for their "Ready" operational state instead. postgres/kafka
        // report no state at all and are deliberately not waited on.
        foreach (var resource in new[]
        {
            "meter-simulator",
            "notification-service",
            "grid-ops-console"
        })
        {
            await _app.ResourceNotifications
                .WaitForResourceAsync(resource, new[] { "Ready" }, CancellationToken.None);
        }

        // ── Capture infrastructure endpoints ─────────────────────────────────────
        KafkaBootstrapServers = (await _app.GetConnectionStringAsync("kafka", CancellationToken.None))
            ?? throw new InvalidOperationException("Kafka connection string not available.");

        SchemaRegistryUrl = _app.GetEndpoint("schema-registry", "http")?.ToString()
            ?? throw new InvalidOperationException("Schema registry endpoint not available.");

        IdentityEndpoint = _app.GetEndpoint("identity", "http")?.ToString()
            ?? throw new InvalidOperationException("Identity endpoint not available.");

        GatewayEndpoint = _app.GetEndpoint("grid-operations-gateway", "http")?.ToString()
            ?? throw new InvalidOperationException("Grid operations gateway endpoint not available.");

        // Use GetConnectionStringAsync like the original code — the KAFKA_ADVERTISED_LISTENERS
        // env var added in AppHost.cs ensures the Kafka container advertises its address
        // correctly for cross-container communication, so GetConnectionStringAsync("kafka")
        // will resolve to the right address even from inside Docker containers.
        KafkaBootstrapServers = (await _app.GetConnectionStringAsync("kafka", CancellationToken.None))
            ?? throw new InvalidOperationException("Kafka connection string not available.");

        _accountCustomerClient = _app.CreateHttpClient("account-customer");

        // ── Fetch the smoke-test token via the plain client-credentials endpoint ─
        // The AppHost provisions "grid-ops-console-smoke-test" (client_credentials, scope
        // grid-ops-api, secret from SmokeTestClient__Secret, default "smoke-test-client-secret").
        // No IdentityModel package is referenced from the test project, so this is a plain
        // form-encoded POST to /connect/token.
        using var tokenClient = new HttpClient();
        var tokenResponse = await tokenClient.PostAsync(
            $"{IdentityEndpoint}/connect/token",
            new System.Net.Http.FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = SmokeTestClientId,
                ["client_secret"] = Environment.GetEnvironmentVariable("SmokeTestClient__Secret")
                                     ?? "smoke-test-client-secret",
                ["scope"] = SmokeTestApiScope
            }),
            CancellationToken.None);

        tokenResponse.EnsureSuccessStatusCode();
        using var tokenDocument = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync(CancellationToken.None));
        SmokeToken = tokenDocument.RootElement.GetProperty("access_token").GetString()
            ?? throw new InvalidOperationException("Identity did not return an access token.");
    }

    public ValueTask DisposeAsync()
    {
        if (_accountCustomerClient is not null)
        {
            _accountCustomerClient.Dispose();
            _accountCustomerClient = null;
        }

        if (_app is not null)
        {
            var dispose = _app.DisposeAsync();
            _app = null;
            return dispose;
        }

        return ValueTask.CompletedTask;
    }
}
