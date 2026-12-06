using System.Net;
using System.Text;

namespace GridPulse.MeterSimulator.Tests;

internal sealed record CapturedRequest(HttpMethod Method, Uri? RequestUri, string? Body);

// Captures each outgoing request's method, URI and body as plain values: HttpRequestMessage is
// disposed once the send completes, so holding the message itself would be unreadable later.
// The production code is asserted against these values (client name is asserted through
// FakeHttpClientFactory).
internal sealed class FakeHttpMessageHandler(HttpStatusCode statusCode, string content) : HttpMessageHandler
{
    private readonly List<CapturedRequest> _requests = [];

    public IReadOnlyList<CapturedRequest> Requests => _requests;

    public CapturedRequest SingleRequest =>
        _requests.Count == 1
            ? _requests[0]
            : throw new InvalidOperationException($"Expected exactly one request, captured {_requests.Count}.");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);

        _requests.Add(new CapturedRequest(request.Method, request.RequestUri, body));

        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };
    }
}
