using System.Diagnostics;
using Confluent.SchemaRegistry;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace GridPulse.UsageAggregation.Tests;

// UsageAggregation's startup behaviour, covered from two sides.
//
// The process-launch class below runs Program.cs's startup gate, which sits after builder.Build() and
// ends the process with a value that can be asserted:
//
//   L57  options validation,  return 1
//   L64  GetRequiredService<UsageAggregationDbContext>()
//   L69  Migrate()
//
// A WebApplicationFactory host never gets that far: reaching the gate means starting the host, and the
// host start resolves the Kafka consumer first, so a startup fault there surfaces as an exception from
// the container rather than an exit code. Launching the built dll runs Main() end to end.
//
// The class after it covers the piece the launched process cannot show. Program.cs's schema-registry
// guard is unreachable from a launched app: it is a lazily-constructed singleton, and the DbContext
// scope at L64 fails before anything resolves it. The test host can get there, because clearing the
// configuration sources takes the key away and the host start then pulls the consumer builder, which
// asks for that singleton - so the guard is asserted in-process, against a control host that has the
// key and starts cleanly.
public sealed class ProgramStartupTests
{
    // The application's own dll, copied next to this assembly's by the project reference, along with
    // its appsettings.json - which the single-field test below depends on for valid values.
    private static string AppDll => Path.Combine(AppContext.BaseDirectory, "GridPulse.UsageAggregation.dll");

    // UsageAggregationTestWebApplicationFactory publishes these two keys into the process environment
    // from its static constructor, and ProcessStartInfo inherits the parent environment. A launched app
    // would then read infrastructure that no test actually provides, so every launch takes them back
    // out first and adds only what that test means to configure.
    private static readonly string[] LeakedKeys =
    [
        "services__schema-registry__http__0",
        "ConnectionStrings__kafka",
        "ConnectionStrings__gridpulsedb"
    ];

    [Fact]
    public async Task EveryUsageAnomalyOptionInvalid_ExitsWithCodeOneNamingAllFour()
    {
        var result = await Launch(new Dictionary<string, string>
        {
            ["UsageAnomaly__ExpectedReadingIntervalSeconds"] = "0",
            ["UsageAnomaly__MissedIntervalMultiplier"] = "-1",
            ["UsageAnomaly__MaxAnomalyLookbackSeconds"] = "0",
            ["UsageAnomaly__SweepIntervalSeconds"] = "-2"
        });

        Assert.Equal(1, result.ExitCode);

        // TryGetValidatedStartupOptions writes each failure straight to standard error, one line per
        // attribute, before anything reaches the database. Each attribute carries its own ErrorMessage,
        // so match those sentences rather than a prefix shared by all four.
        Assert.Contains("DataAnnotation validation failed", result.AllOutput);
        Assert.Contains("ExpectedReadingIntervalSeconds must be set to the meter's normal reading cadence.", result.AllOutput);
        Assert.Contains("MissedIntervalMultiplier must be set to a positive number of missed intervals before an anomaly is declared.", result.AllOutput);
        Assert.Contains("MaxAnomalyLookbackSeconds must be set to the maximum age of a reading that can still signal a new anomaly.", result.AllOutput);
        Assert.Contains("SweepIntervalSeconds must be set to how often the detector checks for stale meters.", result.AllOutput);
    }

    // One bad field among otherwise-valid settings. The other three are left to appsettings.json, so
    // this also proves the shipped configuration clears the gate: had it not, the output would name
    // four fields instead of one.
    [Fact]
    public async Task ASingleInvalidUsageAnomalyOption_ExitsWithCodeOneNamingOnlyThatField()
    {
        var result = await Launch(new Dictionary<string, string>
        {
            ["UsageAnomaly__SweepIntervalSeconds"] = "0"
        });

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("SweepIntervalSeconds must be set to how often the detector checks for stale meters.", result.AllOutput);

        Assert.DoesNotContain("ExpectedReadingIntervalSeconds must be set", result.AllOutput);
        Assert.DoesNotContain("MissedIntervalMultiplier must be set", result.AllOutput);
        Assert.DoesNotContain("MaxAnomalyLookbackSeconds must be set", result.AllOutput);
    }

    // Options valid, so the gate lets the app through to the database scope - and the connection string
    // is not there. Asserted as "not zero" rather than a specific code on purpose: an unhandled
    // exception exits 0xE0434352 on Windows and something else on Linux, which is where CI runs. What
    // is pinned is that startup fails, and that it names the key an operator would have to fill in.
    [Fact]
    public async Task AMissingDatabaseConnectionString_FailsStartupAndNamesTheConnectionKey()
    {
        var result = await Launch(new Dictionary<string, string>
        {
            // Supplied so the database is the only thing missing. The Kafka side resolves later than
            // the DbContext scope, so a broker failure here would report over this one.
            ["ConnectionStrings__kafka"] = "localhost:9092",
            ["services__schema-registry__http__0"] = "http://localhost:8081"
        },
            // The crash itself lands within seconds; what lags past a 60s backstop on a loaded
            // machine is the process teardown after the "ConnectionString is missing" unhandled
            // exception. 120_000, the same hardening as the CustomerBillingGateway and
            // GridOperationsGateway siblings.
            timeoutMs: 120_000);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("ConnectionString is missing", result.AllOutput);
        Assert.Contains("gridpulsedb", result.AllOutput);
    }

    private static async Task<LaunchResult> Launch(Dictionary<string, string> config, int timeoutMs = 60_000)
    {
        if (!File.Exists(AppDll))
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

        // Drained before waiting on exit: both streams fill a fixed pipe buffer, and an app that prints
        // a long stack trace would block on writing once it is full while this side waited.
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        var exitTask = process.WaitForExitAsync(TestContext.Current.CancellationToken);
        if (await Task.WhenAny(exitTask, Task.Delay(timeoutMs, TestContext.Current.CancellationToken)) != exitTask)
        {
            TryKill(process);
            Assert.Fail($"GridPulse.UsageAggregation did not exit within {timeoutMs / 1000}s. stderr so far:\n{Text(stderrTask)}");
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

    // The two streams kept apart so a failure can point at one, plus joined: which one a startup
    // failure lands on depends on whether it came from Console.Error, the logger, or the runtime's
    // unhandled-exception report.
    private sealed record LaunchResult(int ExitCode, string StandardOutput, string StandardError)
    {
        public string AllOutput => StandardOutput + "\n" + StandardError;
    }
}

// Program.cs's schema-registry guard and the service graph it registers, both read through the test
// host. Each host here clears the configuration sources and supplies its own settings, because the
// guard only fires when nothing at all provides the key - and the endpoints class leaks that key into
// the process environment, where AddEnvironmentVariables would otherwise hand it back.
public sealed class ProgramConfigurationTests
{
    // Valid UsageAnomaly values are supplied here as well. ValidateOnStart runs during the host start,
    // so a host left without appsettings.json would fail on its options, and a failure that names the
    // options would be a different bug from the one this class is about.
    private static WebApplicationFactory<Program> HostWith(bool schemaRegistryConfigured) =>
        new UsageAggregationTestWebApplicationFactory().WithWebHostBuilder(builder => builder
            .ConfigureAppConfiguration((_, config) =>
            {
                config.Sources.Clear();
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:kafka"] = "localhost:9092",
                    ["Logging:LogLevel:Default"] = "None",
                    ["UsageAnomaly:ExpectedReadingIntervalSeconds"] = "5",
                    ["UsageAnomaly:MissedIntervalMultiplier"] = "6",
                    ["UsageAnomaly:MaxAnomalyLookbackSeconds"] = "300",
                    ["UsageAnomaly:SweepIntervalSeconds"] = "10",
                    ["services:schema-registry:http:0"] = schemaRegistryConfigured ? "http://localhost:8081" : null
                });
            }));

    [Fact]
    public void AMissingSchemaRegistryEndpoint_FailsTheHostWithTheNamedGuard()
    {
        using var host = HostWith(schemaRegistryConfigured: false);

        // The host's Services getter internally calls Start(). A failed start that already disposed
        // the root provider makes the getter return ObjectDisposedException('IServiceProvider') instead
        // of the guard's InvalidOperationException. We therefore try InvalidOperationException first,
        // and fall back to verifying the message from ObjectDisposedException's inner exception.
        InvalidOperationException? invalidEx = null;
        try
        {
            var _ = host.Services;
        }
        catch (ObjectDisposedException ode)
        {
            // If start already disposed the provider, the guard exception may be the inner cause.
            invalidEx = ode.InnerException as InvalidOperationException;
        }
        catch (InvalidOperationException ex)
        {
            invalidEx = ex;
        }

        Assert.True(invalidEx != null,
            "Expected InvalidOperationException('Schema registry endpoint not configured.') from host.Services. " +
            "This can happen if the host start sequence changes; investigate the host factory startup logic.");
        Assert.Equal("Schema registry endpoint not configured.", invalidEx.Message);
    }

    // The control for the test above: the identical host, with the key present, builds and hands back a
    // real client. Without it the previous test would only prove that clearing the configuration
    // sources breaks startup.
    [Fact]
    public void ASuppliedSchemaRegistryEndpoint_BuildsTheClientTheProducersNeed()
    {
        using var host = HostWith(schemaRegistryConfigured: true);

        Assert.IsType<CachedSchemaRegistryClient>(host.Services.GetRequiredService<ISchemaRegistryClient>());
    }

    // The whole startup graph, read by what the container hands back rather than by the AddScoped and
    // AddSingleton calls themselves. The two processors are scoped because each one takes the DbContext,
    // so two scopes must not end up sharing a context; the publishers and the schema-registry client are
    // shared, because each one wraps a Kafka producer and a producer per request is not something this
    // service can afford to build.
    //
    // (Scoped services also resolve from the root provider, which acts as a scope of its own - so "it
    // threw at the root" would prove nothing here, and does not even hold.)
    [Fact]
    public void TheServiceGraph_HoldsEachRegistrationAtItsOwnLifetime()
    {
        using var host = new UsageAggregationTestWebApplicationFactory();

        using var firstScope = host.Services.CreateScope();
        using var secondScope = host.Services.CreateScope();

        Assert.NotSame(
            firstScope.ServiceProvider.GetRequiredService<ReadingProcessor>(),
            secondScope.ServiceProvider.GetRequiredService<ReadingProcessor>());
        Assert.NotSame(
            firstScope.ServiceProvider.GetRequiredService<UsageAnomalyProcessor>(),
            secondScope.ServiceProvider.GetRequiredService<UsageAnomalyProcessor>());

        var aggregatedPublisher = host.Services.GetRequiredService<IUsageAggregatedPublisher>();
        Assert.Same(aggregatedPublisher, firstScope.ServiceProvider.GetRequiredService<IUsageAggregatedPublisher>());
        Assert.Same(aggregatedPublisher, secondScope.ServiceProvider.GetRequiredService<IUsageAggregatedPublisher>());

        var anomalyPublisher = host.Services.GetRequiredService<IUsageAnomalyPublisher>();
        Assert.Same(anomalyPublisher, firstScope.ServiceProvider.GetRequiredService<IUsageAnomalyPublisher>());

        var schemaRegistry = host.Services.GetRequiredService<ISchemaRegistryClient>();
        Assert.Same(schemaRegistry, firstScope.ServiceProvider.GetRequiredService<ISchemaRegistryClient>());
    }
}
