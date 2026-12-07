namespace GridPulse.Billing.Tests;

public sealed class TimeOfUseRatePlanTests
{
    private static HourlyUsageSnapshot UsageAt(int hour, double kwh)
    {
        var periodStart = new DateTimeOffset(2026, 9, 12, hour, 0, 0, TimeSpan.Zero);
        return new HourlyUsageSnapshot("MTR-100-Elm St", periodStart, periodStart.AddHours(1), kwh);
    }

    [Fact]
    public void CalculateCost_UsageDuringPeakWindow_ChargesPeakRate()
    {
        var ratePlan = new TimeOfUseRatePlan(
            peakRatePerKwh: 0.22m, offPeakRatePerKwh: 0.10m,
            peakStart: new TimeOnly(14, 0), peakEnd: new TimeOnly(19, 0));

        var cost = ratePlan.CalculateCost([UsageAt(hour: 17, kwh: 10)]);

        Assert.Equal(2.2m, cost);
    }

    [Fact]
    public void CalculateCost_UsageOutsidePeakWindow_ChargesOffPeakRate()
    {
        var ratePlan = new TimeOfUseRatePlan(
            peakRatePerKwh: 0.22m, offPeakRatePerKwh: 0.10m,
            peakStart: new TimeOnly(14, 0), peakEnd: new TimeOnly(19, 0));

        var cost = ratePlan.CalculateCost([UsageAt(hour: 3, kwh: 10)]);

        Assert.Equal(1.0m, cost);
    }

    [Fact]
    public void CalculateCost_MixOfPeakAndOffPeakHours_ChargesEachAtItsOwnRate()
    {
        var ratePlan = new TimeOfUseRatePlan(
            peakRatePerKwh: 0.22m, offPeakRatePerKwh: 0.10m,
            peakStart: new TimeOnly(14, 0), peakEnd: new TimeOnly(19, 0));

        var cost = ratePlan.CalculateCost([UsageAt(hour: 17, kwh: 10), UsageAt(hour: 3, kwh: 10)]);

        Assert.Equal(3.2m, cost);
    }

    [Fact]
    public void CalculateCost_PeakWindowWrapsPastMidnight_ClassifiesHoursCorrectly()
    {
        var ratePlan = new TimeOfUseRatePlan(
            peakRatePerKwh: 0.22m, offPeakRatePerKwh: 0.10m,
            peakStart: new TimeOnly(22, 0), peakEnd: new TimeOnly(6, 0));

        var cost = ratePlan.CalculateCost(
        [
            UsageAt(hour: 23, kwh: 10), // peak: after 22:00
            UsageAt(hour: 3, kwh: 10),  // peak: before 06:00
            UsageAt(hour: 12, kwh: 10)  // off-peak: midday
        ]);

        Assert.Equal(5.4m, cost);
    }

    // The two ends of the window, exactly. The comparison is hourOfDay >= peakStart && hourOfDay <
    // peakEnd, so 14:00 is peak and 19:00 is not - the peak window is five hours, 14 through 18, not six
    // and not 15 through 19. Each hour is the same 10 kWh, so the rate is the only thing changing.
    //
    // Expected costs are cents: an attribute argument cannot be a decimal, and a double one would be
    // converted to the decimal parameter rather than proven exact, so the theory carries ints and the
    // decimal is built in the body, where 220 / 100m is exact.
    [Theory]
    [InlineData(13, 100)]  // the hour before: off-peak
    [InlineData(14, 220)]  // peakStart itself: peak, start-inclusive
    [InlineData(18, 220)]  // the last hour inside
    [InlineData(19, 100)]  // peakEnd itself: off-peak, end-exclusive
    public void CalculateCost_AtTheExactWindowBoundary_PeakStartCountsAndPeakEndDoesNot(int hour, int expectedCostCents)
    {
        var ratePlan = new TimeOfUseRatePlan(
            peakRatePerKwh: 0.22m, offPeakRatePerKwh: 0.10m,
            peakStart: new TimeOnly(14, 0), peakEnd: new TimeOnly(19, 0));

        var cost = ratePlan.CalculateCost([UsageAt(hour, kwh: 10)]);

        Assert.Equal(expectedCostCents / 100m, cost);
    }

    // One second short of the boundary is still peak, which is what "the hour that starts at 18:59:59"
    // means for a snapshot whose PeriodStart is a timestamp rather than an hour label. The classification
    // reads PeriodStart only, so the snapshot's own end at 19:59:59 - most of it outside the window - has
    // no say.
    [Fact]
    public void CalculateCost_PeriodStartOneSecondBeforePeakEnd_IsStillPeak()
    {
        var ratePlan = new TimeOfUseRatePlan(
            peakRatePerKwh: 0.22m, offPeakRatePerKwh: 0.10m,
            peakStart: new TimeOnly(14, 0), peakEnd: new TimeOnly(19, 0));

        var periodStart = new DateTimeOffset(2026, 9, 12, 18, 59, 59, TimeSpan.Zero);
        var cost = ratePlan.CalculateCost(
            [new HourlyUsageSnapshot("MTR-100-Elm St", periodStart, periodStart.AddHours(1), 10)]);

        Assert.Equal(2.2m, cost);
    }

    // Same two boundaries on the wrapping window, where the comparison becomes >= peakStart || < peakEnd.
    // 22:00 is peak (start-inclusive) and 06:00 is off-peak (end-exclusive) - so the wrapped window is
    // still four hours plus six, 22 through 05, not 22 through 06.
    [Theory]
    [InlineData(21, 100)] // the hour before the window opens
    [InlineData(22, 220)] // peakStart itself
    [InlineData(5, 220)]  // the last hour inside
    [InlineData(6, 100)]  // peakEnd itself
    public void CalculateCost_WrappedWindowBoundary_CountsPeakStartButNotPeakEnd(int hour, int expectedCostCents)
    {
        var ratePlan = new TimeOfUseRatePlan(
            peakRatePerKwh: 0.22m, offPeakRatePerKwh: 0.10m,
            peakStart: new TimeOnly(22, 0), peakEnd: new TimeOnly(6, 0));

        var cost = ratePlan.CalculateCost([UsageAt(hour, kwh: 10)]);

        Assert.Equal(expectedCostCents / 100m, cost);
    }

    // Classification is on UtcDateTime, so the offset a timestamp happens to carry is not what decides
    // the rate - the instant is. 22:00 at UTC-5 is 03:00Z, off-peak, even though the wall clock reads
    // 22:00; 10:00 at UTC-5 is 15:00Z, peak, even though the wall clock reads 10:00. Both agree with the
    // same instants written directly in UTC below them, which is the comparison that shows the offset was
    // converted rather than read. It matters because nothing here guarantees the offset: the consumers
    // rebuild PeriodStart with DateTimeOffset.FromUnixTimeMilliseconds, which always yields offset zero,
    // while an invoice period hand-built from a local clock would not.
    [Fact]
    public void CalculateCost_PeriodStartCarriesANonUtcOffset_ClassifiesByTheUtcHour()
    {
        var ratePlan = new TimeOfUseRatePlan(
            peakRatePerKwh: 0.22m, offPeakRatePerKwh: 0.10m,
            peakStart: new TimeOnly(14, 0), peakEnd: new TimeOnly(19, 0));

        var offset = TimeSpan.FromHours(-5);
        var at22Local = new DateTimeOffset(2026, 9, 12, 22, 0, 0, offset); // 03:00Z
        var at10Local = new DateTimeOffset(2026, 9, 12, 10, 0, 0, offset); // 15:00Z

        var offPeakCost = ratePlan.CalculateCost(
            [new HourlyUsageSnapshot("MTR-100-Elm St", at22Local, at22Local.AddHours(1), 10)]);
        var peakCost = ratePlan.CalculateCost(
            [new HourlyUsageSnapshot("MTR-100-Elm St", at10Local, at10Local.AddHours(1), 10)]);

        Assert.Equal(1.0m, offPeakCost);
        Assert.Equal(2.2m, peakCost);
        Assert.Equal(
            ratePlan.CalculateCost([UsageAt(hour: 3, kwh: 10)]),
            offPeakCost);
        Assert.Equal(
            ratePlan.CalculateCost([UsageAt(hour: 15, kwh: 10)]),
            peakCost);
    }

    [Fact]
    public void CalculateCost_NoUsage_ReturnsZero()
    {
        var ratePlan = new TimeOfUseRatePlan(
            peakRatePerKwh: 0.22m, offPeakRatePerKwh: 0.10m,
            peakStart: new TimeOnly(14, 0), peakEnd: new TimeOnly(19, 0));

        Assert.Equal(0m, ratePlan.CalculateCost([]));
    }
}
