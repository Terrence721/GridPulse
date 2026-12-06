namespace GridPulse.Shared.Tests;

// The factory is trusted plumbing: it does not validate its inputs. The
// out-of-range guards live in AccountSeedOptions (Range/Required attributes
// validated at startup); the edge cases below pin the factory's own behavior
// when called with values that guard would have rejected.
public sealed class CityBlockMeterIdFactoryTests
{
    [Fact]
    public void Create_ReturnsTwoMetersPerBuilding()
    {
        var meters = new CityBlockMeterIdFactory().Create("Elm St", 10, 2);

        Assert.Equal(4, meters.Count);
    }

    [Fact]
    public void Create_GeneratesConsecutiveAddressesStartingAtStartingAddress()
    {
        var meters = new CityBlockMeterIdFactory().Create("Elm St", 10, 2);

        Assert.Equal(
            ["MTR-10-Elm St", "MTR-11-Elm St", "MTR-12-Elm St", "MTR-13-Elm St"],
            meters.Select(m => m.MeterId));
        Assert.Equal([10, 11, 12, 13], meters.Select(m => m.StreetNumber));
        Assert.All(meters, m => Assert.Equal("Elm St", m.StreetName));
    }

    [Fact]
    public void Create_ReturnsOnlyUniqueMeterIds()
    {
        var meters = new CityBlockMeterIdFactory().Create("Elm St", 100, 14);

        Assert.Equal(meters.Count, meters.Select(m => m.MeterId).Distinct().Count());
    }

    [Fact]
    public void Create_ZeroBuildingsPerSide_ReturnsNoMeters()
    {
        var meters = new CityBlockMeterIdFactory().Create("Elm St", 10, 0);

        Assert.NotNull(meters);
        Assert.Empty(meters);
    }

    [Fact]
    public void Create_NegativeBuildingsPerSide_ThrowsArgumentOutOfRangeException()
    {
        var factory = new CityBlockMeterIdFactory();

        // The List capacity on L9 is buildingsPerSide * 2, so any negative count asks
        // for a negative-capacity list.
        Assert.Throws<ArgumentOutOfRangeException>(
            () => factory.Create("Elm St", 10, -1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Create_NonPositiveStartingAddress_ProducesTheRawAddresses(int startingAddress)
    {
        var meters = new CityBlockMeterIdFactory().Create("Elm St", startingAddress, 1);

        Assert.Equal([startingAddress, startingAddress + 1], meters.Select(m => m.StreetNumber));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Create_EmptyOrWhitespaceStreetName_KeepsItInTheMeterIdAndField(string streetName)
    {
        var meters = new CityBlockMeterIdFactory().Create(streetName, 10, 1);

        // No trimming or rejection: the name is interpolated verbatim, so the empty
        // case yields ids like "MTR-10-" and whitespace is carried through.
        Assert.Equal(
            [$"MTR-10-{streetName}", $"MTR-11-{streetName}"],
            meters.Select(m => m.MeterId));
        Assert.All(meters, m => Assert.Equal(streetName, m.StreetName));
    }
}
