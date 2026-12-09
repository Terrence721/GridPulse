using System.IO.Compression;
using System.Text;

namespace GridPulse.MeterSimulator.Tests;

// Covers the C# mirror in HouseholdPowerDataset of the month-selection logic in
// scripts/refresh-power-dataset.py. The Python is only exercised by the monthly refresh
// workflow, which runs the script with no test runner attached, and this repo's coverage
// report is Cobertura from the .NET test run — so Python lines never appear in it. The mirror
// plus these tests is what actually puts that selection logic under test.
public sealed class RefreshPowerDatasetTests
{
    // The real UCI archive's header row: nine semicolon-separated columns, of which only the
    // first three are what GridPulse uses. Every archive built below starts with it, so the
    // tests prove the header is skipped rather than parsed as data.
    private const string ArchiveHeader =
        "Date;Time;Global_active_power;Global_reactive_power;Voltage;Global_intensity;" +
        "Sub_metering_1;Sub_metering_2;Sub_metering_3";

    // Builds the shape scripts/refresh-power-dataset.py reads back out of the downloaded zip:
    // one entry named ArchiveEntryName, header line first, then the given data lines.
    private static byte[] BuildArchive(params string[] dataLines)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(
                archive.CreateEntry(HouseholdPowerDataset.ArchiveEntryName).Open(), Encoding.UTF8);
            writer.WriteLine(ArchiveHeader);
            foreach (var line in dataLines)
            {
                writer.WriteLine(line);
            }
        }
        return stream.ToArray();
    }

    [Fact]
    public void NextMonth_AdvancesOneCalendarMonthMidYear()
    {
        Assert.Equal((2007, 2), HouseholdPowerDataset.NextMonth(2007, 1));
        Assert.Equal((2007, 12), HouseholdPowerDataset.NextMonth(2007, 11));
    }

    [Fact]
    public void NextMonth_RollsDecemberIntoJanuaryOfTheNextYear()
    {
        Assert.Equal((2007, 1), HouseholdPowerDataset.NextMonth(2006, 12));
        Assert.Equal((2027, 1), HouseholdPowerDataset.NextMonth(2026, 12));
    }

    [Fact]
    public void NextMonth_WrapsFromArchiveEndBackToArchiveStart()
    {
        Assert.Equal(HouseholdPowerDataset.ArchiveStart, HouseholdPowerDataset.NextMonth(2010, 11));
    }

    [Fact]
    public void NextMonth_StepsEveryMonthInTheArchiveOnceAndNeverStepsPastIt()
    {
        // The archive covers December 2006 through November 2010 inclusive: 48 months. Walking
        // forward from ArchiveStart must land on each of the other 47 exactly once, in order,
        // and the 48th call must return to ArchiveStart instead of stepping into December 2010.
        var monthsInArchive = new List<(int Year, int Month)>();
        for (var year = 2006; year <= 2010; year++)
        {
            for (var month = 1; month <= 12; month++)
            {
                // ValueTuple orders Item1 (the year) before Item2, so this is chronological.
                var thisMonth = (year, month);
                if (thisMonth.CompareTo(HouseholdPowerDataset.ArchiveStart) < 0) continue;
                if (thisMonth.CompareTo(HouseholdPowerDataset.ArchiveEnd) > 0) continue;
                monthsInArchive.Add(thisMonth);
            }
        }
        Assert.Equal(48, monthsInArchive.Count);

        var visited = new List<(int Year, int Month)>();
        var current = HouseholdPowerDataset.ArchiveStart;
        for (var i = 0; i < monthsInArchive.Count; i++)
        {
            current = HouseholdPowerDataset.NextMonth(current.Year, current.Month);
            visited.Add(current);
        }

        var expectedAfterStart = monthsInArchive.Skip(1).ToList();
        for (var i = 0; i < expectedAfterStart.Count; i++)
        {
            Assert.Equal(expectedAfterStart[i], visited[i]);
        }
        Assert.Equal(HouseholdPowerDataset.ArchiveStart, current);
    }

    [Fact]
    public void ExtractMonth_ReturnsOnlyTheRequestedMonthAndYear()
    {
        var bytes = BuildArchive(
            "12/12/2006;00:01:00;1.00",
            "31/01/2007;23:59:00;2.00",
            "01/02/2007;00:00:00;3.00",
            "01/11/2010;00:00:00;4.00",
            "15/01/2007;08:30:00;5.00");

        var rows = HouseholdPowerDataset.ExtractMonth(bytes, 2007, 1);

        // January 2007 only, in archive order — the December 2006, February 2007 and
        // November 2010 rows are all skipped.
        Assert.Equal(2, rows.Count);
        Assert.Equal("31/01/2007", rows[0].Date);
        Assert.Equal("23:59:00", rows[0].Time);
        Assert.Equal(2.00, rows[0].GlobalActivePowerKw);
        Assert.Equal("15/01/2007", rows[1].Date);
    }

    [Fact]
    public void ExtractMonth_DropsRowsWhosePowerValueIsMissing()
    {
        // The archive marks its minute-level gaps with a literal "?" — April 2007 surfaced 3,723
        // of them. The refresh reports what's real rather than padding, so those rows must never
        // reach the dataset the simulator cycles through.
        var bytes = BuildArchive(
            "01/04/2007;00:00:00;?",
            "01/04/2007;00:01:00;1.2",
            "02/04/2007;00:00:00;?",
            "02/04/2007;00:01:00;3.4");

        var rows = HouseholdPowerDataset.ExtractMonth(bytes, 2007, 4);

        Assert.Equal(2, rows.Count);
        Assert.Equal(1.2, rows[0].GlobalActivePowerKw);
        Assert.Equal(3.4, rows[1].GlobalActivePowerKw);
    }

    [Fact]
    public void ExtractMonth_ParsesBothZeroPaddedAndSingleDigitDateParts()
    {
        var bytes = BuildArchive(
            "1/1/2007;12:00:00;1.2",
            "01/01/2007;12:01:00;3.4");

        var rows = HouseholdPowerDataset.ExtractMonth(bytes, 2007, 1);

        Assert.Equal(2, rows.Count);
        // Both rows match January 2007, and each keeps the date exactly as the archive wrote it:
        // the Python appends fields[0] unchanged rather than a normalized date, and the output
        // JSON is read back by HouseholdPowerDataset, which never parses those strings.
        Assert.Equal("1/1/2007", rows[0].Date);
        Assert.Equal("01/01/2007", rows[1].Date);
    }

    [Fact]
    public void ExtractMonth_ReadsPowerValuesAsLocaleIndependentDoubles()
    {
        var bytes = BuildArchive(
            "01/01/2007;00:00:00;0.0",
            "01/01/2007;00:01:00;15.5",
            "01/01/2007;00:02:00;100.99",
            "01/01/2007;00:03:00;0.084");

        var rows = HouseholdPowerDataset.ExtractMonth(bytes, 2007, 1);

        Assert.Equal(4, rows.Count);
        Assert.Equal(0.0, rows[0].GlobalActivePowerKw);
        Assert.Equal(15.5, rows[1].GlobalActivePowerKw);
        Assert.Equal(100.99, rows[2].GlobalActivePowerKw);
        // A decimal part smaller than a cent: MeterReadingGenerator's kW -> kWh conversion
        // (Math.Round(kw * 5 / 3600, 6)) depends on these staying real fractional numbers.
        Assert.Equal(0.084, rows[3].GlobalActivePowerKw);
    }

    [Fact]
    public void ExtractMonth_SkipsTheHeaderRowRatherThanParsingIt()
    {
        var bytes = BuildArchive("01/01/2007;00:00:00;1.0");

        var rows = HouseholdPowerDataset.ExtractMonth(bytes, 2007, 1);

        // "Date" would throw in int.Parse if the header line were treated as a data row.
        Assert.Single(rows);
        Assert.Equal("01/01/2007", rows[0].Date);
    }

    [Fact]
    public void ExtractMonth_FiltersOnTheRequestedMonthNotOnTheArchiveWindow()
    {
        var bytes = BuildArchive(
            "15/06/2015;12:00:00;1.2",
            "15/07/2015;12:00:00;3.4");

        var rows = HouseholdPowerDataset.ExtractMonth(bytes, 2015, 6);

        // extract_month matches whatever the archive bytes hold — staying inside December 2006
        // through November 2010 is next_month's job, and the Python has no bounds check here
        // either. So June 2015 comes back and July 2015 does not.
        Assert.Single(rows);
        Assert.Equal("15/06/2015", rows[0].Date);
    }

    [Fact]
    public void ExtractMonth_ReturnsNoRowsForAMonthWithOnlyMissingValues()
    {
        var bytes = BuildArchive(
            "01/09/2009;00:00:00;?",
            "01/09/2009;00:01:00;?");

        var rows = HouseholdPowerDataset.ExtractMonth(bytes, 2009, 9);

        Assert.Empty(rows);
    }

    [Fact]
    public void ExtractMonth_ThrowsWhenTheArchiveHasNoPowerConsumptionEntry()
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(archive.CreateEntry("household_power.txt").Open(), Encoding.UTF8);
            writer.WriteLine(ArchiveHeader);
        }

        // The Python's zf.open() raises KeyError for a renamed entry; the mirror surfaces the
        // same failure as an InvalidOperationException naming the entry it wanted.
        var ex = Assert.Throws<InvalidOperationException>(
            () => HouseholdPowerDataset.ExtractMonth(stream.ToArray(), 2007, 1));
        Assert.Contains(HouseholdPowerDataset.ArchiveEntryName, ex.Message);
    }
}
