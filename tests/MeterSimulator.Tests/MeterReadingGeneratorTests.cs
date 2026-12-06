namespace GridPulse.MeterSimulator.Tests;

public sealed class MeterReadingGeneratorTests
{
    [Fact]
    public void Generate_UsesProvidedMeterId()
    {
        var generator = new MeterReadingGenerator(new HouseholdPowerDataset());

        var reading = generator.Generate("MTR-100-Elm St", intervalSeconds: 5);

        Assert.Equal("MTR-100-Elm St", reading.MeterId);
    }

    [Fact]
    public void Generate_ProducesNonNegativeKwh()
    {
        var generator = new MeterReadingGenerator(new HouseholdPowerDataset());

        var reading = generator.Generate("MTR-100-Elm St", intervalSeconds: 5);

        Assert.True(reading.Kwh >= 0);
    }

    [Fact]
    public void Generate_ConvertsRealDatasetKwToKwhForTheGivenInterval()
    {
        var dataset = new HouseholdPowerDataset();
        var generator = new MeterReadingGenerator(dataset);
        const string meterId = "MTR-100-Elm St";
        var expectedCursor = Math.Abs(meterId.GetHashCode()) % dataset.Count;
        var expectedKw = dataset.GlobalActivePowerKwAt(expectedCursor);
        var expectedKwh = Math.Round(expectedKw * 5 / 3600.0, 6);

        var reading = generator.Generate(meterId, intervalSeconds: 5);

        Assert.Equal(expectedKwh, reading.Kwh);
    }

    [Fact]
    public void Generate_ProducesUniqueReadingIds()
    {
        var generator = new MeterReadingGenerator(new HouseholdPowerDataset());

        var first = generator.Generate("MTR-100-Elm St", intervalSeconds: 5);
        var second = generator.Generate("MTR-100-Elm St", intervalSeconds: 5);

        Assert.NotEqual(first.ReadingId, second.ReadingId);
    }

    [Fact]
    public void Generate_SetsTimestampCloseToNow()
    {
        var generator = new MeterReadingGenerator(new HouseholdPowerDataset());
        var before = DateTimeOffset.UtcNow;

        var reading = generator.Generate("MTR-100-Elm St", intervalSeconds: 5);

        var after = DateTimeOffset.UtcNow;
        Assert.InRange(reading.Timestamp, before, after);
    }

    [Fact]
    public void Generate_AdvancesTheCursorToTheNextDatasetRowOnEachCall()
    {
        var dataset = new HouseholdPowerDataset();
        var generator = new MeterReadingGenerator(dataset);
        const string meterId = "MTR-100-Elm St";
        var startCursor = StartCursor(dataset, meterId);

        // A run short enough to stay clear of the array end, so every expected value is a
        // distinct successive row rather than a wrap.
        for (var offset = 0; offset < 50 && startCursor + offset < dataset.Count; offset++)
        {
            var reading = generator.Generate(meterId, intervalSeconds: 5);

            Assert.Equal(
                Kwh(dataset.GlobalActivePowerKwAt(startCursor + offset), 5),
                reading.Kwh,
                precision: 6);
        }
    }

    [Fact]
    public void Generate_WrapsTheCursorBackToTheFirstRowAfterTheLastRow()
    {
        var dataset = new HouseholdPowerDataset();
        var generator = new MeterReadingGenerator(dataset);
        const string meterId = "MTR-100-Elm St";
        var startCursor = StartCursor(dataset, meterId);

        // Consume exactly the rows from the start cursor through the final row...
        for (var i = 0; i < dataset.Count - startCursor; i++)
        {
            generator.Generate(meterId, intervalSeconds: 5);
        }

        // ...so the next reading has to come back around to row 0.
        var wrapped = generator.Generate(meterId, intervalSeconds: 5);

        Assert.Equal(Kwh(dataset.GlobalActivePowerKwAt(0), 5), wrapped.Kwh, precision: 6);

        // And the cycle keeps going: the row after row 0 is row 1.
        var next = generator.Generate(meterId, intervalSeconds: 5);
        Assert.Equal(Kwh(dataset.GlobalActivePowerKwAt(1), 5), next.Kwh, precision: 6);
    }

    [Fact]
    public void Generate_EveryMeterIdWalksTheWholeDatasetInItsOwnCycle()
    {
        var dataset = new HouseholdPowerDataset();
        var generator = new MeterReadingGenerator(dataset);
        const string meterId = "MTR-100-Elm St";

        // Walking the full cycle proves the cursor is modulo the length rather than clamped or
        // reset: after Count calls we are back where we started.
        var firstCursor = StartCursor(dataset, meterId);
        for (var i = 0; i < dataset.Count; i++)
        {
            generator.Generate(meterId, intervalSeconds: 5);
        }

        var afterFullCycle = generator.Generate(meterId, intervalSeconds: 5);
        Assert.Equal(Kwh(dataset.GlobalActivePowerKwAt(firstCursor), 5), afterFullCycle.Kwh, precision: 6);
    }

    [Fact]
    public void Generate_CursorsAreIndependentPerMeterId()
    {
        var dataset = new HouseholdPowerDataset();
        var generator = new MeterReadingGenerator(dataset);
        const string firstMeter = "MTR-100-Elm St";
        const string secondMeter = "MTR-101-Elm St";
        var firstCursor = StartCursor(dataset, firstMeter);
        var secondCursor = StartCursor(dataset, secondMeter);

        // Advance the first meter on its own before the second meter is ever touched.
        var a0 = generator.Generate(firstMeter, intervalSeconds: 5);
        var a1 = generator.Generate(firstMeter, intervalSeconds: 5);
        var b0 = generator.Generate(secondMeter, intervalSeconds: 5);

        Assert.Equal(Kwh(dataset.GlobalActivePowerKwAt(Advance(dataset.Count, firstCursor, 0)), 5), a0.Kwh, precision: 6);
        Assert.Equal(Kwh(dataset.GlobalActivePowerKwAt(Advance(dataset.Count, firstCursor, 1)), 5), a1.Kwh, precision: 6);

        // The second meter starts from its own hash-derived row, not from where the first left off.
        Assert.Equal(Kwh(dataset.GlobalActivePowerKwAt(secondCursor), 5), b0.Kwh, precision: 6);

        var a2 = generator.Generate(firstMeter, intervalSeconds: 5);
        var b1 = generator.Generate(secondMeter, intervalSeconds: 5);
        Assert.Equal(Kwh(dataset.GlobalActivePowerKwAt(Advance(dataset.Count, firstCursor, 2)), 5), a2.Kwh, precision: 6);
        Assert.Equal(Kwh(dataset.GlobalActivePowerKwAt(Advance(dataset.Count, secondCursor, 1)), 5), b1.Kwh, precision: 6);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(30)]
    [InlineData(300)]
    [InlineData(3600)]
    public void Generate_ScalesKwhLinearlyWithTheInterval(int intervalSeconds)
    {
        var dataset = new HouseholdPowerDataset();
        var generator = new MeterReadingGenerator(dataset);
        const string meterId = "MTR-100-Elm St";
        var kw = dataset.GlobalActivePowerKwAt(StartCursor(dataset, meterId));

        var reading = generator.Generate(meterId, intervalSeconds);

        Assert.Equal(Kwh(kw, intervalSeconds), reading.Kwh, precision: 6);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Generate_NonPositiveInterval_HasNoGuardAndScalesTheSameWay(int intervalSeconds)
    {
        var dataset = new HouseholdPowerDataset();
        var generator = new MeterReadingGenerator(dataset);
        const string meterId = "MTR-100-Elm St";
        var kw = dataset.GlobalActivePowerKwAt(StartCursor(dataset, meterId));

        var reading = generator.Generate(meterId, intervalSeconds);

        // The generator applies the same formula with no guard, so a negative interval produces
        // negative kWh (and 0 produces 0). Nothing in this class rejects it, which is why
        // MeterSimulatorOptions.IntervalSeconds needs its own Range attribute.
        Assert.Equal(Kwh(kw, intervalSeconds), reading.Kwh, precision: 6);
        Assert.True(reading.Kwh <= 0);
    }

    [Fact]
    public void Generate_HashDerivedStartCursorIsAlwaysInRangeAcrossManyMeterIds()
    {
        var dataset = new HouseholdPowerDataset();
        var generator = new MeterReadingGenerator(dataset);

        // L11 derives the start row from Math.Abs(meterId.GetHashCode()) % dataset.Count.
        // Math.Abs(int.MinValue) returns int.MinValue, and a negative dividend makes the modulo
        // negative, which would throw from GlobalActivePowerKwAt; that result is only reachable if
        // some string hashes to exactly int.MinValue, and string hashing is randomized per process
        // so it cannot be forced from a test. Sweep a wide set of ids instead: any out-of-range
        // cursor surfaces here as a throw or a negative kWh.
        var ids = Enumerable.Range(0, 2_000)
            .Select(i => $"MTR-{i}-Elm St")
            .Append("MTR-")
            .Append(string.Empty)
            .Append(" ")
            .Append(new string('a', 4_096));

        Assert.All(ids, id =>
        {
            var reading = generator.Generate(id, intervalSeconds: 5);
            var cursor = Math.Abs(id.GetHashCode()) % dataset.Count;

            Assert.InRange(cursor, 0, dataset.Count - 1);
            Assert.Equal(Kwh(dataset.GlobalActivePowerKwAt(cursor), 5), reading.Kwh, precision: 6);
        });
    }

    // String hashing is randomized per process, so the expected cursor is recomputed in-process
    // rather than hardcoded.
    private static int StartCursor(HouseholdPowerDataset dataset, string meterId) =>
        Math.Abs(meterId.GetHashCode()) % dataset.Count;

    // The generator's own wrap: (cursor + 1) % dataset.Count, generalized to N steps.
    private static int Advance(int count, int cursor, int steps) =>
        (cursor + steps) % count;

    private static double Kwh(double kw, int intervalSeconds) =>
        Math.Round(kw * intervalSeconds / 3600.0, 6);
}
