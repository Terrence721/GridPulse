namespace GridPulse.Shared;

/// <summary>
/// The demo city block a local development run seeds: one geocodable street with its
/// city and the block geometry <see cref="CityBlockMeterIdFactory"/> turns into meter IDs.
/// Both the AppHost (as the <c>AddParameter</c> defaults for the meter-simulator params)
/// and the AppHost.Tests smoke test source their address values from this one record, so
/// the two can never drift apart. It is a *development* default only — field deployments
/// supply their own street via configuration (see docs/architecture.md, "Meter Simulator
/// configuration: field-supplied, never hardcoded"), and overriding these values requires
/// no code change, just the same user-secrets values the AppHost already reads.
/// </summary>
public sealed record DemoCityBlock(string StreetName, int StartingAddress, int BuildingsPerSide, string City, string ZipCode)
{
    /// <summary>
    /// 100–109 Michigan Ave, Lansing, MI 48933 — verified against the Census geocoding
    /// API for every house number <see cref="CityBlockMeterIdFactory"/> generates on this
    /// block (100 through 109), so both the simulator's address validation and the
    /// console's work-order map geocoding succeed on it.
    /// </summary>
    public static DemoCityBlock Default { get; } = new("Michigan Ave", 100, 5, "Lansing", "48933");
}
