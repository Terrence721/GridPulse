using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Confluent.Kafka;
using Confluent.Kafka.SyncOverAsync;
using Confluent.SchemaRegistry;
// cspell:ignore Serdes
using Confluent.SchemaRegistry.Serdes;
using GridPulse.AppHost.Tests.Avro;

namespace GridPulse.AppHost.Tests;

/// <summary>
/// End to end through the Node notification-service container: a billing invoice lands on
/// <c>billing.invoice.generated</c>, the service decodes it, looks up the account's stored
/// <c>contactWebhookUrl</c> via account-customer, and POSTs the notification to a real
/// HTTP listener running on the host machine.
///
/// The webhook URL is the account's <c>ContactWebhookUrl</c> (account JSON is camelCase,
/// <c>contactWebhookUrl</c>), so the listener is registered on the account created here —
/// not the AppHost's <c>notificationWebhookUrl</c> parameter, which only seeds
/// account-customer's demo data. Inside the container the host machine is reachable via
/// <c>host.docker.internal</c> (Docker Desktop on Windows). The fixture already waited for
/// the notification-service "Ready" state, and the consumer reads with
/// <c>fromBeginning: false</c>, so the invoice is produced only after that point.
/// Delivery failures are swallowed by the service (it logs and keeps consuming), so a
/// missing delivery is reported as a timeout, not a silent pass.
/// </summary>
public sealed class NotificationServiceWebhookE2ETests
{
    private const double ExpectedAmountDue = 42.50;
    private readonly TimeSpan _deliveryTimeout = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Binds an HTTP listener on every interface of <paramref name="port"/> so the
    /// container's <c>host.docker.internal</c> routing reaches it, and awaits a single
    /// POST to <paramref name="webhookPath"/>. Non-matching paths get a 404 so the
    /// service's lookup of another path cannot wedge the loop.
    /// </summary>
    private static async Task<(string ContentType, string Body)> CaptureWebhookAsync(int port, string webhookPath, TimeSpan timeout)
    {
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://*:{port}/");
        try
        {
            listener.Start();
        }
        catch (HttpListenerException)
        {
            // The wildcard prefix requires administrator rights on Windows; fall back to
            // loopback, which host.docker.internal still resolves to for the test host.
            listener = new HttpListener();
            listener.Prefixes.Add($"http://localhost:{port}/");
            listener.Start();
        }

        try
        {
            var requestTask = Task.Run(() =>
            {
                while (true)
                {
                    var context = listener.GetContext();
                    if (context.Request?.Url?.AbsolutePath == webhookPath)
                    {
                        using var reader = new StreamReader(context.Request.InputStream);
                        var body = reader.ReadToEnd();
                        var contentType = context.Request.ContentType ?? string.Empty;

                        var responseBytes = System.Text.Encoding.UTF8.GetBytes("{}");
                        context.Response.StatusCode = 200;
                        context.Response.ContentLength64 = responseBytes.Length;
                        context.Response.OutputStream.Write(responseBytes, 0, responseBytes.Length);
                        context.Response.Close();

                        return (contentType, body);
                    }

                    context.Response.StatusCode = 404;
                    context.Response.ContentLength64 = 0;
                    context.Response.Close();
                }
            });

            return await requestTask.WaitAsync(timeout);
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>
    /// Asks the OS for a free ephemeral port by briefly binding port 0.
    /// </summary>
    private static async Task<int> AllocateFreePortAsync()
    {
        using var probe = new TcpListener(IPAddress.Any, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        await Task.CompletedTask;
        return port;
    }

    private sealed record AccountResponse(Guid Id, string ContactWebhookUrl);
}