namespace GridPulse.MeterSimulator;

public sealed class MeterReadingGenerator(HouseholdPowerDataset dataset)
{
    private readonly Dictionary<string, int> _cursorsByMeterId = [];
    private const int MaxTrackedMeters = 10_000;

    public MeterReading Generate(string meterId, int intervalSeconds)
    {
        if (!_cursorsByMeterId.TryGetValue(meterId, out var cursor))
        {
            // Limit the dictionary size to prevent unbounded growth if meter IDs are dynamic
            if (_cursorsByMeterId.Count >= MaxTrackedMeters)
            {
                // Remove the oldest entries (simple FIFO-ish cleanup)
                var keys = _cursorsByMeterId.Keys.ToArray();
                foreach (var key in keys.Take(MaxTrackedMeters / 10))
                {
                    _cursorsByMeterId.Remove(key);
                }
            }

            cursor = Math.Abs(meterId.GetHashCode()) % dataset.Count;
        }

        var kw = dataset.GlobalActivePowerKwAt(cursor);
        var kwh = Math.Round(kw * intervalSeconds / 3600.0, 6);
        _cursorsByMeterId[meterId] = (cursor + 1) % dataset.Count;

        return new MeterReading(
            MeterId: meterId,
            Timestamp: DateTimeOffset.UtcNow,
            Kwh: kwh,
            ReadingId: Guid.NewGuid());
    }
}
