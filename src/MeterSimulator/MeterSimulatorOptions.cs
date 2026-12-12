using System.ComponentModel.DataAnnotations;

namespace GridPulse.MeterSimulator;

public sealed class MeterSimulatorOptions
{
    public const string SectionName = "MeterSimulator";

    [Range(1, int.MaxValue, ErrorMessage = "IntervalSeconds must be a positive number of seconds.")]
    public int IntervalSeconds { get; set; } = 5;

    [Required(AllowEmptyStrings = false, ErrorMessage = "StreetName must be set by the field engineer for this deployment.")]
    public string StreetName { get; set; } = string.Empty;

    [Range(1, int.MaxValue, ErrorMessage = "StartingAddress must be set by the field engineer for this deployment.")]
    public int StartingAddress { get; set; }

    [Range(1, int.MaxValue, ErrorMessage = "BuildingsPerSide must be set by the field engineer for this deployment.")]
    public int BuildingsPerSide { get; set; }

    [Required(AllowEmptyStrings = false, ErrorMessage = "City must be set by the field engineer for this deployment.")]
    public string City { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false, ErrorMessage = "ZipCode must be set by the field engineer for this deployment.")]
    public string ZipCode { get; set; } = string.Empty;

    /// <summary>True when running under CI smoke tests. Skips address/account validation so the simulator can start without real data.</summary>
    public bool SmokeTest { get; set; }

    /// <summary>
    /// Base address of the Census geocoding service the simulator uses to check meter
    /// addresses against the real world. Empty (the default) means the real Census
    /// geocoder at its public endpoint, so an unconfigured section keeps working as
    /// before; a field deployment can point this at an internal proxy or a stub instead.
    ///
    /// Deliberately has no validation attributes: this is an optional override, not a
    /// required one, and the address validator degrades to "skip the check" when the
    /// call fails, so a misconfigured value can't take the simulation down.
    /// </summary>
    public string CensusGeocoderBaseUrl { get; set; } = string.Empty;
}
