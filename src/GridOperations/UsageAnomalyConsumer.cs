using System.Net;
using System.Net.Http.Json;
using Confluent.Kafka;
using GridPulse.GridOperations.Avro;

namespace GridPulse.GridOperations;

public sealed class UsageAnomalyConsumer(
    IConsumer<string, UsageAnomalyDetected> consumer,
    IServiceScopeFactory scopeFactory,
    IHttpClientFactory httpClientFactory,
    ILogger<UsageAnomalyConsumer> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        consumer.Subscribe("usage.anomaly.detected");

        while (!stoppingToken.IsCancellationRequested)
        {
            ConsumeResult<string, UsageAnomalyDetected> result;

            try
            {
                result = await Task.Run(() => consumer.Consume(stoppingToken), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ConsumeException ex)
            {
                logger.LogWarning(ex, "Failed to consume a usage anomaly message");
                continue;
            }

            // Consume returns a result with a null Message when nothing arrived before the poll timeout,
            // so the null check has to reach through Message, not just Value - dereferencing here would
            // throw outside every catch below and take the hosted service (and with it the API) down over
            // an ordinary idle poll. Same defect MeterReadingConsumer had; see 549ef21.
            var anomaly = result.Message?.Value;

            if (anomaly is null)
            {
                logger.LogWarning("Skipping usage anomaly message with no payload");
                continue;
            }

            try
            {
                var httpClient = httpClientFactory.CreateClient("account-customer");
                MeterLookupResponse? meter;

                try
                {
                    meter = await httpClient.GetFromJsonAsync<MeterLookupResponse>(
                        $"/meters/{Uri.EscapeDataString(anomaly.MeterId)}", stoppingToken);
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    meter = null;
                }

                if (meter is null)
                {
                    logger.LogWarning("Usage anomaly for unknown meter {MeterId} - skipping", anomaly.MeterId);
                    continue;
                }

                var detectedAnomaly = new DetectedAnomaly(
                    anomaly.MeterId,
                    anomaly.AccountId,
                    meter.StreetName,
                    meter.StreetNumber,
                    DateTimeOffset.FromUnixTimeMilliseconds(anomaly.LastSeenAtUnixMilliseconds));

                using var scope = scopeFactory.CreateScope();
                var processor = scope.ServiceProvider.GetRequiredService<WorkOrderCorrelationProcessor>();
                await processor.ProcessAsync(detectedAnomaly, stoppingToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to process usage anomaly for meter {MeterId}", anomaly.MeterId);
            }
        }
    }

    private sealed record MeterLookupResponse(string StreetName, int StreetNumber);
}
