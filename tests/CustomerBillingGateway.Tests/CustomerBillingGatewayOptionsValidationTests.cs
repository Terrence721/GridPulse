using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace GridPulse.CustomerBillingGateway.Tests;

/// <summary>
/// CustomerBillingGatewayOptions' DataAnnotations and the startup gate Program.cs puts them behind,
/// checked without launching the app. Mirrors GridOperationsGateway.Tests/GridOperationsGatewayOptionsValidationTests,
/// minus the City/ZipCode pair this options type does not have: AllowedCorsOrigins is the only validated
/// member here, so every "what the operator sees" case below names exactly one field.
///
/// Two layers are covered on purpose. Validator.TryValidateObject on a hand-built instance pins the
/// attributes themselves - which message fires for which value - because that mapping is what an operator
/// reads off the console. AddValidatedOptions on a real host pins the wiring Program.cs relies on: the
/// section name, the numbered array binding AppHost and appsettings.json both use, and that a failing
/// deployment is refused at startup instead of serving a console no browser can reach.
/// </summary>
public sealed class CustomerBillingGatewayOptionsValidationTests
{
    // Spelled exactly as CustomerBillingGatewayOptions.cs writes them, because these strings are the only
    // thing the failure surfaces to an operator, and a test that paraphrases them proves nothing.
    private const string AllowedOriginsMessage =
        "AllowedCorsOrigins must be set (at least one allowed browser origin, e.g. http://localhost:5109).";
    private const string EmptyOriginsMessage =
        "AllowedCorsOrigins must contain at least one origin.";

    private static CustomerBillingGatewayOptions ValidOptions() =>
        new() { AllowedCorsOrigins = ["http://localhost:5109"] };

    private static IList<ValidationResult> Validate(CustomerBillingGatewayOptions options)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(options, new ValidationContext(options), results, validateAllProperties: true);
        return results;
    }

    [Fact]
    public void Validate_FullyConfiguredOptions_ProducesNoErrors()
    {
        var results = Validate(ValidOptions());

        Assert.Empty(results);
    }

    [Fact]
    public void Validate_SingleAllowedOrigin_ProducesNoErrors()
    {
        // The shipped shape: appsettings.json carries one origin for the console's dev server.
        var options = new CustomerBillingGatewayOptions { AllowedCorsOrigins = ["http://localhost:5109"] };

        Assert.Empty(Validate(options));
    }

    [Fact]
    public void Validate_MultipleAllowedOrigins_ProduceNoErrors()
    {
        // Two consoles (or a console on a second port) against the same gateway: the attribute counts
        // entries, it does not narrow the policy to one.
        var options = new CustomerBillingGatewayOptions
        {
            AllowedCorsOrigins = ["http://localhost:5109", "http://localhost:5110"]
        };

        Assert.Empty(Validate(options));
    }

    [Fact]
    public void Validate_EmptyAllowedOrigins_ProducesErrorNamingTheField()
    {
        var options = new CustomerBillingGatewayOptions { AllowedCorsOrigins = [] };

        var result = Assert.Single(Validate(options));

        Assert.Equal(EmptyOriginsMessage, result.ErrorMessage);
        Assert.Equal("AllowedCorsOrigins", Assert.Single(result.MemberNames));
    }

    [Fact]
    public void Validate_AllowedOriginsLeftAtItsDefault_ReportsTheMinLengthErrorNotTheRequiredOne()
    {
        // The initializer is [], not null, so an unset section trips MinLength(1) - and only that. Worth
        // pinning because Program.cs's whole gate rests on the default being an array the validator refuses.
        var options = new CustomerBillingGatewayOptions();

        var result = Assert.Single(Validate(options));

        Assert.Equal(EmptyOriginsMessage, result.ErrorMessage);
        Assert.DoesNotContain(AllowedOriginsMessage, result.ErrorMessage);
    }

    [Fact]
    public void Validate_NullAllowedOrigins_ProducesErrorNamingTheField()
    {
        // Not reachable through binding (a missing key leaves the initializer in place), but the attributes
        // are the contract, and Required is what stops a hand-constructed options object from slipping through.
        var options = new CustomerBillingGatewayOptions { AllowedCorsOrigins = null! };

        var result = Assert.Single(Validate(options));

        Assert.Equal(AllowedOriginsMessage, result.ErrorMessage);
        Assert.Equal("AllowedCorsOrigins", Assert.Single(result.MemberNames));
    }

    [Fact]
    public void Validate_BlankAllowedOrigin_IsAcceptedByTheCurrentAttributes()
    {
        // Documents current behaviour rather than the behaviour someone might want: MinLength counts array
        // entries, so one blank string passes and the gateway would publish a CORS policy matching no real
        // origin. Changing this is a change to the attributes, so it is stated here instead of hidden.
        var blank = new CustomerBillingGatewayOptions { AllowedCorsOrigins = [""] };
        var space = new CustomerBillingGatewayOptions { AllowedCorsOrigins = [" "] };

        Assert.Empty(Validate(blank));
        Assert.Empty(Validate(space));
    }

    [Fact]
    public void Validate_AllFieldsLeftAtTheirDefaults_ProducesExactlyOneError()
    {
        // AllowedCorsOrigins is this options type's only validated member, so a completely unconfigured
        // deployment gets one sentence, not a list. Anything here growing to two means a new required field
        // landed without a test saying what it looks like when missing.
        var results = Validate(new CustomerBillingGatewayOptions());

        var result = Assert.Single(results);
        Assert.Equal(EmptyOriginsMessage, result.ErrorMessage);
    }

    [Fact]
    public void AddValidatedOptions_FullyConfiguredSection_ResolvesTheOptionsAndPassesStartupValidation()
    {
        var builder = NewApplicationBuilder();
        ConfigureSection(builder, ValidOptions());
        builder.AddValidatedOptions<CustomerBillingGatewayOptions>(CustomerBillingGatewayOptions.SectionName);
        using var host = builder.Build();

        var options = host.Services.GetRequiredService<IOptions<CustomerBillingGatewayOptions>>().Value;
        Assert.Equal("http://localhost:5109", Assert.Single(options.AllowedCorsOrigins));

        Assert.True(host.Services.TryValidateStartupOptions<CustomerBillingGatewayOptions>());
        Assert.NotNull(host.Services.TryGetValidatedStartupOptions<CustomerBillingGatewayOptions>());
    }

    [Fact]
    public void AddValidatedOptions_OriginsBindFromNumberedConfigKeys_InOrder()
    {
        // AppHost (CustomerBillingGateway__AllowedCorsOrigins__0) and appsettings.json both spell the array
        // as AllowedCorsOrigins:0 / :1, and Program.cs:18-20 reads that same section for the CORS policy it
        // has to register on the builder. Order is what the policy sees, so a binding that sorted or dropped
        // an entry would break the console's origin match.
        var builder = NewApplicationBuilder();
        var section = CustomerBillingGatewayOptions.SectionName;
        builder.Configuration[$"{section}:AllowedCorsOrigins:0"] = "http://localhost:5109";
        builder.Configuration[$"{section}:AllowedCorsOrigins:1"] = "http://localhost:5110";
        builder.AddValidatedOptions<CustomerBillingGatewayOptions>(CustomerBillingGatewayOptions.SectionName);
        using var host = builder.Build();

        var options = host.Services.GetRequiredService<IOptions<CustomerBillingGatewayOptions>>().Value;
        Assert.Equal(2, options.AllowedCorsOrigins.Length);
        Assert.Equal("http://localhost:5109", options.AllowedCorsOrigins[0]);
        Assert.Equal("http://localhost:5110", options.AllowedCorsOrigins[1]);
        Assert.True(host.Services.TryValidateStartupOptions<CustomerBillingGatewayOptions>());
    }

    [Fact]
    public void AddValidatedOptions_SectionWithNoOriginsKey_KeepsTheEmptyArrayDefaultAndFailsStartup()
    {
        // The realistic broken deployment: the section exists but the origins array was left out of
        // appsettings.json. Binding does not null the property, it leaves the [] initializer, and startup has
        // to refuse it here rather than serve a customer console no browser can reach.
        var builder = NewApplicationBuilder();
        builder.AddValidatedOptions<CustomerBillingGatewayOptions>(CustomerBillingGatewayOptions.SectionName);
        using var host = builder.Build();

        using var console = new ConsoleErrorCapture();
        Assert.Null(host.Services.TryGetValidatedStartupOptions<CustomerBillingGatewayOptions>());

        var written = console.Output;
        Assert.Contains("DataAnnotation validation failed for 'CustomerBillingGatewayOptions'", written);
        Assert.Contains("'AllowedCorsOrigins'", written);
        Assert.Contains(EmptyOriginsMessage, written);
    }

    [Fact]
    public void AddValidatedOptions_OptionsUnderADifferentSectionName_AreNotSeen()
    {
        // Program.cs:13 passes CustomerBillingGatewayOptions.SectionName explicitly. Values parked anywhere
        // else leave the origins array at its default, which the gate then refuses.
        var builder = NewApplicationBuilder();
        builder.Configuration["CustomerBillingGatewayOverride:AllowedCorsOrigins:0"] = "http://localhost:5109";
        builder.AddValidatedOptions<CustomerBillingGatewayOptions>(CustomerBillingGatewayOptions.SectionName);
        using var host = builder.Build();

        using var console = new ConsoleErrorCapture();
        Assert.Null(host.Services.TryGetValidatedStartupOptions<CustomerBillingGatewayOptions>());
    }

    [Fact]
    public async Task AddValidatedOptions_RegistersStartupValidator_ThatRejectsAnEmptyOriginsArray()
    {
        // No origins keys at all: binding leaves the [] initializer in place, which is the value the validator
        // has to refuse before UsageAnomalyRelayConsumer ever starts relaying to a hub nothing can connect to.
        // The keys are omitted rather than set to one empty element - one element holding "" is still a
        // one-element array, and MinLength(1) lets it through.
        var builder = NewApplicationBuilder();
        builder.AddValidatedOptions<CustomerBillingGatewayOptions>(CustomerBillingGatewayOptions.SectionName);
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
        builder.AddValidatedOptions<CustomerBillingGatewayOptions>(CustomerBillingGatewayOptions.SectionName);
        using var host = builder.Build();

        await host.Services.GetRequiredService<IAsyncStartupValidator>()
            .ValidateAsync(CancellationToken.None);
    }

    private static HostApplicationBuilder NewApplicationBuilder() =>
        Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { ApplicationName = "CustomerBillingGateway.Tests" });

    // Written through the configuration keys rather than a bound object, because that is how the real
    // deployment supplies these values (AppHost's CustomerBillingGateway__* environment variables and
    // appsettings.json).
    private static void ConfigureSection(HostApplicationBuilder builder, CustomerBillingGatewayOptions options)
    {
        var section = CustomerBillingGatewayOptions.SectionName;
        for (var i = 0; i < options.AllowedCorsOrigins.Length; i++)
        {
            builder.Configuration[$"{section}:AllowedCorsOrigins:{i}"] = options.AllowedCorsOrigins[i];
        }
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
