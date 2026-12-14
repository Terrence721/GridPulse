namespace GridPulse.GridOperationsGateway.Contracts;

public sealed record SetWorkOrderSessionRequest
{
    public string Action { get; init; } = "";
}

/// <summary>
/// Allowed session actions: "start" and "stop".
/// </summary>
public static class SetWorkOrderSessionRequestExtensions
{
    public static bool IsValidAction(this SetWorkOrderSessionRequest req)
        => string.Equals(req.Action, "start", StringComparison.OrdinalIgnoreCase)
            || string.Equals(req.Action, "stop", StringComparison.OrdinalIgnoreCase);
}