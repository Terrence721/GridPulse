using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace GridPulse.GridOperations.Tests;

// Two levels, mirroring UsageAggregation's options tests, because Program.cs reaches these options through
// two different surfaces. The Validator-level tests pin what each [Range] itself accepts and reports, field
// by field. The host-level tests run the same options through AddValidatedOptions +
// TryValidateStartupOptions - the exact pair Program.cs calls at Program.cs:13 and Program.cs:51 - so a
// registration mistake (wrong section name, a missing ValidateOnStart, an error message the operator would
// never see) fails here rather than only at run time.
//
// Neither field has a default, so an unconfigured GridOperations section reports both - which is what the
// `return 1` at Program.cs:53 exists to catch. appsettings.json ships 10 and 60, so nothing here reads that
// file (Host.CreateEmptyApplicationBuilder does not) and every configured value is written explicitly.
public sealed class GridOperationsOptionsValidationTests
{
    private static GridOperationsOptions ValidOptions() => new()
    {
        CorrelationAddressWindow = 10,
        CorrelationTimeWindowSeconds = 60
    };

    private static IList<ValidationResult> Validate(GridOperationsOptions options)
    {
        var context = new ValidationContext(options);
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(options, context, results, validateAllProperties: true);
        return results;
    }

    [Fact]
    public void Validate_FullyConfiguredOptions_ProducesNoErrors()
    {
        Assert.Empty(Validate(ValidOptions()));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(9999)]
    [InlineData(int.MaxValue)]
    public void Validate_PositiveCorrelationAddressWindow_ProducesNoErrors(int value)
    {
        var options = ValidOptions();
        options.CorrelationAddressWindow = value;

        Assert.Empty(Validate(options));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-25)]
    [InlineData(int.MinValue)]
    public void Validate_NonPositiveCorrelationAddressWindow_ProducesErrorNamingTheField(int value)
    {
        // OutageCorrelator compares |anomaly.StreetNumber - draft.StreetNumber| against this window. Zero
        // would correlate only an identical house number and a negative one nothing at all, so the service
        // would run quietly without ever grouping an anomaly with the drafts around it.
        var options = ValidOptions();
        options.CorrelationAddressWindow = value;

        var results = Validate(options);

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(GridOperationsOptions.CorrelationAddressWindow)));
        Assert.Contains(
            results,
            r => r.ErrorMessage == "CorrelationAddressWindow must be set to the maximum street-number distance between correlated anomalies.");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(60)]
    [InlineData(86400)]
    [InlineData(int.MaxValue)]
    public void Validate_PositiveCorrelationTimeWindowSeconds_ProducesNoErrors(int value)
    {
        var options = ValidOptions();
        options.CorrelationTimeWindowSeconds = value;

        Assert.Empty(Validate(options));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void Validate_NonPositiveCorrelationTimeWindowSeconds_ProducesErrorNamingTheField(int value)
    {
        // The same correlator compares the elapsed seconds between the anomaly and each draft against this.
        // A non-positive window makes every draft too old, so anomalies would each spawn a new draft forever
        // instead of being matched to the outage nearby.
        var options = ValidOptions();
        options.CorrelationTimeWindowSeconds = value;

        var results = Validate(options);

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(GridOperationsOptions.CorrelationTimeWindowSeconds)));
        Assert.Contains(
            results,
            r => r.ErrorMessage == "CorrelationTimeWindowSeconds must be set to the maximum time gap between correlated anomalies.");
    }

    [Fact]
    public void Validate_AllFieldsUnset_ProducesBothErrors()
    {
        // Both, not one: neither option has a working default, so an entirely unconfigured GridOperations
        // section fails on every field at once rather than one per restart.
        var results = Validate(new GridOperationsOptions());

        Assert.Equal(2, results.Count);
    }

    [Fact]
    public void AddValidatedOptions_FullyConfiguredSection_ResolvesTheOptionsAndPassesStartupValidation()
    {
        var builder = NewApplicationBuilder();
        ConfigureSection(builder, ValidOptions());
        builder.AddValidatedOptions<GridOperationsOptions>(GridOperationsOptions.SectionName);
        using var host = builder.Build();

        var options = host.Services.GetRequiredService<IOptions<GridOperationsOptions>>().Value;
        Assert.Equal(10, options.CorrelationAddressWindow);
        Assert.Equal(60, options.CorrelationTimeWindowSeconds);

        Assert.True(host.Services.TryValidateStartupOptions<GridOperationsOptions>());
        Assert.NotNull(host.Services.TryGetValidatedStartupOptions<GridOperationsOptions>());
    }

    [Fact]
    public void AddValidatedOptions_ZeroCorrelationAddressWindow_ReturnsNullAndNamesTheFieldToConsole()
    {
        var builder = NewApplicationBuilder();
        ConfigureSection(builder, ValidOptions());
        builder.Configuration[$"{GridOperationsOptions.SectionName}:CorrelationAddressWindow"] = "0";
        builder.AddValidatedOptions<GridOperationsOptions>(GridOperationsOptions.SectionName);
        using var host = builder.Build();

        // This is the exact call Program.cs makes; the null it returns is what Program.cs turns into
        // `return 1`, and the console text is what the operator reads to fix it.
        using var console = new ConsoleErrorCapture();

        Assert.Null(host.Services.TryGetValidatedStartupOptions<GridOperationsOptions>());

        var written = console.Output;
        Assert.Contains("DataAnnotation validation failed for 'GridOperationsOptions'", written);
        Assert.Contains("'CorrelationAddressWindow'", written);
        Assert.Contains(
            "CorrelationAddressWindow must be set to the maximum street-number distance between correlated anomalies.",
            written);

        // Only the offending field is named: the other one is still configured, so the operator is not sent
        // hunting for a problem that is not there.
        Assert.DoesNotContain("CorrelationTimeWindowSeconds must be set", written);
    }

    [Fact]
    public void AddValidatedOptions_NegativeCorrelationTimeWindowSeconds_TryValidateReportsFalse()
    {
        var builder = NewApplicationBuilder();
        ConfigureSection(builder, ValidOptions());
        builder.Configuration[$"{GridOperationsOptions.SectionName}:CorrelationTimeWindowSeconds"] = "-1";
        builder.AddValidatedOptions<GridOperationsOptions>(GridOperationsOptions.SectionName);
        using var host = builder.Build();

        using var console = new ConsoleErrorCapture();
        Assert.False(host.Services.TryValidateStartupOptions<GridOperationsOptions>());
    }

    [Fact]
    public void AddValidatedOptions_UnconfiguredSection_ReportsBothFieldsAtOnce()
    {
        // Nothing is configured here at all: Host.CreateEmptyApplicationBuilder does not read
        // appsettings.json, so the section is empty even though the deployed service ships 10 and 60 in it.
        var builder = NewApplicationBuilder();
        builder.AddValidatedOptions<GridOperationsOptions>(GridOperationsOptions.SectionName);
        using var host = builder.Build();

        using var console = new ConsoleErrorCapture();
        Assert.Null(host.Services.TryGetValidatedStartupOptions<GridOperationsOptions>());

        var written = console.Output;
        Assert.Contains("CorrelationAddressWindow", written);
        Assert.Contains("CorrelationTimeWindowSeconds", written);
    }

    [Fact]
    public void AddValidatedOptions_OptionsUnderADifferentSectionName_AreNotSeen()
    {
        // Program.cs passes GridOperationsOptions.SectionName explicitly. Values parked under any other
        // section leave both fields unset, which is the failure the exit-1 path exists for.
        var builder = NewApplicationBuilder();
        builder.Configuration["GridOperationsOverride:CorrelationAddressWindow"] = "10";
        builder.Configuration["GridOperationsOverride:CorrelationTimeWindowSeconds"] = "60";
        builder.AddValidatedOptions<GridOperationsOptions>(GridOperationsOptions.SectionName);
        using var host = builder.Build();

        using var console = new ConsoleErrorCapture();
        Assert.Null(host.Services.TryGetValidatedStartupOptions<GridOperationsOptions>());
    }

    [Fact]
    public async Task AddValidatedOptions_RegistersStartupValidator_ThatRejectsZeroCorrelationAddressWindow()
    {
        var builder = NewApplicationBuilder();
        ConfigureSection(builder, ValidOptions());
        builder.Configuration[$"{GridOperationsOptions.SectionName}:CorrelationAddressWindow"] = "0";
        builder.AddValidatedOptions<GridOperationsOptions>(GridOperationsOptions.SectionName);
        using var host = builder.Build();

        // IAsyncStartupValidator is what the host runs before any hosted service starts, so this is the
        // surface ValidateOnStart is reachable through: UsageAnomalyConsumer never sees an unusable window.
        var validator = host.Services.GetRequiredService<IAsyncStartupValidator>();

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(
            () => validator.ValidateAsync(TestContext.Current.CancellationToken));
        Assert.Contains(
            "CorrelationAddressWindow must be set to the maximum street-number distance between correlated anomalies.",
            exception.Message);
    }

    [Fact]
    public async Task AddValidatedOptions_RegistersStartupValidator_ThatAcceptsAConfiguredDeployment()
    {
        var builder = NewApplicationBuilder();
        ConfigureSection(builder, ValidOptions());
        builder.AddValidatedOptions<GridOperationsOptions>(GridOperationsOptions.SectionName);
        using var host = builder.Build();

        await host.Services.GetRequiredService<IAsyncStartupValidator>()
            .ValidateAsync(TestContext.Current.CancellationToken);
    }

    private static HostApplicationBuilder NewApplicationBuilder() =>
        Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { ApplicationName = "GridOperations.Tests" });

    // Written through the configuration keys rather than a bound object, because that is how the real
    // deployment supplies these values (AppHost's GridOperations__* environment variables and appsettings.json).
    private static void ConfigureSection(HostApplicationBuilder builder, GridOperationsOptions options)
    {
        var section = GridOperationsOptions.SectionName;
        builder.Configuration[$"{section}:CorrelationAddressWindow"] = options.CorrelationAddressWindow.ToString();
        builder.Configuration[$"{section}:CorrelationTimeWindowSeconds"] = options.CorrelationTimeWindowSeconds.ToString();
    }

    /// <summary>
    /// Redirects Console.Error for the duration of a test so TryGetValidatedStartupOptions' own reporting can
    /// be read back; restored on dispose so a later test in the process is unaffected.
    /// </summary>
    private sealed class ConsoleErrorCapture : IDisposable
    {
        private readonly TextWriter _original = Console.Error;
        private readonly StringWriter _captured = new();

        public ConsoleErrorCapture() => Console.SetError(_captured);

        public string Output => _captured.ToString();

        public void Dispose() => Console.SetError(_original);
    }
}
