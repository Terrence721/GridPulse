using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GridPulse.GridOperations;

// Seeds one geocodable work order at startup so a live session always has a row with a street
// address for the console's map button to drive. Idempotent on Description: a rerun against a
// persisted database (volumes across restarts) adds nothing. The seeder itself no-ops when
// Enabled is false - the default - so hosts that never configure the section are untouched.
public sealed class WorkOrderSeeder(GridOperationsDbContext dbContext, IOptions<WorkOrderSeedOptions> seedOptions)
{
    public async Task SeedAsync(CancellationToken cancellationToken)
    {
        var options = seedOptions.Value;
        // Seeding is opt-in, and a half-configured host must not take the service down at
        // startup: a row with any of these missing is not a work order, so there is
        // nothing to seed.
        if (!options.Enabled
            || string.IsNullOrWhiteSpace(options.HazardType)
            || string.IsNullOrWhiteSpace(options.StreetName)
            || string.IsNullOrWhiteSpace(options.Description))
        {
            return;
        }

        var alreadySeeded = await dbContext.WorkOrders
            .AnyAsync(workOrder => workOrder.Description == options.Description, cancellationToken);
        if (alreadySeeded)
        {
            return;
        }

        // A host-provided crew is honored only when it is a member of the fixed roster;
        // an unknown option value leaves the work order unassigned rather than writing a
        // free-text crew into the database.
        var assignedCrew = options.AssignedCrew is not null && WorkOrderCrews.All.Contains(options.AssignedCrew)
            ? options.AssignedCrew
            : null;

        dbContext.WorkOrders.Add(new WorkOrder
        {
            Id = Guid.NewGuid(),
            HazardType = options.HazardType,
            // The console builds the geocode address from StreetNumber + StreetName, and the
            // MeterId follows CityBlockMeterIdFactory's "MTR-{number}-{street}" shape, so a
            // work order on a seeded meter is the one that resolves on the map.
            MeterId = $"MTR-{options.StreetNumber}-{options.StreetName}",
            StreetName = options.StreetName,
            StreetNumber = options.StreetNumber,
            Description = options.Description,
            AssignedCrew = assignedCrew,
            Status = "Reported",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });

        await dbContext.SaveChangesAsync(cancellationToken);
    }
}
