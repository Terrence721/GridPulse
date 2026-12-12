using System.ComponentModel.DataAnnotations;
using GridPulse.GridOperationsGateway;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace GridPulse.GridOperationsGateway.Tests;

// Two levels, because Program.cs reaches these options through two different surfaces: the CORS origins are
// read straight out of IConfiguration on the builder (Program.cs:18-20), while the validated options are only
// reachable after Build() through TryValidateStartupOptions (Program.cs:58). The Validator-level tests pin what
// each attribute itself accepts and reports, field by field. The host-level tests run the same values through
// AddValidatedOptions (Program.cs:13) + TryValidateStartupOptions, so a registration mistake - wrong section
// name, a missing ValidateOnStart, an error message the operator would never see - fails here instead of only
// at run time.
//
// Unlike GridOperations' options, all three of these have initializers, so an unconfigured section does not
// report "unset" the same way: AllowedCorsOrigins falls back to an empty array, which the [MinLength(1)]
// attribute - not the [Required] one - is what rejects. Every accepted/rejected row below is the message an
// operator would actually read from `return 1` at Program.cs:60.
public sealed class GridOperationsGatewayOptionsValidationTests
{
    private const string AllowedOriginsMessage =
        "AllowedCorsOrigins must be set (at least one allowed browser origin, e.g. http://localhost:5173).";
    private const string EmptyOriginsMessage = "AllowedCorsOrigins must contain at least one origin.";
    private const string CityMessage =
        "City must be set (used to geocode work order/outage addresses for Street View links).";
    private const string ZipCodeMessage =
        "ZipCode must be set (used to geocode work order/outage addresses for Street View links).";

    // The values appsettings.json plus Aspire's GridOperationsGateway__City/__ZipCode supply in a real
    // deployment - appsettings.json only carries the origin, so the city pair is what the AppHost adds.
    private static GridOperationsGatewayOptions ValidOptions() => new()
    {
        AllowedCorsOrigins = ["http://localhost:5173"],
        City = "Detroit",
        ZipCode = "48201"
    };

    private static IList<ValidationResult> Validate(GridOperationsGatewayOptions options)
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
    [InlineData("http://localhost:5173")]
    [InlineData("https://grid-ops.example.com")]
    [InlineData("http://localhost:5107")]
[InlineData("null")] // CORS treats the literal "null" origin as "no Origin header"; a real value, not an absence
    public void Validate_SingleAllowedOrigin_ProducesNoErrors(string origin)
    {
        var options = ValidOptions();
        options.AllowedCorsOrigins = [origin];

        Assert.Empty(Validate(options));
    }

    [Fact]
    public void Validate_MultipleAllowedOrigins_ProduceNoErrors()
    {
        // Both the Vite dev origin and the console's own configured port are listed in a real deployment, so
        // the array has to carry more than one entry without tripping anything.
        var options = ValidOptions();
        options.AllowedCorsOrigins = ["http://localhost:5173", "http://localhost:5107"];

        Assert.Empty(Validate(options));
    }

    [Fact]
    public void Validate_EmptyAllowedOrigins_ProducesErrorNamingTheField()
    {
        // The initializer's own value. Nothing in the deployment overrode the section, so the array exists but
        // carries no origin - AddGatewayCors would build a policy WithOrigins([]) that rejects every browser,
        // which is a silently broken console rather than a startup failure without this attribute.
        var options = ValidOptions();
        options.AllowedCorsOrigins = [];

        var results = Validate(options);

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(GridOperationsGatewayOptions.AllowedCorsOrigins)));
        Assert.Contains(results, r => r.ErrorMessage == EmptyOriginsMessage);
    }

    [Fact]
    public void Validate_AllowedOriginsLeftAtItsDefault_ReportsTheMinLengthErrorNotTheRequiredOne()
    {
        // A brand-new options object never assigns the property, so it holds the [] initializer rather than
        // null. Required sees a non-null value and passes; MinLength is the attribute that actually fires, and
        // the two messages name different fixes (set the section vs. add an entry).
        var results = Validate(new GridOperationsGatewayOptions { City = "Detroit", ZipCode = "48201" });

        Assert.Contains(results, r => r.ErrorMessage == EmptyOriginsMessage);
        Assert.DoesNotContain(results, r => r.ErrorMessage == AllowedOriginsMessage);
    }

    [Fact]
    public void Validate_NullAllowedOrigins_ProducesErrorNamingTheField()
    {
        // The only way the [Required] message is reachable: something explicitly assigned null (a section
        // written as "AllowedCorsOrigins": null, or code that cleared the array).
        var options = ValidOptions();
        options.AllowedCorsOrigins = null!;

        var results = Validate(options);

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(GridOperationsGatewayOptions.AllowedCorsOrigins)));
        Assert.Contains(results, r => r.ErrorMessage == AllowedOriginsMessage);
    }

    // Deliberately documented as accepted rather than rejected: Required(AllowEmptyStrings = false) is only on
    // City/ZipCode, and AllowedCorsOrigins carries a plain [Required] plus [MinLength(1)], both of which count
    // a single blank entry as content. An origin of "" or " " is not a URL any browser will match, so the
    // policy it produces rejects every request while the options validate clean - pinned here so a future
    // tightening of this attribute is a deliberate change rather than a surprise.
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void Validate_BlankAllowedOrigin_IsAcceptedByTheCurrentAttributes(string origin)
    {
        var options = ValidOptions();
        options.AllowedCorsOrigins = [origin];

        Assert.Empty(Validate(options));
    }

    [Theory]
    [InlineData("Detroit", "48201")]
    [InlineData("Dearborn Heights", "48127")]
    [InlineData("Grosse Pointe Woods", "48236")]
    public void Validate_CityAndZipCodePair_ProducesNoErrors(string city, string zipCode)
    {
        var options = ValidOptions();
        options.City = city;
        options.ZipCode = zipCode;

        Assert.Empty(Validate(options));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void Validate_BlankCity_ProducesErrorNamingTheField(string city)
    {
        // CensusGeocoder builds its one-line address from this at CensusGeocoder.cs:12; an empty city sends the
        // Census endpoint "123 Main St, , MI 48201", which returns no match, so every Street View link comes
        // back as a 404 rather than a map.
        var options = ValidOptions();
        options.City = city;

        var results = Validate(options);

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(GridOperationsGatewayOptions.City)));
        Assert.Contains(results, r => r.ErrorMessage == CityMessage);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void Validate_BlankZipCode_ProducesErrorNamingTheField(string zipCode)
    {
        var options = ValidOptions();
        options.ZipCode = zipCode;

        var results = Validate(options);

        Assert.Contains(results, r => r.MemberNames.Contains(nameof(GridOperationsGatewayOptions.ZipCode)));
        Assert.Contains(results, r => r.ErrorMessage == ZipCodeMessage);
    }

    [Fact]
    public void Validate_AllFieldsLeftAtTheirDefaults_ProducesThreeErrors()
    {
        // All three at once, so one restart tells the operator the section is entirely missing rather than
        // sending them back after each fix. The origins half reports the MinLength wording, per the default
        // case above.
        var results = Validate(new GridOperationsGatewayOptions());

        Assert.Equal(3, results.Count);
        Assert.Contains(results, r => r.ErrorMessage == EmptyOriginsMessage);
        Assert.Contains(results, r => r.ErrorMessage == CityMessage);
        Assert.Contains(results, r => r.ErrorMessage == ZipCodeMessage);
    }

    [Fact]
    public void AddValidatedOptions_FullyConfiguredSection_ResolvesTheOptionsAndPassesStartupValidation()
    {
        var builder = NewApplicationBuilder();
        ConfigureSection(builder, ValidOptions());
        builder.AddValidatedOptions<GridOperationsGatewayOptions>(GridOperationsGatewayOptions.SectionName);
        using var host = builder.Build();

        var options = host.Services.GetRequiredService<IOptions<GridOperationsGatewayOptions>>().Value;
        Assert.Equal("http://localhost:5173", Assert.Single(options.AllowedCorsOrigins));
        Assert.Equal("Detroit", options.City);
        Assert.Equal("48201", options.ZipCode);

        Assert.True(host.Services.TryValidateStartupOptions<GridOperationsGatewayOptions>());
        Assert.NotNull(host.Services.TryGetValidatedStartupOptions<GridOperationsGatewayOptions>());
    }

    [Fact]
    public void AddValidatedOptions_OriginsBindFromNumberedConfigKeys_InOrder()
    {
        // AppHost and appsettings.json both spell the array as AllowedCorsOrigins:0 / :1, and Program.cs:18-20
        // reads the same section for the CORS policy. Order is what the policy sees, so a binding that sorted
        // or dropped an entry would break the console's origin match.
        var builder = NewApplicationBuilder();
        var section = GridOperationsGatewayOptions.SectionName;
        builder.Configuration[$"{section}:AllowedCorsOrigins:0"] = "http://localhost:5173";
        builder.Configuration[$"{section}:AllowedCorsOrigins:1"] = "http://localhost:5107";
        builder.Configuration[$"{section}:City"] = "Detroit";
        builder.Configuration[$"{section}:ZipCode"] = "48201";
        builder.AddValidatedOptions<GridOperationsGatewayOptions>(GridOperationsGatewayOptions.SectionName);
        using var host = builder.Build();

        var options = host.Services.GetRequiredService<IOptions<GridOperationsGatewayOptions>>().Value;
        Assert.Equal(2, options.AllowedCorsOrigins.Length);
        Assert.Equal("http://localhost:5173", options.AllowedCorsOrigins[0]);
        Assert.Equal("http://localhost:5107", options.AllowedCorsOrigins[1]);
        Assert.True(host.Services.TryValidateStartupOptions<GridOperationsGatewayOptions>());
    }

    [Fact]
    public void AddValidatedOptions_SectionWithNoOriginsKey_KeepsTheEmptyArrayDefaultAndFailsStartup()
    {
        // The realistic broken deployment: City/ZipCode supplied by Aspire, the origins array left out of
        // appsettings.json. Binding does not null the property, it leaves the [] initializer, and startup has
        // to refuse it here rather than serve a console no browser can reach.
        var builder = NewApplicationBuilder();
        builder.Configuration[$"{GridOperationsGatewayOptions.SectionName}:City"] = "Detroit";
        builder.Configuration[$"{GridOperationsGatewayOptions.SectionName}:ZipCode"] = "48201";
        builder.AddValidatedOptions<GridOperationsGatewayOptions>(GridOperationsGatewayOptions.SectionName);
        using var host = builder.Build();

        using var console = new ConsoleErrorCapture();
        Assert.Null(host.Services.TryGetValidatedStartupOptions<GridOperationsGatewayOptions>());

        var written = console.Output;
        Assert.Contains("DataAnnotation validation failed for 'GridOperationsGatewayOptions'", written);
        Assert.Contains("'AllowedCorsOrigins'", written);
        Assert.Contains(EmptyOriginsMessage, written);
        Assert.DoesNotContain(CityMessage, written);
    }

    [Fact]
    public void AddValidatedOptions_MissingCityAndZipCode_ReportBothFieldsToConsoleAndPassTheOrigins()
    {
        // Exactly the shipped-appsettings case: AllowedCorsOrigins is in the file, the city pair is not, so
        // the two errors the operator gets name only what is actually missing.
        var builder = NewApplicationBuilder();
        builder.Configuration[$"{GridOperationsGatewayOptions.SectionName}:AllowedCorsOrigins:0"] = "http://localhost:5107";
        builder.AddValidatedOptions<GridOperationsGatewayOptions>(GridOperationsGatewayOptions.SectionName);
        using var host = builder.Build();

        using var console = new ConsoleErrorCapture();
        Assert.Null(host.Services.TryGetValidatedStartupOptions<GridOperationsGatewayOptions>());

        var written = console.Output;
        Assert.Contains(CityMessage, written);
        Assert.Contains(ZipCodeMessage, written);
        Assert.DoesNotContain("AllowedCorsOrigins", written);
    }

    [Fact]
    public void AddValidatedOptions_OptionsUnderADifferentSectionName_AreNotSeen()
    {
        // Program.cs:13 passes GridOperationsGatewayOptions.SectionName explicitly. Values parked anywhere else
        // leave all three fields at their defaults.
        var builder = NewApplicationBuilder();
        builder.Configuration["GridOperationsGatewayOverride:AllowedCorsOrigins:0"] = "http://localhost:5173";
        builder.Configuration["GridOperationsGatewayOverride:City"] = "Detroit";
        builder.Configuration["GridOperationsGatewayOverride:ZipCode"] = "48201";
        builder.AddValidatedOptions<GridOperationsGatewayOptions>(GridOperationsGatewayOptions.SectionName);
        using var host = builder.Build();

        using var console = new ConsoleErrorCapture();
        Assert.Null(host.Services.TryGetValidatedStartupOptions<GridOperationsGatewayOptions>());
    }

    [Fact]
    public async Task AddValidatedOptions_RegistersStartupValidator_ThatRejectsAnEmptyOriginsArray()
    {
        // No origins keys at all: binding leaves the [] initializer in place, which is the value the validator
        // has to refuse before AnomalyRelayConsumer ever starts relaying to a hub nothing can connect to.
        // Omitting the AllowedCorsOrigins keys entirely (rather than setting one element to null) ensures the
        // array stays at its default [] so both [Required] and [MinLength(1)] can fire — setting a single element
        // to null leaves a one-element array holding null, which satisfies both attributes erroneously.
        var builder = NewApplicationBuilder();
        // No ConfigureSection call: the section gets City/ZipCode only, so the origins array is whatever
        // the initializer put there.
        builder.Configuration[$"{GridOperationsGatewayOptions.SectionName}:City"] = "Detroit";
        builder.Configuration[$"{GridOperationsGatewayOptions.SectionName}:ZipCode"] = "48201";
        builder.AddValidatedOptions<GridOperationsGatewayOptions>(GridOperationsGatewayOptions.SectionName);
        using var host = builder.Build();

        // IAsyncStartupValidator is what the host runs before any hosted service starts - the async surface
        // ValidateOnStart is reachable through. Anomalies could otherwise be relayed to the hub while the
        // console that reads them is locked out.
        var validator = host.Services.GetRequiredService<IAsyncStartupValidator>();

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(
            () => validator.ValidateAsync(CancellationToken.None));
        Assert.Contains(EmptyOriginsMessage, exception.Message);
    }

    [Fact]
    public async Task AddValidatedOptions_RegistersStartupValidator_ThatAcceptsAConfiguredDeployment()
    {
        var builder = NewApplicationBuilder();
        ConfigureSection(builder, ValidOptions());
        builder.AddValidatedOptions<GridOperationsGatewayOptions>(GridOperationsGatewayOptions.SectionName);
        using var host = builder.Build();

        await host.Services.GetRequiredService<IAsyncStartupValidator>()
            .ValidateAsync(CancellationToken.None);
    }

    private static HostApplicationBuilder NewApplicationBuilder() =>
        Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { ApplicationName = "GridOperationsGateway.Tests" });

    // Written through the configuration keys rather than a bound object, because that is how the real deployment
    // supplies these values (AppHost's GridOperationsGateway__* environment variables and appsettings.json).
    private static void ConfigureSection(HostApplicationBuilder builder, GridOperationsGatewayOptions options)
    {
        var section = GridOperationsGatewayOptions.SectionName;
        for (var i = 0; i < options.AllowedCorsOrigins.Length; i++)
        {
            builder.Configuration[$"{section}:AllowedCorsOrigins:{i}"] = options.AllowedCorsOrigins[i];
        }

        builder.Configuration[$"{section}:City"] = options.City;
        builder.Configuration[$"{section}:ZipCode"] = options.ZipCode;
    }

    /// <summary>
    /// Redirects Console.Error for the duration of a test so TryGetValidatedStartupOptions' own reporting can be
    /// read back; restored on dispose so a later test in the process is unaffected.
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
