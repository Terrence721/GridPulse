namespace GridPulse.GridOperations;

// The fixed roster of field crews a dispatcher can assign to a work order.
// Mirrors WorkOrderHazardTypes: a closed set of constants plus an All collection
// the endpoints validate against, so AssignedCrew is a real value from a known
// roster instead of an arbitrary free-text string.
public static class WorkOrderCrews
{
    public const string Crew1 = "Crew1";
    public const string Crew2 = "Crew2";
    public const string Crew3 = "Crew3";
    public const string Crew4 = "Crew4";
    public const string Crew5 = "Crew5";
    public const string Crew6 = "Crew6";
    public const string Crew7 = "Crew7";
    public const string Crew8 = "Crew8";
    public const string Crew9 = "Crew9";
    public const string Crew10 = "Crew10";

    public static readonly IReadOnlyCollection<string> All =
    [
        Crew1, Crew2, Crew3, Crew4, Crew5, Crew6, Crew7, Crew8, Crew9, Crew10
    ];
}
