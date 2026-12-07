namespace GridPulse.GridOperations.Tests;

/// <summary>
/// A handler whose whole behaviour is the delegate passed in, so a test can answer
/// GET /meters/{id} with a 200 body, a 404, or a throw without a listening port.
/// Copied from GridOperationsGateway.Tests, where the same class is internal to that assembly.
/// </summary>
internal sealed class FakeHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        handler(request, cancellationToken);
}
