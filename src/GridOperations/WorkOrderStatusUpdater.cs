namespace GridPulse.GridOperations;

public sealed class WorkOrderStatusUpdater(GridOperationsDbContext dbContext, WorkOrderStatusTransitioner transitioner)
{
    public async Task<bool> UpdateStatusAsync(WorkOrder workOrder, string newStatus, CancellationToken cancellationToken)
    {
        if (!transitioner.CanTransition(workOrder.Status, newStatus))
        {
            return false;
        }

        workOrder.Status = newStatus;
        workOrder.UpdatedAt = DateTimeOffset.UtcNow;

        // Nothing else in the codebase ever moves an Outage off its "Suspected" default -
        // without this, WorkOrderCorrelationProcessor's `o.Status != "Restored"` query would
        // treat every outage as open forever, so a genuinely new anomaly at the same address
        // range would be silently folded into a long-since-fixed incident instead of opening
        // a new one.
        if (newStatus == "Restored" && workOrder.OutageId is { } outageId)
        {
            var outage = await dbContext.Outages.FindAsync([outageId], cancellationToken);
            outage?.Status = "Restored";
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    // Records the field crew's work-session timestamps that the console's expanded row shows.
    // "start" stamps CrewStartedAt only when the session has no start yet, so a dispatcher who
    // taps Start twice cannot move the original start time and shorten the recorded duration.
    // "stop" stamps CrewStoppedAt even when no start was recorded - a crew can turn up mid-job,
    // and closing the session is still worth knowing about.
    public async Task<bool> SetSessionAsync(WorkOrder workOrder, string action, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;

        switch (action?.ToLowerInvariant())
        {
            case "start":
                workOrder.CrewStartedAt ??= now;
                break;
            case "stop":
                workOrder.CrewStoppedAt = now;
                break;
            default:
                return false;
        }

        workOrder.UpdatedAt = now;
        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }
}
