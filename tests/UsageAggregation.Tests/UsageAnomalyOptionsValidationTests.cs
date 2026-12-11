using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace GridPulse.UsageAggregation.Tests;

/// <summary>
/// Two levels, mirroring MeterSimulatorOptionsValidationTests, because Program.cs reaches these
/// options through two different surfaces. The Validator-level tests pin what each [Range] itself
/// accepts and reports, field by field. The host-level tests run the same options through
/// AddValidatedOptions + TryValidateStartupOptions - the exact pair Program.cs calls at
/// Program.cs:57 - so a registration mistake (wrong section name, a missing ValidateOnStart, an
/// error message the operator would never see) fails here rather than only at run time.
///
/// Unlike MeterSimulatorOptions, none of these four fields has a default, so an unconfigured
/// section reports all four - which is what the exit-1 path exists to catch.
/// </summary>
public sealed class UsageAnomalyOptionsValidationTests
{
    private static UsageAnomalyOptions ValidOptions() => new()
    {
        ExpectedReadingIntervalSeconds = 5,
        MissedIntervalMultiplier = 6,
        MaxAnomalyLookbackSeconds = 300,
        SweepIntervalSeconds = 10
    };

    private static IList<ValidationResult> Validate(UsageAnomalyOptions options)
    {
        var context = new ValidationContext(options);
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(options, context, results, validateAllProperties: true);
        return results;
    }

    [Fact]
    public void Validate_FullyConfiguredOptions_ProducesNoErrors()
    {
        var results = Validate(ValidOptions());

        Assert.Empty(results);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(3600)]
    [InlineData(int.MaxValue)]
    public void Validate_PositiveExpectedReadingIntervalSeconds_ProducesNoErrors(int value)
    {
        var options = ValidOptions();
        options.ExpectedReadingIntervalSeconds = value;

        Assert.Empty(Validate(options));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-300)]
    [InlineData(int.MinValue)]
    public void Validate_NonPositiveExpectedReadingIntervalSeconds_ProducesErrorNamingTheField(int value)
    {
        // UsageAnomalyProcessor multiplies this by MissedIntervalMultiplier to get the stale-since
        // cutoff; 0 makes every meter stale immediately and a negative number puts the cutoff in the
        // future, so neither is a value to tolerate.
        var options = ValidOptions();
        options.ExpectedReadingIntervalSeconds = value;

        var results = Validate(options);

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(UsageAnomalyOptions.ExpectedReadingIntervalSeconds)));
        Assert.Contains(
            results,
            r => r.ErrorMessage == "ExpectedReadingIntervalSeconds must be set to the meter's normal reading cadence.");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void Validate_NonPositiveMissedIntervalMultiplier_ProducesErrorNamingTheField(int value)
    {
        var options = ValidOptions();
        options.MissedIntervalMultiplier = value;

        var results = Validate(options);

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(UsageAnomalyOptions.MissedIntervalMultiplier)));
        Assert.Contains(
            results,
            r => r.ErrorMessage == "MissedIntervalMultiplier must be set to a positive number of missed intervals before an anomaly is declared.");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(300)]
    [InlineData(int.MaxValue)]
    public void Validate_PositiveMaxAnomalyLookbackSeconds_ProducesNoErrors(int value)
    {
        var options = ValidOptions();
        options.MaxAnomalyLookbackSeconds = value;

        Assert.Empty(Validate(options));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void Validate_NonPositiveMaxAnomalyLookbackSeconds_ProducesErrorNamingTheField(int value)
    {
        // The lower bound of the anomaly window. Zero or negative makes the window empty, so the
        // detector would report nothing forever without ever saying so.
        var options = ValidOptions();
        options.MaxAnomalyLookbackSeconds = value;

        var results = Validate(options);

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(UsageAnomalyOptions.MaxAnomalyLookbackSeconds)));
        Assert.Contains(
            results,
            r => r.ErrorMessage == "MaxAnomalyLookbackSeconds must be set to the maximum age of a reading that can still signal a new anomaly.");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void Validate_NonPositiveSweepIntervalSeconds_ProducesErrorNamingTheField(int value)
    {
        // UsageAnomalyDetector hands this straight to new PeriodicTimer(...), which throws
        // ArgumentOutOfRangeException for a non-positive period - after the host has already
        // reported a clean start.
        var options = ValidOptions();
        options.SweepIntervalSeconds = value;

        var results = Validate(options);

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(UsageAnomalyOptions.SweepIntervalSeconds)));
        Assert.Contains(
            results,
            r => r.ErrorMessage == "SweepIntervalSeconds must be set to how often the detector checks for stale meters.");
    }

    [Fact]
    public void Validate_AllFieldsUnset_ProducesFourErrors()
    {
        // Four, not three: none of these options has a working default, so an entirely unconfigured
        // UsageAnomaly section fails on every one of them.
        var results = Validate(new UsageAnomalyOptions());

        Assert.Equal(4, results.Count);
    }

    [Fact]
    public void AddValidatedOptions_FullyConfiguredSection_ResolvesTheOptionsAndPassesStartupValidation()
    {
        var builder = NewApplicationBuilder();
        ConfigureSection(builder, ValidOptions());
        builder.AddValidatedOptions<UsageAnomalyOptions>(UsageAnomalyOptions.SectionName);
        using var host = builder.Build();

        var options = host.Services.GetRequiredService<IOptions<UsageAnomalyOptions>>().Value;
        Assert.Equal(5, options.ExpectedReadingIntervalSeconds);
        Assert.Equal(6, options.MissedIntervalMultiplier);
        Assert.Equal(300, options.MaxAnomalyLookbackSeconds);
        Assert.Equal(10, options.SweepIntervalSeconds);

        Assert.True(host.Services.TryValidateStartupOptions<UsageAnomalyOptions>());
        Assert.NotNull(host.Services.TryGetValidatedStartupOptions<UsageAnomalyOptions>());
    }

    [Fact]
    public void AddValidatedOptions_NonPositiveSweepIntervalSeconds_ReturnsNullAndNamesTheFieldToConsole()
    {
        var builder = NewApplicationBuilder();
        ConfigureSection(builder, ValidOptions());
        builder.Configuration[$"{UsageAnomalyOptions.SectionName}:SweepIntervalSeconds"] = "0";
        builder.AddValidatedOptions<UsageAnomalyOptions>(UsageAnomalyOptions.SectionName);
        using var host = builder.Build();

        // This is the exact call Program.cs makes; the null it returns is what Program.cs turns into
        // `return 1`, and the console text is what the operator reads to fix it.
        using var console = new ConsoleErrorCapture();

        Assert.Null(host.Services.TryGetValidatedStartupOptions<UsageAnomalyOptions>());

        var written = console.Output;
        Assert.Contains("DataAnnotation validation failed for 'UsageAnomalyOptions'", written);
        Assert.Contains("'SweepIntervalSeconds'", written);
        Assert.Contains("SweepIntervalSeconds must be set to how often the detector checks for stale meters.", written);
    }

    [Fact]
    public void AddValidatedOptions_NonPositiveMaxAnomalyLookbackSeconds_TryValidateReportsFalse()
    {
        var builder = NewApplicationBuilder();
        ConfigureSection(builder, ValidOptions());
        builder.Configuration[$"{UsageAnomalyOptions.SectionName}:MaxAnomalyLookbackSeconds"] = "-1";
        builder.AddValidatedOptions<UsageAnomalyOptions>(UsageAnomalyOptions.SectionName);
        using var host = builder.Build();

        using var console = new ConsoleErrorCapture();
        Assert.False(host.Services.TryValidateStartupOptions<UsageAnomalyOptions>());
    }

    [Fact]
    public void AddValidatedOptions_UnconfiguredSection_ReportsAllFourFieldsAtOnce()
    {
        // Nothing is configured here at all: Host.CreateEmptyApplicationBuilder does not read
        // appsettings.json, so the section is empty and every required field is reported together
        // rather than one per restart.
        var builder = NewApplicationBuilder();
        builder.AddValidatedOptions<UsageAnomalyOptions>(UsageAnomalyOptions.SectionName);
        using var host = builder.Build();

        using var console = new ConsoleErrorCapture();
        Assert.Null(host.Services.TryGetValidatedStartupOptions<UsageAnomalyOptions>());

        var written = console.Output;
        Assert.Contains("ExpectedReadingIntervalSeconds", written);
        Assert.Contains("MissedIntervalMultiplier", written);
        Assert.Contains("MaxAnomalyLookbackSeconds", written);
        Assert.Contains("SweepIntervalSeconds", written);
    }

    [Fact]
    public void AddValidatedOptions_OptionsUnderADifferentSectionName_AreNotSeen()
    {
        // Program.cs passes UsageAnomalyOptions.SectionName explicitly. Values parked under any other
        // section leave every required field unset, which is the failure the exit-1 path exists for.
        var builder = NewApplicationBuilder();
        builder.Configuration["UsageAnomalyOverride:ExpectedReadingIntervalSeconds"] = "5";
        builder.Configuration["UsageAnomalyOverride:MissedIntervalMultiplier"] = "6";
        builder.Configuration["UsageAnomalyOverride:MaxAnomalyLookbackSeconds"] = "300";
        builder.Configuration["UsageAnomalyOverride:SweepIntervalSeconds"] = "10";
        builder.AddValidatedOptions<UsageAnomalyOptions>(UsageAnomalyOptions.SectionName);
        using var host = builder.Build();

        using var console = new ConsoleErrorCapture();
        Assert.Null(host.Services.TryGetValidatedStartupOptions<UsageAnomalyOptions>());
    }

    [Fact]
    public async Task AddValidatedOptions_RegistersStartupValidator_ThatRejectsNonPositiveExpectedReadingIntervalSeconds()
    {
        var builder = NewApplicationBuilder();
        ConfigureSection(builder, ValidOptions());
        builder.Configuration[$"{UsageAnomalyOptions.SectionName}:ExpectedReadingIntervalSeconds"] = "0";
        builder.AddValidatedOptions<UsageAnomalyOptions>(UsageAnomalyOptions.SectionName);
        using var host = builder.Build();

        // IAsyncStartupValidator is what the host runs before any hosted service starts, so this is the
        // surface ValidateOnStart is reachable through: UsageAnomalyDetector never sees an invalid cadence.
        var validator = host.Services.GetRequiredService<IAsyncStartupValidator>();

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(
            () => validator.ValidateAsync(TestContext.Current.CancellationToken));
        Assert.Contains("ExpectedReadingIntervalSeconds must be set to the meter's normal reading cadence.", exception.Message);
    }

    [Fact]
    public async Task AddValidatedOptions_RegistersStartupValidator_ThatAcceptsAConfiguredDeployment()
    {
        var builder = NewApplicationBuilder();
        ConfigureSection(builder, ValidOptions());
        builder.AddValidatedOptions<UsageAnomalyOptions>(UsageAnomalyOptions.SectionName);
        using var host = builder.Build();

        await host.Services.GetRequiredService<IAsyncStartupValidator>()
            .ValidateAsync(TestContext.Current.CancellationToken);
    }

    private static HostApplicationBuilder NewApplicationBuilder() =>
        Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { ApplicationName = "UsageAggregation.Tests" });

    // Written through the configuration keys rather than a bound object, because that is how the real
    // deployment supplies these values (AppHost's UsageAnomaly__* environment variables and appsettings.json).
    private static void ConfigureSection(HostApplicationBuilder builder, UsageAnomalyOptions options)
    {
        var section = UsageAnomalyOptions.SectionName;
        builder.Configuration[$"{section}:ExpectedReadingIntervalSeconds"] = options.ExpectedReadingIntervalSeconds.ToString();
        builder.Configuration[$"{section}:MissedIntervalMultiplier"] = options.MissedIntervalMultiplier.ToString();
        builder.Configuration[$"{section}:MaxAnomalyLookbackSeconds"] = options.MaxAnomalyLookbackSeconds.ToString();
        builder.Configuration[$"{section}:SweepIntervalSeconds"] = options.SweepIntervalSeconds.ToString();
    }

    /// <summary>
    /// Redirects Console.Error for the duration of a test so TryGetValidatedStartupOptions' own
    /// reporting can be read back; restored on dispose so a later test in the process is unaffected.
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
