using GridPulse.Identity;
using GridPulse.Shared;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.AddValidatedOptions<SmokeTestClientOptions>(SmokeTestClientOptions.SectionName);

var app = builder
    .ConfigureServices()
    .ConfigurePipeline();

if (!app.Services.TryValidateStartupOptions<SmokeTestClientOptions>())
{
    return 1;
}

if (!builder.Environment.IsDevelopment())
{
    // The gate above proved the secret is present; this one proves it is not still the
    // placeholder the AppHost's identity-smoke-test-client-secret AddParameter default falls
    // back to - single-sourced in GridPulse.Shared.SecretPlaceholders. Outside Development,
    // reaching this point with it means the operator never overrode it (user-secrets or
    // --params-file locally; a vault or platform secret store in a deployment), and a smoke
    // client whose secret is committed in the repo must not start.
    var smokeTestClient = app.Services.TryGetValidatedStartupOptions<SmokeTestClientOptions>();
    if (smokeTestClient is not null
        && string.Equals(smokeTestClient.Secret, SecretPlaceholders.IdentitySmokeTestClientSecret, StringComparison.Ordinal))
    {
        Console.Error.WriteLine(
            "Startup refused: Identity is running on the committed smoke-test client-secret " +
            "placeholder. Override the AppHost's identity-smoke-test-client-secret (user-secrets " +
            "or --params-file locally; a vault or platform secret store in a deployment) so " +
            "SmokeTestClient:Secret carries a real secret, then restart.");
        return 1;
    }

    // M2MClient:Secret gets the same gate, but the check is conditional in the other direction
    // because the key is optional by design: Config.cs appends the grid-ops-m2m client only when
    // the key is present, and the test hosts plus standalone launches depend on that absent-state.
    // So an absent key stays the normal two-client startup, and only a *present* key that still
    // carries the placeholder is refused. This matters more than the smoke gate: grid-ops-m2m is
    // the credential MeterSimulator and GridOperations actually present to mint tokens against a
    // running system, so a deployment left on the committed value is running on a public secret.
    var m2mSecret = builder.Configuration["M2MClient:Secret"];
    if (!string.IsNullOrEmpty(m2mSecret)
        && string.Equals(m2mSecret, SecretPlaceholders.IdentityM2MClientSecret, StringComparison.Ordinal))
    {
        Console.Error.WriteLine(
            "Startup refused: Identity is running on the committed M2M client-secret placeholder. " +
            "Override the AppHost's m2m-client-secret (user-secrets or --params-file locally; a " +
            "vault or platform secret store in a deployment) so M2MClient:Secret carries a real " +
            "secret, then restart. Leaving M2MClient:Secret unset instead keeps the two-client " +
            "set and disables the M2M callers entirely.");
        return 1;
    }
}

app.MapDefaultEndpoints();
app.Run();
return 0;

// Required so WebApplicationFactory<Program> can host the app in tests: top-level statements
// only generate an internal Program class, which the test project cannot reference without this.
public partial class Program;