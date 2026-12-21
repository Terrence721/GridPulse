using System.Diagnostics;

namespace GridPulse.MeterSimulator.Tests;

/// <summary>
/// Covers Program.cs - the one surface the in-process unit tests cannot reach: the real process
/// exit codes and the Console.Error lines a field engineer reads when a deployment is misconfigured.
/// Each test launches the already-built GridPulse.MeterSimulator.dll as a child process with a
/// bounded timeout and asserts on its exit code and stderr.
///
/// The app's own output (dll + deps + apphost) is copied into this test project's bin by the
/// ProjectReference, so it sits next to the test assembly. `dotnet &lt;dll&gt;` is the portable launch
/// form: it behaves the same on the Windows apphost build and on the Linux CI runner, with no
/// platform-specific apphost name to guess.
///
/// Only the branches that are *deterministic without a live dependency* are exercised here:
/// options validation, the schema-registry/kafka configuration exceptions, and the census
/// HttpRequestException catch (forced by pointing the proxy at a closed port). The two remaining
/// census branches in the !SmokeTest block - `!isRealAddress` and the account-resolution failure -
/// both require a *live* Census "match" to reach, so they are pinned at the component level by
/// CensusAddressValidatorTests and AccountResolverTests instead.
/// </summary>
public sealed class ProgramStartupTests
{
    private static string AppDll =>
        Path.Combine(AppContext.BaseDirectory, "GridPulse.MeterSimulator.dll");

    [Fact]
    public async Task UnconfiguredSection_ExitCode1_AndNamesEveryFieldEngineerSetting()
    {
        // An entirely empty MeterSimulator section: none of the five required fields are set, so the
        // host-level validation fails and Program.cs returns 1 before any hosted service starts.
        var result = await Launch(new Dictionary<string, string>());

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("DataAnnotation validation failed", result.StandardError);
        foreach (var field in new[] { "StreetName", "StartingAddress", "BuildingsPerSide", "City", "ZipCode" })
        {
            Assert.Contains(field, result.StandardError);
        }
        // IntervalSeconds is the one option with a working default, so it is not named here.
        Assert.DoesNotContain("IntervalSeconds", result.StandardError);
    }

    [Fact]
    public async Task NonPositiveIntervalSeconds_ExitCode1_NamesTheField()
    {
        // Everything else valid, but IntervalSeconds=0 fails the [Range] added to MeterSimulatorOptions;
        // Worker.cs would otherwise turn it straight into a non-positive cadence.
        var result = await Launch(ValidConfig(IntervalSeconds: "0"));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("IntervalSeconds must be a positive number of seconds.", result.StandardError);
    }

    [Fact]
    public async Task SchemaRegistryNotConfigured_ProducesUnhandledException()
    {
        // Kafka has bootstrap servers but the schema-registry endpoint is missing. Building the
        // producer resolves ISchemaRegistryClient, whose factory lambda throws before any network
        // connection - so this needs no running Kafka or schema registry.
        // 180_000: the "Schema registry endpoint not configured" exception prints within a second,
        // but it escapes host.RunAsync() while the OpenTelemetry MeterProvider SDK is mid-construct
        // (see the trace in the original failure), and the host's post-crash unwind lags far past
        // even a 120s backstop on the memory-pressured 16GB host. CensusUnreachable below exits 0 on
        // its own in ~17-19s, so it stays at 120s; only this crash-class needs the wider bound.
        var result = await Launch(
            ValidConfig(SmokeTest: "true", ConnectionStringsKafka: "127.0.0.1:9092"), timeoutMs: 180_000);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Schema registry endpoint not configured.", result.StandardError);
    }

    [Fact]
    public async Task NoKafkaBootstrapServers_ProducesUnhandledException()
    {
        // SmokeTest=true skips the census/account block; with no kafka connection string and no
        // schema-registry endpoint, Aspire's Kafka settings validation throws before the producer can
        // resolve the schema registry, so this is a clean configuration failure, not a connection one.
        // 180_000: same crash-class unwind as SchemaRegistryNotConfigured above - the "No bootstrap
        // servers configured." exception prints fast, but the host's post-crash teardown (with the
        // OpenTelemetry SDK mid-construct on the Kafka producer instrumentation) lags past 120s on the
        // loaded host. CensusUnreachable exits 0 on its own in ~17-19s, so it keeps its 120s.
        var result = await Launch(ValidConfig(SmokeTest: "true"), timeoutMs: 180_000);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("No bootstrap servers configured.", result.StandardError);
    }

    [Fact]
    public async Task CensusUnreachable_Exits0_WithVerifyMessage()
    {
        // SmokeTest=false runs the real census/account block. Pointing the proxy at a closed port makes
        // the Census call fail deterministically (no live API, no match to reason about), so Program.cs
        // hits its HttpRequestException catch and exits 0 with the verify message instead of crashing.
        var config = ValidConfig(SmokeTest: "false");
        config["HTTPS_PROXY"] = "http://127.0.0.1:1";
        config["HTTP_PROXY"] = "http://127.0.0.1:1";

        // AddServiceDefaults puts AddStandardResilienceHandler on every client, so this failure is
        // retried with jittered backoff before HttpRequestException reaches Program.cs - measured at
        // ~17-19s, against the 60s other tests get. The wider bound is headroom for CI jitter, not a
        // longer expectation: the app still exits on its own, well inside this.
        var result = await Launch(config, timeoutMs: 120_000);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Could not verify", result.StandardError);
        Assert.Contains("Census geocoding API", result.StandardError);
    }

    // A valid, fully-populated MeterSimulator section, overridable where a test wants to break one
    // field or switch SmokeTest. Optional Aspire overrides are only written when supplied, so a test
    // that does not pass them sees the real (absent) configuration for that key.
    private static Dictionary<string, string> ValidConfig(
        string SmokeTest = "false",
        string IntervalSeconds = "5",
        string? ConnectionStringsKafka = null,
        string? SchemaRegistryHttp0 = null,
        string? AccountCustomerHttp0 = null)
    {
        var config = new Dictionary<string, string>
        {
            ["MeterSimulator__StreetName"] = "Elm St",
            ["MeterSimulator__StartingAddress"] = "100",
            ["MeterSimulator__BuildingsPerSide"] = "1",
            ["MeterSimulator__City"] = "Lansing",
            ["MeterSimulator__ZipCode"] = "48933",
            ["MeterSimulator__IntervalSeconds"] = IntervalSeconds,
            ["MeterSimulator__SmokeTest"] = SmokeTest,
        };

        if (ConnectionStringsKafka is not null)
        {
            config["ConnectionStrings__kafka"] = ConnectionStringsKafka;
        }

        if (SchemaRegistryHttp0 is not null)
        {
            config["services__schema-registry__http__0"] = SchemaRegistryHttp0;
        }

        if (AccountCustomerHttp0 is not null)
        {
            config["services__account-customer__http__0"] = AccountCustomerHttp0;
        }

        return config;
    }

    private static async Task<LaunchResult> Launch(Dictionary<string, string> config, int timeoutMs = 60_000)
    {
        if (!File.Exists(AppDll))
        {
            // The build should have placed the app next to the test; fail loudly rather than let
            // Process.Start throw a cryptic "file not found" deep in the helper.
            Assert.Fail($"GridPulse.MeterSimulator.dll not found at {AppDll}.");
        }

        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            // Run the app from its own output directory so it reads the same appsettings.json the
            // deployed service would, whatever directory the test host happens to start in.
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add(AppDll);
        psi.Environment["DOTNET_ENVIRONMENT"] = "Production";
        // Keep the app's own startup chatter out of stderr so the asserts target Program.cs's messages.
        psi.Environment["Logging__LogLevel__Default"] = "Warning";
        foreach (var (key, value) in config)
        {
            psi.Environment[key] = value;
        }

        using var process = Process.Start(psi)!;

        // Start draining both pipes before waiting. Reading them after the wait would deadlock if
        // the app ever filled a pipe buffer without exiting, which is the one failure mode a
        // bounded-timeout test must not have.
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        // Both waits carry the test's own cancellation token: without it, a child that never exits leaves
        // the await hanging past the runner's own limits instead of reporting the bounded failure below.
        Task exitTask = process.WaitForExitAsync(TestContext.Current.CancellationToken);

        if (await Task.WhenAny(exitTask, Task.Delay(timeoutMs, TestContext.Current.CancellationToken)) != exitTask)
        {
            TryKill(process);

            // Let the readers finish against the killed process so nothing leaks past the fail.
            await Task.WhenAll(
                stdoutTask.ContinueWith(_ => { }),
                stderrTask.ContinueWith(_ => { }));

            Assert.Fail(
                $"MeterSimulator did not exit within {timeoutMs / 1000}s. stderr so far:\n{Text(stderrTask)}");
        }

        await exitTask;

        return new LaunchResult(process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch
        {
            // The process already left on its own; the timeout bound is the guarantee the test needs.
        }
    }

    private static string Text(Task<string> task) =>
        task.IsCompletedSuccessfully ? task.Result : "(stream not finished)";

    private sealed record LaunchResult(int ExitCode, string StandardOutput, string StandardError);
}
