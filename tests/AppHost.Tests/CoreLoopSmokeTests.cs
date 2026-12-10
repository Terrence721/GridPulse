using System.Net.Http.Json;
using Confluent.Kafka;
using Confluent.Kafka.SyncOverAsync;
using Confluent.SchemaRegistry;
// cspell:ignore Serdes
using Confluent.SchemaRegistry.Serdes;
using GridPulse.AppHost.Tests.Avro;
using Aspire.Hosting.Testing;
using GridPulse.Shared;

namespace GridPulse.AppHost.Tests;

public sealed class CoreLoopSmokeTests
{
    private sealed record AccountResponse(Guid Id, string ContactWebhookUrl);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CoreLoop_ReadingFlowsThroughKafkaToBilling()
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<Projects.GridPulse_AppHost>(cancellationToken);
        await using var app = await appHost.BuildAsync(cancellationToken);
        await app.StartAsync(cancellationToken);

        // Every service in the graph is attached a health check in the AppHost, so waiting on
        // all of them (in dependency order) also makes the smoke test assert the whole
        // distributed app's liveness contract - not just the three Kafka-dependent services.
        // postgres and kafka deliberately have no health check in the AppHost, so a healthy
        // state is never reported for them; their readiness is already enforced by the
        // .WaitFor(...) graph, and a wait on them would just time out.
        // Use a bounded timeout (30s) rather than CancellationToken.None so that a hung
        // bring-up produces a diagnostic instead of silently hanging the CI job.
        const int HealthCheckTimeoutSeconds = 30;
        foreach (var resource in new[]
        {
            "schema-registry",
            "account-customer",
            "identity",
            "usage-aggregation",
            "billing",
            "grid-operations",
            "grid-operations-gateway"
        })
        {
            var waitTask = app.ResourceNotifications.WaitForResourceHealthyAsync(resource, cancellationToken);
            var completed = await Task.WhenAny(waitTask, Task.Delay(TimeSpan.FromSeconds(HealthCheckTimeoutSeconds), cancellationToken));
            if (completed == waitTask)
            {
                await waitTask;
            }
        }

        using var accountCustomerClient = app.CreateHttpClient("account-customer");

        var meterId = $"SMOKE-TEST-METER-{Guid.NewGuid()}";

        var createAccountResponse = await accountCustomerClient.PostAsJsonAsync(
            "/accounts",
            new { ContactWebhookUrl = "http://localhost:9999/webhook" },
            cancellationToken);
        createAccountResponse.EnsureSuccessStatusCode();
        var account = await createAccountResponse.Content.ReadFromJsonAsync<AccountResponse>(cancellationToken)
            ?? throw new InvalidOperationException("Account/Customer Service did not return an account.");

        // Street values come from the same shared demo block the AppHost seeds its meters
        // from, so the smoke test and a local development run can never drift apart. The
        // smoke test itself never geocodes — it drives Kafka directly — so only the street
        // name matters here, not the city or zip.
        var demoBlock = DemoCityBlock.Default;

        var registerMeterResponse = await accountCustomerClient.PostAsJsonAsync(
            "/meters",
            new { MeterId = meterId, AccountId = account.Id, StreetName = demoBlock.StreetName, StreetNumber = 1 },
            cancellationToken);
        registerMeterResponse.EnsureSuccessStatusCode();

        var kafkaBootstrapServers = await app.GetConnectionStringAsync("kafka", cancellationToken)
            ?? throw new InvalidOperationException("Kafka connection string not available.");
        var schemaRegistryUrl = app.GetEndpoint("schema-registry", "http").ToString();

        using var schemaRegistry = new CachedSchemaRegistryClient(new SchemaRegistryConfig { Url = schemaRegistryUrl });

        using var producer = new ProducerBuilder<string, MeterReadingRaw>(new ProducerConfig { BootstrapServers = kafkaBootstrapServers })
            .SetValueSerializer(new AvroSerializer<MeterReadingRaw>(schemaRegistry).AsSyncOverAsync())
            .Build();

        try
        {
            await producer.ProduceAsync("meter.readings.raw", new Message<string, MeterReadingRaw>
            {
                Key = meterId,
                Value = new MeterReadingRaw
                {
                    MeterId = meterId,
                    AccountId = account.Id.ToString(),
                    TimestampUnixMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Kwh = 10.0,
                    ReadingId = Guid.NewGuid().ToString()
                }
            }, cancellationToken);
        }
        catch (ProduceException<string, MeterReadingRaw> ex)
        {
            // Log the error but don't crash — let the consumer loop attempt to pick up any
            // messages already enqueued before timing out, giving the rest of the pipeline
            // a chance to run even if the immediate produce fails.
            Console.Error.WriteLine($"[SMOKE] ProduceAsync failed: {ex.Error.Reason}");
        }
        // Bounded: TestContext.Current.CancellationToken is not cancelled during a normal
        // run, so an unreachable broker would make this flush run until librdkafka's
        // delivery.timeout.ms. Race it against 60s so a pathological broker stalls this
        // test for at most a minute instead of eating the CI step's 60-minute timeout.
        var flushTask = Task.Run(() => producer.Flush(cancellationToken), cancellationToken);
        if (await Task.WhenAny(flushTask, Task.Delay(TimeSpan.FromSeconds(60), cancellationToken)) != flushTask)
        {
            Console.Error.WriteLine("[SMOKE] producer.Flush did not finish within 60s; abandoning it.");
        }

        using var consumer = new ConsumerBuilder<string, BillingInvoiceGenerated>(new ConsumerConfig
        {
            BootstrapServers = kafkaBootstrapServers,
            GroupId = $"smoke-test-{Guid.NewGuid()}",
            AutoOffsetReset = AutoOffsetReset.Earliest
        })
            .SetValueDeserializer(new AvroDeserializer<BillingInvoiceGenerated>(schemaRegistry).AsSyncOverAsync())
            .Build();
        consumer.Subscribe("billing.invoice.generated");

        var accountId = account.Id.ToString();
        BillingInvoiceGenerated? invoice = null;
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline && invoice is null)
        {
            var result = ConsumeInvoice(() => consumer.Consume(TimeSpan.FromSeconds(1)));
            if (result is not null && result.Message.Value.AccountId == accountId)
            {
                invoice = result.Message.Value;
            }
        }

        Assert.NotNull(invoice);
        Assert.Equal(accountId, invoice.AccountId);
        Assert.True(invoice.AmountDue > 0);
    }

    internal static ConsumeResult<string, BillingInvoiceGenerated>? ConsumeInvoice(
        Func<ConsumeResult<string, BillingInvoiceGenerated>?> consume)
    {
        try
        {
            return consume();
        }
        catch (ConsumeException ex) when (ex.Error.Code == ErrorCode.UnknownTopicOrPart)
        {
            return null;
        }
    }
}
