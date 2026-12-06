using GridPulse.Identity;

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

app.MapDefaultEndpoints();
app.Run();
return 0;

// Required so WebApplicationFactory<Program> can host the app in tests: top-level statements
// only generate an internal Program class, which the test project cannot reference without this.
public partial class Program;