using System.Net;
using System.Text.Json;

namespace GridPulse.MeterSimulator.Tests;

public sealed class AccountResolverTests
{
    private const string AccountJson = """{"meterId": "MTR-100-Elm St", "accountId": "4b9e8c7d-2a1f-4e5a-8a3b-9d6e7f8a2b1c"}""";

    private static (AccountResolver Resolver, FakeHttpMessageHandler Handler, FakeHttpClientFactory Factory)
        Create(HttpStatusCode statusCode = HttpStatusCode.OK, string content = AccountJson)
    {
        var handler = new FakeHttpMessageHandler(statusCode, content);
        var factory = new FakeHttpClientFactory(FakeHttpClientFactory.AccountClientName, handler);

        return (new AccountResolver(factory), handler, factory);
    }

    [Fact]
    public async Task ResolveAccountIdsAsync_MultipleMeters_ReturnsPerMeterMapping()
    {
        var (resolver, _, _) = Create();

        var meterIds = new List<string> { "MTR-100-Elm St", "MTR-200-Elm St" };

        var result = await resolver.ResolveAccountIdsAsync(meterIds, CancellationToken.None);

        Assert.Equal(2, result.Count);
        var expectedGuid = Guid.Parse("4b9e8c7d-2a1f-4e5a-8a3b-9d6e7f8a2b1c");
        Assert.Equal(expectedGuid, result["MTR-100-Elm St"]);
        Assert.Equal(expectedGuid, result["MTR-200-Elm St"]);
    }

    [Fact]
    public async Task ResolveAccountIdsAsync_MeterIdWithSpaces_EncodesInPath()
    {
        var (resolver, handler, _) = Create();

        var result = await resolver.ResolveAccountIdsAsync(["MTR-100-Elm St"], CancellationToken.None);

        Assert.Single(result);
        var expectedGuid = Guid.Parse("4b9e8c7d-2a1f-4e5a-8a3b-9d6e7f8a2b1c");
        Assert.Equal(expectedGuid, result["MTR-100-Elm St"]);

        // The meter id carries spaces, so it has to arrive as one escaped path segment rather
        // than as query text or a broken path.
        var uri = handler.SingleRequest.RequestUri!;
        Assert.Equal("/meters/MTR-100-Elm%20St", uri.AbsolutePath);
        Assert.Empty(uri.Query);
    }

    [Fact]
    public async Task ResolveAccountIdsAsync_RequestsEveryMeterAgainstTheAccountService()
    {
        var (resolver, handler, factory) = Create();

        var meterIds = new List<string> { "MTR-100-Elm St", "MTR-200-Elm St", "MTR-300-Oak Ave" };

        await resolver.ResolveAccountIdsAsync(meterIds, CancellationToken.None);

        // One GET per meter, in order, against the base address Program.cs registers for
        // "account-customer".
        Assert.Equal(meterIds.Count, handler.Requests.Count);
        Assert.All(handler.Requests, request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Body);
            Assert.Equal("account-customer", request.RequestUri!.Host);
        });
        Assert.Equal(
            meterIds.Select(id => $"/meters/{Uri.EscapeDataString(id)}"),
            handler.Requests.Select(r => r.RequestUri!.AbsolutePath));
        Assert.Equal([FakeHttpClientFactory.AccountClientName], factory.RequestedNames.Distinct());
    }

    [Fact]
    public async Task ResolveAccountIdsAsync_UsesTheNamedAccountClient()
    {
        var (resolver, _, factory) = Create();

        await resolver.ResolveAccountIdsAsync(["MTR-100-Elm St"], CancellationToken.None);

        Assert.Equal(FakeHttpClientFactory.AccountClientName, factory.SingleRequestedName);
    }

    [Fact]
    public async Task ResolveAccountIdsAsync_UnregisteredClientName_Throws()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, AccountJson);
        var factory = new FakeHttpClientFactory(FakeHttpClientFactory.CensusClientName, handler);
        var resolver = new AccountResolver(factory);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => resolver.ResolveAccountIdsAsync(["MTR-100-Elm St"], CancellationToken.None));
    }

    [Fact]
    public async Task ResolveAccountIdsAsync_404_ReturnsHttpRequestException()
    {
        var (resolver, _, _) = Create(HttpStatusCode.NotFound, "");

        await Assert.ThrowsAsync<HttpRequestException>(
            () => resolver.ResolveAccountIdsAsync(["MTR-100-Elm St"], CancellationToken.None));
    }

    [Fact]
    public async Task ResolveAccountIdsAsync_404_StopsAfterTheFirstFailedLookup()
    {
        var (resolver, handler, _) = Create(HttpStatusCode.NotFound, "");

        await Assert.ThrowsAsync<HttpRequestException>(
            () => resolver.ResolveAccountIdsAsync(["MTR-100-Elm St", "MTR-200-Elm St"], CancellationToken.None));

        // The loop has no per-meter try/catch, so the first failure aborts the whole resolution
        // and Program.cs never reaches Populate.
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ResolveAccountIdsAsync_EmptyBody_ThrowsJsonException()
    {
        var (resolver, _, _) = Create(HttpStatusCode.OK, "");

        await Assert.ThrowsAsync<JsonException>(
            () => resolver.ResolveAccountIdsAsync(["MTR-100-Elm St"], CancellationToken.None));
    }

    [Fact]
    public async Task ResolveAccountIdsAsync_JsonNullBody_ThrowsNullReferenceException()
    {
        // GetFromJsonAsync returns null for the JSON literal null, and the resolver dereferences
        // it with meter!.AccountId, so a null payload surfaces as a NullReferenceException rather
        // than a mapping entry.
        var (resolver, _, _) = Create(HttpStatusCode.OK, "null");

        await Assert.ThrowsAsync<NullReferenceException>(
            () => resolver.ResolveAccountIdsAsync(["MTR-100-Elm St"], CancellationToken.None));
    }

    [Fact]
    public async Task ResolveAccountIdsAsync_MalformedJson_ThrowsJsonException()
    {
        var (resolver, _, _) = Create(HttpStatusCode.OK, """{"meterId": """);

        await Assert.ThrowsAsync<JsonException>(
            () => resolver.ResolveAccountIdsAsync(["MTR-100-Elm St"], CancellationToken.None));
    }

    [Fact]
    public async Task ResolveAccountIdsAsync_AccountIdNotAGuid_ThrowsJsonException()
    {
        var (resolver, _, _) = Create(
            HttpStatusCode.OK,
            """{"meterId": "MTR-100-Elm St", "accountId": "not-a-guid"}""");

        await Assert.ThrowsAsync<JsonException>(
            () => resolver.ResolveAccountIdsAsync(["MTR-100-Elm St"], CancellationToken.None));
    }

    [Fact]
    public async Task ResolveAccountIdsAsync_MissingAccountIdField_DefaultsToEmptyGuid()
    {
        var (resolver, _, _) = Create(HttpStatusCode.OK, """{"meterId": "MTR-100-Elm St"}""");

        var result = await resolver.ResolveAccountIdsAsync(["MTR-100-Elm St"], CancellationToken.None);

        Assert.Equal(Guid.Empty, result["MTR-100-Elm St"]);
    }

    [Fact]
    public async Task ResolveAccountIdsAsync_NoMeters_ReturnsEmptyMappingWithoutCallingTheService()
    {
        var (resolver, handler, factory) = Create();

        var result = await resolver.ResolveAccountIdsAsync([], CancellationToken.None);

        // The client is created before the loop, so the name is still requested; what an empty
        // list guarantees is that no HTTP request goes out.
        Assert.Empty(result);
        Assert.Empty(handler.Requests);
        Assert.Equal([FakeHttpClientFactory.AccountClientName], factory.RequestedNames);
    }

    [Fact]
    public async Task ResolveAccountIdsAsync_CanceledToken_ThrowsOperationCanceledException()
    {
        var (resolver, _, _) = Create();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => resolver.ResolveAccountIdsAsync(["MTR-100-Elm St"], cts.Token));
    }
}
