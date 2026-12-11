// cSpell:ignore Geocoder
using GridPulse.GridOperationsGateway.Contracts;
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
        var handler = new FakeHttpMessageHandler(async (req, ct) =>
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        });
        var factory = new FakeHttpClientFactory(new Dictionary<string, HttpMessageHandler>
        {
            ["census-geocoder"] = handler
        });
        var options = Options.Create(new GridOperationsGatewayOptions
        {
            City = "Detroit",
            ZipCode = "48201",
            AllowedCorsOrigins = ["http://localhost:5173"]
        });
        var service = new CensusGeocoder(factory, options);
        var result = await service.GeocodeAsync(123, "Main St", TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.Equal(42.0, result.Latitude);
        Assert.Equal(-83.0, result.Longitude);
    }

    [Fact]
    public async Task GeocodeAsync_ReturnsNull_WhenNotFound()
    {
        var handler = new FakeHttpMessageHandler(async (req, ct) =>
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"result\":{\"addressMatches\":[]}}", Encoding.UTF8, "application/json")
            };
        });
        var factory = new FakeHttpClientFactory(new Dictionary<string, HttpMessageHandler>
        {
            ["census-geocoder"] = handler
        });
        var options = Options.Create(new GridOperationsGatewayOptions
        {
            City = "Detroit",
            ZipCode = "48201",
            AllowedCorsOrigins = ["http://localhost:5173"]
        });
        var service = new CensusGeocoder(factory, options);
        var result = await service.GeocodeAsync(999, "NonExistent St", TestContext.Current.CancellationToken);
        Assert.Null(result);
    }

    [Fact]
    public async Task GeocodeAsync_ReturnsNull_WhenAddressMatchesAreEmpty()
    {
        var handler = new FakeHttpMessageHandler(async (req, ct) =>
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"result\":{\"addressMatches\":[]}}", Encoding.UTF8, "application/json")
            };
        });
        var factory = new FakeHttpClientFactory(new Dictionary<string, HttpMessageHandler>
        {
            ["census-geocoder"] = handler
        });
        var options = Options.Create(new GridOperationsGatewayOptions
        {
            City = "Detroit",
            ZipCode = "48201",
            AllowedCorsOrigins = ["http://localhost:5173"]
        });
        var service = new CensusGeocoder(factory, options);
        var result = await service.GeocodeAsync(999, "NonExistent St", TestContext.Current.CancellationToken);
        Assert.Null(result);
    }

    [Fact]
    public async Task GeocodeAsync_BuildsCorrectUrl()
    {
        HttpRequestMessage? capturedRequest = null;
        var handler = new FakeHttpMessageHandler(async (req, ct) =>
        {
            capturedRequest = req;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"result\":{\"addressMatches\":[]}}", Encoding.UTF8, "application/json")
            };
        });
        var factory = new FakeHttpClientFactory(new Dictionary<string, HttpMessageHandler>
        {
            ["census-geocoder"] = handler
        });
        var options = Options.Create(new GridOperationsGatewayOptions
        {
            City = "Detroit",
            ZipCode = "48201",
            AllowedCorsOrigins = ["http://localhost:5173"]
        });
        var service = new CensusGeocoder(factory, options);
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
    public async Task GeocodeAsync_Timeouts_ReturnsNull()
    {
        var handler = new FakeHttpMessageHandler(async (req, ct) =>
        {
            var tcs = new TaskCompletionSource<HttpResponseMessage>();
            ct.Register(() => tcs.TrySetCanceled());
            // Simulate timeout by not completing the task
            await Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => { });
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var factory = new FakeHttpClientFactory(new Dictionary<string, HttpMessageHandler>
        {
            ["census-geocoder"] = handler
        });
        var options = Options.Create(new GridOperationsGatewayOptions
        {
            City = "Detroit",
            ZipCode = "48201",
            AllowedCorsOrigins = ["http://localhost:5173"]
        });
        var service = new CensusGeocoder(factory, options);
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var result = await service.GeocodeAsync(123, "Main St", cts.Token);
        Assert.Null(result);
    }

    [Fact]
    public async Task GeocodeAsync_Returns_HttpError_ReturnsNull()
    {
        var handler = new FakeHttpMessageHandler(async (req, ct) =>
        {
            return new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        });
        var factory = new FakeHttpClientFactory(new Dictionary<string, HttpMessageHandler>
        {
            ["census-geocoder"] = handler
        });
        var options = Options.Create(new GridOperationsGatewayOptions
        {
            City = "Detroit",
            ZipCode = "48201",
            AllowedCorsOrigins = ["http://localhost:5173"]
        });
        var service = new CensusGeocoder(factory, options);
        var result = await service.GeocodeAsync(123, "Main St", TestContext.Current.CancellationToken);
        Assert.Null(result);
    }

    [Fact]
    public async Task GeocodeAsync_Returns_MalformedJson_ReturnsNull()
    {
        var handler = new FakeHttpMessageHandler(async (req, ct) =>
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("not valid json{{{", Encoding.UTF8, "application/json")
            };
        });
        var factory = new FakeHttpClientFactory(new Dictionary<string, HttpMessageHandler>
        {
            ["census-geocoder"] = handler
        });
        var options = Options.Create(new GridOperationsGatewayOptions
        {
            City = "Detroit",
            ZipCode = "48201",
            AllowedCorsOrigins = ["http://localhost:5173"]
        });
        var service = new CensusGeocoder(factory, options);
        var result = await service.GeocodeAsync(123, "Main St", TestContext.Current.CancellationToken);
        Assert.Null(result);
    }

    [Fact]
    public async Task GeocodeAsync_Returns_MissingCoordinates_ReturnsNull()
    {
        var responseJson = @"{
            ""result"": {
                ""addressMatches"": [{
                    ""coordinates"": null
                }]
            }
        }";
        var handler = new FakeHttpMessageHandler(async (req, ct) =>
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        });
        var factory = new FakeHttpClientFactory(new Dictionary<string, HttpMessageHandler>
        {
            ["census-geocoder"] = handler
        });
        var options = Options.Create(new GridOperationsGatewayOptions
        {
            City = "Detroit",
            ZipCode = "48201",
            AllowedCorsOrigins = ["http://localhost:5173"]
        });
        var service = new CensusGeocoder(factory, options);
        var result = await service.GeocodeAsync(123, "Main St", TestContext.Current.CancellationToken);
        Assert.Null(result);
    }
}
