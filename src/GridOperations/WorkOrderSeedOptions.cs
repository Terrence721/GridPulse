namespace GridPulse.GridOperations;

// Development-only seed for one live work order, so the console's work-order list has a row
// to drive its geocode interaction (the map button on a row needs a StreetName + StreetNumber).
// The AppHost points this at the demo city block, whose addresses the console's Census geocoding
// resolves; field deployments override the same keys through Aspire's configuration.
//
// Deliberately no validation attributes: every field is optional and the seeder is a no-op when
// Enabled is false, so hosts that don't configure the section (including the test hosts, which
// swap the database to InMemory and never enable seeding) start up unchanged.
public sealed class WorkOrderSeedOptions
{
    public const string SectionName = "WorkOrderSeed";

    public bool Enabled { get; set; }

    public string? HazardType { get; set; }

    public string? StreetName { get; set; }

    public int StreetNumber { get; set; }

    public string? Description { get; set; }

    // The field crew to assign the seeded work order to. Omitted means no crew, matching
    // a freshly reported outage that has not yet been dispatched; a host that wants to
    // demo the assigned-crew view sets one of the fixed WorkOrderCrews values.
    public string? AssignedCrew { get; set; }
}
