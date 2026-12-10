namespace GridPulse.AppHost.Tests;

/// <summary>
/// Covers the AppHost.cs standalone-mode branches that are *unreachable* under test
/// hosting, as far as the test host safely can — without launching the built AppHost
/// as a standalone child process (see <see cref="TestHosting_SkipsStandaloneOnlyBranches"/>).
///
/// AppHost.cs distinguishes "standalone" (dotnet run / VS / aspire launch of
/// GridPulse.AppHost) from "test host" (the Aspire xunit builder, which hosts the same
/// code behind a different entry assembly) with:
///
///     isStandaloneAppHost =
///         Assembly.GetEntryAssembly()?.GetName().Name ==
///         Assembly.GetExecutingAssembly().GetName().Name;
///
/// Under this test run the entry assembly is the xunit test runner, never
/// GridPulse.AppHost, so <c>isStandaloneAppHost</c> is false and three AppHost.cs
/// branches are intentionally skipped:
///
///  * postgres + kafka <c>WithDataVolume()</c> — skipped, so tests get fresh
///    containers and clean Kafka state every run;
///  * <c>MeterSimulator__SmokeTest = "true"</c> — the simulator is parked (its
///    loop is disabled), keeping the test environment deterministic; a standalone
///    run sets it to "false" instead, letting the simulator produce live
///    meter.readings.raw on the shared demo block;
///  * the Windows <c>ApplicationStopping</c> stop-app.ps1 sweep — skipped, because
///    stop-app.ps1 matches the repository path in command lines and walks process
///    ancestry; registered under test hosting it would kill the test host itself.
///
/// These tests assert what the skipped sweep *depends on* (the script exists where
/// AppHost.cs looks for it) and document, as executable invariants, why the other
/// branches must stay skipped here.
///
/// Deliberately NOT in the "AppHost" collection: both assertions read a file path and
/// the entry/executing assembly names, so they need no stood-up stack. Carrying the
/// collection attribute here made xunit construct AppHostAppFixture — a full DCP plus
/// Docker bring-up — just to run them, which is the only reason this project still paid
/// for the Aspire graph. Keeping the attribute off means these two facts run in
/// milliseconds, on any machine, with no Docker.
/// </summary>
public sealed class StandaloneBranchCoverageTests
{
    /// <summary>
    /// The exact stop-app.ps1 path AppHost.cs guards with <c>File.Exists</c> before
    /// invoking it on <c>ApplicationStopping</c>:
    /// <c>Path.GetFullPath(Path.Combine(appHostDirectory, "..", "..", "scripts", "stop-app.ps1"))</c>
    /// — i.e. <c>{repo root}/scripts/stop-app.ps1</c>, where the repo root is the
    /// directory two levels above src/AppHost.
    ///
    /// Under a standalone launch from the built src/AppHost output directory,
    /// <c>appHostDirectory</c> resolves into src/AppHost and the relative walk lands
    /// on the repository root — the same directory <see cref="FindRepositoryRoot"/>
    /// locates for the test process. A missing script silently disables the sweep
    /// (the File.Exists guard at AppHost.cs), so this assertion is the guarantee that
    /// the standalone sweep would actually run.
    /// </summary>
    [Fact]
    public void StopAppScript_Exists_AtThePathTheStandaloneSweepGuards()
    {
        var repositoryRoot = FindRepositoryRoot();
        var stopAppScript = Path.Combine(repositoryRoot, "scripts", "stop-app.ps1");

        Assert.True(
            File.Exists(stopAppScript),
            $"AppHost.cs's ApplicationStopping sweep (Windows, standalone only) guards " +
            $"File.Exists(\"{stopAppScript}\") before invoking it; the script is missing.");
    }

    /// <summary>
    /// Documents and locks in the test-hosting detection invariant: the entry assembly
    /// is the xunit runner, never GridPulse.AppHost, so AppHost.cs's
    /// <c>isStandaloneAppHost</c> is false for every test that runs through this host.
    ///
    /// Consequences, all deliberate:
    ///
    /// * <c>WithDataVolume()</c> on postgres and kafka is skipped → fresh volumes,
    ///   clean Kafka offsets, deterministic integration state;
    /// * <c>MeterSimulator__SmokeTest</c> is "true" → the meter-simulator parks its
    ///   generation loop so it cannot contaminate assertions;
    /// * the <c>ApplicationStopping</c> stop-app.ps1 sweep is never registered → it
    ///   would match repository-path command lines (including this test host) and walk
    ///   process ancestry into dcp.exe, killing the run.
    ///
    /// The flip side is the deliberate decision NOT to launch the built
    /// GridPulse.AppHost as a standalone child process to "cover" those branches:
    /// the same stop-app.ps1 hazard would then run *from that child* with the real
    /// repository path in its command line, and the child's sweep would still match
    /// this test host. The standalone branches are only exercised by a human running
    /// <c>dotnet run</c> in src/AppHost (or VS / aspire), never by the test suite.
    /// </summary>
    [Fact]
    public void TestHosting_SkipsStandaloneOnlyBranches()
    {
        var entryAssembly = System.Reflection.Assembly.GetEntryAssembly();

        // AppHost.cs evaluates its check *inside* GridPulse.AppHost, so its
        // GetExecutingAssembly() is that assembly. Reached here through the
        // Projects.GridPulse_AppHost type Aspire's source generator emits into it.
        //
        // Mirroring the comparison against this test assembly instead misfires: the
        // project builds as an executable (OutputType=Exe) under Microsoft.Testing
        // Platform, so this dll is its own entry assembly — executing assembly and
        // entry assembly are the same name, and a naive mirror reports "standalone",
        // exactly the state that would arm the stop-app.ps1 sweep against the test host.
        var appHostAssembly = typeof(Projects.GridPulse_AppHost).Assembly;

        // AppHost.cs's detection, mirrored against the assembly it actually runs in:
        // a standalone launch starts from GridPulse.AppHost's Main, so its entry
        // assembly is GridPulse.AppHost; a test run's entry assembly is this one.
        var isStandaloneAppHost =
            entryAssembly?.GetName().Name == appHostAssembly.GetName().Name;

        Assert.False(
            isStandaloneAppHost,
            "If the entry assembly were GridPulse.AppHost, the WithDataVolume() " +
            "branches, MeterSimulator__SmokeTest=false, and the ApplicationStopping " +
            "stop-app.ps1 sweep would all be active — and the sweep would kill this " +
            "test host. The Aspire test host must never present itself as standalone.");
    }

    /// <summary>
    /// Walks up from the executing assembly's directory to the repository root — the
    /// directory containing the solution file (GridPulse.slnx) or the .git directory —
    /// the same directory a standalone launch's <c>appHostDirectory/../..</c> walk
    /// lands on.
    /// </summary>
    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(
            Path.GetDirectoryName(typeof(StandaloneBranchCoverageTests).Assembly.Location)!);

        while (directory is not null)
        {
            if (
                directory.EnumerateFiles("GridPulse.slnx").Any()
                || directory.EnumerateFiles("GridPulse.sln").Any()
                || directory.EnumerateDirectories(".git").Any())
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            "Could not locate the GridPulse repository root (GridPulse.slnx or .git) " +
            "while walking up from the test assembly directory.");
    }
}
