using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace GridPulse.ServiceDefaults.Tests;

/// <summary>
/// AddDefaultHealthChecks is the health-check-only slice of AddServiceDefaults: it adds the single
/// liveness check every service relies on, and nothing else. Services that only need a health
/// endpoint should be able to take it without pulling in tracing, metrics or logging exporters.
/// </summary>
public sealed class AddDefaultHealthChecksTests
{
    [Fact]
    public void AddDefaultHealthChecks_AddsSingleSelfCheckTaggedLive()
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.AddDefaultHealthChecks();
        using var host = builder.Build();

        var self = Assert.Single(host.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations);
        Assert.Equal("self", self.Name);
        Assert.Contains("live", self.Tags);
    }

    [Fact]
    public void AddDefaultHealthChecks_RegistersHealthCheckService()
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.AddDefaultHealthChecks();
        using var host = builder.Build();

        Assert.NotNull(host.Services.GetService<HealthCheckService>());
        Assert.Contains(
            host.Services.GetServices<IHostedService>(),
            service => service.GetType().Name == "HealthCheckPublisherHostedService");
    }

    [Fact]
    public void AddDefaultHealthChecks_DoesNotRegisterTelemetryProviders()
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.AddDefaultHealthChecks();
        using var host = builder.Build();

        Assert.Null(host.Services.GetService<TracerProvider>());
        Assert.Null(host.Services.GetService<MeterProvider>());
        Assert.Null(host.Services.GetService<LoggerProvider>());
    }
}
