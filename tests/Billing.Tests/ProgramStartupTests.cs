using System.Diagnostics;
using Confluent.SchemaRegistry;
using GridPulse.Billing;
using GridPulse.Shared;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Stripe;

namespace GridPulse.Billing.Tests;

// Billing's startup behaviour, covered from two sides - the same split UsageAggregation uses.
//
// The process-launch class below runs Program.cs's startup gates, which sit after builder.Build() and
// end the process with a value that can be asserted:
//
//   L83  TryValidateStartupOptions<BillingOptions>()   -> return 1
//   L88  TryValidateStartupOptions<StripeOptions>()    -> return 1
//   L93  Placeholder-secrets refusal (non-Development, Stripe values still
//        SecretPlaceholders)                             -> return 1
//   L116 GetRequiredService<BillingDbContext>() / Migrate()
//
// A WebApplicationFactory host never gets that far: reaching the gates means starting the host, and the
// host start resolves the Kafka consumer first, so a startup fault there surfaces as an exception from
// the container rather than an exit code. Launching the built dll runs the entry point end to end.
//
// The class after it covers the piece the launched process cannot show. Program.cs's schema-registry
// guard is a lazily-constructed singleton, and the DbContext scope at L92 fails before anything resolves
// it - so the guard is asserted in-process, against a control host that has the key and starts cleanly.
public sealed class ProgramStartupTests
{
    // The application's own dll, copied next to this assembly's by the project reference, along with its
    // appsettings.json - which the single-field tests below depend on for valid values.
    private static string AppDll => Path.Combine(AppContext.BaseDirectory, "GridPulse.Billing.dll");

    // BillingTestWebApplicationFactory publishes these four keys into the process environment from its
    // static constructor, and ProcessStartInfo inherits the parent environment. A launched app would then
    // read infrastructure no test actually provides - including the two Stripe secrets, which is what
    // would let it walk straight through the Stripe gate - so every launch takes them back out first and
    // adds only what that test means to configure. (The factory also sets ASPNETCORE_ENVIRONMENT to
    // Testing; Launch below overwrites it, so it needs no entry here.)
    private static readonly string[] LeakedKeys =
    [
        "services__schema-registry__http__0",
        "ConnectionStrings__kafka",
        "Stripe__SecretKey",
        "Stripe__WebhookSigningSecret",
        "ConnectionStrings__gridpulsedb"
    ];

    // appsettings.json ships Billing:PaymentTermsDays = 30. Zeroing it here makes this the only failure
    // the gate reports, which is also what proves the shipped configuration clears the gate: had it not,
    // the output would name more than this one field.
    [Fact]
    public async Task ANonPositivePaymentTermsDays_ExitsWithCodeOneNamingThatField()
    {
        var result = await Launch(new Dictionary<string, string>
        {
            ["Billing__PaymentTermsDays"] = "0"
        });

        Assert.Equal(1, result.ExitCode);

        // TryGetValidatedStartupOptions writes each failure straight to standard error, one line per
        // attribute, before anything reaches the database. Each attribute carries its own ErrorMessage,
        // so match those sentences rather than the prefix the failures share.
        Assert.Contains("DataAnnotation validation failed", result.AllOutput);
        Assert.Contains("PaymentTermsDays must be set to a positive number of days.", result.AllOutput);
        Assert.DoesNotContain("DefaultRatePlanType must be set", result.AllOutput);
    }

    [Fact]
    public async Task AnEmptyDefaultRatePlanType_ExitsWithCodeOneNamingThatField()
    {
        var result = await Launch(new Dictionary<string, string>
        {
            ["Billing__DefaultRatePlanType"] = ""
        });

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("DefaultRatePlanType must be set (\"Flat\", \"Tiered\", or \"TimeOfUse\").", result.AllOutput);
        Assert.DoesNotContain("PaymentTermsDays must be set", result.AllOutput);
    }

    // The two gates run Billing first, Stripe second. With both broken, only Billing is reported - the
    // process never reaches the Stripe gate. Worth pinning: an operator who fixes the Stripe section and
    // restarts still sees a failure, but it is a different one, and which section is at fault has to stay
    // legible from the output.
    [Fact]
    public async Task BillingAndStripeOptionsBothInvalid_ReportsOnlyTheBillingGateItReachedFirst()
    {
        var result = await Launch(new Dictionary<string, string>
        {
            ["Billing__PaymentTermsDays"] = "0"
            // The Stripe keys are already removed from the environment, so SecretKey and
            // WebhookSigningSecret are missing as well - and still unreported.
        });

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("PaymentTermsDays must be set to a positive number of days.", result.AllOutput);
        Assert.DoesNotContain("SecretKey must be set", result.AllOutput);
        Assert.DoesNotContain("WebhookSigningSecret must be set", result.AllOutput);
    }

    // Stripe is the gate that actually bites in a fresh checkout: appsettings.json supplies
    // SuccessUrl/CancelUrl/Currency but deliberately ships neither secret. Supplying valid Billing values
    // (left to appsettings.json) and no Stripe secrets reports both required strings and nothing else.
    [Fact]
    public async Task MissingStripeSecrets_ExitsWithCodeOneNamingBothRequiredKeys()
    {
        var result = await Launch(new Dictionary<string, string>());

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("SecretKey must be set (a Stripe test-mode secret key, sk_test_...).", result.AllOutput);
        Assert.Contains("WebhookSigningSecret must be set (from `stripe listen --print-secret`).", result.AllOutput);

        // The three Stripe values appsettings.json does supply are absent from the report, so the gate
        // names exactly what is missing rather than the whole section.
        Assert.DoesNotContain("SuccessUrl must be set", result.AllOutput);
        Assert.DoesNotContain("CancelUrl must be set", result.AllOutput);
        Assert.DoesNotContain("Currency must be set", result.AllOutput);
    }

    // One Stripe field empty while both secrets are present. The two secrets are what lets the process
    // get past the point the previous test stopped at, so this is the case that shows the gate reports a
    // single field rather than the whole required set.
    [Fact]
    public async Task AnEmptyStripeCurrency_ExitsWithCodeOneNamingOnlyThatField()
    {
        var result = await Launch(new Dictionary<string, string>
        {
            ["Stripe__SecretKey"] = "sk_test_startup_gate",
            ["Stripe__WebhookSigningSecret"] = "whsec_startup_gate",
            ["Stripe__Currency"] = ""
        });

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Currency must be set (a lowercase ISO 4217 code, e.g. \"usd\").", result.AllOutput);
        Assert.DoesNotContain("SecretKey must be set", result.AllOutput);
        Assert.DoesNotContain("WebhookSigningSecret must be set", result.AllOutput);
        Assert.DoesNotContain("PaymentTermsDays must be set", result.AllOutput);
    }

    // Options valid, so both gates let the app through to the database scope - and the connection string
    // is not there. Asserted as "not zero" rather than a specific code on purpose: an unhandled exception
    // exits 0xE0434352 on Windows and something else on Linux, which is where CI runs. What is pinned is
    // that startup fails, that it names the key an operator would have to fill in, and - because the
    // failure is a database one rather than an options one - that the options gates were passed.
    [Fact]
    public async Task AMissingDatabaseConnectionString_FailsStartupAndNamesTheConnectionKey()
    {
        var result = await Launch(new Dictionary<string, string>
        {
            // Both secrets supplied so the Stripe gate is passed and the app reaches the DbContext scope.
            ["Stripe__SecretKey"] = "sk_test_startup_gate",
            ["Stripe__WebhookSigningSecret"] = "whsec_startup_gate",
            ["ConnectionStrings__kafka"] = "localhost:9092",
            ["services__schema-registry__http__0"] = "http://localhost:8081"
        });

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("ConnectionString is missing", result.AllOutput);
        Assert.Contains("gridpulsedb", result.AllOutput);

        // The failure is the database, not the gates: a run that had stopped at an options gate would have
        // exited 1 and named an option instead.
        Assert.DoesNotContain("DataAnnotation validation failed", result.AllOutput);
    }

    // The options gate above proves the Stripe values are *present*; this one proves they are not still the
    // placeholders the AppHost's secret AddParameter defaults ship. Launch in Production with exactly
    // those committed values: both options gates pass, the placeholder refusal fires, and the message
    // names the override remedy an operator has to act on.
    [Fact]
    public async Task ProductionStart_OnTheCommittedStripePlaceholders_RefusesToStart()
    {
        var result = await Launch(new Dictionary<string, string>
        {
            ["Stripe__SecretKey"] = SecretPlaceholders.StripeSecretKey,
            ["Stripe__WebhookSigningSecret"] = SecretPlaceholders.StripeWebhookSigningSecret
        });

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Startup refused: Billing is running on the committed Stripe placeholder values.", result.AllOutput);
    }

    private static async Task<LaunchResult> Launch(Dictionary<string, string> config, int timeoutMs = 120_000)
    {
        if (!System.IO.File.Exists(AppDll))
        {
            Assert.Fail($"Expected the application to have been built at {AppDll}.");
        }

        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add(AppDll);

        // Production, so the app reads the same appsettings.json a deployment would rather than a
        // Development overlay; Warning, so ordinary startup logging cannot be mistaken for the failure
        // being asserted on.
        psi.Environment["DOTNET_ENVIRONMENT"] = "Production";
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        psi.Environment["Logging__LogLevel__Default"] = "Warning";

        foreach (var key in LeakedKeys)
        {
            psi.Environment.Remove(key);
        }

        foreach (var (key, value) in config)
        {
            psi.Environment[key] = value;
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {AppDll}.");

        // Drained before waiting on exit: both streams fill a fixed pipe buffer, and an app that prints a
        // long stack trace would block on writing once it is full while this side waited.
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        var exitTask = process.WaitForExitAsync(TestContext.Current.CancellationToken);
        if (await Task.WhenAny(exitTask, Task.Delay(timeoutMs, TestContext.Current.CancellationToken)) != exitTask)
        {
            TryKill(process);
            Assert.Fail($"GridPulse.Billing did not exit within {timeoutMs / 1000}s. stderr so far:\n{Text(stderrTask)}");
        }

        await exitTask;
        return new LaunchResult(process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // The process is on its way out either way; a kill that loses the race is not a test failure.
        }
    }

    private static string Text(Task<string> readTask) =>
        readTask.IsCompletedSuccessfully ? readTask.Result : "(stream not finished)";

    // The two streams kept apart so a failure can point at one, plus joined: which one a startup failure
    // lands on depends on whether it came from Console.Error, the logger, or the runtime's
    // unhandled-exception report.
    private sealed record LaunchResult(int ExitCode, string StandardOutput, string StandardError)
    {
        public string AllOutput => StandardOutput + "\n" + StandardError;
    }
}

// Program.cs's schema-registry guard and the service graph it registers, both read through the test host.
// Each host here clears the configuration sources and supplies its own settings, because the guard only
// fires when nothing at all provides the key - and the endpoints class leaks that key into the process
// environment, where AddEnvironmentVariables would otherwise hand it back.
public sealed class ProgramConfigurationTests
{
    // Valid Billing and Stripe values are supplied here as well. ValidateOnStart runs during the host
    // start, so a host left without appsettings.json would fail on its options - and a failure that names
    // the options would be a different bug from the one this class is about.
    private static WebApplicationFactory<Program> HostWith(bool schemaRegistryConfigured) =>
        new BillingTestWebApplicationFactory().WithWebHostBuilder(builder => builder
            .ConfigureAppConfiguration((_, config) =>
            {
                config.Sources.Clear();
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:kafka"] = "localhost:9092",
                    ["Logging:LogLevel:Default"] = "None",
                    ["Billing:DefaultRatePlanType"] = "Flat",
                    ["Billing:PaymentTermsDays"] = "30",
                    ["Stripe:SecretKey"] = "sk_test_host_config",
                    ["Stripe:WebhookSigningSecret"] = "whsec_host_config",
                    ["Stripe:SuccessUrl"] = "http://localhost:5102/checkout/success",
                    ["Stripe:CancelUrl"] = "http://localhost:5102/checkout/cancelled",
                    ["Stripe:Currency"] = "usd",
                    ["services:schema-registry:http:0"] = schemaRegistryConfigured ? "http://localhost:8081" : null
                });
            }));

    [Fact]
    public void AMissingSchemaRegistryEndpoint_ThrowsTheNamedGuard()
    {
        Func<IServiceProvider, object>? registryFactory = null;
        using var host = HostWith(schemaRegistryConfigured: false).WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                var descriptor = services.Single(d => d.ServiceType == typeof(ISchemaRegistryClient));
                registryFactory = descriptor.ImplementationFactory;
                services.Remove(descriptor);
                services.AddSingleton<ISchemaRegistryClient>(
                    _ => new CachedSchemaRegistryClient(new SchemaRegistryConfig { Url = "http://localhost:8081" }));
            }));

        // Start with a substitute client so a deferred host startup failure cannot mask the guard.
        // Invoke the original registration against the started host to verify the actual guard.
        var services = host.Services;
        Assert.NotNull(registryFactory);
        var exception = Assert.Throws<InvalidOperationException>(() => registryFactory(services));
        Assert.Equal("Schema registry endpoint not configured.", exception.Message);
    }

    // The control for the test above: a host with the key present builds and hands back a real client.
    // Without it the previous test would only prove that clearing the configuration sources breaks startup.
    [Fact]
    public void ASuppliedSchemaRegistryEndpoint_BuildsTheClientTheSerdesNeed()
    {
        using var host = HostWith(schemaRegistryConfigured: true);

        Assert.IsType<CachedSchemaRegistryClient>(host.Services.GetRequiredService<ISchemaRegistryClient>());
    }

    // The whole startup graph, read by what the container hands back rather than by the AddScoped and
    // AddSingleton calls themselves. The invoice generator, the checkout-session creator, the payment
    // initiator and the webhook handler are scoped because each one takes the DbContext, so two scopes
    // must not end up sharing a context; the publisher, the schema-registry client and the Stripe client
    // are shared, because each wraps something (a Kafka producer, a connection pool) that this service
    // cannot afford to build per request.
    //
    // (Scoped services also resolve from the root provider, which acts as a scope of its own - so "it
    // threw at the root" would prove nothing here, and does not even hold.)
    [Fact]
    public void TheServiceGraph_HoldsEachRegistrationAtItsOwnLifetime()
    {
        using var host = new BillingTestWebApplicationFactory();

        using var firstScope = host.Services.CreateScope();
        using var secondScope = host.Services.CreateScope();

        Assert.NotSame(
            firstScope.ServiceProvider.GetRequiredService<InvoiceGenerator>(),
            secondScope.ServiceProvider.GetRequiredService<InvoiceGenerator>());
        Assert.NotSame(
            firstScope.ServiceProvider.GetRequiredService<IStripeCheckoutSessionCreator>(),
            secondScope.ServiceProvider.GetRequiredService<IStripeCheckoutSessionCreator>());
        Assert.NotSame(
            firstScope.ServiceProvider.GetRequiredService<InvoicePaymentInitiator>(),
            secondScope.ServiceProvider.GetRequiredService<InvoicePaymentInitiator>());
        Assert.NotSame(
            firstScope.ServiceProvider.GetRequiredService<StripeWebhookHandler>(),
            secondScope.ServiceProvider.GetRequiredService<StripeWebhookHandler>());

        var publisher = host.Services.GetRequiredService<IBillingInvoiceGeneratedPublisher>();
        Assert.Same(publisher, firstScope.ServiceProvider.GetRequiredService<IBillingInvoiceGeneratedPublisher>());
        Assert.Same(publisher, secondScope.ServiceProvider.GetRequiredService<IBillingInvoiceGeneratedPublisher>());

        var schemaRegistry = host.Services.GetRequiredService<ISchemaRegistryClient>();
        Assert.Same(schemaRegistry, firstScope.ServiceProvider.GetRequiredService<ISchemaRegistryClient>());

        // One Stripe client for the whole process: it holds the named "stripe" HttpClient, and
        // Program.cs sets maxNetworkRetries to 0 because ServiceDefaults already wraps that client.
        var stripeClient = host.Services.GetRequiredService<IStripeClient>();
        Assert.Same(stripeClient, firstScope.ServiceProvider.GetRequiredService<IStripeClient>());
    }

    // Program.cs only calls Migrate() when the provider is relational, which is what lets the test host's
    // InMemory swap boot at all (see BillingTestWebApplicationFactory). Asserting the swap reached the
    // context pins the guard's precondition rather than trusting that the endpoints tests starting up
    // means it held.
    [Fact]
    public void TheTestHostSwapLeavesTheStartupMigrationSkipped()
    {
        using var host = new BillingTestWebApplicationFactory();

        using var scope = host.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<BillingDbContext>();

        Assert.False(dbContext.Database.IsRelational());
    }
}
