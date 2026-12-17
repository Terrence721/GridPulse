using System.Net;
using System.Net.Http;
using Xunit;

namespace GridPulse.CustomerBillingGateway.Tests;

/// <summary>
/// The BFF registers one CORS policy, "CustomerBillingConsole", and applies it
/// globally (app.UseCors) plus per-endpoint on the hub. Allowed origins come from
/// CustomerBillingGateway__AllowedCorsOrigins, which TestWebApplicationFactory sets
/// to the customer console's dev-server origin.
/// </summary>
public sealed class GatewayCorsPreflightTests : IClassFixture<TestWebApplicationFactory>
{
    private const string AllowedOrigin = "http://localhost:5109";
    private const string UnlistedOrigin = "https://evil.example.com";

    private readonly TestWebApplicationFactory _factory;

    public GatewayCorsPreflightTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    private static HttpRequestMessage Preflight(string origin)
    {
        var request = new HttpRequestMessage(HttpMethod.Options, "/api/customer/accounts");
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", "GET");
        return request;
    }

    [Fact]
    public async Task PreflightAllowedOriginReturnsCorsHeadersForTheConsoleOrigin()
    {
        // Arrange
        var client = _factory.CreateClient();

        // Act
        var response = await client.SendAsync(Preflight(AllowedOrigin), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(AllowedOrigin, response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Contains("GET", response.Headers.GetValues("Access-Control-Allow-Methods"));
        Assert.Equal("true", response.Headers.GetValues("Access-Control-Allow-Credentials").Single());
    }

    [Fact]
    public async Task PreflightUnlistedOriginCarriesNoCorsHeaders()
    {
        // Arrange
        var client = _factory.CreateClient();

        // Act
        var response = await client.SendAsync(Preflight(UnlistedOrigin), TestContext.Current.CancellationToken);

        // Assert
        // GetValues throws when the header is absent, so absence is asserted via TryGetValues.
        Assert.False(response.Headers.TryGetValues("Access-Control-Allow-Origin", out _));
    }
}
