// cSpell:ignore geocoder onelineaddress
using System.Net;
using System.Text.Json;

namespace GridPulse.MeterSimulator.Tests;

public sealed class CensusAddressValidatorTests
{
    private static MeterSimulatorOptions Options() => new()
    {
        StreetName = "W Michigan Ave",
        StartingAddress = 100,
        BuildingsPerSide = 14,
        City = "Lansing",
        ZipCode = "48933"
    };

    private static (CensusAddressValidator Validator, FakeHttpMessageHandler Handler, FakeHttpClientFactory Factory)
        Create(HttpStatusCode statusCode, string responseJson)
    {
        var handler = new FakeHttpMessageHandler(statusCode, responseJson);
        var factory = new FakeHttpClientFactory(FakeHttpClientFactory.CensusClientName, handler);

        return (new CensusAddressValidator(factory), handler, factory);
    }

    [Fact]
    public async Task IsRealAddressAsync_MatchFound_ReturnsTrue()
    {
        const string responseJson = """{"result":{"addressMatches":[{"matchedAddress":"100 W MICHIGAN AVE, LANSING, MI, 48933"}]}}""";
        var (validator, _, _) = Create(HttpStatusCode.OK, responseJson);

        var isReal = await validator.IsRealAddressAsync(Options(), CancellationToken.None);

        Assert.True(isReal);
    }

    [Fact]
    public async Task IsRealAddressAsync_NoMatchFound_ReturnsFalse()
    {
        const string responseJson = """{"result":{"addressMatches":[]}}""";
        var (validator, _, _) = Create(HttpStatusCode.OK, responseJson);

        var isReal = await validator.IsRealAddressAsync(Options(), CancellationToken.None);

        Assert.False(isReal);
    }

    [Fact]
    public async Task IsRealAddressAsync_MissingResultObject_ReturnsFalse()
    {
        // The Census API answers with no "result" key at all when the request is malformed; the
        // null-conditional chain has to report "not a real address" rather than throw.
        var (validator, _, _) = Create(HttpStatusCode.OK, "{}");

        var isReal = await validator.IsRealAddressAsync(Options(), CancellationToken.None);

        Assert.False(isReal);
    }

    [Fact]
    public async Task IsRealAddressAsync_NullResult_ReturnsFalse()
    {
        var (validator, _, _) = Create(HttpStatusCode.OK, """{"result":null}""");

        var isReal = await validator.IsRealAddressAsync(Options(), CancellationToken.None);

        Assert.False(isReal);
    }

    [Fact]
    public async Task IsRealAddressAsync_NullAddressMatches_ReturnsFalse()
    {
        var (validator, _, _) = Create(HttpStatusCode.OK, """{"result":{"addressMatches":null}}""");

        var isReal = await validator.IsRealAddressAsync(Options(), CancellationToken.None);

        Assert.False(isReal);
    }

    [Fact]
    public async Task IsRealAddressAsync_JsonLiteralNull_ReturnsFalse()
    {
        var (validator, _, _) = Create(HttpStatusCode.OK, "null");

        var isReal = await validator.IsRealAddressAsync(Options(), CancellationToken.None);

        Assert.False(isReal);
    }

    [Fact]
    public async Task IsRealAddressAsync_MalformedJson_ThrowsJsonException()
    {
        var (validator, _, _) = Create(HttpStatusCode.OK, """{"result": """);

        await Assert.ThrowsAsync<JsonException>(
            () => validator.IsRealAddressAsync(Options(), CancellationToken.None));
    }

    [Fact]
    public async Task IsRealAddressAsync_WrongJsonShape_ThrowsJsonException()
    {
        // An array where an object is expected, and a "result" that is not an object.
        var (arrayValidator, _, _) = Create(HttpStatusCode.OK, "[]");
        await Assert.ThrowsAsync<JsonException>(
            () => arrayValidator.IsRealAddressAsync(Options(), CancellationToken.None));

        var (scalarValidator, _, _) = Create(HttpStatusCode.OK, """{"result":42}""");
        await Assert.ThrowsAsync<JsonException>(
            () => scalarValidator.IsRealAddressAsync(Options(), CancellationToken.None));
    }

    [Fact]
    public async Task IsRealAddressAsync_EmptyBody_ThrowsJsonException()
    {
        var (validator, _, _) = Create(HttpStatusCode.OK, "");

        await Assert.ThrowsAsync<JsonException>(
            () => validator.IsRealAddressAsync(Options(), CancellationToken.None));
    }

    [Fact]
    public async Task IsRealAddressAsync_ApiReturnsError_ThrowsHttpRequestException()
    {
        var (validator, _, _) = Create(HttpStatusCode.InternalServerError, "");

        await Assert.ThrowsAsync<HttpRequestException>(
            () => validator.IsRealAddressAsync(Options(), CancellationToken.None));
    }

    [Fact]
    public async Task IsRealAddressAsync_UsesTheNamedCensusClient()
    {
        var (validator, _, factory) = Create(
            HttpStatusCode.OK,
            """{"result":{"addressMatches":[{"matchedAddress":"100 W MICHIGAN AVE, LANSING, MI, 48933"}]}}""");

        await validator.IsRealAddressAsync(Options(), CancellationToken.None);

        // Program.cs registers this name with the Census base address; asking for any other name
        // would hit a client with no base address and fail at request time.
        Assert.Equal(FakeHttpClientFactory.CensusClientName, factory.SingleRequestedName);
        Assert.Equal([FakeHttpClientFactory.CensusClientName], factory.RequestedNames);
    }

    [Fact]
    public async Task IsRealAddressAsync_UnregisteredClientName_Throws()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, "{}");
        var factory = new FakeHttpClientFactory(FakeHttpClientFactory.AccountClientName, handler);
        var validator = new CensusAddressValidator(factory);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => validator.IsRealAddressAsync(Options(), CancellationToken.None));
    }

    [Fact]
    public async Task IsRealAddressAsync_BuildsTheOnelineaddressQueryAgainstTheCensusBase()
    {
        var (validator, handler, _) = Create(HttpStatusCode.OK, """{"result":{"addressMatches":[]}}""");

        await validator.IsRealAddressAsync(Options(), CancellationToken.None);

        var request = handler.SingleRequest;
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.NotNull(request.RequestUri);
        Assert.Null(request.Body);

        var uri = request.RequestUri!;
        Assert.Equal("https", uri.Scheme);
        Assert.Equal("geocoding.geo.census.gov", uri.Host);
        Assert.Equal("/geocoder/locations/onelineaddress", uri.AbsolutePath);

        var query = ParseQuery(uri.Query);
        Assert.Equal("100 W Michigan Ave, Lansing, MI 48933", query["address"]);
        Assert.Equal("Public_AR_Current", query["benchmark"]);
        Assert.Equal("json", query["format"]);
    }

    [Fact]
    public async Task IsRealAddressAsync_EscapesTheWholeAddressInTheRawQuery()
    {
        var (validator, handler, _) = Create(HttpStatusCode.OK, """{"result":{"addressMatches":[]}}""");

        await validator.IsRealAddressAsync(Options(), CancellationToken.None);

        // PathAndQuery is the escaped, on-the-wire form; Uri.ToString() re-un-escapes for display
        // and would hide the very encoding being asserted here.
        var wireForm = handler.SingleRequest.RequestUri!.PathAndQuery;

        // Uri.EscapeDataString turns the spaces and commas of "100 W Michigan Ave, Lansing, MI
        // 48933" into %20/%2C, so the wire form carries no bare delimiters.
        Assert.Contains("address=100%20W%20Michigan%20Ave%2C%20Lansing%2C%20MI%2048933", wireForm);
        Assert.DoesNotContain(" ", handler.SingleRequest.RequestUri!.Query);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("/")]
    [InlineData("#")]
    public async Task IsRealAddressAsync_EscapesAwkwardStreetNames(string streetName)
    {
        var (validator, handler, _) = Create(HttpStatusCode.OK, """{"result":{"addressMatches":[]}}""");
        var options = Options();
        options.StreetName = streetName;

        await validator.IsRealAddressAsync(options, CancellationToken.None);

        Assert.Contains(
            $"address={Uri.EscapeDataString($"100 {streetName}, Lansing, MI 48933")}",
            handler.SingleRequest.RequestUri!.PathAndQuery);

        // A '#' in the unescaped address would truncate the query, and a newline would break the
        // request line; both survive only because the address is escaped.
        var parsed = ParseQuery(handler.SingleRequest.RequestUri!.Query);
        Assert.Equal($"100 {streetName}, Lansing, MI 48933", parsed["address"]);
    }

    [Fact]
    public async Task IsRealAddressAsync_OneCallMakesExactlyOneRequest()
    {
        var (validator, handler, factory) = Create(HttpStatusCode.OK, """{"result":{"addressMatches":[]}}""");

        await validator.IsRealAddressAsync(Options(), CancellationToken.None);

        Assert.Single(handler.Requests);
        Assert.Single(factory.RequestedNames);
    }

    // Uri.Query arrives already-escaped, so decode each name/value pair back to what the API
    // would actually see.
    private static Dictionary<string, string?> ParseQuery(string query)
    {
        var trimmed = query.StartsWith('?') ? query[1..] : query;

        return trimmed
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .ToDictionary(
                pair =>
                {
                    var equals = pair.IndexOf('=');
                    return Uri.UnescapeDataString(equals < 0 ? pair : pair[..equals]);
                },
                pair =>
                {
                    var equals = pair.IndexOf('=');
                    return equals < 0 ? null : Uri.UnescapeDataString(pair[(equals + 1)..]);
                });
    }
}
