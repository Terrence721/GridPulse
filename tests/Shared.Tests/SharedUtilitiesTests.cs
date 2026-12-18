namespace GridPulse.Shared.Tests;

public sealed class SharedUtilitiesTests
{
    [Fact]
    public void CityBlockMeterIdFactory_Create_SingleBuilding_ReturnsTwoMeters()
    {
        var factory = new CityBlockMeterIdFactory();
        var meters = factory.Create("Maple Ave", 50, 1);

        Assert.Equal(2, meters.Count);
        Assert.Equal(["MTR-50-Maple Ave", "MTR-51-Maple Ave"], meters.Select(m => m.MeterId));
        Assert.Equal([50, 51], meters.Select(m => m.StreetNumber));
        Assert.All(meters, m => Assert.Equal("Maple Ave", m.StreetName));
    }

    [Fact]
    public void CityBlockMeterIdFactory_Create_LargeBuilding_ReturnsExpectedCount()
    {
        var factory = new CityBlockMeterIdFactory();
        var meters = factory.Create("Oak St", 1, 100);

        Assert.Equal(200, meters.Count);
        Assert.Equal(200, meters.Select(m => m.MeterId).Distinct().Count());
        Assert.Equal("Oak St", meters.First().StreetName);
    }

    [Fact]
    public void SecretPlaceholders_AllHaveNonEmptyValues()
    {
        foreach (var field in new[]
        {
            GridPulse.Shared.SecretPlaceholders.StripeSecretKey,
            GridPulse.Shared.SecretPlaceholders.StripeWebhookSigningSecret,
            GridPulse.Shared.SecretPlaceholders.IdentitySmokeTestClientSecret,
            GridPulse.Shared.SecretPlaceholders.IdentityM2MClientSecret,
            GridPulse.Shared.SecretPlaceholders.WebhookSigningSecret
        })
        {
            Assert.False(string.IsNullOrWhiteSpace(field), $"{field} should not be null or whitespace");
            Assert.True(field.Length >= 10, $"{field} should have at least 10 characters");
        }
    }
}