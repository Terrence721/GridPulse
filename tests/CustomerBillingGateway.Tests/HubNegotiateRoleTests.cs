// cSpell:ignore negotiate
using System.Net.Http.Headers;
using GridPulse.CustomerBillingGateway;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace GridPulse.CustomerBillingGateway.Tests;

/// <summary>
/// The negotiate endpoint with TestAuthHandler standing in for JwtBearer. UsageFeedHub's
/// [Authorize] carries no role policy (src/CustomerBillingGateway/Hubs/UsageFeedHub.cs),
/// so any authenticated principal can open the feed - in contrast with the /api/customer
/// group, which is RequireRole("customer").
/// </summary>
public sealed class HubNegotiateRoleTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly WebApplicationFactory<Program> _factory;

    public HubNegotiateRoleTests(TestWebApplicationFactory factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                // The test handler registers under its own name, not the "Bearer" scheme
                // Program.cs already claimed (duplicate scheme names throw), and the
                // default/challenge schemes point at it.
                services.AddAuthentication(options =>
                    {
                        options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                        options.DefaultScheme = TestAuthHandler.SchemeName;
                        options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                    })
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
            }));
    }

    [Fact]
    public async Task NegotiateReturnsTransportList_ForCustomerRole()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "customer");

        var response = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Post, "/hubs/usage-feed/negotiate"),
            TestContext.Current.CancellationToken);

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        // The negotiate payload offers the transports a client will use to open the
        // connection - proof the hub's endpoint was reachable, not just that auth passed.
        Assert.Contains("availableTransports", body);
    }

    [Fact]
    public async Task NegotiateReturnsOk_ForAnyAuthenticatedRole()
    {
        // [Authorize] without RequireRole: a dispatcher token also negotiates, which is
        // the deliberate looseness of the hub compared with the API group.
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "dispatcher");

        var response = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Post, "/hubs/usage-feed/negotiate"),
            TestContext.Current.CancellationToken);

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task NegotiateReturnsUnauthorized_WithoutBearerToken()
    {
        var client = _factory.CreateClient();

        var response = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Post, "/hubs/usage-feed/negotiate"),
            TestContext.Current.CancellationToken);

        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
