using System.Diagnostics;
using GridPulse.AccountCustomer;

namespace GridPulse.AccountCustomer.Tests;

// AccountCustomer's startup behaviour, covered from one side - the process-launch approach.
// This class runs Program.cs's startup gates, which sit after builder.Build() and end the process
// with a value that can be asserted:
//
//   L15  TryValidateStartupOptions<AccountSeedOptions>()   -> return 1
//   L20  using (var scope = app.Services.CreateScope())   -> dbContext.Database.Migrate()
//        -> seeder.SeedAsync()
//   L107 app.Run()  ...  L108 return 0
//
// A WebApplicationFactory host never gets that far: reaching the gates means starting the host, and the
// host start resolves the Kafka consumer first, so a startup fault there surfaces as an exception from
// the container rather than an exit code. Launching the built dll runs the entry point end to end.
//
// The return-0 path is deliberately absent: it sits after app.Run(), so reaching it means the app served
// requests until something stopped it. StartupSeedOptionsValidationTests already covers the same gate on
// the in-process side, where the provider can be inspected without a host start.

public sealed class ProgramStartupTests
{
    // The application's own dll, copied next to this assembly's by the project reference, along with its
    // appsettings.json - which the single-field tests below depend on for valid values.
    private static string AppDll => Path.Combine(AppContext.BaseDirectory, "GridPulse.AccountCustomer.dll");

    // AccountSeedOptions has no appsettings.json source (this service carries none), so
    // TryValidateStartupOptions<AccountSeedOptions>() would fail and the app would
    // `return 1` before any endpoint is mapped. The required values are supplied as
    // environment variables below.
    //
    // The four AccountSeed__ keys are listed as leaked as well: AccountCustomerTestWebApplicationFactory
    // publishes them from its static constructor (Endpoints.cs), a static constructor runs the first
    // time that class is touched rather than at a predictable point in the run, and ProcessStartInfo
    // hands the child the whole parent environment. Without the removal below, whether a launch here
    // sees an unconfigured AccountSeed section depends on which test built a host earlier in the same
    // process - the "unconfigured" launch silently inherited a fully configured one and exited 0.
    private static readonly string[] LeakedKeys =
    [
        "ConnectionStrings__kafka",
        "services__schema-registry__http__0",
        "AccountSeed__StreetName",
        "AccountSeed__StartingAddress",
        "AccountSeed__BuildingsPerSide",
        "AccountSeed__NotificationWebhookUrl",
    ];

    [Fact]
    public async Task UnconfiguredSection_ExitCode1_AndNamesEveryFieldEngineerSetting()
    {
        // An entirely empty AccountSeed section: none of the four required fields are set, so the
        // host-level validation fails and Program.cs returns 1 before any hosted service starts.
        var result = await Launch(new Dictionary<string, string>());

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("DataAnnotation validation failed", result.AllOutput);
        foreach (var field in new[] { "StreetName", "StartingAddress", "BuildingsPerSide", "NotificationWebhookUrl" })
        {
            Assert.Contains(field, result.AllOutput);
        }
    }

    [Fact]
    public async Task NonPositiveStartingAddress_ExitCode1_NamesTheField()
    {
        // StartingAddress=0 fails the [Range(1, int.MaxValue)] added to AccountSeedOptions;
        // the gate writes the field's ErrorMessage straight to standard error.
        var result = await Launch(new Dictionary<string, string>
        {
            ["AccountSeed__StartingAddress"] = "0"
        });

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("StartingAddress must be set by the field engineer for this deployment.", result.AllOutput);
    }

    [Fact]
    public async Task NonPositiveBuildingsPerSide_ExitCode1_NamesTheField()
    {
        // BuildingsPerSide=0 fails the [Range(1, int.MaxValue)] added to AccountSeedOptions;
        // the gate writes the field's ErrorMessage straight to standard error.
        var result = await Launch(new Dictionary<string, string>
        {
            ["AccountSeed__BuildingsPerSide"] = "0"
        });

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("BuildingsPerSide must be set by the field engineer for this deployment.", result.AllOutput);
    }

    [Fact]
    public async Task EmptyStreetName_ExitCode1_NamesTheField()
    {
        // StreetName="" fails the [Required(AllowEmptyStrings = false)] added to AccountSeedOptions.
        var result = await Launch(new Dictionary<string, string>
        {
            ["AccountSeed__StreetName"] = ""
        });

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("StreetName must be set by the field engineer for this deployment.", result.AllOutput);
    }

    [Fact]
    public async Task EmptyNotificationWebhookUrl_ExitCode1_NamesTheField()
    {
        // NotificationWebhookUrl="" fails the [Required(AllowEmptyStrings = false)] added to AccountSeedOptions.
        var result = await Launch(new Dictionary<string, string>
        {
            ["AccountSeed__NotificationWebhookUrl"] = ""
        });

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("NotificationWebhookUrl must be set for this deployment.", result.AllOutput);
    }

    // Options valid, so the app reaches the point where it resolves the pooled DbContext - and the
    // connection string is not there at all. Asserted as "not zero" rather than a specific code on purpose:
    // an unhandled exception exits 0xE0434352 on Windows and something else on Linux, which is where CI runs.
    // What is pinned is that startup fails after the options gate was passed, that Aspire names the connection
    // key, and - because the failure is a database one rather than an options one - that the options gate passed.
    //
    // The key must stay absent, not be filled with a placeholder: a present-but-malformed string ("localhost:5432")
    // gets past Aspire's validation and dies deeper inside Npgsql instead, with
    // "Format of the initialization string does not conform to specification" and no mention of the key.
    [Fact]
    public async Task AMissingDatabaseConnectionString_FailsStartupAndNamesTheConnectionKey()
    {
        var result = await Launch(new Dictionary<string, string>
        {
            ["AccountSeed__StreetName"] = "Test St",
            ["AccountSeed__StartingAddress"] = "100",
            ["AccountSeed__BuildingsPerSide"] = "1",
            ["AccountSeed__NotificationWebhookUrl"] = "https://example.com/webhook",
        });

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("ConnectionString is missing", result.AllOutput);
        Assert.Contains("accountsdb", result.AllOutput);

        // The failure is the database, not the options: a run that had stopped at an options gate would have
        // exited 1 and named an option instead.
        Assert.DoesNotContain("DataAnnotation validation failed", result.AllOutput);
    }

    // A key that is present but not a connection string is the other half of the same gate: Aspire only checks
    // for absence, so the value reaches Npgsql and the app still dies at startup - it just says so in Npgsql's
    // words. Pinned here so a future reader knows why the test above cannot use a placeholder value.
    [Fact]
    public async Task AMalformedDatabaseConnectionString_StillFailsStartup_InsideNpgsql()
    {
        var result = await Launch(new Dictionary<string, string>
        {
            ["AccountSeed__StreetName"] = "Test St",
            ["AccountSeed__StartingAddress"] = "100",
            ["AccountSeed__BuildingsPerSide"] = "1",
            ["AccountSeed__NotificationWebhookUrl"] = "https://example.com/webhook",
            ["ConnectionStrings__accountsdb"] = "localhost:5432",
        });

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Format of the initialization string does not conform to specification", result.AllOutput);
        Assert.DoesNotContain("ConnectionString is missing", result.AllOutput);
    }

    // There is no third exit path to pin, and this test is the closest thing to one: AccountSeedOptions carries
    // no SmokeTest field, and Program.cs has no early-exit switch (no IHostApplicationLifetime request, no
    // "if (options.SmokeTest) return 0"), so the app with valid options reaches app.Run() and blocks - which is
    // also what it does when everything is healthy, and why no test here asserts "the process exited cleanly".
    // What can be pinned instead is the order of the two gates: with nothing configured at all, the app exits 1
    // naming all four options and never reaches the DbContext scope. If a future change moved the validation
    // after the seeding block, that launch would fail inside Npgsql instead - a stack trace where a field
    // engineer should see what to set.
    [Fact]
    public async Task UnconfiguredOptions_FailBeforeTheConnectionStringIsLookedAt()
    {
        var result = await Launch(new Dictionary<string, string>());

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("DataAnnotation validation failed", result.AllOutput);
        Assert.DoesNotContain("ConnectionString is missing", result.AllOutput);
    }

    private sealed record LaunchResult(int ExitCode, string StandardOutput, string StandardError)
    {
        public string AllOutput => StandardOutput + Environment.NewLine + StandardError;
    }

    private static async Task<LaunchResult> Launch(Dictionary<string, string> config, int timeoutMs = 60_000)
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

        // Remove leaked Aspire / infrastructure keys that would let the app reach infrastructure
        // it cannot start (Kafka, schema registry), so the failure stays in the options or
        // database gate rather than surfacing as a connection attempt.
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
        var exitTask = process.WaitForExitAsync();

        if (await Task.WhenAny(exitTask, Task.Delay(timeoutMs)) != exitTask)
        {
            TryKill(process);

            // The kill closes both pipes, so the drains finish; each read is bounded anyway in case the
            // child left a handle open in something it spawned.
            await Task.WhenAny(exitTask, Task.Delay(5_000));
            Assert.Fail(
                $"GridPulse.AccountCustomer did not exit within {timeoutMs / 1000}s.\n" +
                $"stdout:\n{await Text(stdoutTask)}\nstderr:\n{await Text(stderrTask)}");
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

    // A stream that never finished is read with a short grace period rather than awaited forever: a process
    // killed above can leave a pipe held by something it spawned, and "(stream not finished)" is a legible
    // answer in the failure message in that case.
    private static async Task<string> Text(Task<string> readTask)
    {
        if (await Task.WhenAny(readTask, Task.Delay(2_000)) != readTask)
        {
            return "(stream not finished)";
        }

        return await readTask;
    }
}
