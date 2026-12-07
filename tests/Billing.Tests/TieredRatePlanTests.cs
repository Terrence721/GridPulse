namespace GridPulse.Billing.Tests;

public sealed class TieredRatePlanTests
{
    private static readonly IReadOnlyList<RateTier> Tiers =
    [
        new RateTier(UpToKwh: 500, PricePerKwh: 0.14m),
        new RateTier(UpToKwh: 1000, PricePerKwh: 0.17m),
        new RateTier(UpToKwh: 100000, PricePerKwh: 0.21m)
    ];

    private static IReadOnlyList<HourlyUsageSnapshot> UsageOf(double totalKwh) =>
    [
        new("MTR-100-Elm St", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1), totalKwh)
    ];

    // Several snapshots, one per hour, so the total is the sum the consumer would build up. TieredRatePlan
    // sums first and tiers once, which is what these cases are about: tiering each snapshot on its own
    // would be a different bill from tiering the day.
    private static IReadOnlyList<HourlyUsageSnapshot> UsageOverHours(params double[] kwhPerHour)
    {
        var baseTime = DateTimeOffset.UtcNow;
        return kwhPerHour
            .Select((totalKwh, index) => new HourlyUsageSnapshot(
                "MTR-100-Elm St",
                baseTime.AddHours(index),
                baseTime.AddHours(index + 1),
                totalKwh))
            .ToList();
    }

    [Fact]
    public void CalculateCost_WithinFirstTier_ChargesFirstTierRateOnly()
    {
        var ratePlan = new TieredRatePlan(Tiers);

        var cost = ratePlan.CalculateCost(UsageOf(300));

        Assert.Equal(42m, cost);
    }

    [Fact]
    public void CalculateCost_ExactlyAtTierBoundary_DoesNotSpillIntoNextTier()
    {
        var ratePlan = new TieredRatePlan(Tiers);

        var cost = ratePlan.CalculateCost(UsageOf(500));

        Assert.Equal(70m, cost);
    }

    [Fact]
    public void CalculateCost_SpanningTwoTiers_ChargesEachPortionAtItsOwnRate()
    {
        var ratePlan = new TieredRatePlan(Tiers);

        var cost = ratePlan.CalculateCost(UsageOf(700));

        Assert.Equal(104m, cost);
    }

    [Fact]
    public void CalculateCost_SpanningAllThreeTiers_ChargesEachPortionAtItsOwnRate()
    {
        var ratePlan = new TieredRatePlan(Tiers);

        var cost = ratePlan.CalculateCost(UsageOf(1200));

        Assert.Equal(197m, cost);
    }

    [Fact]
    public void CalculateCost_NoUsage_ReturnsZero()
    {
        var ratePlan = new TieredRatePlan(Tiers);

        var cost = ratePlan.CalculateCost(UsageOf(0));

        Assert.Equal(0m, cost);
    }

    // Several snapshots, one per hour, and the tiers are applied to the *sum*: 300 kWh in one hour and
    // 300 kWh in the next is 600 kWh, billed 500 at 0.14 plus 100 at 0.17. Tiering each snapshot against
    // the ladder on its own would charge 42m twice - 84m - so the difference between 87m and 84m is the
    // difference between one bill for the period and two bills for the hours. This is the shape the
    // consumer hands over too: UsageAggregatedConsumer receives one already-summed TotalKwh per period,
    // and InvoiceGenerator turns it into the single snapshot UsageOf builds.
    [Fact]
    public void CalculateCost_SeveralSnapshots_TiersTheTotalNotEachSnapshotSeparately()
    {
        var ratePlan = new TieredRatePlan(Tiers);

        var cost = ratePlan.CalculateCost(UsageOverHours(300, 300));

        Assert.Equal(87m, cost);
    }

    // The same bill as the single 1 200 kWh snapshot above, reached as four hours of 300 kWh. Spreading
    // the usage across the period changes nothing, which is what makes the tiering independent of how
    // many messages the aggregation happened to emit.
    [Fact]
    public void CalculateCost_SnapshotsSpanningEveryTier_TierTheTotalTheSameAsASingleSnapshot()
    {
        var ratePlan = new TieredRatePlan(Tiers);

        var spread = ratePlan.CalculateCost(UsageOverHours(300, 300, 300, 300));
        var single = ratePlan.CalculateCost(UsageOf(1200));

        Assert.Equal(197m, spread);
        Assert.Equal(single, spread);
    }

    // The shipped tiers stop at 100 000 kWh, and usage past that top threshold is not billed at all: the
    // loop takes Math.Min(remainingKwh, tierCapacity) per tier and never looks at what is left once the
    // tiers run out. So 120 000 kWh bills exactly what 100 000 kWh bills - 500 at 0.14, 500 at 0.17,
    // 99 000 at 0.21 - and the remaining 20 000 kWh is free. Pinned as the behaviour it is, because the
    // reading one might expect (the excess billed at the top tier's rate) would give 25 145m.
    [Fact]
    public void CalculateCost_UsagePastTheHighestTier_BillsNothingForTheExcess()
    {
        var ratePlan = new TieredRatePlan(Tiers);

        var costAtTheTopTier = ratePlan.CalculateCost(UsageOf(100_000));
        var costPastTheTopTier = ratePlan.CalculateCost(UsageOf(120_000));

        Assert.Equal(20_945m, costAtTheTopTier);
        Assert.Equal(20_945m, costPastTheTopTier);
    }

    // No tiers at all - the state RatePlanOptions is in when the RatePlan:Tiers section is left out of
    // configuration, since Tiers defaults to an empty list - so the loop never runs and a tiered plan
    // built from that configuration bills every period at zero regardless of usage. Worth stating
    // plainly rather than leaving to the loop's shape, because "Tiered" as DefaultRatePlanType with no
    // Tiers configured is a configuration mistake that bills nothing rather than failing.
    [Fact]
    public void CalculateCost_NoTiersConfigured_ReturnsZero()
    {
        var ratePlan = new TieredRatePlan([]);

        Assert.Equal(0m, ratePlan.CalculateCost(UsageOf(5_000)));
        Assert.Equal(0m, ratePlan.CalculateCost(UsageOverHours(1_000, 1_000)));
    }
}
