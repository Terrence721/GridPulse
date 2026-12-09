using System.Globalization;
using System.Text.Json;
using System.IO.Compression;
using System.IO;
using System.Text;

namespace GridPulse.MeterSimulator;

public sealed class HouseholdPowerDataset
{
    private readonly double[] _globalActivePowerKw;

    public HouseholdPowerDataset()
    {
        using var stream = typeof(HouseholdPowerDataset).Assembly.GetManifestResourceStream(
            "GridPulse.MeterSimulator.Data.power-data-current-month.json")
            ?? throw new InvalidOperationException("Embedded power dataset not found.");

        var rows = JsonSerializer.Deserialize<List<JsonElement[]>>(stream)
            ?? throw new InvalidOperationException("Power dataset failed to deserialize.");

        _globalActivePowerKw = rows.Select(row => row[2].GetDouble()).ToArray();
    }

    public int Count => _globalActivePowerKw.Length;

    public double GlobalActivePowerKwAt(int index) => _globalActivePowerKw[index];

    // C# mirror of the pure selection logic in scripts/refresh-power-dataset.py, which is the
    // part of that script the refresh workflow exercises but no test covers. Kept faithful to
    // the Python: the same archive bounds, the same dd/mm/yyyy parse, and the same
    // [date, time, global_active_power] row shape.
    public const string ArchiveEntryName = "household_power_consumption.txt";

    public static readonly (int Year, int Month) ArchiveStart = (2006, 12);
    public static readonly (int Year, int Month) ArchiveEnd = (2010, 11);

    public static (int Year, int Month) NextMonth(int year, int month)
    {
        if ((year, month) == ArchiveEnd) return ArchiveStart;
        if (month == 12) return (year + 1, 1);
        return (year, month + 1);
    }

    public static IReadOnlyList<PowerRow> ExtractMonth(byte[] archiveBytes, int year, int month)
    {
        var rows = new List<PowerRow>();
        using var archive = new ZipArchive(new MemoryStream(archiveBytes), ZipArchiveMode.Read);
        var entry = archive.GetEntry(ArchiveEntryName)
            ?? throw new InvalidOperationException($"'{ArchiveEntryName}' not found in the archive.");

        using var raw = entry.Open();
        using var text = new StreamReader(raw, Encoding.UTF8);
        text.ReadLine(); // header

        string? line;
        while ((line = text.ReadLine()) is not null)
        {
            var fields = line.TrimEnd('\n', '\r').Split(';');
            var date = fields[0];
            var time = fields[1];
            var globalActivePower = fields[2];
            if (globalActivePower == "?") continue;

            // Mirrors the Python's `day, mon, yr = (int(p) for p in date.split("/"))`: parsing all
            // three parts is what rejects a malformed date, even though only month and year select.
            var parts = date.Split('/');
            _ = int.Parse(parts[0]);
            var mon = int.Parse(parts[1]);
            var yr = int.Parse(parts[2]);
            if (mon != month || yr != year) continue;

            rows.Add(new PowerRow(date, time, double.Parse(globalActivePower, CultureInfo.InvariantCulture)));
        }
        return rows;
    }

    public sealed record PowerRow(string Date, string Time, double GlobalActivePowerKw);
}
