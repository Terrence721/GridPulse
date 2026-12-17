using System.ComponentModel.DataAnnotations;

namespace GridPulse.CustomerBillingGateway;

public sealed class CustomerBillingGatewayOptions
{
    public const string SectionName = "CustomerBillingGateway";

    [Required(ErrorMessage = "AllowedCorsOrigins must be set (at least one allowed browser origin, e.g. http://localhost:5109).")]
    [MinLength(1, ErrorMessage = "AllowedCorsOrigins must contain at least one origin.")]
    public string[] AllowedCorsOrigins { get; set; } = [];
}
