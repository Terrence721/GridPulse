using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace GridPulse.ServiceDefaults.Tests;

/// <summary>
/// ConfigureOpenTelemetry is public and separately callable, so its own contract is worth pinning:
/// tracing, metrics and logging instrumentation without any health-check plumbing.
/// </summary>
public sealed class ConfigureOpenTelemetryTests
{
    [Fact]
    public void ConfigureOpenTelemetry_RegistersTracingAndMetricsProviders()
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.ConfigureOpenTelemetry();
        using var host = builder.Build();

        Assert.NotNull(host.Services.GetService<TracerProvider>());
        Assert.NotNull(host.Services.GetService<MeterProvider>());
    }

    [Fact]
    public void ConfigureOpenTelemetry_AddsNoHealthChecks()
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.ConfigureOpenTelemetry();
        using var host = builder.Build();

        Assert.Null(host.Services.GetService<HealthCheckService>());
        Assert.Empty(host.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations);
    }

    [Fact]
    public void ConfigureOpenTelemetry_ConfiguresLoggingToIncludeFormattedMessageAndScopes()
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.ConfigureOpenTelemetry();
        using var host = builder.Build();

        var loggingOptions = host.Services.GetRequiredService<IOptions<OpenTelemetryLoggerOptions>>().Value;
        Assert.True(loggingOptions.IncludeFormattedMessage);
        Assert.True(loggingOptions.IncludeScopes);
    }
}
