using GridPulse.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace GridPulse.Identity.Tests;

/// <summary>
/// The startup-secret gate in Program.cs, read through the same IOptions layer it consults.
/// SmokeTestClientOptions is bound from the SmokeTestClient section and validated on start; the valid
/// secret resolves and passes, an empty one throws on first .Value access and answers false/null
/// through the two Try* helpers - exactly the shapes the empty-secret probe measured.
/// </summary>
public sealed class StartupSecretValidationTests
{
    [Fact]
    public void AConfiguredSecret_PassesTheStartupValidation()
    {
        using var factory = new IdentityWebApplicationFactory();
        var options = factory.Services.GetRequiredService<IOptions<SmokeTestClientOptions>>();

        Assert.Equal(IdentityWebApplicationFactory.SmokeClientSecret, options.Value.Secret);

        Assert.True(factory.Services.TryValidateStartupOptions<SmokeTestClientOptions>());
        Assert.Equal(
            IdentityWebApplicationFactory.SmokeClientSecret,
            factory.Services.TryGetValidatedStartupOptions<SmokeTestClientOptions>()!.Secret);
    }

    [Fact]
    public void AnEmptySecret_FailsTheStartupValidation()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var bare = factory.WithWebHostBuilder(b => b.UseSetting("SmokeTestClient:Secret", ""));
        var options = bare.Services.GetRequiredService<IOptions<SmokeTestClientOptions>>();

        // [Required(AllowEmptyStrings = false)] rejects the empty value, so the first .Value access
        // is where the throw surfaces - the empty-secret host in Program.cs returns 1 here.
        var exception = Assert.Throws<OptionsValidationException>(() => options.Value);
        var failure = Assert.Single(exception.Failures);
        Assert.Contains("Secret must be set", failure);

        // The two helpers Program.cs can call without throwing both agree the secret is missing.
        Assert.False(bare.Services.TryValidateStartupOptions<SmokeTestClientOptions>());
        Assert.Null(bare.Services.TryGetValidatedStartupOptions<SmokeTestClientOptions>());
    }
}
