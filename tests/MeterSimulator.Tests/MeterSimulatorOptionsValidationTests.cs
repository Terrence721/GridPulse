using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace GridPulse.MeterSimulator.Tests;

/// <summary>
/// Two levels, because Program.cs reaches these options through two different surfaces. The
/// Validator-level tests pin what each attribute itself accepts and reports, field by field. The
/// host-level tests run the same options through AddValidatedOptions +
/// TryGetValidatedStartupOptions - the exact pair Program.cs calls - so a registration mistake
/// (wrong section name, a missing ValidateOnStart, an error message the field engineer would never
/// see) fails here rather than only at run time.
/// </summary>
public sealed class MeterSimulatorOptionsValidationTests
{
    private static MeterSimulatorOptions ValidOptions() => new()
    {
        StreetName = "Elm St",
        StartingAddress = 100,
        BuildingsPerSide = 14,
        City = "Lansing",
        ZipCode = "48933"
    };

    private static IList<ValidationResult> Validate(MeterSimulatorOptions options)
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

    [Fact]
    public void Validate_DefaultIntervalSeconds_IsAccepted()
    {
        // ValidOptions() never sets IntervalSeconds, so an empty result set here is also the proof
        // that the Range attribute leaves the default (5) valid: an unset option still starts.
        var options = ValidOptions();

        Assert.Equal(5, options.IntervalSeconds);
        Assert.Empty(Validate(options));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(60)]
    [InlineData(int.MaxValue)]
    public void Validate_PositiveIntervalSeconds_ProducesNoErrors(int intervalSeconds)
    {
        var options = ValidOptions();
        options.IntervalSeconds = intervalSeconds;

        Assert.Empty(Validate(options));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-5)]
    [InlineData(int.MinValue)]
    public void Validate_NonPositiveIntervalSeconds_ProducesErrorNamingTheFieldAndItsRange(int intervalSeconds)
    {
        // Worker.cs turns this value straight into TimeSpan.FromSeconds(...) and the reading
        // cadence, so 0 or a negative number is not a value to tolerate.
        var options = ValidOptions();
        options.IntervalSeconds = intervalSeconds;

        var results = Validate(options);

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(MeterSimulatorOptions.IntervalSeconds)));
        Assert.Contains(results, r => r.ErrorMessage == "IntervalSeconds must be a positive number of seconds.");
    }

    [Fact]
    public void Validate_MissingStreetName_ProducesError()
    {
        var options = ValidOptions();
        options.StreetName = "";

        var results = Validate(options);

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(MeterSimulatorOptions.StreetName)));
    }

    [Fact]
    public void Validate_ZeroStartingAddress_ProducesError()
    {
        var options = ValidOptions();
        options.StartingAddress = 0;

        var results = Validate(options);

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(MeterSimulatorOptions.StartingAddress)));
    }

    [Fact]
    public void Validate_NegativeStartingAddress_ProducesError()
    {
        var options = ValidOptions();
        options.StartingAddress = -100;

        var results = Validate(options);

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(MeterSimulatorOptions.StartingAddress)));
    }

    [Fact]
    public void Validate_ZeroBuildingsPerSide_ProducesError()
    {
        var options = ValidOptions();
        options.BuildingsPerSide = 0;

        var results = Validate(options);

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(MeterSimulatorOptions.BuildingsPerSide)));
    }

    [Fact]
    public void Validate_NegativeBuildingsPerSide_ProducesError()
    {
        var options = ValidOptions();
        options.BuildingsPerSide = -14;

        var results = Validate(options);

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(MeterSimulatorOptions.BuildingsPerSide)));
    }

    [Fact]
    public void Validate_MissingCity_ProducesError()
    {
        var options = ValidOptions();
        options.City = "";

        var results = Validate(options);

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(MeterSimulatorOptions.City)));
    }

    [Fact]
    public void Validate_MissingZipCode_ProducesError()
    {
        var options = ValidOptions();
        options.ZipCode = "";

        var results = Validate(options);

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(MeterSimulatorOptions.ZipCode)));
    }

    [Fact]
    public void Validate_AllFieldsUnset_ProducesFiveErrors()
    {
        // Five, not six: IntervalSeconds is the one option with a working default, so an entirely
        // unconfigured section reports the five field-engineer settings and nothing else.
        var options = new MeterSimulatorOptions();

        var results = Validate(options);

        Assert.Equal(5, results.Count);
    }

    [Fact]
    public void AddValidatedOptions_FullyConfiguredSection_ResolvesTheOptionsAndPassesStartupValidation()
    {
        var builder = NewApplicationBuilder();
        ConfigureSection(builder, ValidOptions());
        builder.AddValidatedOptions<MeterSimulatorOptions>(MeterSimulatorOptions.SectionName);
        using var host = builder.Build();

        var options = host.Services.GetRequiredService<IOptions<MeterSimulatorOptions>>().Value;
        Assert.Equal("Elm St", options.StreetName);
        Assert.Equal(100, options.StartingAddress);
        Assert.Equal(14, options.BuildingsPerSide);
        Assert.Equal("Lansing", options.City);
        Assert.Equal("48933", options.ZipCode);
        Assert.Equal(5, options.IntervalSeconds);

        Assert.True(host.Services.TryValidateStartupOptions<MeterSimulatorOptions>());
        Assert.NotNull(host.Services.TryGetValidatedStartupOptions<MeterSimulatorOptions>());
    }

    [Fact]
    public void AddValidatedOptions_NonPositiveIntervalSeconds_ReturnsNullAndWritesItsOwnMessageToConsole()
    {
        var builder = NewApplicationBuilder();
        ConfigureSection(builder, ValidOptions());
        builder.Configuration[$"{MeterSimulatorOptions.SectionName}:IntervalSeconds"] = "0";
        builder.AddValidatedOptions<MeterSimulatorOptions>(MeterSimulatorOptions.SectionName);
        using var host = builder.Build();

        // This is the exact call Program.cs makes, and the null it returns is what Program.cs turns
        // into `return 1`; the console text is what the field engineer would read to fix it.
        using var console = new ConsoleErrorCapture();

        Assert.Null(host.Services.TryGetValidatedStartupOptions<MeterSimulatorOptions>());

        var written = console.Output;
        Assert.Contains("DataAnnotation validation failed for 'MeterSimulatorOptions'", written);
        Assert.Contains("'IntervalSeconds'", written);
        Assert.Contains("IntervalSeconds must be a positive number of seconds.", written);
    }

    [Fact]
    public void AddValidatedOptions_NonPositiveIntervalSeconds_TryValidateReportsFalse()
    {
        var builder = NewApplicationBuilder();
        ConfigureSection(builder, ValidOptions());
        builder.Configuration[$"{MeterSimulatorOptions.SectionName}:IntervalSeconds"] = "-5";
        builder.AddValidatedOptions<MeterSimulatorOptions>(MeterSimulatorOptions.SectionName);
        using var host = builder.Build();

        using var console = new ConsoleErrorCapture();
        Assert.False(host.Services.TryValidateStartupOptions<MeterSimulatorOptions>());
    }

    [Fact]
    public void AddValidatedOptions_UnconfiguredSection_ReportsEveryFieldEngineerSettingAtOnce()
    {
        var builder = NewApplicationBuilder();
        builder.AddValidatedOptions<MeterSimulatorOptions>(MeterSimulatorOptions.SectionName);
        using var host = builder.Build();

        using var console = new ConsoleErrorCapture();

        Assert.Null(host.Services.TryGetValidatedStartupOptions<MeterSimulatorOptions>());

        var written = console.Output;
        Assert.Contains("StreetName", written);
        Assert.Contains("StartingAddress", written);
        Assert.Contains("BuildingsPerSide", written);
        Assert.Contains("City", written);
        Assert.Contains("ZipCode", written);
        Assert.DoesNotContain("IntervalSeconds", written);
    }

    [Fact]
    public void AddValidatedOptions_OptionsUnderADifferentSectionName_AreNotSeen()
    {
        // Program.cs passes MeterSimulatorOptions.SectionName explicitly; a section the simulator
        // does not read leaves every required field unset, which is the failure the exit-1 path
        // exists for.
        var builder = NewApplicationBuilder();
        builder.Configuration["MeterSimulatorOverride:StreetName"] = "Elm St";
        builder.Configuration["MeterSimulatorOverride:StartingAddress"] = "100";
        builder.Configuration["MeterSimulatorOverride:BuildingsPerSide"] = "14";
        builder.Configuration["MeterSimulatorOverride:City"] = "Lansing";
        builder.Configuration["MeterSimulatorOverride:ZipCode"] = "48933";
        builder.AddValidatedOptions<MeterSimulatorOptions>(MeterSimulatorOptions.SectionName);
        using var host = builder.Build();

        using var console = new ConsoleErrorCapture();
        Assert.Null(host.Services.TryGetValidatedStartupOptions<MeterSimulatorOptions>());
    }

    [Fact]
    public void AddValidatedOptions_RegistersStartupValidator_ThatRejectsNonPositiveIntervalSeconds()
    {
        var builder = NewApplicationBuilder();
        ConfigureSection(builder, ValidOptions());
        builder.Configuration[$"{MeterSimulatorOptions.SectionName}:IntervalSeconds"] = "0";
        builder.AddValidatedOptions<MeterSimulatorOptions>(MeterSimulatorOptions.SectionName);
        using var host = builder.Build();

        // IStartupValidator is what the host runs before any hosted service starts, so this is the
        // surface ValidateOnStart is reachable through: the Worker never sees an invalid interval.
        var validator = host.Services.GetRequiredService<IStartupValidator>();

        var exception = Assert.Throws<OptionsValidationException>(validator.Validate);
        Assert.Contains("IntervalSeconds must be a positive number of seconds.", exception.Message);
    }

    [Fact]
    public void AddValidatedOptions_RegistersStartupValidator_ThatAcceptsAConfiguredDeployment()
    {
        var builder = NewApplicationBuilder();
        ConfigureSection(builder, ValidOptions());
        builder.AddValidatedOptions<MeterSimulatorOptions>(MeterSimulatorOptions.SectionName);
        using var host = builder.Build();

        host.Services.GetRequiredService<IStartupValidator>().Validate();
    }

    private static HostApplicationBuilder NewApplicationBuilder() =>
        Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { ApplicationName = "MeterSimulator.Tests" });

    // Written through the configuration keys rather than a bound object, because that is how the
    // real deployment supplies these values (AppHost's MeterSimulator__* environment variables and
    // appsettings.json).
    private static void ConfigureSection(HostApplicationBuilder builder, MeterSimulatorOptions options)
    {
        var section = MeterSimulatorOptions.SectionName;
        builder.Configuration[$"{section}:IntervalSeconds"] = options.IntervalSeconds.ToString();
        builder.Configuration[$"{section}:StreetName"] = options.StreetName;
        builder.Configuration[$"{section}:StartingAddress"] = options.StartingAddress.ToString();
        builder.Configuration[$"{section}:BuildingsPerSide"] = options.BuildingsPerSide.ToString();
        builder.Configuration[$"{section}:City"] = options.City;
        builder.Configuration[$"{section}:ZipCode"] = options.ZipCode;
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
