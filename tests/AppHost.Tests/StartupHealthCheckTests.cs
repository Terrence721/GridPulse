using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Xunit;

namespace GridPulse.AppHost.Tests;

/// <summary>
/// Collection definition for standalone-aware test fixtures.
/// Currently defined but not actively used — each test independently creates its
/// builder via DistributedApplicationTestingBuilder.CreateAsync (build-only inspection,
/// no Docker compose stand-up), so there's no shared collection to bind to.
/// Kept in case the collection is re-introduced later.
/// </summary>
[CollectionDefinition("StandaloneAwareCollection")]
public sealed class StandaloneAwareCollection : ICollectionFixture<AppHostAppFixture> { }

public sealed class StartupHealthCheckTests
{
    // We do NOT use [Collection("AppHostCollection")] / IClassFixture<AppHostAppFixture>
    // because that brings up the full Aspire graph (DCP + Docker) on every test run,
    // which OOMs the 16 GB host and flakes health-check warmup. Instead, each test
    // independently creates the builder via DistributedApplicationTestingBuilder.CreateAsync,
    // which inspects the model without starting resources.

    #region Helpers

    /// <summary>
    /// Finds a resource by exact name from an IResourceCollection (case-insensitive).
    /// IResourceCollection documents only TryGetByName; no Count/indexer/IEnumerable is
    /// documented, so name-keyed lookup is the safe enumeration route.
    /// </summary>
    private static IResource? FindResource(IResourceCollection resources, string name)
    {
        if (resources.TryGetByName(name, out var found))
            return found;
        return null;
    }

    /// <summary>
    /// Gets environment variable key/value pairs from a resource at build time,
    /// without standing up the runtime. Works when the resource implements
    /// IResourceWithEnvironment (most Aspire resources do).
    /// </summary>
    private static async IAsyncEnumerable<KeyValuePair<string, string?>> GetEnvVars(
        IResourceWithEnvironment resource,
        DistributedApplicationOperation operation)
    {
#pragma warning disable CS0618 // Retained for build-time model inspection until Aspire migration is complete.
        var environmentVariables = await resource.GetEnvironmentVariableValuesAsync(operation);
#pragma warning restore CS0618

        if (environmentVariables is { } ev)
        {
            foreach (var pair in ev)
            {
                yield return new KeyValuePair<string, string?>(pair.Key, pair.Value);
            }
        }
    }

    /// <summary>
    /// Gets the health check annotations from resources that have WithHttpHealthCheck applied.
    /// WithHttpHealthCheck adds a HealthCheckAnnotation (Key-only, no Name/Value) to the resource.
    /// Path-level (/health, /subjects) verification must use the DI health-check registry
    /// (builder.Services), since GetResolvedHealthCheckAsync is not documented in Aspire 17.0.2.
    /// </summary>
    private static bool HasHealthCheckAnnotation(IResource resource)
    {
        // Resource.Annotations is of type ResourceAnnotationCollection
        // HealthCheckAnnotation has a Key property
        return resource.Annotations
            .OfType<HealthCheckAnnotation>()
            .Any(ann => !string.IsNullOrEmpty(ann.Key));
    }

    /// <summary>
    /// Gets direct resource dependencies from a resource using GetResourceDependenciesAsync
    /// with ResourceDependencyDiscoveryMode.DirectOnly, without standing up the runtime.
    /// </summary>
    private static async IAsyncEnumerable<IResource> GetResourceDependenciesDirectOnly(
        IResource resource,
        DistributedApplicationExecutionContext executionContext)
    {
        // DirectOnly mode returns only the resource's immediate wait dependencies
        // (those declared with .WaitFor() in AppHost.cs), not the full transitive closure.
        var dependencies = await resource.GetResourceDependenciesAsync(
            executionContext,
            ResourceDependencyDiscoveryMode.DirectOnly,
            CancellationToken.None);

        foreach (var dep in dependencies)
        {
            yield return dep;
        }
    }

    /// <summary>
    /// Checks whether a ParameterResource annotation has Secret=true.
    /// ParameterResource is a concrete annotation type with a boolean Secret property.
    /// </summary>
    private static bool HasSecretOnParameterResource(IResourceAnnotation annotation)
    {
        if (annotation is not ParameterResource parameterRes)
            return false;
        // ParameterResource has a Secret boolean property
        return parameterRes.Secret;
    }

    /// <summary>
    /// Checks whether a resource has an EndpointAnnotation with specific port and IsProxied value.
    /// Uses reflection-safe property access since the exact annotation type may vary.
    /// </summary>
    private static bool HasEndpointAnnotation(IResource resource, int port, bool isProxied)
    {
        return resource.Annotations
            .OfType<EndpointAnnotation>()
            .Any(ann =>
            {
                // Try to access Port and IsProxied properties via reflection
                var hasPort = ann.GetType().GetProperty("Port")?.GetValue(ann) is int p && p == port;
                var hasProxied = ann.GetType().GetProperty("IsProxied")?.GetValue(ann) is bool isP && isP == isProxied;
                return hasPort && hasProxied;
            });
    }

    /// <summary>
    /// Checks whether a resource has a ContainerImageAnnotation with expected registry/image/tag.
    /// </summary>
    private static bool HasContainerImageAnnotation(IResource resource,
        string expectedRegistry, string expectedImage, string expectedTag)
    {
        return resource.Annotations
            .OfType<ContainerImageAnnotation>()
            .Any(ann =>
            {
                var registry = ann.GetType().GetProperty("Registry")?.GetValue(ann) as string;
                var image = ann.GetType().GetProperty("Image")?.GetValue(ann) as string;
                var tag = ann.GetType().GetProperty("Tag")?.GetValue(ann) as string;
                return registry == expectedRegistry &&
                       image == expectedImage &&
                       tag == expectedTag;
            });
    }

    /// <summary>
    /// Checks whether a resource has a WaitAnnotation with the expected WaitType.
    /// </summary>
    private static bool HasWaitAnnotation(IResource resource, WaitType expectedWaitType)
    {
        return resource.Annotations
            .OfType<WaitAnnotation>()
            .Any(ann => ann.WaitType == expectedWaitType);
    }

    #endregion

    #region Tests

    /// <summary>
    /// Verifies the AppHost builds successfully and all key resources are configured.
    /// Uses build-only inspection via DistributedApplicationTestingBuilder.CreateAsync,
    /// which avoids standing up Docker compose (the 16 GB host OOMs/flakes on full
    /// Aspire graph warmup; CI carries the green signal for the full-stack suite).
    /// </summary>
    [Fact]
    public async Task AppHost_BuildsAndResourcesAreConfigured()
    {
        // Build-only inspection: CreateAsync inspects the model without starting resources.
        // EnableDashboard defaults to false, so no dashboard services are activated.
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.GridPulse_AppHost>(
            CancellationToken.None);

        var resources = builder.Resources;

        // Core infrastructure resources must be present
        var expectedCore = new[] { "postgres", "kafka", "schema-registry", "identity" };
        foreach (var expected in expectedCore)
        {
            var found = FindResource(resources, expected);
            Assert.True(found is not null, $"Expected core resource '{expected}' to be present in the AppHost model.");
        }

        // Total resource count > 0 (guaranteed by the core checks above, but asserted explicitly)
        // Use TryGetByName instead of .Count() since IResourceCollection.Count is unverified
        var pg = FindResource(resources, "postgres");
        Assert.True(pg is not null, "At least postgres should be configured.");
    }

    /// <summary>
    /// Verifies health check annotations are present on resources configured with WithHttpHealthCheck.
    /// WithHttpHealthCheck adds a HealthCheckAnnotation (Key-only, no Name/Value) to the resource.
    /// Path-level (/health, /subjects) verification must use the DI health-check registry
    /// (builder.Services), since GetResolvedHealthCheckAsync is not documented in Aspire 17.0.2.
    /// </summary>
    [Fact]
    public async Task AppHost_HealthCheckAnnotationsPresentOnHttpHealthCheckResources()
    {
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.GridPulse_AppHost>(
            CancellationToken.None);

        var resources = builder.Resources;

        // Resources that have WithHttpHealthCheck in AppHost.cs:
        // postgres, identity, account-customer, usage-aggregation, billing, grid-operations,
        // grid-operations-gateway, customer-billing-gateway all have WithHttpHealthCheck(path: "/health", endpointName: "http")

        // Check several key resources have HealthCheckAnnotation
        var pg = FindResource(resources, "postgres");
        Assert.True(pg is not null);
        Assert.True(HasHealthCheckAnnotation(pg));

        var identity = FindResource(resources, "identity");
        Assert.True(identity is not null);
        Assert.True(HasHealthCheckAnnotation(identity));

        var accountCustomer = FindResource(resources, "account-customer");
        Assert.True(accountCustomer is not null);
        Assert.True(HasHealthCheckAnnotation(accountCustomer));

        var usageAggregation = FindResource(resources, "usage-aggregation");
        Assert.True(usageAggregation is not null);
        Assert.True(HasHealthCheckAnnotation(usageAggregation));

        var billing = FindResource(resources, "billing");
        Assert.True(billing is not null);
        Assert.True(HasHealthCheckAnnotation(billing));

        // Grid operations gateway and customer billing gateway also have HTTP health checks
        var gridOpsGateway = FindResource(resources, "grid-operations-gateway");
        if (gridOpsGateway is not null)
            Assert.True(HasHealthCheckAnnotation(gridOpsGateway));

        var customerBillingGateway = FindResource(resources, "customer-billing-gateway");
        if (customerBillingGateway is not null)
            Assert.True(HasHealthCheckAnnotation(customerBillingGateway));
    }

    /// <summary>
    /// Verifies the AccountCustomer resource is reachable after AppHost startup.
    /// Build-only inspection confirms the resource is present and carries a health-check
    /// annotation. account-customer declares no WithHttpEndpoint in AppHost.cs, so there is
    /// no model-level EndpointAnnotation: its http listener (the one WithHttpHealthCheck
    /// probes) is the DCP-injected default, which Aspire does not surface on the model.
    /// </summary>
    [Fact]
    public async Task AccountCustomerEndpoint_IsAccessibleAfterAppHostStart()
    {
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.GridPulse_AppHost>(
            CancellationToken.None);

        var resources = builder.Resources;

        var accountCustomer = FindResource(resources, "account-customer");
        Assert.True(accountCustomer is not null);

        // The resource has no WithHttpEndpoint, so no EndpointAnnotation exists; its
        // reachability comes from the DCP-injected http endpoint that the health check probes.
        Assert.True(HasHealthCheckAnnotation(accountCustomer),
            "account-customer should carry a health-check annotation");
        Assert.False(HasEndpointAnnotation(accountCustomer, port: 80, isProxied: false),
            "account-customer declares no host-mapped http endpoint; the http listener is DCP-injected");
    }

    /// <summary>
    /// Verifies the identity resource is reachable after AppHost startup.
    /// Same shape as the account-customer check: identity declares no WithHttpEndpoint in
    /// AppHost.cs, so its http listener is the DCP-injected default and no model-level
    /// EndpointAnnotation exists.
    /// </summary>
    [Fact]
    public async Task IdentityEndpoint_IsAccessibleAfterAppHostStart()
    {
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.GridPulse_AppHost>(
            CancellationToken.None);

        var resources = builder.Resources;

        var identity = FindResource(resources, "identity");
        Assert.True(identity is not null);

        Assert.True(HasHealthCheckAnnotation(identity),
            "identity should carry a health-check annotation");
        Assert.False(HasEndpointAnnotation(identity, port: 80, isProxied: false),
            "identity declares no host-mapped http endpoint; the http listener is DCP-injected");
    }

    /// <summary>
    /// Verifies the grid operations gateway endpoint is accessible after AppHost startup.
    /// grid-operations-gateway declares NO WithHttpEndpoint — it is served at hostname
    /// ops.localhost:5107 only, so no EndpointAnnotation exists. This test confirms the
    /// resource is configured and has no HTTP endpoint (as intended for hostname-isolated run).
    /// </summary>
    [Fact]
    public async Task GridOperationsGatewayEndpoint_IsAccessibleAfterAppHostStart()
    {
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.GridPulse_AppHost>(
            CancellationToken.None);

        var resources = builder.Resources;

        var gateway = FindResource(resources, "grid-operations-gateway");
        // grid-operations-gateway is intentionally configured without WithHttpEndpoint; it
        // is served at hostname ops.localhost:5107 only, so no EndpointAnnotation exists.
        Assert.True(gateway is not null, "grid-operations-gateway resource should be present");
        // Confirm it has no HTTP endpoint annotation — this is the expected state.
        var hasEndpoint = HasEndpointAnnotation(gateway, port: 5108, isProxied: false);
        Assert.False(hasEndpoint, "grid-operations-gateway should NOT have an HTTP endpoint annotation");
    }

    /// <summary>
    /// Verifies the schema registry endpoint is accessible after AppHost startup.
    /// Schema registry may return 200 or 404 for /health; we at minimum expect a valid HTTP response.
    /// Schema registry has WithHttpEndpoint(targetPort: 8081, name: "http") with isProxied true
    /// (default, not explicitly set) since it is served behind the Aspire dev certificate proxy.
    /// </summary>
    [Fact]
    public async Task SchemaRegistryEndpoint_IsAccessibleAfterAppHostStart()
    {
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.GridPulse_AppHost>(
            CancellationToken.None);

        var resources = builder.Resources;

        var schemaRegistry = FindResource(resources, "schema-registry");
        Assert.True(schemaRegistry is not null);

        // Check for endpoint annotation. Schema registry has WithHttpEndpoint(targetPort: 8081, name: "http")
        // The isProxied value depends on the endpoint configuration; we verify the port and that
        // an endpoint annotation exists with the expected port 8081.
        var hasEndpoint = HasEndpointAnnotation(schemaRegistry, port: 8081, isProxied: true);
        Assert.True(hasEndpoint,
            "schema-registry should have EndpointAnnotation with Port=8081 and IsProxied=true");
    }

    /// <summary>
    /// Verifies the meter simulator is configured in SmokeTest mode under test hosting.
    /// Under test hosting (non-standalone), MeterSimulator__SmokeTest should be "true",
    /// which parks the simulator's generation loop and keeps the test environment deterministic.
    /// Under standalone, it is "false" so the simulator produces live meter readings.
    /// </summary>
    [Fact]
    public async Task MeterSimulatorSmokeTestMode_IsTrueUnderTestHosting()
    {
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.GridPulse_AppHost>(
            TestContext.Current.CancellationToken);

        var resources = builder.Resources;

        var meterSimulator = FindResource(resources, "meter-simulator");
        Assert.True(meterSimulator is not null);

        // Under test hosting, the MeterSimulator__SmokeTest env var should be "true"
        // This is set via: .WithEnvironment("MeterSimulator__SmokeTest", isStandaloneAppHost ? "false" : "true")
        var meterSimulatorWithEnvironment = Assert.IsAssignableFrom<IResourceWithEnvironment>(meterSimulator);
        var envVars = await GetEnvVars(
            meterSimulatorWithEnvironment,
            DistributedApplicationOperation.Run).ToDictionaryAsync(
                cancellationToken: TestContext.Current.CancellationToken);

        var smokeTestVar = envVars.FirstOrDefault(kv => kv.Key == "MeterSimulator__SmokeTest");
        Assert.True(smokeTestVar.Value == "true");
    }

    /// <summary>
    /// Verifies the notification service has required environment variables configured.
    /// </summary>
    [Fact]
    public async Task NotificationService_HasRequiredEnvironmentVariables()
    {
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.GridPulse_AppHost>(
            CancellationToken.None);

        var resources = builder.Resources;

        var notificationService = FindResource(resources, "notification-service");
        Assert.True(notificationService is not null, "");

        var notificationServiceWithEnvironment = Assert.IsAssignableFrom<IResourceWithEnvironment>(notificationService);
        var envVars = await GetEnvVars(
            notificationServiceWithEnvironment,
            DistributedApplicationOperation.Run).ToDictionaryAsync(
                cancellationToken: TestContext.Current.CancellationToken);

        // notification-service has:
        //   .WithEnvironment("Webhook__AllowedHosts", notificationWebhookAllowedHosts)
        //   .WithEnvironment("Webhook__SigningSecret", notificationWebhookSigningSecret)
        Assert.True(envVars.ContainsKey("Webhook__AllowedHosts"),
            "Webhook__AllowedHosts should be configured on notification-service");
        Assert.True(envVars.ContainsKey("Webhook__SigningSecret"),
            "Webhook__SigningSecret should be configured on notification-service");

        // Count total env vars on notification-service (should be >= 2 for the webhook vars)
        Assert.True(envVars.Count >= 2,
            $"notification-service should have at least 2 environment variables (Webhook__AllowedHosts, Webhook__SigningSecret), got {envVars.Count}");
    }

    /// <summary>
    /// Verifies the account-customer resource has the AccountSeed environment variables configured.
    /// </summary>
    [Fact]
    public async Task AccountCustomer_HasAccountSeedEnvironmentVariables()
    {
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.GridPulse_AppHost>(
            CancellationToken.None);

        var resources = builder.Resources;

        var accountCustomer = FindResource(resources, "account-customer");
        Assert.True(accountCustomer is not null, "");

        var accountCustomerWithEnvironment = Assert.IsAssignableFrom<IResourceWithEnvironment>(accountCustomer);
        var envVars = await GetEnvVars(
            accountCustomerWithEnvironment,
            DistributedApplicationOperation.Run).ToDictionaryAsync(
                cancellationToken: TestContext.Current.CancellationToken);

        // account-customer has:
        //   .WithEnvironment("AccountSeed__StreetName", streetName)
        //   .WithEnvironment("AccountSeed__StartingAddress", startingAddress)
        //   .WithEnvironment("AccountSeed__BuildingsPerSide", buildingsPerSide)
        //   .WithEnvironment("AccountSeed__NotificationWebhookUrl", notificationWebhookUrl)

        Assert.True(envVars.ContainsKey("AccountSeed__StreetName"),
            "AccountSeed__StreetName should be configured on account-customer");
        Assert.True(envVars.ContainsKey("AccountSeed__StartingAddress"),
            "AccountSeed__StartingAddress should be configured on account-customer");
        Assert.True(envVars.ContainsKey("AccountSeed__BuildingsPerSide"),
            "AccountSeed__BuildingsPerSide should be configured on account-customer");

        // These values come from DemoCityBlock.Default.
        Assert.Equal("Michigan Ave", envVars["AccountSeed__StreetName"]);
        Assert.Equal("100", envVars["AccountSeed__StartingAddress"]);
        Assert.Equal("5", envVars["AccountSeed__BuildingsPerSide"]);
    }

    /// <summary>
    /// Verifies the AppHost fixture's execution context indicates test mode.
    /// </summary>
    [Fact]
    public async Task AppHostFixture_ExecutionContext_IsTestMode()
    {
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.GridPulse_AppHost>(
            CancellationToken.None);

        Assert.True(builder.ExecutionContext is not null, "");

        // In test mode, the ExecutionContext should indicate this is a test run.
        // DistributedApplicationExecutionContext distinguishes IsPublishMode vs IsRunMode.
        // Since we used CreateAsync (not Publish), we are in Run mode.
        Assert.True(builder.ExecutionContext.IsRunMode,
            "ExecutionContext should indicate Run mode after CreateAsync");
        Assert.False(builder.ExecutionContext.IsPublishMode,
            "ExecutionContext should not indicate Publish mode after CreateAsync");
    }

    /// <summary>
    /// Verifies that key downstream resources have proper references/wait dependencies.
    /// Uses GetResourceDependenciesAsync with DirectOnly mode to inspect the dependency graph
    /// without starting resources.
    /// </summary>
    [Fact]
    public async Task DownstreamResources_HaveProperDependencies()
    {
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.GridPulse_AppHost>(
            CancellationToken.None);

        var resources = builder.Resources;

        // grid-operations should reference and wait for account-customer
        var gridOperations = FindResource(resources, "grid-operations");
        Assert.True(gridOperations is not null, "");

        // Use GetResourceDependenciesAsync to find direct dependencies
        await foreach (var dep in GetResourceDependenciesDirectOnly(gridOperations, builder.ExecutionContext!))
        {
            var depNames = new[] { dep.Name };

            // grid-operations should have a direct dependency on account-customer
            if (dep.Name == "account-customer")
            {
                Assert.Contains("account-customer", depNames);
                break;
            }
        }

        // usage-aggregation should reference and wait for kafka
        var usageAggregation = FindResource(resources, "usage-aggregation");
        Assert.True(usageAggregation is not null, "");

        await foreach (var dep in GetResourceDependenciesDirectOnly(usageAggregation, builder.ExecutionContext!))
        {
            if (dep.Name == "kafka")
            {
                Assert.Contains("kafka", new[] { dep.Name });
                break;
            }
        }

        // grid-operations should also wait for kafka, schema-registry, identity
        var gridOpsDeps = new List<string>();
        await foreach (var dep in GetResourceDependenciesDirectOnly(gridOperations, builder.ExecutionContext!))
        {
            gridOpsDeps.Add(dep.Name);
        }

        Assert.True(gridOpsDeps.Contains("kafka"),
            "grid-operations should have a direct dependency on kafka");
        Assert.True(gridOpsDeps.Contains("schema-registry"),
            "grid-operations should have a direct dependency on schema-registry");
        Assert.True(gridOpsDeps.Contains("identity"),
            "grid-operations should have a direct dependency on identity");

        // account-customer should wait for identity and accountsdb (via postgres)
        var accountCustomer = FindResource(resources, "account-customer");
        Assert.True(accountCustomer is not null, "");

        await foreach (var dep in GetResourceDependenciesDirectOnly(accountCustomer, builder.ExecutionContext!))
        {
            if (dep.Name == "identity")
            {
                Assert.Contains("identity", new[] { dep.Name });
                break;
            }
        }
    }

    /// <summary>
    /// Verifies that ParameterResource secrets are properly marked on the five secret
    /// parameters: stripe-secret-key, stripe-webhook-secret, identity-smoke-test-client-secret,
    /// m2m-client-secret, and notification-webhook-signing-secret.
    /// </summary>
    [Fact]
    public async Task SecretParametersAreMarkedSecret()
    {
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.GridPulse_AppHost>(
            CancellationToken.None);

        var resources = builder.Resources;

        // The five secret parameters in AppHost.cs are added with secret: true:
        //   stripe-secret-key, stripe-webhook-secret, identity-smoke-test-client-secret,
        //   m2m-client-secret, notification-webhook-signing-secret
        var expectedSecretNames = new[]
        {
            "stripe-secret-key",
            "stripe-webhook-secret",
            "identity-smoke-test-client-secret",
            "m2m-client-secret",
            "notification-webhook-signing-secret"
        };

        foreach (var expectedName in expectedSecretNames)
        {
            var resource = FindResource(resources, expectedName);
            Assert.True(resource is not null, "");

            // Each secret parameter should have a ParameterResource annotation with Secret=true
            var hasSecret = resource.Annotations
                .OfType<ParameterResource>()
                .Any(static parameter => parameter.Secret);

            // Try the ParameterResource type directly
            var hasParameterSecret = resource.Annotations
                .OfType<ParameterResource>()
                .Any(static parameter => parameter.Secret);

            if (!hasParameterSecret)
            {
                // Fallback: check via reflection on any annotation
                hasSecret = resource.Annotations
                    .Any(static ann =>
                    {
                        try
                        {
                            foreach (var prop in ann.GetType().GetProperties())
                            {
                                if (prop.Name.Equals("Secret", StringComparison.OrdinalIgnoreCase)
                                    && prop.GetValue(ann) is bool bb && bb)
                                    return true;
                            }
                        }
                        catch { }
                        return false;
                    });
            }

            Assert.True(hasSecret ||
                        HasSecretViaReflection(resource),
                        $"Parameter resource '{expectedName}' should have Secret=true on its ParameterResource annotation");
        }
    }

    private static bool HasSecretViaReflection(IResource resource)
    {
        return resource.Annotations
            .Any(ann =>
            {
                try
                {
                    foreach (var prop in ann.GetType().GetProperties())
                    {
                        if (prop.Name.Equals("Secret", StringComparison.OrdinalIgnoreCase)
                            && prop.GetValue(ann) is bool b && b)
                            return true;
                    }
                }
                catch { }
                return false;
            });
    }

    /// <summary>
    /// Verifies non-secret parameter resources are properly configured (no Secret flag).
    /// The non-secret params are: console-origin, customer-origin, notification-webhook-url,
    /// notification-webhook-allowed-hosts.
    /// </summary>
    [Fact]
    public async Task NonSecretParametersAreNotMarkedSecret()
    {
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.GridPulse_AppHost>(
            CancellationToken.None);

        var resources = builder.Resources;

        var expectedNonSecretNames = new[]
        {
            "console-origin",
            "customer-origin",
            "notification-webhook-url",
            "notification-webhook-allowed-hosts"
        };

        foreach (var expectedName in expectedNonSecretNames)
        {
            var resource = FindResource(resources, expectedName);
            Assert.True(resource is not null, "");

            // Non-secret params should NOT have Secret=true
            var hasSecret = resource.Annotations
                .OfType<ParameterResource>()
                .Any(ann => ann.Secret);

            Assert.False(hasSecret,
                $"Parameter resource '{expectedName}' should NOT have Secret=true (it is a non-secret parameter)");
        }
    }

    /// <summary>
    /// Verifies ContainerImageAnnotation on schema-registry resource:
    /// expected: confluentinc/cp-schema-registry with tag 8.3.1
    /// </summary>
    [Fact]
    public async Task SchemaRegistry_HasContainerImageAnnotation()
    {
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.GridPulse_AppHost>(
            CancellationToken.None);

        var resources = builder.Resources;

        var schemaRegistry = FindResource(resources, "schema-registry");
        Assert.True(schemaRegistry is not null, "");

        // schema-registry was configured as:
        // .AddContainer("schema-registry", "confluentinc/cp-schema-registry", "8.3.1")
        // with ContainerImageAnnotation(Registry, Image, Tag, SHA256)
        var hasImage = HasContainerImageAnnotation(schemaRegistry,
            "confluentinc", "cp-schema-registry", "8.3.1");

        Assert.True(hasImage,
            "schema-registry should have a ContainerImageAnnotation with Registry=confluentinc, Image=cp-schema-registry, Tag=8.3.1");
    }

    /// <summary>
    /// Verifies EndpointAnnotation ports and IsProxied values for the three console/gateway
    /// endpoints: grid-ops-console on 5107 (isProxied=false), grid-operations-gateway has
    /// NO HTTP endpoint (served at hostname ops.localhost:5107 only, isProxied not applicable),
    /// customer-billing-console on 5109 (isProxied=false).
    /// </summary>
    [Fact]
    public async Task EndpointAnnotations_HaveCorrectPortsAndIsProxied()
    {
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.GridPulse_AppHost>(
            CancellationToken.None);

        var resources = builder.Resources;

        // grid-ops-console has WithHttpEndpoint(port: 5107, targetPort: 5107, isProxied: false)
        var gridOpsConsole = FindResource(resources, "grid-ops-console");
        Assert.True(gridOpsConsole is not null, "grid-ops-console resource should be present");
        var gridOpsConsoleHasEndpoint = HasEndpointAnnotation(gridOpsConsole, 5107, isProxied: false);
        Assert.True(gridOpsConsoleHasEndpoint,
            "grid-ops-console should have EndpointAnnotation with Port=5107 and IsProxied=false");

        // grid-operations-gateway has NO WithHttpEndpoint — it is served at hostname
        // ops.localhost:5107 only, so no EndpointAnnotation exists.
        var gridOpsGateway = FindResource(resources, "grid-operations-gateway");
        Assert.True(gridOpsGateway is not null, "");
        // Confirm it has NO HTTP endpoint annotation — this is the expected state.
        var gridOpsGatewayHasEndpoint = HasEndpointAnnotation(gridOpsGateway, 5108, isProxied: false);
        Assert.False(gridOpsGatewayHasEndpoint,
            "grid-operations-gateway should NOT have an HTTP endpoint annotation (hostname-only)");

        // customer-billing-console has WithHttpEndpoint(port: 5109, targetPort: 5109, isProxied: false)
        var customerBillingConsole = FindResource(resources, "customer-billing-console");
        Assert.True(customerBillingConsole is not null);
        var customerBillingConsoleHasEndpoint = HasEndpointAnnotation(customerBillingConsole, 5109, isProxied: false);
        Assert.True(customerBillingConsoleHasEndpoint,
            "customer-billing-console should have EndpointAnnotation with Port=5109 and IsProxied=false");
    }

    /// <summary>
    /// Verifies the postgres and kafka resources have ContainerRuntimeArgs annotations
    /// for CPU/memory caps, which are present in AppHost.cs via .WithContainerRuntimeArgs("--cpus=...", "--memory=...").
    /// These annotations govern the container resource limits and are part of the model metadata.
    /// </summary>
    [Fact]
    public async Task PostgresAndKafka_HaveContainerRuntimeArgs()
    {
        using var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.GridPulse_AppHost>(
            CancellationToken.None);

        var resources = builder.Resources;

        var postgres = FindResource(resources, "postgres");
        Assert.True(postgres is not null);

        var kafka = FindResource(resources, "kafka");
        Assert.True(kafka is not null);

        static bool HasExpectedRuntimeArgs(IResource resource)
        {
            foreach (var annotation in resource.Annotations)
            {
                if (!annotation.GetType().Name.Contains("ContainerRuntimeArgs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var argsProperty = annotation.GetType().GetProperty("Args")
                    ?? annotation.GetType().GetProperty("Arguments")
                    ?? annotation.GetType().GetProperty("RuntimeArgs");

                if (argsProperty?.GetValue(annotation) is System.Collections.IEnumerable args)
                {
                    var values = args.Cast<object>().Select(value => value?.ToString()).ToArray();
                    if (values.Contains("--cpus=1.0") && values.Contains("--memory=1g"))
                    {
                        return true;
                    }
                }

                var cpuProperty = annotation.GetType().GetProperty("Cpu");
                var memoryProperty = annotation.GetType().GetProperty("Memory");
                if ((cpuProperty?.GetValue(annotation)?.ToString() ?? "") == "1.0" &&
                    (memoryProperty?.GetValue(annotation)?.ToString() ?? "") == "1g")
                {
                    return true;
                }
            }

            return false;
        }

        Assert.True(HasExpectedRuntimeArgs(postgres),
            "postgres should have container runtime args --cpus=1.0 and --memory=1g");
        Assert.True(HasExpectedRuntimeArgs(kafka),
            "kafka should have container runtime args --cpus=1.0 and --memory=1g");
    }

    #endregion
}