namespace GridPulse.GridOperations;

// Body of POST /work-orders/{id}/session. "start" opens a crew session, "stop" closes it.
// Mirrors the gateway's contract of the same name so the two services agree on the wire shape.
public sealed record SetWorkOrderSessionRequest(string Action);
