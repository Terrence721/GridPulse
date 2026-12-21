using System.Diagnostics;
using GridPulse.Shared;
using Microsoft.Extensions.Hosting;

namespace GridPulse.Identity.Tests;

/// <summary>
/// Program.cs's startup gates and Config.cs client configuration, run end to end by launching the
/// built application dll as a child process. Each scenario is its own process because a gate is only
/// observable as the value or exit status the process ends with.
///
/// Identity has two startup boundaries:
///
///   1) HostingExtensions.ConfigureServices -> Config.Clients(IConfiguration):
///      Reads configuration["SmokeTestClient:Secret"] directly during builder setup. If missing (null),
///      it throws InvalidOperationException before the host is built - resulting in a non-zero exit
///      with the exception message on stderr.
///
///   2) Program.cs:11 TryValidateStartupOptions&lt;SmokeTestClientOptions&gt;():
///      The options validation gate. If the secret is present but empty (""), the DataAnnotation
///      [Required(AllowEmptyStrings = false)] fails, and Program.cs explicitly returns 1, printing
///      the DataAnnotation validation failure to stderr.
///
///   3) Control run:
///      With SmokeTestClient__Secret provided, all gates pass and Kestrel starts listening.
/// </summary>
public sealed class ProgramStartupTests
{
    private static string AppDll => Path.Combine(AppContext.BaseDirectory, "GridPulse.Identity.dll");

    // Keys published into process environment by IdentityWebApplicationFactory's static constructor.
    // Must be removed so launched child processes don't inherit test host values.
    private static readonly string[] LeakedKeys =
    [
        "SmokeTestClient__Secret",
        "ASPNETCORE_ENVIRONMENT",
        "ASPNETCORE_URLS"
    ];

    [Fact]
    public async Task MissingSecret_FailsServicesConfigurationWithTheNamedGuard()
    {
        // 120_000 rather than the 20_000 default: the guard's crash is printed within seconds of
        // startup, but the process's final exit can lag well past a 60s backstop on a loaded
        // machine (host teardown after a failed host start), which flaked this test. 120_000,
        // the same hardening as the CustomerBillingGateway, UsageAggregation, and
        // GridOperationsGateway siblings.
        var result = await LaunchAsync(without: ["SmokeTestClient__Secret"], timeoutMs: 120_000);

        Assert.NotEqual(0, AssertExited(result));
        Assert.Contains("SmokeTestClient:Secret must be set", result.StandardError);
    }

    [Fact]
    public async Task EmptySecret_FailsOptionsGateWithExitOne()
    {
        // 120_000: the empty secret reaches the options gate and returns 1 quickly, but on a loaded
        // machine the process start plus host teardown can lag past a small backstop (same slack
        // as the other launch-test siblings).
        var result = await LaunchAsync(
            overrides: new Dictionary<string, string> { ["SmokeTestClient__Secret"] = "" },
            timeoutMs: 120_000);

        Assert.Equal(1, AssertExited(result));
        Assert.Contains(nameof(SmokeTestClientOptions), result.StandardError);
        Assert.Contains("Secret must be set", result.StandardError);
    }

    [Fact]
    public async Task FullyConfiguredStartup_PassesEveryGateAndStartsTheHost()
    {
        var result = await LaunchAsync(
            overrides: new Dictionary<string, string> { ["SmokeTestClient__Secret"] = "gridpulse-test-smoke-secret" },
            listenOn: "http://127.0.0.1:0",
            timeoutMs: 12_000);

        Assert.True(result.TimedOut, $"Expected Identity to stay running; it exited with {result.ExitCode}.\n{result.AllOutput}");
        Assert.Contains("Now listening on", result.StandardOutput);
        Assert.Contains("Application started", result.StandardOutput);
        Assert.DoesNotContain("DataAnnotation validation failed", result.StandardError);
        Assert.DoesNotContain("Unhandled exception", result.StandardError);
    }

    // The placeholder the AppHost's identity-smoke-test-client-secret parameter falls back to is a
    // development convenience, not a secret a deployment may run on. Pinned here the same way the
    // options gate above is pinned: Production, the committed placeholder value, and the startup
    // refusal must name the operator-facing remedy.
    [Fact]
    public async Task ProductionStart_OnTheCommittedPlaceholderSecret_RefusesToStart()
    {
        // 120_000: the refusal is a synchronous return 1, so nothing lags except process start and
        // host teardown on a loaded machine, which flaked this test in CI (same slack as
        // MissingSecret above and the other launch-test siblings).
        var result = await LaunchAsync(
            overrides: new Dictionary<string, string> { ["SmokeTestClient__Secret"] = SecretPlaceholders.IdentitySmokeTestClientSecret },
            timeoutMs: 120_000);

        Assert.Equal(1, AssertExited(result));
        Assert.Contains("Startup refused: Identity is running on the committed smoke-test client-secret placeholder.", result.StandardError);
    }

    private static async Task<LaunchResult> LaunchAsync(
        string[]? without = null,
        Dictionary<string, string>? overrides = null,
        string? listenOn = null,
        int timeoutMs = 20_000)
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

        psi.Environment["DOTNET_ENVIRONMENT"] = "Production";
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        psi.Environment["Logging__LogLevel__Default"] = "Warning";
        psi.Environment["Logging__LogLevel__Microsoft.Hosting.Lifetime"] = "Information";

        foreach (var key in LeakedKeys)
        {
            psi.Environment.Remove(key);
        }

        if (overrides is not null)
        {
            foreach (var (key, value) in overrides)
            {
                if (without is not null && Array.IndexOf(without, key) >= 0)
                {
                    continue;
                }

                psi.Environment[key] = value;
            }
        }

        if (listenOn is not null)
        {
            psi.Environment["ASPNETCORE_URLS"] = listenOn;
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {AppDll}.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        var exitTask = process.WaitForExitAsync(TestContext.Current.CancellationToken);
        var timedOut = await Task.WhenAny(exitTask, Task.Delay(timeoutMs, TestContext.Current.CancellationToken)) != exitTask;

        if (timedOut)
        {
            TryKill(process);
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
            // Ignore race condition on process exit
        }
    }

    private static async Task<string> TextAsync(Task<string> readTask)
    {
        if (await Task.WhenAny(readTask, Task.Delay(5_000, TestContext.Current.CancellationToken)) != readTask)
        {
            return "(stream not finished)";
        }

        return await readTask;
    }

    private static int AssertExited(LaunchResult result)
    {
        Assert.False(result.TimedOut, $"Expected Identity to exit; it was still running at the deadline.\n{result.AllOutput}");
        return result.ExitCode;
    }

    private sealed record LaunchResult(bool TimedOut, int ExitCode, string StandardOutput, string StandardError)
    {
        public string AllOutput => StandardOutput + "\n" + StandardError;
    }
}
