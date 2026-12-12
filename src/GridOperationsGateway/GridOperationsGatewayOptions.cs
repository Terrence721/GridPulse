using System.ComponentModel.DataAnnotations;

namespace GridPulse.GridOperationsGateway;

public sealed class GridOperationsGatewayOptions
{
    public const string SectionName = "GridOperationsGateway";

    [Required(ErrorMessage = "AllowedCorsOrigins must be set (at least one allowed browser origin, e.g. http://localhost:5173).")]
    [MinLength(1, ErrorMessage = "AllowedCorsOrigins must contain at least one origin.")]
    public string[] AllowedCorsOrigins { get; set; } = [];

    [Required(AllowEmptyStrings = false, ErrorMessage = "City must be set (used to geocode work order/outage addresses for Street View links).")]
    public string City { get; set; } = string.Empty;

    [Required(AllowEmptyStrings = false, ErrorMessage = "ZipCode must be set (used to geocode work order/outage addresses for Street View links).")]
    public string ZipCode { get; set; } = string.Empty;

    /// <summary>
    /// Base address of the Census geocoding service the gateway uses for Street View links.
    /// Empty (the default) means the real Census geocoder at its public endpoint, so an
    /// unconfigured section keeps working as before; a field deployment can point this at
    /// an internal proxy or a stub instead.
    /// </summary>
    public string CensusGeocoderBaseUrl { get; set; } = string.Empty;
}
