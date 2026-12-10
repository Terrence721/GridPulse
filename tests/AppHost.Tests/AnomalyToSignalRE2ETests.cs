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
/// The smoke-test client carries no <c>role</c> claim, so the identity → grid-ops-api
/// flow resolves to: outage and self-introspection open, dispatcher-only work orders
/// closed, and everything closed without a token at all.
/// </summary>
public sealed class AnomalyToSignalRE2ETests
{
    private sealed record AccountResponse(Guid Id, string ContactWebhookUrl);

    // ── WebSocket helpers ───────────────────────────────────────────────────────

    /// <summary>
    /// Reads SignalR JSON-protocol frames until one matches <paramref name="predicate"/>, discarding non-matching complete messages (e.g. the periodic type-6 Ping). Frames may coalesce several messages, so they are split on top-level JSON objects rather than assumed one-per-frame.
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
    /// Splits a buffer of concatenated top-level JSON objects into complete messages, returning any trailing partial object as the leftover.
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
    /// raw unix-milliseconds number, so the assertion does not depend on the gateway's JSON serializer configuration.
    /// </summary>
    private static long ToUnixMilliseconds(JsonElement element)
        => element.ValueKind switch
        {
            JsonValueKind.Number => element.GetInt64(),
            JsonValueKind.String => DateTimeOffset.Parse(element.GetString()!, System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds(),
            _ => throw new InvalidOperationException($"Unexpected JSON value kind {element.ValueKind} for a timestamp.")
        };
}