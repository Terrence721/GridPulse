// cSpell:ignore negotiate lift
using GridPulse.CustomerBillingGateway;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace GridPulse.CustomerBillingGateway.Tests;

/// <summary>
/// The customer console opens the SignalR hub with EventSource-style negotiation,
/// which cannot set an Authorization header, so AddGatewayAuthentication registers
/// OnMessageReceived to lift ?access_token= into the token pipeline - but only for
/// /hubs paths. These tests call the registered events directly, on a throwaway
/// host, rather than going through HTTP: the point being proven is the path guard,
/// and a real request would also need a signed token from IdentityServer.
/// </summary>
public sealed class GatewayQueryTokenLiftTests
{
    private static async Task<MessageReceivedContext> RunLift(string path, string? accessToken)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration["services:identity:http:0"] = "http://localhost:5000";
        builder.Configuration["services:identity:https:0"] = "https://localhost:5001";
        builder.AddGatewayAuthentication(audience: "billing-api");
        using var host = builder.Build();

        var options = host.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(JwtBearerDefaults.AuthenticationScheme);
        Assert.NotNull(options.Events);

        var httpContext = new DefaultHttpContext
        {
            Request =
            {
                Path = path,
                QueryString = accessToken is null ? default : new QueryString($"?access_token={accessToken}")
            }
        };

        var context = new MessageReceivedContext(
            httpContext,
            new AuthenticationScheme(JwtBearerDefaults.AuthenticationScheme, null, typeof(JwtBearerHandler)),
            options);

        await options.Events!.OnMessageReceived(context);
        return context;
    }

    [Fact]
    public async Task QueryTokenIsLiftedOnTheUsageFeedPath()
    {
        var context = await RunLift("/hubs/usage-feed", "tok-123");

        Assert.Equal("tok-123", context.Token);
    }

    [Fact]
    public async Task QueryTokenIsLiftedOnTheUsageFeedNegotiateSubpath()
    {
        var context = await RunLift("/hubs/usage-feed/negotiate", "tok-123");

        Assert.Equal("tok-123", context.Token);
    }

    [Fact]
    public async Task QueryTokenIsNotLiftedOnAnApiPath()
    {
        var context = await RunLift("/api/customer/accounts", "tok-123");

        Assert.Null(context.Token);
    }

    [Fact]
    public async Task AbsentQueryTokenLeavesTheTokenUnset()
    {
        var context = await RunLift("/hubs/usage-feed", null);

        Assert.Null(context.Token);
    }

    [Fact]
    public async Task EmptyQueryTokenLeavesTheTokenUnset()
    {
        var context = await RunLift("/hubs/usage-feed", string.Empty);

        Assert.Null(context.Token);
    }
}
