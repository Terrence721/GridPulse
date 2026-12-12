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
}

app.MapDefaultEndpoints();
app.Run();
return 0;

// Required so WebApplicationFactory<Program> can host the app in tests: top-level statements
// only generate an internal Program class, which the test project cannot reference without this.
public partial class Program;