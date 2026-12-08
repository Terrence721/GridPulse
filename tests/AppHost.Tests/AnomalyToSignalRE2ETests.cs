using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Confluent.Kafka.SyncOverAsync;
using Confluent.SchemaRegistry;
// cspell:ignore Serdes
using Confluent.SchemaRegistry.Serdes;
using GridPulse.AppHost.Tests.Avro;

namespace GridPulse.AppHost.Tests;

/// <summary>
/// The full detection pipeline end to end: two registered meters stop transmitting, the
/// grid-operations correlator turns the two nearby drafts into a Suspected outage, and the
/// gateway relays the anomaly to its SignalR subscribers.
///
/// The raw WebSocket is opened (and the SignalR handshake completed) *before* the anomalies
/// are produced, because the gateway's relay consumer group starts at offset "Latest" — a
/// connection that opens after the relay already consumed the messages would never receive
/// them. Two *different* meters are used on one run-unique street, because a second anomaly
/// for the same meter is treated as AlreadyCovered and never creates an outage.
/// </summary>
[Collection("AppHost")]
public sealed class AnomalyToSignalRE2ETests(AppHostAppFixture fixture)
{
    private sealed record AccountResponse(Guid Id, string ContactWebhookUrl);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TwoMeterAnomalies_CreateSuspectedOutage_AndRelayToSignalRFeed()
    {
        var ct = CancellationToken.None;

        // ── 1. One account, two distinct meters on a run-unique street ─────────
        // OutageCorrelator promotes two nearby drafts into an Outage only when a
        // *second* meter on the same street (within its 10-number address window)
        // shows a draft within the 60-second time window. The street name is unique to
        // this run so no pre-seeded or simulator data can contaminate the assertion.
        var accountResponse = await fixture.AccountCustomerClient.PostAsJsonAsync(
            "/accounts",
            new { ContactWebhookUrl = "http://127.0.0.1:9/webhook" },
            ct);
        accountResponse.EnsureSuccessStatusCode();
        var account = await accountResponse.Content.ReadFromJsonAsync<AccountResponse>(ct)
            ?? throw new InvalidOperationException("Account/Customer Service did not return an account.");

        var streetName = $"E2E-OUTAGE-{Guid.NewGuid():N}";
        var meterA = $"E2E-METER-A-{Guid.NewGuid():N}";
        var meterB = $"E2E-METER-B-{Guid.NewGuid():N}";

        foreach (var (meterId, streetNumber) in new[] { (meterA, 1), (meterB, 2) })
        {
            var registerResponse = await fixture.AccountCustomerClient.PostAsJsonAsync(
                "/meters",
                new
                {
                    MeterId = meterId,
                    AccountId = account.Id,
                    StreetName = streetName,
                    StreetNumber = streetNumber
                },
                ct);
            registerResponse.EnsureSuccessStatusCode();
        }

        // ── 2. SignalR connection + handshake, completed BEFORE any produce ─────
        var gatewayUri = new Uri(fixture.GatewayEndpoint);
        var wsUri = new UriBuilder(
                gatewayUri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
                gatewayUri.Host,
                gatewayUri.Port,
                "/hubs/anomaly-feed")
        {
            Query = $"access_token={Uri.EscapeDataString(fixture.SmokeToken)}"
        }.Uri;

        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(wsUri, ct);

        var handshake = "{\"protocol\":\"json\",\"version\":1}";
        await socket.SendAsync(
            Encoding.UTF8.GetBytes(handshake),
            WebSocketMessageType.Text,
            endOfMessage: true,
            ct);

        var handshakeAck = await ReadMessageAsync(socket, frame => frame.Contains("\"protocol\""), TimeSpan.FromSeconds(30), "the SignalR handshake ack");
        var handshakeDocument = JsonDocument.Parse(handshakeAck);
        Assert.Equal("json", handshakeDocument.RootElement.GetProperty("protocol").GetString());

        // ── 3. Two anomalies, a short gap apart: draft → outage ───────────────
        // The gap ensures the first draft is committed before the second anomaly is
        // consumed, so the correlator deterministically creates an outage rather than
        // racing two simultaneous drafts.
        using var schemaRegistry = new CachedSchemaRegistryClient(new SchemaRegistryConfig { Url = fixture.SchemaRegistryUrl });
        using var producer = new ProducerBuilder<string, UsageAnomalyDetected>(new ProducerConfig { BootstrapServers = fixture.KafkaBootstrapServers })
            .SetValueSerializer(new AvroSerializer<UsageAnomalyDetected>(schemaRegistry).AsSyncOverAsync())
            .Build();

        var lastSeen1 = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await producer.ProduceAsync(
            "usage.anomaly.detected",
            new Message<string, UsageAnomalyDetected>
            {
                Key = meterA,
                Value = new UsageAnomalyDetected
                {
                    MeterId = meterA,
                    AccountId = account.Id.ToString(),
                    LastSeenAtUnixMilliseconds = lastSeen1
                }
            },
            ct);

        await Task.Delay(TimeSpan.FromSeconds(5), ct);

        var lastSeen2 = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await producer.ProduceAsync(
            "usage.anomaly.detected",
            new Message<string, UsageAnomalyDetected>
            {
                Key = meterB,
                Value = new UsageAnomalyDetected
                {
                    MeterId = meterB,
                    AccountId = account.Id.ToString(),
                    LastSeenAtUnixMilliseconds = lastSeen2
                }
            },
            ct);

        producer.Flush(ct);

        // ── 4. The correlator's outage surfaces through the identity-protected gateway ─
        using var gatewayClient = new HttpClient { BaseAddress = gatewayUri };
        gatewayClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.SmokeToken);

        string outage = string.Empty;
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < deadline)
        {
            var outagesResponse = await gatewayClient.GetAsync("/api/outages", ct);
            outagesResponse.EnsureSuccessStatusCode();
            foreach (var element in JsonDocument.Parse(await outagesResponse.Content.ReadAsStringAsync(ct)).RootElement.EnumerateArray())
            {
                if (element.GetProperty("streetName").GetString() == streetName)
                {
                    outage = element.GetRawText();
                    break;
                }
            }

            if (outage.Length > 0)
            {
                break;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }

        Assert.True(outage.Length > 0, $"No outage on street '{streetName}' appeared at the gateway within the wait window.");

        var outageDocument = JsonDocument.Parse(outage);
        Assert.Equal("Suspected", outageDocument.RootElement.GetProperty("status").GetString());
        Assert.Equal(1, outageDocument.RootElement.GetProperty("streetNumberRangeStart").GetInt32());
        Assert.Equal(2, outageDocument.RootElement.GetProperty("streetNumberRangeEnd").GetInt32());
        Assert.NotEqual(Guid.Empty, outageDocument.RootElement.GetProperty("id").GetGuid());

        // ── 5. The gateway relayed the anomaly to the SignalR feed ─────────────
        var eventFrame = await ReadMessageAsync(socket, frame => frame.Contains("\"AnomalyDetected\""), TimeSpan.FromSeconds(60), "the AnomalyDetected SignalR event");
        var eventDocument = JsonDocument.Parse(eventFrame);
        Assert.Equal(1, eventDocument.RootElement.GetProperty("type").GetInt32());
        Assert.Equal("AnomalyDetected", eventDocument.RootElement.GetProperty("target").GetString());

        var payload = eventDocument.RootElement.GetProperty("arguments").EnumerateArray().First();
        var relayMeterId = payload.GetProperty("meterId").GetString();
        var relayAccountId = payload.GetProperty("accountId").GetString();
        Assert.Contains(relayMeterId, new[] { meterA, meterB });
        Assert.Equal(account.Id.ToString(), relayAccountId);

        var relayLastSeenAt = ToUnixMilliseconds(payload.GetProperty("lastSeenAt"));
        var minSeen = Math.Min(lastSeen1, lastSeen2);
        var maxSeen = Math.Max(lastSeen1, lastSeen2);
        Assert.InRange(relayLastSeenAt, minSeen - 1000, maxSeen + 1000);

        var relayReceivedAt = ToUnixMilliseconds(payload.GetProperty("receivedAt"));
        Assert.InRange(relayReceivedAt, minSeen, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    /// <summary>
    /// The smoke-test client carries no <c>role</c> claim, so the identity → grid-ops-api
    /// flow resolves to: outage and self-introspection open, dispatcher-only work orders
    /// closed, and everything closed without a token at all.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task SmokeTestToken_Matrix_AgainstGateway()
    {
        var ct = CancellationToken.None;
        var gatewayUri = new Uri(fixture.GatewayEndpoint);

        using var authorizedClient = new HttpClient { BaseAddress = gatewayUri };
        authorizedClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.SmokeToken);

        var outagesResponse = await authorizedClient.GetAsync("/api/outages", ct);
        Assert.Equal(HttpStatusCode.OK, outagesResponse.StatusCode);

        var meResponse = await authorizedClient.GetAsync("/api/me", ct);
        Assert.Equal(HttpStatusCode.OK, meResponse.StatusCode);

        var workOrdersResponse = await authorizedClient.GetAsync("/api/work-orders", ct);
        Assert.Equal(HttpStatusCode.Forbidden, workOrdersResponse.StatusCode);

        using var anonymousClient = new HttpClient { BaseAddress = gatewayUri };
        var anonymousResponse = await anonymousClient.GetAsync("/api/outages", ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);
    }

    // ── WebSocket helpers ───────────────────────────────────────────────────────

    /// <summary>
    /// Reads SignalR JSON-protocol frames until one matches <paramref name="predicate"/>,
    /// discarding non-matching complete messages (e.g. the periodic type-6 Ping). Frames
    /// may coalesce several messages, so they are split on top-level JSON objects rather
    /// than assumed one-per-frame.
    /// </summary>
    private static async Task<string> ReadMessageAsync(
        ClientWebSocket socket,
        Func<string, bool> predicate,
        TimeSpan timeout,
        string what)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);

        try
        {
            var pending = string.Empty;
            while (true)
            {
                var buffer = new byte[8192];
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeoutCts.Token);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        throw new InvalidOperationException("The SignalR WebSocket closed before the expected event arrived.");
                    }

                    pending += Encoding.UTF8.GetString(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                var (messages, leftover) = SplitJsonMessages(pending);
                pending = leftover;

                foreach (var message in messages)
                {
                    if (predicate(message))
                    {
                        return message;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"Timed out after {timeout.TotalSeconds:0}s waiting for {what} on the anomaly feed.");
        }
    }

    /// <summary>
    /// Splits a buffer of concatenated top-level JSON objects into complete messages,
    /// returning any trailing partial object as the leftover.
    /// </summary>
    private static (List<string> Messages, string Leftover) SplitJsonMessages(string input)
    {
        var messages = new List<string>();
        var depth = 0;
        var inString = false;
        var escaped = false;
        var start = -1;

        for (var i = 0; i < input.Length; i++)
        {
            var character = input[i];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (character == '\\')
                {
                    escaped = true;
                }
                else if (character == '"')
                {
                    inString = false;
                }

                continue;
            }

            switch (character)
            {
                case '"':
                    inString = true;
                    break;

                case '{':
                case '[':
                    if (depth == 0)
                    {
                        start = i;
                    }

                    depth++;
                    break;

                case '}':
                case ']':
                    depth--;
                    if (depth == 0 && start >= 0)
                    {
                        messages.Add(input[start..(i + 1)]);
                        start = -1;
                    }

                    break;
            }
        }

        return (messages, start >= 0 ? input[start..] : string.Empty);
    }

    /// <summary>
    /// Accepts either the ISO-8601 string System.Text.Json emits for a DateTimeOffset or a
    /// raw unix-milliseconds number, so the assertion does not depend on the gateway's JSON
    /// serializer configuration.
    /// </summary>
    private static long ToUnixMilliseconds(JsonElement element)
        => element.ValueKind switch
        {
            JsonValueKind.Number => element.GetInt64(),
            JsonValueKind.String => DateTimeOffset.Parse(element.GetString()!, System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds(),
            _ => throw new InvalidOperationException($"Unexpected JSON value kind {element.ValueKind} for a timestamp.")
        };
}
