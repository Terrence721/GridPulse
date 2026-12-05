using Xunit;

namespace GridPulse.MeterSimulator.Tests;

public sealed class AccountLookupCacheTests
{
    [Fact]
    public void IsEmpty_InitiallyTrue()
    {
        var cache = new AccountLookupCache();
        Assert.True(cache.IsEmpty);
    }

    [Fact]
    public void IsEmpty_FalseAfterPopulate()
    {
        var cache = new AccountLookupCache();
        var accounts = new Dictionary<string, Guid>
        {
            ["MTR-100-Elm St"] = Guid.NewGuid()
        };
        cache.Populate(accounts);
        Assert.False(cache.IsEmpty);
    }

    [Fact]
    public void GetAccountId_ReturnsPopulatedValue()
    {
        var cache = new AccountLookupCache();
        var expectedId = Guid.NewGuid();
        var accounts = new Dictionary<string, Guid>
        {
            ["MTR-100-Elm St"] = expectedId
        };
        cache.Populate(accounts);
        var result = cache.GetAccountId("MTR-100-Elm St");
        Assert.Equal(expectedId, result);
    }

    [Fact]
    public void GetAccountId_UnknownKey_ThrowsKeyNotFoundException()
    {
        // Populated, but not with this meter: a meter the resolver never looked up.
        var cache = new AccountLookupCache();
        cache.Populate(new Dictionary<string, Guid>
        {
            ["MTR-100-Elm St"] = Guid.NewGuid()
        });

        var ex = Assert.Throws<KeyNotFoundException>(() => cache.GetAccountId("MTR-999-Oak Ave"));
        Assert.StartsWith("The given key 'MTR-999-Oak Ave'", ex.Message);
    }

    [Fact]
    public void GetAccountId_BeforePopulate_ThrowsNullReferenceException()
    {
        // GetAccountId's `!` asserts the cache is populated, so an unpopulated one surfaces
        // as a bare NullReferenceException rather than a descriptive error. Worker never
        // gets here - it checks IsEmpty first and idles instead - which is exactly what
        // IsEmpty_InitiallyTrue and ExecuteAsync_EmptyCache_IdlesWithoutProducing pin down.
        var cache = new AccountLookupCache();
        Assert.Throws<NullReferenceException>(() => cache.GetAccountId("any-meter"));
    }
}
