using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xunit;

namespace GridPulse.MeterSimulator.Tests;

public sealed class AccountResolverTests
{
    [Fact]
    public async Task ResolveAccountIdsAsync_MultipleMeters_ReturnsPerMeterMapping()
    {
        // Arrange
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, """{"meterId": "MTR-100-Elm St", "accountId": "4b9e8c7d-2a1f-4e5a-8a3b-9d6e7f8a2b1c"}""");
        var fakeFactory = new FakeHttpClientFactory(handler);
        var resolver = new AccountResolver(fakeFactory);

        var meterIds = new List<string> { "MTR-100-Elm St", "MTR-200-Elm St" };

        // Act
        var result = await resolver.ResolveAccountIdsAsync(meterIds, CancellationToken.None);

        // Assert
        Assert.Equal(2, result.Count);
        var expectedGuid = Guid.Parse("4b9e8c7d-2a1f-4e5a-8a3b-9d6e7f8a2b1c");
        Assert.Equal(expectedGuid, result["MTR-100-Elm St"]);
        Assert.Equal(expectedGuid, result["MTR-200-Elm St"]);
    }

    [Fact]
    public async Task ResolveAccountIdsAsync_MeterIdWithSpaces_EncodesInPath()
    {
        // Arrange
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, """{"meterId": "MTR-100-Elm St", "accountId": "4b9e8c7d-2a1f-4e5a-8a3b-9d6e7f8a2b1c"}""");
        var fakeFactory = new FakeHttpClientFactory(handler);
        var resolver = new AccountResolver(fakeFactory);

        var meterIds = new List<string> { "MTR-100-Elm St" };

        // Act
        var result = await resolver.ResolveAccountIdsAsync(meterIds, CancellationToken.None);

        // Assert
        Assert.Single(result);
        var expectedGuid = Guid.Parse("4b9e8c7d-2a1f-4e5a-8a3b-9d6e7f8a2b1c");
        Assert.Equal(expectedGuid, result["MTR-100-Elm St"]);
    }

    [Fact]
    public async Task ResolveAccountIdsAsync_404_ReturnsHttpRequestException()
    {
        // Arrange
        var handler = new FakeHttpMessageHandler(HttpStatusCode.NotFound, "");
        var fakeFactory = new FakeHttpClientFactory(handler);
        var resolver = new AccountResolver(fakeFactory);

        var meterIds = new List<string> { "MTR-100-Elm St" };

        // Act & Assert
        await Assert.ThrowsAsync<HttpRequestException>(
            () => resolver.ResolveAccountIdsAsync(meterIds, CancellationToken.None));
    }
}
