using System.Diagnostics;
using Microsoft.Extensions.Hosting;

namespace GridPulse.CustomerBillingGateway.Tests;

/// <summary>
/// The BFF's Program.cs startup gates, run end to end by launching the built application dll rather than by
/// rebuilding its wiring in a test host. Each scenario is its own process, because a gate is only observable
/// as the value the process ends with, and only with exactly the configuration that scenario means to
/// describe. A WebApplicationFactory host cannot show any of this - it never calls the exit-returning Main().
///
/// Program.cs fails in three different places, and the exit value differs by which one it is:
///
///   L22  AddGatewayAuthentication      the two identity keys are read on the builder
///        (GatewayExtensions.cs:28/31)  (GatewayExtensions.cs:28/31), so a missing one throws before the host
///                                      exists: an unhandled exception, non-zero exit, nothing on stdout.
///   L81  TryValidateStartupOptions     the options gate, the only one that ends the process with a value
///        (return 1 at L83)             Program.cs chose: 1, with OptionsValidationExtensions' own sentence per
///                                      failing member on stderr and an otherwise silent run.
///   L137 app.Run()                     the Kafka consumer and the schema-registry client are resolved during
///                                      the host start, so their guards surface as "Hosting failed to start" on
///                                      stdout plus an unhandled exception on stderr - never as 1, no matter
///                                      which key is missing.
///
/// Order matters too: with the identity keys gone the process dies at L22 and never reaches the options gate,
/// which is why every scenario below supplies the keys it is not testing.
///
/// Unlike GridOperationsGateway, this service has no City/ZipCode pair, so the options gate here has exactly
/// one member - AllowedCorsOrigins - and that one is backfilled by the shipped appsettings.json (see the
/// control test for it at the end).
/// </summary>
public sealed class ProgramStartupTests
{
    // The application's own dll, copied next to this assembly's by the project reference - along with its
    // appsettings.json, which is what the process reads as its content root configuration.
    private static string AppDll => Path.Combine(AppContext.BaseDirectory, "GridPulse.CustomerBillingGateway.dll");

    // Everything AppHost hands this service, spelled as environment keys. Every scenario starts from this
    // baseline and removes the one key it is about, so "missing" here means nothing else supplied it.
    private static readonly Dictionary<string, string> DeploymentSettings = new()
    {
        ["services__identity__http__0"] = "http://localhost:5000",
        ["services__identity__https__0"] = "https://localhost:5001",
        ["services__schema-registry__http__0"] = "http://localhost:8081",
        ["ConnectionStrings__kafka"] = "localhost:9092",
        ["CustomerBillingGateway__AllowedCorsOrigins__0"] = "http://localhost:5109"
    };

    // TestWebApplicationFactory publishes these same keys into this process's environment from its static
    // constructor, and ProcessStartInfo hands its child the inherited environment. Without taking them back
    // out first, a launched app would read infrastructure no test actually provides - and a "missing key"
    // scenario would silently not be missing it.
    private static readonly string[] LeakedKeys =
    [
        .. DeploymentSettings.Keys,
        "ASPNETCORE_ENVIRONMENT",
        "ASPNETCORE_URLS"
    ];

    // AddApiAuthentication (the tolerant sibling) gracefully handles missing identity config
    // by registering authentication with no schemes instead of throwing. The process starts
    // successfully; authorization-required endpoints get 401 instead of the host crashing.
    [Fact]
    public async Task MissingIdentityHttpEndpoint_StartsWithTolerantAuth()
    {
        var result = await LaunchAsync(
            without: ["services__identity__http__0"],
            listenOn: "http://127.0.0.1:0",
            timeoutMs: 120_000,
            waitForStdOut: "Application started");

        // Process starts gracefully - AddApiAuthentication falls back to no auth schemes
        Assert.True(result.TimedOut, $"Expected the gateway to stay running; it exited with {result.ExitCode}.\n{result.AllOutput}");
        Assert.Contains("Application started", result.StandardOutput);
        Assert.DoesNotContain("DataAnnotation validation failed", result.StandardError);
        Assert.DoesNotContain("Unhandled exception", result.StandardError);
    }

    // The second identity key is the HTTPS authority used for ValidIssuers, and it is read right after the
    // first - so this one fails the same way, and only after the http:// key has been satisfied.
    // AddApiAuthentication also handles this gracefully.
    [Fact]
    public async Task MissingIdentityHttpsEndpoint_StartsWithTolerantAuth()
    {
        // 120_000 rather than the 20_000 default and a port-0 listener, the same hardening as the GridOperationsGateway
        // sibling: on a loaded machine - here the whole suite plus the live AppHost stack competing for memory -
        // reaching Kestrel can lag well past a 60_000 backstop, which flaked this test with stdout still empty.
        // The announcement, not the window, is what ends the wait.
        var result = await LaunchAsync(
            without: ["services__identity__https__0"],
            listenOn: "http://127.0.0.1:0",
            timeoutMs: 120_000,
            waitForStdOut: "Application started");

        // Process starts gracefully - AddApiAuthentication falls back to no auth schemes
        Assert.True(result.TimedOut, $"Expected the gateway to stay running; it exited with {result.ExitCode}.\n{result.AllOutput}");
        Assert.Contains("Application started", result.StandardOutput);
        Assert.DoesNotContain("DataAnnotation validation failed", result.StandardError);
        Assert.DoesNotContain("Unhandled exception", result.StandardError);
    }

    // The schema-registry guard lives in a singleton factory (Program.cs:55-56) that is only resolved when
    // AddKafkaConsumer's deserializer callback runs, i.e. during the host start. So the process reaches
    // Kestrel, fails in a hosted startup, and reports it as a hosting failure rather than an exit code
    // Program.cs chose. The slack is because the exit lags on a loaded machine.
    [Fact]
    public async Task MissingSchemaRegistryEndpoint_FailsTheHostStartWithTheNamedGuard()
    {
        var result = await LaunchAsync(
            without: ["services__schema-registry__http__0"],
            listenOn: "http://127.0.0.1:0",
            timeoutMs: 120_000);

        Assert.NotEqual(0, AssertExited(result));
        Assert.Contains("Schema registry endpoint not configured.", result.StandardError);
        Assert.Contains("Hosting failed to start", result.StandardOutput);
        Assert.DoesNotContain("DataAnnotation validation failed", result.AllOutput);
    }

    // AddKafkaConsumer's own bootstrap-servers guard (ServiceDefaults), resolved in the same host-start pass,
    // so it surfaces the same way the schema-registry guard is.
    [Fact]
    public async Task MissingKafkaBootstrapServers_FailsTheHostStartWithTheNamedGuard()
    {
        var result = await LaunchAsync(
            without: ["ConnectionStrings__kafka"],
            listenOn: "http://127.0.0.1:0",
            timeoutMs: 120_000);

        Assert.NotEqual(0, AssertExited(result));
        Assert.Contains("No bootstrap servers configured.", result.StandardError);
        Assert.Contains("Hosting failed to start", result.StandardOutput);
        Assert.DoesNotContain("DataAnnotation validation failed", result.AllOutput);
    }

    // The control for all of the above: the same launch with every key supplied. A gateway that clears the
    // gates does not exit - it serves - so the assertion is that it was still running when this test drew the
    // line, that Kestrel had announced its address, and that neither gate had written anything to stderr.
    // (The Kafka client is unhappy about having no broker to talk to; that noise is on stdout and is not a
    // startup gate, which is exactly the distinction this control holds.)
    [Fact]
    public async Task FullyConfiguredStartup_PassesEveryGateAndStartsTheHost()
    {
        // Waits on the announcement rather than on the window (see waitForStdOut in LaunchAsync): the old
        // 10_000 fixed wait was the whole test, and a child process started while the suite and the live
        // AppHost stack were competing for the machine had not reached Kestrel by then - the deadline hit
        // with stdout still empty, so "Application started" was never read. 30_000 is only the backstop;
        // a healthy gateway is stopped as soon as it says it has started.
        var result = await LaunchAsync(listenOn: "http://127.0.0.1:0", timeoutMs: 30_000, waitForStdOut: "Application started");

        Assert.True(result.TimedOut, $"Expected the gateway to stay running; it exited with {result.ExitCode}.\n{result.AllOutput}");
        Assert.Contains("Now listening on", result.StandardOutput);
        Assert.Contains("Application started", result.StandardOutput);
        Assert.DoesNotContain("DataAnnotation validation failed", result.StandardError);
        Assert.DoesNotContain("Unhandled exception", result.StandardError);
        Assert.DoesNotContain("Hosting failed to start", result.StandardOutput);
    }

    // Documents why no launched-process test can show the AllowedCorsOrigins gate: the shipped
    // appsettings.json carries one origin, so dropping the environment key does not leave the options section
    // unset - the array is still populated and the gate passes. That gate is covered in
    // CustomerBillingGatewayOptionsValidationTests instead, against a host with no such backfill.
    [Fact]
    public async Task AllowedCorsOriginsEnvironmentKeyAbsent_StillStartsBecauseAppsettingsSuppliesOne()
    {
        // Same treatment as FullyConfiguredStartup above: this control used to burn its whole 10s window on
        // purpose, so under whole-suite load it was the deadline that ended the run, with stdout drained as
        // "" and "Application started" never read.
        var result = await LaunchAsync(
            without: ["CustomerBillingGateway__AllowedCorsOrigins__0"],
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
    /// An ASPNETCORE_URLS value, for the scenarios expected to reach Kestrel. Port 0 lets the OS pick a free
    /// port, so a control run cannot fail on a busy one.
    /// </param>
    /// <param name="timeoutMs">
    /// How long to wait for an exit or, when supplied, <paramref name="waitForStdOut"/>. Every gate here reports
    /// within a second of startup; the slack is for process start and for the control scenarios.
    /// </param>
    /// <param name="waitForStdOut">If supplied, stop waiting once this text appears on standard output.</param>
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

        // Production, so the app reads the same appsettings.json a deployment would rather than a Development
        // overlay. Warning for everything else, so ordinary startup logging cannot be mistaken for the failure
        // being asserted on - except the Lifetime category, whose "Now listening on" / "Application started"
        // lines are what the control scenarios assert on.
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
        var cancellationToken = TestContext.Current.CancellationToken;
        var stdout = new System.Text.StringBuilder();
        var stderr = new System.Text.StringBuilder();
        var stdoutMatched = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Drain both streams concurrently so a full pipe cannot block startup, while watching stdout for the
        // requested lifecycle announcement before the overall deadline expires.
        var stdoutTask = CaptureAsync(process.StandardOutput, stdout, waitForStdOut, stdoutMatched, cancellationToken);
        var stderrTask = CaptureAsync(process.StandardError, stderr, null, null, cancellationToken);

        var exitTask = process.WaitForExitAsync(cancellationToken);
        var outputTask = waitForStdOut is null ? Task.Delay(Timeout.Infinite, cancellationToken) : stdoutMatched.Task;
        var completed = await Task.WhenAny(exitTask, outputTask, Task.Delay(timeoutMs, cancellationToken));
        var timedOut = completed != exitTask;

        if (timedOut)
        {
            TryKill(process);
            // Let the killed process settle so its exit task is not left unobserved and the pipes close.
            await Task.WhenAny(exitTask, Task.Delay(2_000, cancellationToken));
        }
        else
        {
            await exitTask;
        }

        await TextAsync(stdoutTask);
        await TextAsync(stderrTask);

        return new LaunchResult(
            timedOut,
            process.HasExited ? process.ExitCode : 0,
            stdout.ToString(),
            stderr.ToString());
    }

    private static async Task CaptureAsync(
        StreamReader reader,
        System.Text.StringBuilder output,
        string? marker,
        TaskCompletionSource<bool>? markerFound,
        CancellationToken cancellationToken)
    {
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            output.AppendLine(line);
            if (marker is not null && line.Contains(marker, StringComparison.Ordinal))
            {
                markerFound!.TrySetResult(true);
            }
        }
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
    private static async Task TextAsync(Task readTask)
    {
        if (await Task.WhenAny(readTask, Task.Delay(5_000, TestContext.Current.CancellationToken)) != readTask)
        {
            return;
        }

        await readTask;
    }

    // Turns "it never exited" into a readable failure instead of a bare 0-vs-1 mismatch.
    private static int AssertExited(LaunchResult result)
    {
        Assert.False(result.TimedOut, $"Expected the gateway to exit; it was still running at the deadline.\n{result.AllOutput}");
        return result.ExitCode;
    }

    // The two streams kept apart so a failure can point at one, plus joined. Which stream a startup failure
    // lands on depends on whether it came from Console.Error (the options gate), the logger (the host start),
    // or the runtime's unhandled-exception report (both of the ones here).
    private sealed record LaunchResult(bool TimedOut, int ExitCode, string StandardOutput, string StandardError)
    {
        public string AllOutput => StandardOutput + "\n" + StandardError;
    }
}
