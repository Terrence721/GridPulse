using Microsoft.EntityFrameworkCore;

namespace GridPulse.UsageAggregation.Tests;

/// <summary>
/// The processor does two commits in a row - SaveChangesAsync, then PublishAsync - and returns a bool
/// that says only whether the reading was new. So the claims that matter are not visible from the
/// return value: that a new reading produced exactly one usage.aggregated publish carrying the total
/// it had at that moment, that a duplicate produced none, that the hour bucket is cut on the reading's
/// own offset, and what is left behind when the save succeeds but the publish does not.
/// </summary>
public sealed class ReadingProcessorTests
{
    private static UsageAggregationDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<UsageAggregationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        return new UsageAggregationDbContext(options);
    }

    [Fact]
    public async Task ProcessAsync_NewReading_ReturnsTrueAndPersistsIt()
    {
        await using var dbContext = CreateDbContext();
        var processor = new ReadingProcessor(dbContext, new FakeUsageAggregatedPublisher());
        var request = new MeterReadingRequest("MTR-100-Elm St", "ACC-1", DateTimeOffset.UtcNow, 2.5, Guid.NewGuid());

        var processed = await processor.ProcessAsync(request, CancellationToken.None);

        Assert.True(processed);
        Assert.Single(dbContext.ProcessedReadings);
    }

    [Fact]
    public async Task ProcessAsync_DuplicateReadingId_ReturnsFalseAndDoesNotReprocess()
    {
        await using var dbContext = CreateDbContext();
        var processor = new ReadingProcessor(dbContext, new FakeUsageAggregatedPublisher());
        var request = new MeterReadingRequest("MTR-100-Elm St", "ACC-1", DateTimeOffset.UtcNow, 2.5, Guid.NewGuid());

        await processor.ProcessAsync(request, CancellationToken.None);
        var processedAgain = await processor.ProcessAsync(request, CancellationToken.None);

        Assert.False(processedAgain);
        Assert.Single(dbContext.ProcessedReadings);
    }

    [Fact]
    public async Task ProcessAsync_TwoReadingsSameAccountSameHour_SumsIntoOneHourlyUsageRow()
    {
        await using var dbContext = CreateDbContext();
        var processor = new ReadingProcessor(dbContext, new FakeUsageAggregatedPublisher());
        var timestamp = new DateTimeOffset(2026, 9, 12, 17, 15, 0, TimeSpan.Zero);

        await processor.ProcessAsync(new MeterReadingRequest("MTR-100-Elm St", "ACC-1", timestamp, 2.5, Guid.NewGuid()), CancellationToken.None);
        await processor.ProcessAsync(new MeterReadingRequest("MTR-100-Elm St", "ACC-1", timestamp.AddMinutes(20), 1.75, Guid.NewGuid()), CancellationToken.None);

        var hourlyUsage = Assert.Single(dbContext.HourlyUsages);
        Assert.Equal(4.25, hourlyUsage.TotalKwh);
    }

    [Fact]
    public async Task ProcessAsync_ReadingsInDifferentHours_CreatesSeparateHourlyUsageRows()
    {
        await using var dbContext = CreateDbContext();
        var processor = new ReadingProcessor(dbContext, new FakeUsageAggregatedPublisher());
        var firstHour = new DateTimeOffset(2026, 9, 12, 17, 15, 0, TimeSpan.Zero);
        var secondHour = firstHour.AddHours(1);

        await processor.ProcessAsync(new MeterReadingRequest("MTR-100-Elm St", "ACC-1", firstHour, 2.5, Guid.NewGuid()), CancellationToken.None);
        await processor.ProcessAsync(new MeterReadingRequest("MTR-100-Elm St", "ACC-1", secondHour, 1.75, Guid.NewGuid()), CancellationToken.None);

        Assert.Equal(2, dbContext.HourlyUsages.Count());
    }

    [Fact]
    public async Task ProcessAsync_TwoMetersSameAccountSameHour_RollUpIntoOneHourlyUsageRow()
    {
        await using var dbContext = CreateDbContext();
        var processor = new ReadingProcessor(dbContext, new FakeUsageAggregatedPublisher());
        var timestamp = new DateTimeOffset(2026, 9, 12, 17, 15, 0, TimeSpan.Zero);

        await processor.ProcessAsync(new MeterReadingRequest("MTR-100-Elm St", "ACC-1", timestamp, 2.5, Guid.NewGuid()), CancellationToken.None);
        await processor.ProcessAsync(new MeterReadingRequest("MTR-200-Elm St", "ACC-1", timestamp.AddMinutes(5), 1.5, Guid.NewGuid()), CancellationToken.None);

        var hourlyUsage = Assert.Single(dbContext.HourlyUsages);
        Assert.Equal("ACC-1", hourlyUsage.AccountId);
        Assert.Equal(4.0, hourlyUsage.TotalKwh);
    }

    // The publish is the only thing that carries the aggregate out of this service. A processor that
    // persisted correctly but never published would pass every assertion above.
    [Fact]
    public async Task ProcessAsync_NewReading_PublishesItsHourlyBucketOnce()
    {
        await using var dbContext = CreateDbContext();
        var publisher = new FakeUsageAggregatedPublisher();
        var processor = new ReadingProcessor(dbContext, publisher);
        var periodStart = new DateTimeOffset(2026, 9, 12, 17, 15, 0, TimeSpan.Zero);

        await processor.ProcessAsync(
            new MeterReadingRequest("MTR-100-Elm St", "ACC-1", periodStart, 2.5, Guid.NewGuid()), CancellationToken.None);

        var published = Assert.Single(publisher.Published);
        Assert.Equal("ACC-1", published.AccountId);
        Assert.Equal(new DateTimeOffset(2026, 9, 12, 17, 0, 0, TimeSpan.Zero), published.PeriodStart);
        Assert.Equal(2.5, published.TotalKwh);
    }

    // The duplicate branch returns before the publish, so a redelivered Kafka message cannot add the
    // same kWh to the account's total a second time.
    [Fact]
    public async Task ProcessAsync_DuplicateReadingId_PublishesNothing()
    {
        await using var dbContext = CreateDbContext();
        var publisher = new FakeUsageAggregatedPublisher();
        var processor = new ReadingProcessor(dbContext, publisher);
        var request = new MeterReadingRequest("MTR-100-Elm St", "ACC-1", new DateTimeOffset(2026, 9, 12, 17, 15, 0, TimeSpan.Zero), 2.5, Guid.NewGuid());

        await processor.ProcessAsync(request, CancellationToken.None);
        await processor.ProcessAsync(request, CancellationToken.None);

        Assert.Single(publisher.Published);
    }

    // Each publish must carry the total as of that reading, not the row's final total: the second
    // reading's message is what a consumer sees for the 18:00 bucket, and it says 1.75, not 4.25.
    [Fact]
    public async Task ProcessAsync_SecondReadingInANewHour_PublishesOnlyThatHoursTotal()
    {
        await using var dbContext = CreateDbContext();
        var publisher = new FakeUsageAggregatedPublisher();
        var processor = new ReadingProcessor(dbContext, publisher);
        var firstHour = new DateTimeOffset(2026, 9, 12, 17, 15, 0, TimeSpan.Zero);

        // 17:15 and 17:55 both truncate to the 17:00 bucket; 18:15 truncates to a new one.
        await processor.ProcessAsync(new MeterReadingRequest("MTR-100-Elm St", "ACC-1", firstHour, 2.5, Guid.NewGuid()), CancellationToken.None);
        await processor.ProcessAsync(new MeterReadingRequest("MTR-100-Elm St", "ACC-1", firstHour.AddMinutes(40), 1.0, Guid.NewGuid()), CancellationToken.None);
        await processor.ProcessAsync(new MeterReadingRequest("MTR-100-Elm St", "ACC-1", firstHour.AddHours(1), 1.75, Guid.NewGuid()), CancellationToken.None);

        Assert.Equal(3, publisher.Published.Count);
        Assert.Equal([2.5, 3.5, 1.75], publisher.Published.Select(p => p.TotalKwh).ToList());
        Assert.Equal(
            [new DateTimeOffset(2026, 9, 12, 17, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 9, 12, 17, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 9, 12, 18, 0, 0, TimeSpan.Zero)],
            publisher.Published.Select(p => p.PeriodStart).ToList());
    }

    [Fact]
    public async Task ProcessAsync_ForwardsTheCallersCancellationTokenToThePublisher()
    {
        await using var dbContext = CreateDbContext();
        var publisher = new FakeUsageAggregatedPublisher();
        var processor = new ReadingProcessor(dbContext, publisher);
        using var cts = new CancellationTokenSource();

        await processor.ProcessAsync(
            new MeterReadingRequest("MTR-100-Elm St", "ACC-1", new DateTimeOffset(2026, 9, 12, 17, 15, 0, TimeSpan.Zero), 2.5, Guid.NewGuid()),
            cts.Token);

        Assert.Equal(cts.Token, Assert.Single(publisher.Published).CancellationToken);
    }

    // ReadingProcessor truncates to the reading's own calendar hour and keeps that reading's offset, so
    // a meter reporting local time is bucketed on its local hour - 22:15 at UTC-5 belongs to the
    // 22:00-05:00 bucket, not the 03:00Z one. The instant is unchanged either way, which is why the
    // ESPI feed's unix seconds still come out right.
    [Fact]
    public async Task ProcessAsync_ReadingCarriesALocalOffset_BucketsOnThatLocalHourNotTheUtcHour()
    {
        await using var dbContext = CreateDbContext();
        var processor = new ReadingProcessor(dbContext, new FakeUsageAggregatedPublisher());

        await processor.ProcessAsync(
            new MeterReadingRequest("MTR-100-Elm St", "ACC-1", new DateTimeOffset(2026, 9, 12, 22, 15, 0, TimeSpan.FromHours(-5)), 2.5, Guid.NewGuid()),
            CancellationToken.None);

        var hourlyUsage = Assert.Single(dbContext.HourlyUsages);
        Assert.Equal(new DateTimeOffset(2026, 9, 12, 22, 0, 0, TimeSpan.FromHours(-5)), hourlyUsage.PeriodStart);
        Assert.Equal(TimeSpan.FromHours(-5), hourlyUsage.PeriodStart.Offset);
        Assert.Equal(TimeSpan.FromHours(1), hourlyUsage.PeriodEnd - hourlyUsage.PeriodStart);

        // 22:00 at UTC-5 is 03:00 UTC the next day: the bucket is a different wall-clock hour, but the
        // same point in time, so nothing is shifted by the truncation.
        Assert.Equal(
            new DateTimeOffset(2026, 9, 13, 3, 0, 0, TimeSpan.Zero),
            hourlyUsage.PeriodStart.ToUniversalTime());
    }

    // The save and the publish are separate commits, so a producer outage mid-processing leaves a
    // committed reading and a committed bucket with no message about them. The processor rethrows -
    // which is what makes the consumer log it - instead of reporting success.
    [Fact]
    public async Task ProcessAsync_PublisherFailsAfterTheSave_ThrowsAndLeavesTheSaveBehind()
    {
        await using var dbContext = CreateDbContext();
        var failure = new InvalidOperationException("simulated broker outage");
        var publisher = new ThrowingUsageAggregatedPublisher(failure);
        var processor = new ReadingProcessor(dbContext, publisher);
        var request = new MeterReadingRequest("MTR-100-Elm St", "ACC-1", new DateTimeOffset(2026, 9, 12, 17, 15, 0, TimeSpan.Zero), 2.5, Guid.NewGuid());

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => processor.ProcessAsync(request, CancellationToken.None));

        Assert.Same(failure, thrown);
        Assert.Equal(1, publisher.Attempts);

        // Dropped from the change tracker, so the counts below can only come from what was written.
        dbContext.ChangeTracker.Clear();
        Assert.Single(dbContext.ProcessedReadings);
        Assert.Single(dbContext.HourlyUsages);
    }

    [Fact]
    public async Task ProcessAsync_RetryingAReadingWhosePublishFailed_SkipsItAsADuplicate()
    {
        // The consequence of the partial commit above: the ReadingId guard sees the row that survived,
        // so the retry that would have re-published the lost message returns false instead. Recovery
        // has to come from re-reading the store, not from replaying the message.
        await using var dbContext = CreateDbContext();
        var request = new MeterReadingRequest("MTR-100-Elm St", "ACC-1", new DateTimeOffset(2026, 9, 12, 17, 15, 0, TimeSpan.Zero), 2.5, Guid.NewGuid());

        var failingProcessor = new ReadingProcessor(dbContext, new ThrowingUsageAggregatedPublisher(new InvalidOperationException("simulated broker outage")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => failingProcessor.ProcessAsync(request, CancellationToken.None));

        var publisher = new FakeUsageAggregatedPublisher();
        var retryProcessor = new ReadingProcessor(dbContext, publisher);
        var retried = await retryProcessor.ProcessAsync(request, CancellationToken.None);

        Assert.False(retried);
        Assert.Empty(publisher.Published);
    }
}
