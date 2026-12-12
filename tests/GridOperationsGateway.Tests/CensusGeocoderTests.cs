// cSpell:ignore Geocoder
using GridPulse.GridOperationsGateway.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GridPulse.GridOperationsGateway.Tests;

public sealed class CensusGeocoderTests
{
    [Fact]
    public async Task GeocodeAsync_ReturnsCoordinates_WhenFound()
    {
        var responseJson = @"{
            ""result"": {
                ""addressMatches"": [{
                    ""coordinates"": {""x"": -83.0, ""y"": 42.0}
                }]
            }
        }";
        var service = CreateGeocoder(JsonResponse(HttpStatusCode.OK, responseJson));
        var result = await service.GeocodeAsync(123, "Main St", TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.Equal(42.0, result.Latitude);
        Assert.Equal(-83.0, result.Longitude);
    }

    [Fact]
    public async Task GeocodeAsync_ReturnsNull_WhenNotFound()
    {
        var service = CreateGeocoder(JsonResponse(HttpStatusCode.OK, "{\"result\":{\"addressMatches\":[]}}"));
        var result = await service.GeocodeAsync(999, "NonExistent St", TestContext.Current.CancellationToken);
        Assert.Null(result);
    }

    [Fact]
    public async Task GeocodeAsync_ReturnsNull_WhenAddressMatchesAreNull()
    {
        var service = CreateGeocoder(JsonResponse(HttpStatusCode.OK, "{\"result\":{\"addressMatches\":null}}"));
        var result = await service.GeocodeAsync(999, "NonExistent St", TestContext.Current.CancellationToken);
        Assert.Null(result);
    }

    [Fact]
    public async Task GeocodeAsync_BuildsCorrectUrl()
    {
        HttpRequestMessage? capturedRequest = null;
        var service = CreateGeocoder((req, ct) =>
        {
            capturedRequest = req;
            return Task.FromResult(JsonMessage(HttpStatusCode.OK, "{\"result\":{\"addressMatches\":[]}}"));
        });
        await service.GeocodeAsync(100, "Michigan Ave", TestContext.Current.CancellationToken);
        Assert.NotNull(capturedRequest);
        Assert.NotNull(capturedRequest.RequestUri);
        var uri = capturedRequest!.RequestUri!.ToString();
        // Uri.EscapeDataString encodes spaces as %20; verify address segment exists
        Assert.Contains("Detroit", uri);
        Assert.Contains("48201", uri);
        Assert.True(uri.Contains("Michigan"), $"Expected URI to contain 'Michigan' but was: {uri}");
    }

    [Fact]
    public async Task GeocodeAsync_ReturnsNull_WhenCensusRequestTimesOut()
    {
        // HttpClient surfaces a request timeout as TaskCanceledException while the caller's
        // token is still live, which is the case the geocoder degrades to null for.
        var service = CreateGeocoder((req, ct) =>
            Task.FromException<HttpResponseMessage>(new TaskCanceledException("The Census request timed out.")));
        var result = await service.GeocodeAsync(123, "Main St", TestContext.Current.CancellationToken);
        Assert.Null(result);
    }

    [Fact]
    public async Task GeocodeAsync_ReturnsNull_OnHttpErrorStatus()
    {
        var service = CreateGeocoder(JsonResponse(HttpStatusCode.InternalServerError, "{}"));
        var result = await service.GeocodeAsync(123, "Main St", TestContext.Current.CancellationToken);
        Assert.Null(result);
    }

    [Fact]
    public async Task GeocodeAsync_ReturnsNull_OnMalformedJson()
    {
        var service = CreateGeocoder(JsonResponse(HttpStatusCode.OK, "not valid json{{{"));
        var result = await service.GeocodeAsync(123, "Main St", TestContext.Current.CancellationToken);
        Assert.Null(result);
    }

    [Fact]
    public async Task GeocodeAsync_ReturnsNull_OnMissingCoordinates()
    {
        var service = CreateGeocoder(JsonResponse(HttpStatusCode.OK, "{\"result\":{\"addressMatches\":[{\"coordinates\":null}]}}"));
        var result = await service.GeocodeAsync(123, "Main St", TestContext.Current.CancellationToken);
        Assert.Null(result);
    }

    [Fact]
    public async Task GeocodeAsync_Rethrows_WhenTheCallerCancels()
    {
        // A cancellation the caller asked for is not a Census-side failure, so it must not be
        // swallowed into a null result.
        using var cts = new CancellationTokenSource();
        var service = CreateGeocoder(async (req, ct) =>
        {
            cts.Cancel();
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.GeocodeAsync(123, "Main St", cts.Token));
    }

    private static CensusGeocoder CreateGeocoder(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
    {
        var factory = new FakeHttpClientFactory(new Dictionary<string, HttpMessageHandler>
        {
            ["census-geocoder"] = new FakeHttpMessageHandler(handler)
        });
        var options = Options.Create(new GridOperationsGatewayOptions
        {
            City = "Detroit",
            ZipCode = "48201",
            AllowedCorsOrigins = ["http://localhost:5173"]
        });
        return new CensusGeocoder(factory, options, NullLogger<CensusGeocoder>.Instance);
    }

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> JsonResponse(HttpStatusCode status, string body) =>
        (req, ct) => Task.FromResult(JsonMessage(status, body));

    private static HttpResponseMessage JsonMessage(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
