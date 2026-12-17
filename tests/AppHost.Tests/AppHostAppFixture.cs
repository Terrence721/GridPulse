using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using GridPulse.Shared;

namespace GridPulse.AppHost.Tests;

/// <summary>
/// Unused collection definition that previously bootstrapped the full Aspire graph
/// (DCP + Docker) for every test in <c>tests/AppHost.Tests</c>. All test assertions
/// have been moved to fixture-independent checks or the Playwright e2e suite under
/// <c>e2e/</c>. Kept only in case the collection is re-introduced, but currently
/// maintained-free to avoid the overhead of stood-up Docker compose on every test run.
/// </summary>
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
    private static readonly int ReadyTimeoutSeconds = 300;
    private static readonly int TeardownTimeoutSeconds = 120;

    /// <summary>
    /// Races <paramref name="waitTask"/> against a <paramref name="timeoutSeconds"/> delay and
    /// throws a <see cref="TimeoutException"/> that names the resource and state when the delay
    /// wins. If the wait's own cancellation fires at the same instant as the delay, the resulting
    /// "operation was canceled" is normalized to the same <see cref="TimeoutException"/>. This
    /// turns a resource that never reports the expected state into a fast, actionable failure
    /// instead of letting the test host run to the CI step's 60-minute timeout — which is what
    /// produced the "health checks 200 but the command never finished" symptom.
    /// </summary>
    private static async Task WaitForWithinAsync(Task waitTask, int timeoutSeconds, string what)
    {
        var completed = await Task.WhenAny(waitTask, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds)));
        if (completed != waitTask)
        {
            throw TimeoutFor(timeoutSeconds, what);
        }

        if (waitTask.IsCanceled)
        {
            throw TimeoutFor(timeoutSeconds, what);
        }

        await waitTask; // propagate success/failure
    }

    private static TimeoutException TimeoutFor(int timeoutSeconds, string what)
    {
        return new TimeoutException(
            $"Timed out after {timeoutSeconds}s waiting for {what}. Inspect the DCP orchestrator " +
            "logs above for that resource's process/container output.");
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
        // A service that never becomes healthy throws a diagnostic naming it, instead
        // of silently skipping on to the next bring-up step.
        foreach (var resource in new[]
        {
            "schema-registry",
            "account-customer",
            "identity",
            "usage-aggregation",
            "billing",
            "grid-operations",
            "grid-operations-gateway",
            "customer-billing-gateway"
        })
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(HealthCheckTimeoutSeconds));
            await WaitForWithinAsync(
                _app.ResourceNotifications.WaitForResourceHealthyAsync(resource, cts.Token),
                HealthCheckTimeoutSeconds,
                $"resource '{resource}' to become healthy");
        }

        // ── Wait Ready on services without health checks ────────────────────────
        // meter-simulator, notification-service, grid-ops-console and
        // customer-billing-console have no /health, so we wait for their "Ready"
        // operational state instead. postgres/kafka report no state at all and are
        // deliberately not waited on. Bounded for the same reason as the healthy
        // wait above: a resource that never reports Ready
        // (e.g. a WithYarn node app that fails to install or start under DCP) must
        // fail with a diagnostic naming it, not hang the fixture — and therefore the
        // whole CI step — until the step's 60-minute timeout.
        foreach (var resource in new[]
        {
            "meter-simulator",
            "notification-service",
            "grid-ops-console",
            "customer-billing-console"
        })
        {
            await WaitForWithinAsync(
                _app.ResourceNotifications.WaitForResourceAsync(resource, ["Ready"], CancellationToken.None),
                ReadyTimeoutSeconds,
                $"resource '{resource}' to reach 'Ready'");
        }

        // ── Capture infrastructure endpoints ─────────────────────────────────────
        // GetConnectionStringAsync (rather than GetEndpoint) is used for Kafka because
        // the KAFKA_ADVERTISED_LISTENERS env var set in AppHost.cs makes the Kafka
        // container advertise an address reachable from the other containers, and the
        // connection string resolves to that address.
        KafkaBootstrapServers = (await _app.GetConnectionStringAsync("kafka", CancellationToken.None))
            ?? throw new InvalidOperationException("Kafka connection string not available.");

        SchemaRegistryUrl = _app.GetEndpoint("schema-registry", "http")?.ToString()
            ?? throw new InvalidOperationException("Schema registry endpoint not available.");

        IdentityEndpoint = _app.GetEndpoint("identity", "http")?.ToString()
            ?? throw new InvalidOperationException("Identity endpoint not available.");

        GatewayEndpoint = _app.GetEndpoint("grid-operations-gateway", "http")?.ToString()
            ?? throw new InvalidOperationException("Grid operations gateway endpoint not available.");

        _accountCustomerClient = _app.CreateHttpClient("account-customer");

        // ── Fetch the smoke-test token via the plain client-credentials endpoint ─
        // The AppHost provisions "grid-ops-console-smoke-test" (client_credentials, scope
        // grid-ops-api, secret from SmokeTestClient__Secret, default "smoke-test-client-secret").
        // No IdentityModel package is referenced from the test project, so this is a plain
        // form-encoded POST to /connect/token.
        // Bounded: a hung identity endpoint must not turn the token dance into an
        // unbounded await.
        using var tokenClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var tokenResponse = await tokenClient.PostAsync(
            $"{IdentityEndpoint}/connect/token",
            new System.Net.Http.FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = SmokeTestClientId,
                ["client_secret"] = Environment.GetEnvironmentVariable("SmokeTestClient__Secret")
                                     ?? SecretPlaceholders.IdentitySmokeTestClientSecret,
                ["scope"] = SmokeTestApiScope
            }),
            CancellationToken.None);

        tokenResponse.EnsureSuccessStatusCode();
        using var tokenDocument = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync(CancellationToken.None));
        SmokeToken = tokenDocument.RootElement.GetProperty("access_token").GetString()
            ?? throw new InvalidOperationException("Identity did not return an access token.");
    }

    public async ValueTask DisposeAsync()
    {
        _accountCustomerClient?.Dispose();
        _accountCustomerClient = null;

        if (_app is null)
        {
            return;
        }

        var app = _app;
        _app = null;
        var teardown = app.DisposeAsync().AsTask();

        // Bounded teardown: DCP shutdown can stall on a resource that refuses to stop
        // (e.g. a stuck node process under WithYarn). Abandon it rather than hold the
        // test host open — this unbounded await is the second way the suite could run
        // to the CI step's 60-minute timeout. Orphaned child processes are reaped when
        // the runner tears down the agent.
        if (await Task.WhenAny(teardown, Task.Delay(TimeSpan.FromSeconds(TeardownTimeoutSeconds))) != teardown)
        {
            Console.Error.WriteLine(
                $"[AppHostAppFixture] DCP teardown did not finish within {TeardownTimeoutSeconds}s; " +
                "abandoning it so the test host can exit.");
        }
    }
}
