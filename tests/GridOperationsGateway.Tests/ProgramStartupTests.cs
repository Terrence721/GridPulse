using System.Diagnostics;
using Microsoft.Extensions.Hosting;

namespace GridPulse.GridOperationsGateway.Tests;

/// <summary>
/// Program.cs's startup gates, run end to end by launching the built application dll rather than by
/// rebuilding its wiring in a test host. Each scenario is its own process, because a gate is only
/// observable as the value the process ends with, and only with exactly the configuration that scenario
/// means to describe.
///
/// Program.cs fails in three different places, and the exit value differs by which one it is:
///
///   L22  AddGatewayAuthentication      the two identity keys are read on the builder
///        (GatewayExtensions.cs:28-31)  (GatewayExtensions.cs:28/31), so a missing one throws before the
///                                      host exists: an unhandled exception, non-zero exit, nothing on stdout.
///   L58  TryValidateStartupOptions     the options gate, the only one that ends the process with a value
///        (return 1 at L60)             Program.cs chose: 1, with OptionsValidationExtensions' own sentence
///                                      per failing member on stderr and an otherwise silent run.
///   L107 app.Run()                     the Kafka consumer and the schema-registry client are resolved
///                                      during the host start, so their guards surface as
///                                      "Hosting failed to start" on stdout plus an unhandled exception on
///                                      stderr - never as 1, no matter which key is missing.
///
/// Order matters too: with the identity keys gone the process dies at L22 and never reaches the options
/// gate, which is why every scenario below supplies the keys it is not testing.
///
/// A WebApplicationFactory host cannot show any of this - it never calls the exit-returning Main().
/// </summary>
public sealed class ProgramStartupTests
{
    // The application's own dll, copied next to this assembly's by the project reference - along with its
    // appsettings.json, which is what the process reads as its content root configuration.
    private static string AppDll => Path.Combine(AppContext.BaseDirectory, "GridPulse.GridOperationsGateway.dll");

    // Everything AppHost hands this service, spelled as environment keys. Every scenario starts from this
    // baseline and removes the one key it is about, so "missing" here means nothing else supplied it.
    private static readonly Dictionary<string, string> DeploymentSettings = new()
    {
        ["services__identity__http__0"] = "http://localhost:5000",
        ["services__identity__https__0"] = "https://localhost:5001",
        ["services__schema-registry__http__0"] = "http://localhost:8081",
        ["ConnectionStrings__kafka"] = "localhost:9092",
        ["GridOperationsGateway__City"] = "Detroit",
        ["GridOperationsGateway__ZipCode"] = "48201",
        ["GridOperationsGateway__AllowedCorsOrigins__0"] = "http://localhost:5173"
    };

    // WorkOrdersIntegrationTests' TestWebApplicationFactory publishes these same keys into this process's
    // environment from its static constructor, and ProcessStartInfo hands its child the inherited
    // environment. Without taking them back out first, a launched app would read infrastructure no test
    // actually provides - and a "missing key" scenario would silently not be missing it.
    private static readonly string[] LeakedKeys =
    [
        .. DeploymentSettings.Keys,
        "ASPNETCORE_ENVIRONMENT",
        "ASPNETCORE_URLS"
    ];

    private const string CityMessage =
        "City must be set (used to geocode work order/outage addresses for Street View links).";
    private const string ZipCodeMessage =
        "ZipCode must be set (used to geocode work order/outage addresses for Street View links).";

    private static readonly string[] CityAndZipCodeKeys =
    [
        "GridOperationsGateway__City",
        "GridOperationsGateway__ZipCode"
    ];

    // The realistic broken deployment: AppHost wired the service up but the city pair never made it into
    // the environment. 1 is Program.cs's own value (L60), and both sentences arrive in one restart rather
    // than one per fix.
    [Fact]
    public async Task MissingCityAndZipCode_ExitOneNamingBothFields()
    {
        var result = await LaunchAsync(without: CityAndZipCodeKeys);

        Assert.Equal(1, AssertExited(result));
        Assert.Contains(nameof(GridOperationsGatewayOptions), result.StandardError);
        Assert.Contains(CityMessage, result.StandardError);
        Assert.Contains(ZipCodeMessage, result.StandardError);
    }

    // One missing field names only itself. This also proves the shipped appsettings.json does not carry a
    // City/ZipCode that would mask the gap: the origins key alone is enough to keep the CORS half of the
    // gate quiet.
    [Fact]
    public async Task MissingCity_ExitOneNamingOnlyCity()
    {
        var result = await LaunchAsync(without: ["GridOperationsGateway__City"]);

        Assert.Equal(1, AssertExited(result));
        Assert.Contains(CityMessage, result.StandardError);
        Assert.DoesNotContain(ZipCodeMessage, result.StandardError);
        Assert.DoesNotContain("AllowedCorsOrigins", result.StandardError);
    }

    [Fact]
    public async Task MissingZipCode_ExitOneNamingOnlyZipCode()
    {
        var result = await LaunchAsync(without: ["GridOperationsGateway__ZipCode"]);

        Assert.Equal(1, AssertExited(result));
        Assert.Contains(ZipCodeMessage, result.StandardError);
        Assert.DoesNotContain(CityMessage, result.StandardError);
    }

    // Present but empty is the same failure as absent: [Required(AllowEmptyStrings = false)] fires on the
    // value binding produced, and an empty City is what a typo'd GridOperationsGateway__City="" in the
    // AppHost would actually produce.
    [Fact]
    public async Task EmptyCityValue_ExitOneNamingCity()
    {
        var result = await LaunchAsync(overrides: new Dictionary<string, string> { ["GridOperationsGateway__City"] = "" });

        Assert.Equal(1, AssertExited(result));
        Assert.Contains(CityMessage, result.StandardError);
    }

    // Both identity keys are read on the builder (Program.cs:22 -> GatewayExtensions.cs:28), before the
    // options gate at L58 - so this dies as an unhandled exception, not as 1. Asserted as "not zero"
    // because an unhandled exception exits 0xE0434352 on Windows and something else on Linux, which is
    // where CI runs; what is pinned is that startup failed and which guard reported it.
    [Fact]
    public async Task MissingIdentityHttpEndpoint_FailsStartupWithTheNamedGuard()
    {
        // 120_000 rather than the 20_000 default, for the same reason as the schema-registry scenario below.
        var result = await LaunchAsync(without: ["services__identity__http__0"], timeoutMs: 120_000);

        Assert.NotEqual(0, AssertExited(result));
        Assert.Contains("Identity endpoint not configured.", result.StandardError);
        Assert.Contains(nameof(GatewayExtensions.AddGatewayAuthentication), result.StandardError);
        // The http and https guards sit two lines apart and read alike; this pins which one fired.
        Assert.DoesNotContain("Identity HTTPS endpoint not configured.", result.StandardError);
        // Never reached: the process died on the builder, so the options gate and the host both stay silent.
        Assert.DoesNotContain("DataAnnotation validation failed", result.StandardError);
        Assert.DoesNotContain("Hosting failed to start", result.StandardOutput);
    }

    [Fact]
    public async Task MissingIdentityHttpsEndpoint_FailsStartupWithTheNamedGuard()
    {
        // 120_000 rather than the 20_000 default, for the same reason as the schema-registry scenario below.
        var result = await LaunchAsync(without: ["services__identity__https__0"], timeoutMs: 120_000);

        Assert.NotEqual(0, AssertExited(result));
        Assert.Contains("Identity HTTPS endpoint not configured.", result.StandardError);
        Assert.Contains(nameof(GatewayExtensions.AddGatewayAuthentication), result.StandardError);
        Assert.DoesNotContain("InvalidOperationException: Identity endpoint not configured.", result.StandardError);
    }

    // The schema-registry client is a lazily-built singleton (Program.cs:32-37) that the Kafka consumer
    // builder resolves during the host start (Program.cs:52), so the throw lands inside app.Run() at L107:
    // the host reports "Hosting failed to start" on stdout and the runtime reports the guard on stderr.
    // That split is the point - an operator sees the host failure, and the message that says which key to
    // fill in is the one on the other stream.
    [Fact]
    public async Task MissingSchemaRegistryEndpoint_FailsTheHostStartWithTheNamedGuard()
    {
        // 180_000: the "Schema registry endpoint not configured." guard prints within a second, but it
        // escapes app.Run() at Program.cs:139 while the OpenTelemetry MeterProvider SDK is mid-constructing
        // its Kafka-consumer instrumentation, so the host's post-crash unwind lags far past even a 120s
        // backstop on the memory-pressured host. Same crash class as MeterSimulator's schema-registry
        // scenario, which needed 180_000. MissingKafkaBootstrapServers below is the identical host-start
        // crash; the two identity-guard tests throw earlier on the builder (before the host exists) and
        // keep their 120_000.
        var result = await LaunchAsync(without: ["services__schema-registry__http__0"], timeoutMs: 180_000);

        Assert.NotEqual(0, AssertExited(result));
        Assert.Contains("Schema registry endpoint not configured.", result.StandardError);
        Assert.Contains("Hosting failed to start", result.StandardOutput);
        // The options themselves are fine here, so the gate at L58 let the app through to the host start.
        Assert.DoesNotContain("DataAnnotation validation failed", result.StandardError);
    }

    [Fact]
    public async Task MissingKafkaBootstrapServers_FailsTheHostStartWithTheNamedGuard()
    {
        // 180_000: the "No bootstrap servers configured." guard is Aspire.Confluent.Kafka's own settings
        // validation, reached the same way the schema-registry guard is - inside the host start, with the
        // OpenTelemetry Kafka-instrumentation mid-construct - so its post-crash unwind lags past a 120s
        // backstop on the memory-pressured host. Identical to the schema-registry scenario above.
        var result = await LaunchAsync(without: ["ConnectionStrings__kafka"], timeoutMs: 180_000);

        Assert.NotEqual(0, AssertExited(result));
        // Aspire.Confluent.Kafka's own settings validation (KafkaConsumerSettings.Validate), reached the
        // same way the schema-registry guard is.
        Assert.Contains("No bootstrap servers configured.", result.StandardError);
        Assert.Contains("Hosting failed to start", result.StandardOutput);
        Assert.DoesNotContain("DataAnnotation validation failed", result.StandardError);
    }

    // The control for all of the above: the same launch with every key supplied. A gateway that clears the
    // gates does not exit - it serves - so the assertion is that it was still running when this test drew
    // the line, that Kestrel had announced its address, and that neither gate had written anything to
    // stderr. (The Kafka client is unhappy about having no broker to talk to; that noise is on stdout and
    // is not a startup gate, which is exactly the distinction this control holds.)
    [Fact]
    public async Task FullyConfiguredStartup_PassesEveryGateAndStartsTheHost()
    {
        // Waits on the announcement rather than on the window (see waitForStdOut in LaunchAsync): the old
        // 10_000 fixed wait was the whole test, and a child process started while the suite and the live
        // AppHost stack were competing for the machine had not reached Kestrel by then - the deadline hit
        // with stdout still empty. 30_000 is only the backstop; a healthy gateway is stopped as soon as it
        // says "Application started".
        var result = await LaunchAsync(listenOn: "http://127.0.0.1:0", timeoutMs: 30_000, waitForStdOut: "Application started");

        Assert.True(result.TimedOut, $"Expected the gateway to stay running; it exited with {result.ExitCode}.\n{result.AllOutput}");
        Assert.Contains("Now listening on", result.StandardOutput);
        Assert.Contains("Application started", result.StandardOutput);
        Assert.DoesNotContain("DataAnnotation validation failed", result.StandardError);
        Assert.DoesNotContain("Unhandled exception", result.StandardError);
        Assert.DoesNotContain("Hosting failed to start", result.StandardOutput);
    }

    // Documents why no launched-process test can show the AllowedCorsOrigins gate: the shipped
    // appsettings.json carries one origin, so dropping the environment key does not leave the options
    // section unset - the array is still populated and the gate passes. That gate is covered in
    // GridOperationsGatewayOptionsValidationTests instead, against a host with no such backfill.
    [Fact]
    public async Task AllowedCorsOriginsEnvironmentKeyAbsent_StillStartsBecauseAppsettingsSuppliesOne()
    {
        // Same treatment as FullyConfiguredStartup above: this control used to burn its whole 10s window on
        // purpose, so under whole-suite load it was the deadline that ended the run - with stdout drained as
        // "" and "Application started" never read. Waiting on the announcement stops the host the moment it
        // has proven itself, and 30_000 is only the backstop.
        var result = await LaunchAsync(
            without: ["GridOperationsGateway__AllowedCorsOrigins__0"],
            listenOn: "http://127.0.0.1:0",
            timeoutMs: 30_000,
            waitForStdOut: "Application started");

        Assert.True(result.TimedOut, $"Expected the gateway to stay running; it exited with {result.ExitCode}.\n{result.AllOutput}");
        Assert.Contains("Application started", result.StandardOutput);
        Assert.DoesNotContain("AllowedCorsOrigins", result.StandardError);
        Assert.DoesNotContain("DataAnnotation validation failed", result.StandardError);
    }

    /// <summary>
    /// Launches the gateway dll once, with this scenario's configuration and nothing else.
    /// </summary>
    /// <param name="without">Baseline keys this scenario means to have missing.</param>
    /// <param name="overrides">Values to set (or blank out) on top of the remaining baseline.</param>
    /// <param name="listenOn">
    /// An ASPNETCORE_URLS value, for the scenarios expected to reach Kestrel. Port 0 lets the OS pick a
    /// free port, so a control run cannot fail on a busy one.
    /// </param>
    /// <param name="timeoutMs">
    /// How long to wait for an exit or, when supplied, <paramref name="waitForStdOut"/>. Every gate here
    /// reports within a second of startup; the slack is for process start and for the control scenarios.
    /// </param>
    /// <param name="waitForStdOut">If supplied, stop a healthy host as soon as this text appears on stdout.</param>
    private static async Task<LaunchResult> LaunchAsync(
        string[]? without = null,
        Dictionary<string, string>? overrides = null,
        string? listenOn = null,
        int timeoutMs = 20_000,
        string? waitForStdOut = null)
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
        // Development overlay. Warning for everything else, so ordinary startup logging cannot be mistaken
        // for the failure being asserted on - except the Lifetime category, whose "Now listening on" /
        // "Application started" lines are what the control scenarios assert on.
        psi.Environment["DOTNET_ENVIRONMENT"] = "Production";
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        psi.Environment["Logging__LogLevel__Default"] = "Warning";
        psi.Environment["Logging__LogLevel__Microsoft.Hosting.Lifetime"] = "Information";

        foreach (var key in LeakedKeys)
        {
            psi.Environment.Remove(key);
        }

        foreach (var (key, value) in DeploymentSettings)
        {
            if (without is not null && Array.IndexOf(without, key) >= 0)
            {
                continue;
            }

            psi.Environment[key] = value;
        }

        if (overrides is not null)
        {
            foreach (var (key, value) in overrides)
            {
                psi.Environment[key] = value;
            }
        }

        if (listenOn is not null)
        {
            psi.Environment["ASPNETCORE_URLS"] = listenOn;
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {AppDll}.");

        // Drain stdout line-by-line so a successful control can stop as soon as the host announces startup,
        // while also retaining the complete output. Stderr is drained independently to avoid pipe blocking.
        var outputSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stdoutTask = ReadOutputAsync(process.StandardOutput, waitForStdOut, outputSeen);
        var stderrTask = process.StandardError.ReadToEndAsync();

        var exitTask = process.WaitForExitAsync(TestContext.Current.CancellationToken);
        var deadlineTask = Task.Delay(timeoutMs, TestContext.Current.CancellationToken);
        var completedTask = await Task.WhenAny(exitTask, outputSeen.Task, deadlineTask);
        var timedOut = completedTask != exitTask;

        if (timedOut)
        {
            TryKill(process);
            // Let the killed process settle so its exit task is not left unobserved and the pipes close.
            await Task.WhenAny(exitTask, Task.Delay(2_000, TestContext.Current.CancellationToken));
        }
        else
        {
            await exitTask;
        }

        return new LaunchResult(
            timedOut,
            process.HasExited ? process.ExitCode : 0,
            await TextAsync(stdoutTask),
            await TextAsync(stderrTask));
    }

    private static async Task<string> ReadOutputAsync(
        StreamReader reader,
        string? expectedText,
        TaskCompletionSource outputSeen)
    {
        var output = new System.Text.StringBuilder();

        while (await reader.ReadLineAsync() is { } line)
        {
            output.AppendLine(line);
            if (expectedText is not null && line.Contains(expectedText, StringComparison.Ordinal))
            {
                outputSeen.TrySetResult();
            }
        }

        return output.ToString();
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

    // Guard on the stream reads so a hung child cannot turn a scenario into a test-runner timeout.
    private static async Task<string> TextAsync(Task<string> readTask)
    {
        if (await Task.WhenAny(readTask, Task.Delay(5_000, TestContext.Current.CancellationToken)) != readTask)
        {
            return "(stream not finished)";
        }

        return await readTask;
    }

    // Turns "it never exited" into a readable failure instead of a bare 0-vs-1 mismatch.
    private static int AssertExited(LaunchResult result)
    {
        Assert.False(result.TimedOut, $"Expected the gateway to exit; it was still running at the deadline.\n{result.AllOutput}");
        return result.ExitCode;
    }

    // The two streams kept apart so a failure can point at one, plus joined. Which stream a startup
    // failure lands on depends on whether it came from Console.Error (the options gate), the logger (the
    // host start), or the runtime's unhandled-exception report (both of the ones here).
    private sealed record LaunchResult(bool TimedOut, int ExitCode, string StandardOutput, string StandardError)
    {
        public string AllOutput => StandardOutput + "\n" + StandardError;
    }
}
