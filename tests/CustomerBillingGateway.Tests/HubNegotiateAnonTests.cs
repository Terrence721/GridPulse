using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Xunit;

namespace GridPulse.CustomerBillingGateway.Tests;

public sealed class HubNegotiateAnonTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public HubNegotiateAnonTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Negotiate_Returns401_WhenNotAuthenticated()
    {
        // Act
        var response = await _factory.CreateClient().PostAsync("/hubs/usage-feed/negotiate", null, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
