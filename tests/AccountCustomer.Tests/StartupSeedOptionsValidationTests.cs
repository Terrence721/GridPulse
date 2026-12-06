using System.ComponentModel.DataAnnotations;
using GridPulse.AccountCustomer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace GridPulse.AccountCustomer.Tests;

// Program.cs's startup gate (TryValidateStartupOptions<AccountSeedOptions>), read through the
// same IOptions layer it consults. A fully configured deployment resolves and passes; each
// missing or out-of-range field throws on first .Value access and answers false/null through
// the two Try* helpers - the same shape the Identity suite's startup-secret tests pin.
[Collection("AccountCustomerHosts")]
public sealed class StartupSeedOptionsValidationTests
{
    [Fact]
    public void AConfiguredDeployment_PassesTheStartupValidation()
    {
        using var factory = new AccountCustomerTestWebApplicationFactory();
        var options = factory.Services.GetRequiredService<IOptions<AccountSeedOptions>>();

        // The values a real deployment gets from Aspire; the factory supplies them as env vars.
        Assert.Equal("Test St", options.Value.StreetName);
        Assert.Equal(100, options.Value.StartingAddress);
        Assert.Equal(1, options.Value.BuildingsPerSide);
        Assert.Equal("https://example.com/webhook", options.Value.NotificationWebhookUrl);

        Assert.True(factory.Services.TryValidateStartupOptions<AccountSeedOptions>());
        Assert.NotNull(factory.Services.TryGetValidatedStartupOptions<AccountSeedOptions>());
    }

    [Fact]
    public void AnEmptyStreetName_FailsTheStartupValidation()
    {
        using var host = HostWithInvalidSetting("AccountSeed:StreetName", "");
        var options = host.Services.GetRequiredService<IOptions<AccountSeedOptions>>();

        // [Required(AllowEmptyStrings = false)] rejects the empty value, so the first .Value
        // access is where the throw surfaces - the empty-StreetName host in Program.cs returns 1 here.
        var exception = Assert.Throws<OptionsValidationException>(() => options.Value);
        var failure = Assert.Single(exception.Failures);
        Assert.Contains("StreetName must be set by the field engineer", failure);

        // The two helpers Program.cs can call without throwing both agree the seed is incomplete.
        Assert.False(host.Services.TryValidateStartupOptions<AccountSeedOptions>());
        Assert.Null(host.Services.TryGetValidatedStartupOptions<AccountSeedOptions>());
    }

    [Fact]
    public void AZeroStartingAddress_FailsTheStartupValidation()
    {
        using var host = HostWithInvalidSetting("AccountSeed:StartingAddress", "0");

        var options = host.Services.GetRequiredService<IOptions<AccountSeedOptions>>();
        var exception = Assert.Throws<OptionsValidationException>(() => options.Value);
        var failure = Assert.Single(exception.Failures);
        Assert.Contains("StartingAddress must be set by the field engineer", failure);
    }

    [Fact]
    public void AZeroBuildingsPerSide_FailsTheStartupValidation()
    {
        using var host = HostWithInvalidSetting("AccountSeed:BuildingsPerSide", "0");

        var options = host.Services.GetRequiredService<IOptions<AccountSeedOptions>>();
        var exception = Assert.Throws<OptionsValidationException>(() => options.Value);
        var failure = Assert.Single(exception.Failures);
        Assert.Contains("BuildingsPerSide must be set by the field engineer", failure);
    }

    [Fact]
    public void AnEmptyWebhookUrl_FailsTheStartupValidation()
    {
        using var host = HostWithInvalidSetting("AccountSeed:NotificationWebhookUrl", "");

        var options = host.Services.GetRequiredService<IOptions<AccountSeedOptions>>();
        var exception = Assert.Throws<OptionsValidationException>(() => options.Value);
        var failure = Assert.Single(exception.Failures);
        Assert.Contains("NotificationWebhookUrl must be set for this deployment", failure);
    }

    [Fact]
    public void EveryInvalidField_IsReportedAsASeparateFailure()
    {
        using var factory = new AccountCustomerTestWebApplicationFactory();
        using var host = factory.WithWebHostBuilder(builder => builder
            .UseSetting("AccountSeed:StreetName", "")
            .UseSetting("AccountSeed:StartingAddress", "0")
            .UseSetting("AccountSeed:BuildingsPerSide", "0")
            .UseSetting("AccountSeed:NotificationWebhookUrl", ""));

        var options = host.Services.GetRequiredService<IOptions<AccountSeedOptions>>();
        var exception = Assert.Throws<OptionsValidationException>(() => options.Value);

        Assert.Equal(4, exception.Failures.Count());

        // Failures carry the full "DataAnnotation validation failed for 'AccountSeedOptions'
        // members: 'X' with the error: '...'" string, so match each attribute's ErrorMessage
        // as a substring of the combined failures rather than an exact string.
        var allFailures = string.Join("\n", exception.Failures);
        Assert.Contains("StreetName must be set by the field engineer", allFailures);
        Assert.Contains("StartingAddress must be set by the field engineer", allFailures);
        Assert.Contains("BuildingsPerSide must be set by the field engineer", allFailures);
        Assert.Contains("NotificationWebhookUrl must be set for this deployment", allFailures);
    }

    // Every test in this class builds its own host, and each host build re-runs the startup
    // seeder into the same fixed-name InMemory database the endpoints class uses. Both classes
    // therefore share a collection so their host builds serialize instead of racing on
    // primary keys.
    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> HostWithInvalidSetting(string key, string value)
    {
        var factory = new AccountCustomerTestWebApplicationFactory();
        return factory.WithWebHostBuilder(builder => builder.UseSetting(key, value));
    }
}

// The DataAnnotations on AccountSeedOptions enforced without the DI layer - the attributes
// themselves are what the startup gate above validates.
public sealed class AccountSeedOptionsDataAnnotationsTests
{
    [Fact]
    public void ADefaultOptions_Object_ViolatesAllFourAttributes()
    {
        var options = new AccountSeedOptions();
        var errors = new List<ValidationResult>();
        var isValid = Validator.TryValidateObject(options, new ValidationContext(options), errors, validateAllProperties: true);

        Assert.False(isValid);
        Assert.Equal(4, errors.Count);
    }

    [Fact]
    public void AFullyPopulatedOptions_Object_PassesEveryAttribute()
    {
        var options = new AccountSeedOptions
        {
            StreetName = "Elm St",
            StartingAddress = 10,
            BuildingsPerSide = 2,
            NotificationWebhookUrl = "http://localhost:9999/webhook"
        };

        var errors = new List<ValidationResult>();
        var isValid = Validator.TryValidateObject(options, new ValidationContext(options), errors, validateAllProperties: true);

        Assert.True(isValid);
        Assert.Empty(errors);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void AnAddressOutsideOneToMax_FailsTheRangeAttribute(int startingAddress)
    {
        var options = new AccountSeedOptions
        {
            StreetName = "Elm St",
            StartingAddress = startingAddress,
            BuildingsPerSide = 1,
            NotificationWebhookUrl = "http://localhost:9999/webhook"
        };

        var errors = new List<ValidationResult>();
        var isValid = Validator.TryValidateObject(options, new ValidationContext(options), errors, validateAllProperties: true);

        Assert.False(isValid);
        var error = Assert.Single(errors);
        Assert.Contains("StartingAddress must be set by the field engineer", error.ErrorMessage);
    }
}
