using System.Net.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using OpenTelemetry.Exporter;
using OpenTelemetry.Instrumentation.AspNetCore;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace GridPulse.ServiceDefaults.Tests;

/// <summary>
/// What AddServiceDefaults actually leaves in the container: the tagged "self" health check, the
/// resilience-over-service-discovery HttpClient pipeline, the OpenTelemetry providers plus their
/// hosted services, the /health + /alive tracing exclusion, and the OTLP exporter gate. Every
/// expectation here was read back off a built host rather than inferred from the source.
/// </summary>
public sealed class AddServiceDefaultsTests
{
    [Fact]
    public void AddServiceDefaults_AddsSelfHealthCheckTaggedLive()
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.AddServiceDefaults();
        using var host = builder.Build();

        // Registrations live in options, not as HealthCheckRegistration services -
        // GetServices<HealthCheckRegistration>() comes back empty.
        var registrations = host.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations;

        var self = Assert.Single(registrations);
        Assert.Equal("self", self.Name);
        Assert.Contains("live", self.Tags);
        Assert.Equal(HealthStatus.Unhealthy, self.FailureStatus);
        // Timeout.InfiniteTimeSpan is "no per-check override", so the aggregate
        // HealthCheckServiceOptions.Timeout governs instead.
        Assert.Equal(Timeout.InfiniteTimeSpan, self.Timeout);
    }

    [Fact]
    public void AddServiceDefaults_HttpClientPipelineAppliesResilienceOverServiceDiscovery()
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.AddServiceDefaults();
        using var host = builder.Build();

        // The two ConfigureHttpClientDefaults calls surface as handler-builder actions; replaying them
        // against a concrete builder is the only way to see the pipeline ServiceDefaults configured.
        var actions = host.Services.GetRequiredService<IOptions<HttpClientFactoryOptions>>().Value.HttpMessageHandlerBuilderActions;
        Assert.Equal(2, actions.Count);

        var handlerBuilder = new ReplayingHandlerBuilder(host.Services);
        foreach (var action in actions)
        {
            action(handlerBuilder);
        }

        // Order is the point: the standard resilience handler wraps the discovery resolver, so a service
        // name that is not resolvable yet is retried inside the resilience budget rather than surfacing.
        // The resolver type is internal to Aspire, hence the pipeline is asserted by handler names.
        Assert.Equal(["ResilienceHandler", "ResolvingHttpDelegatingHandler", "HttpClientHandler"], HandlerPipeline(handlerBuilder.Build()));
        Assert.IsType<ResilienceHandler>(handlerBuilder.AdditionalHandlers[0]);
    }

    [Fact]
    public void AddServiceDefaults_RegistersTelemetryProvidersAndHostedServices()
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.AddServiceDefaults();
        using var host = builder.Build();

        Assert.NotNull(host.Services.GetService<TracerProvider>());
        Assert.NotNull(host.Services.GetService<MeterProvider>());
        Assert.NotNull(host.Services.GetService<LoggerProvider>());

        // Both hosted services are what make the telemetry and the health-check publication actually
        // run - registering the providers alone would do nothing without them.
        var hostedServiceNames = host.Services.GetServices<IHostedService>().Select(service => service.GetType().Name).ToList();
        Assert.Contains("TelemetryHostedService", hostedServiceNames);
        Assert.Contains("HealthCheckPublisherHostedService", hostedServiceNames);
    }

    [Theory]
    [InlineData("/health", false)]
    [InlineData("/health/", false)]
    [InlineData("/health/readiness", false)]
    [InlineData("/alive", false)]
    [InlineData("/Alive", false)]
    [InlineData("/work", true)]
    [InlineData("/healthz", true)]
    [InlineData("/nope", true)]
    public void AddServiceDefaults_TracingFilter_ExcludesHealthAndAliveRequests(string path, bool expected)
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.AddServiceDefaults();
        using var host = builder.Build();

        // The Filter is configured on the default (unnamed) options instance only, so that is the
        // instance the AspNetCore instrumentation reads; named instances keep the default (no filter).
        var filter = RequireFilter(host.Services);

        Assert.Equal(expected, filter(BuildContext(path)));
    }

    [Fact]
    public void AddServiceDefaults_RegistersOtlpExporterOnlyWhenEndpointIsConfigured()
    {
        var withoutEndpoint = TestBuilders.NewApplicationBuilder();
        withoutEndpoint.AddServiceDefaults();

        var withEndpoint = TestBuilders.NewApplicationBuilder();
        withEndpoint.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://127.0.0.1:4317";
        withEndpoint.AddServiceDefaults();

        // AddOpenTelemetryExporters is private, so the gate is read off the descriptor list:
        // UseOtlpExporterRegistration is the marker AddOpenTelemetry().UseOtlpExporter() leaves behind.
        Assert.DoesNotContain(withoutEndpoint.Services, IsOtlpExporterRegistration);
        Assert.Contains(withEndpoint.Services, IsOtlpExporterRegistration);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("   ")]
    public void AddServiceDefaults_BlankOtlpEndpoint_LeavesExporterUnregistered(string endpoint)
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] = endpoint;
        builder.AddServiceDefaults();

        Assert.DoesNotContain(builder.Services, IsOtlpExporterRegistration);
    }

    [Fact]
    public void AddServiceDefaults_ConfiguredOtlpEndpointFlowsIntoExporterOptions()
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://127.0.0.1:4317";
        builder.AddServiceDefaults();
        using var host = builder.Build();

        // Unset, the exporter options still resolve - to the library default of localhost:4317 - so the
        // value is what proves the configuration reached it, not merely that the type is registered.
        Assert.Equal(new Uri("http://127.0.0.1:4317/"), host.Services.GetRequiredService<IOptions<OtlpExporterOptions>>().Value.Endpoint);
    }

    private static bool IsOtlpExporterRegistration(ServiceDescriptor descriptor) =>
        descriptor.ServiceType.FullName == "OpenTelemetry.Exporter.UseOtlpExporterRegistration";

    private static List<string> HandlerPipeline(HttpMessageHandler handler)
    {
        var names = new List<string>();
        HttpMessageHandler? current = handler;
        while (current is not null)
        {
            names.Add(current.GetType().Name);
            current = current is DelegatingHandler delegating ? delegating.InnerHandler : null;
        }

        return names;
    }

    private static Func<HttpContext, bool> RequireFilter(IServiceProvider services)
    {
        var options = services
            .GetRequiredService<IOptionsMonitor<AspNetCoreTraceInstrumentationOptions>>()
            .Get(Options.DefaultName);

        var filter = options.Filter;
        Assert.NotNull(filter);
        return filter;
    }

    private static HttpContext BuildContext(string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.Method = "GET";
        return context;
    }

    /// <summary>
    /// Concrete stand-in for the builder HttpClientFactory would use, so the registered
    /// HttpMessageHandlerBuilderActions can be invoked and the resulting pipeline read back.
    /// DefaultHttpMessageHandlerBuilder is internal, hence this hand-written subclass.
    /// </summary>
    private sealed class ReplayingHandlerBuilder(IServiceProvider services) : HttpMessageHandlerBuilder
    {
        private readonly List<DelegatingHandler> _additionalHandlers = [];

        public override string Name { get; set; } = "service-defaults-tests";
        public override HttpMessageHandler PrimaryHandler { get; set; } = new HttpClientHandler();
        public override IList<DelegatingHandler> AdditionalHandlers => _additionalHandlers;
        public override IServiceProvider Services { get; } = services;

        public override HttpMessageHandler Build() => CreateHandlerPipeline(PrimaryHandler, AdditionalHandlers);
    }
}
