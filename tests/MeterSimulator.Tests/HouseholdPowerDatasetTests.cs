using System.Text.Json;

namespace GridPulse.MeterSimulator.Tests;

// The constructor has no seam for a test dataset: it reads one hardcoded resource name out of
// its own assembly. So the two InvalidOperationException paths are only reachable by breaking the
// pairing between the csproj <EmbeddedResource Include="Data\power-data-current-month.json"> and
// that name, or by shipping a JSON file whose rows are not the [date, time, kW] shape. The tests
// below pin that pairing and that shape directly, which is what would trip the guards.
public sealed class HouseholdPowerDatasetTests
{
    private const string EmbeddedResourceName = "GridPulse.MeterSimulator.Data.power-data-current-month.json";

    [Fact]
    public void EmbeddedResourceNamedByTheConstructor_IsPresentIntheAssembly()
    {
        using var stream = typeof(HouseholdPowerDataset).Assembly.GetManifestResourceStream(EmbeddedResourceName);

        Assert.NotNull(stream);
    }

    [Fact]
    public void Dataset_LoadsWithEveryRowOfTheEmbeddedResource()
    {
        var dataset = new HouseholdPowerDataset();

        Assert.True(dataset.Count > 0);
        Assert.Equal(ExpectedRowCount(), dataset.Count);
    }

    [Fact]
    public void Dataset_SkipsTheDateAndTimeColumnsAndKeepsTheKwColumn()
    {
        var dataset = new HouseholdPowerDataset();
        using var stream = OpenResource();
        var rows = JsonSerializer.Deserialize<List<JsonElement[]>>(stream) ?? [];

        for (var i = 0; i < dataset.Count; i++)
        {
            Assert.Equal(rows[i][2].GetDouble(), dataset.GlobalActivePowerKwAt(i));
        }
    }

    [Fact]
    public void Dataset_ValuesAreRealPositiveHouseholdLoadsWithinTheSourceRange()
    {
        var dataset = new HouseholdPowerDataset();

        // Guards the row shape the constructor depends on (row[2].GetDouble()): a non-numeric or
        // short row would throw here exactly as it would in the constructor.
        Assert.All(Enumerable.Range(0, dataset.Count), i =>
        {
            var kw = dataset.GlobalActivePowerKwAt(i);
            Assert.True(kw > 0, $"index {i} held {kw}");
            Assert.False(double.IsNaN(kw));
            Assert.False(double.IsInfinity(kw));
        });
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void GlobalActivePowerKwAt_IndexBelowRange_ThrowsIndexOutOfRangeException(int index)
    {
        var dataset = new HouseholdPowerDataset();

        Assert.Throws<IndexOutOfRangeException>(() => dataset.GlobalActivePowerKwAt(index));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    [InlineData(int.MaxValue)]
    public void GlobalActivePowerKwAt_IndexBeyondLastRow_ThrowsIndexOutOfRangeException(int overshoot)
    {
        var dataset = new HouseholdPowerDataset();

        Assert.Throws<IndexOutOfRangeException>(() => dataset.GlobalActivePowerKwAt(dataset.Count + overshoot));
    }

    [Fact]
    public void GlobalActivePowerKwAt_LastRowIndex_IsReadable()
    {
        var dataset = new HouseholdPowerDataset();

        Assert.True(dataset.GlobalActivePowerKwAt(dataset.Count - 1) > 0);
    }

    private static Stream OpenResource() =>
        typeof(HouseholdPowerDataset).Assembly.GetManifestResourceStream(EmbeddedResourceName)
            ?? throw new InvalidOperationException($"Expected embedded resource '{EmbeddedResourceName}'.");

    private static int ExpectedRowCount()
    {
        using var stream = OpenResource();
        return JsonSerializer.Deserialize<List<JsonElement[]>>(stream)?.Count ?? 0;
    }
}
