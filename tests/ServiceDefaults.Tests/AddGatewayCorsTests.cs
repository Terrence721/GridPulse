using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace GridPulse.ServiceDefaults.Tests;

/// <summary>
/// AddGatewayCors is the opt-in CORS surface, kept out of AddServiceDefaults so a service that must
/// never grow CORS/auth cannot inherit it by accident. The policy is read back through
/// ICorsPolicyProvider - the same route the middleware takes - rather than by re-running the
/// configure callback, and the policy name is part of the contract because UseCors has to be told it.
/// </summary>
public sealed class AddGatewayCorsTests
{
    [Fact]
    public async Task AddGatewayCors_RegistersNamedPolicyWithConfiguredOrigins()
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.AddGatewayCors("gateway", ["http://localhost:5173", "https://ops.example.test"]);
        using var host = builder.Build();

        // One IConfigureOptions<CorsOptions> per AddPolicy call: the count proves the policy was
        // registered rather than folded into something the host applies on its own.
        Assert.Single(host.Services.GetServices<IConfigureOptions<CorsOptions>>());

        var policy = await GetPolicyAsync(host.Services, "gateway");
        Assert.NotNull(policy);
        Assert.Equal(["http://localhost:5173", "https://ops.example.test"], policy.Origins);
        Assert.True(policy.AllowAnyHeader);
        Assert.True(policy.AllowAnyMethod);
    }

    [Fact]
    public async Task AddGatewayCors_DoesNotAllowAnyOriginButSupportsCredentials()
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.AddGatewayCors("gateway", ["http://localhost:5173"]);
        using var host = builder.Build();

        // AllowAnyOrigin would defeat the point of listing origins, but we added
        // AllowCredentials() to the policy so SignalR's default withCredentials=true
        // can pass the preflight. The SPA still authenticates with a bearer token
        // rather than cookies.
        var policy = await GetPolicyAsync(host.Services, "gateway");
        Assert.NotNull(policy);
        Assert.False(policy.AllowAnyOrigin);
        Assert.True(policy.SupportsCredentials);
    }

    [Fact]
    public async Task AddGatewayCors_ResolvesNothingForAnUnregisteredPolicyName()
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.AddGatewayCors("gateway", ["http://localhost:5173"]);
        using var host = builder.Build();

        // The policy only exists under the name it was given: a service that calls UseCors without
        // the exact name gets no CORS policy at all, which is the failure mode worth pinning.
        Assert.Null(await GetPolicyAsync(host.Services, "nope"));
    }

    private static async Task<CorsPolicy?> GetPolicyAsync(IServiceProvider services, string policyName)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/anything";
        return await services.GetRequiredService<ICorsPolicyProvider>().GetPolicyAsync(context, policyName);
    }
}
