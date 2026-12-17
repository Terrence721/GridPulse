using GridPulse.CustomerBillingGateway;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace GridPulse.CustomerBillingGateway.Tests;

/// <summary>
/// Supplies the configuration the BFF AppHost normally injects, so
/// WebApplicationFactory<Program> can build the real BFF pipeline.
///
/// These have to arrive as environment variables, not through
/// ConfigureAppConfiguration: BFF Program.cs reads config eagerly, on the builder,
/// before Build() - AddGatewayAuthentication, the schema-registry client and
/// the CORS origins all look keys up at that point, and a ConfigureAppConfiguration
/// callback on the test host builder is only applied when the host is built.
/// Environment variables are the one source WebApplication.CreateBuilder has
/// already loaded by then.
/// </summary>
public sealed class TestWebApplicationFactory : WebApplicationFactory<Program>
{
    private static readonly (string Key, string Value)[] AspireSuppliedSettings =
    [
        ("services__identity__http__0", "http://localhost:5000"),
        ("services__identity__https__0", "https://localhost:5001"),
        ("services__schema-registry__http__0", "http://localhost:8081"),
        ("ConnectionStrings__kafka", "localhost:9092"),
        ("CustomerBillingGateway__AllowedCorsOrigins__0", "http://localhost:5109"),
        ("ASPNETCORE_ENVIRONMENT", "Testing")
    ];

    static TestWebApplicationFactory()
    {
        foreach (var (key, value) in AspireSuppliedSettings)
        {
            Environment.SetEnvironmentVariable(key, value);
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services =>
        {
            // The relay hosted service would open a real Kafka consumer against
            // a broker that does not exist here. These tests exercise the HTTP
            // surface; UsageAnomalyRelayConsumerTests cover the consumer itself.
            var relay = services.FirstOrDefault(d => d.ImplementationType == typeof(UsageAnomalyRelayConsumer));
            if (relay is not null)
            {
                services.Remove(relay);
            }
        });
    }
}
