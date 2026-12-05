using Microsoft.Extensions.Hosting;

namespace GridPulse.ServiceDefaults.Tests;

internal static class TestBuilders
{
    /// <summary>
    /// AddServiceDefaults, AddDefaultHealthChecks and the AddGateway* helpers are generic over
    /// TBuilder : IHostApplicationBuilder, so a bare ServiceCollection cannot bind TBuilder (CS0311).
    /// An empty application builder gives them a real Configuration + Services pair without starting
    /// a web host, which is what these registration-level tests need.
    /// </summary>
    public static HostApplicationBuilder NewApplicationBuilder(string applicationName = "ServiceDefaults.Tests") =>
        Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { ApplicationName = applicationName });
}
