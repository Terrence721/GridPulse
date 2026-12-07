using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GridPulse.UsageAggregation.Tests;

/// <summary>
/// UsageAnomalyProcessor keeps two windows on one query: a meter is stale only once its last reading is
/// older than ExpectedReadingIntervalSeconds * MissedIntervalMultiplier, and it is reported only while
/// that last reading is still inside MaxAnomalyLookbackSeconds. The first window decides when a quiet
/// meter becomes news; the second decides how long it stays news, so a meter that died weeks ago does
/// not re-announce itself on every sweep. Both bounds are strict, and neither threshold is a literal in
/// the code, so the tests pin each one by seeding just inside and just outside it.
///
/// The processor reads DateTimeOffset.UtcNow itself - there is no injected clock - so a timestamp cannot
/// land exactly on a threshold, and the age only grows between seeding and the sweep. Seeds sit two
/// seconds to either side: wide against that drift, still narrow enough that a wrong threshold (the
/// bare interval, the multiplier alone, a dropped lookback) shows up.
/// </summary>
public sealed class UsageAnomalyProcessorTests
{
    private static UsageAggregationDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<UsageAggregationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        return new UsageAggregationDbContext(options);
    }

    private static IOptions<UsageAnomalyOptions> CreateOptions(int expectedIntervalSeconds = 5, int missedIntervalMultiplier = 6, int maxAnomalyLookbackSeconds = 300) =>
        Options.Create(new UsageAnomalyOptions
        {
            ExpectedReadingIntervalSeconds = expectedIntervalSeconds,
            MissedIntervalMultiplier = missedIntervalMultiplier,
            MaxAnomalyLookbackSeconds = maxAnomalyLookbackSeconds,
            SweepIntervalSeconds = 10
        });

    private static ProcessedReading CreateReading(string meterId, string accountId, DateTimeOffset timestamp) => new()
    {
        ReadingId = Guid.NewGuid(),
        MeterId = meterId,
        AccountId = accountId,
        Timestamp = timestamp,
        Kwh = 1.0,
        ReceivedAt = timestamp
    };

    [Fact]
    public async Task DetectAsync_MeterQuietPastThreshold_PublishesAnomaly()
    {
        await using var dbContext = CreateDbContext();
        dbContext.ProcessedReadings.Add(CreateReading("MTR-100-Elm St", "ACC-1", DateTimeOffset.UtcNow.AddSeconds(-40)));
        await dbContext.SaveChangesAsync(CancellationToken.None);

        var publisher = new FakeUsageAnomalyPublisher();
        var processor = new UsageAnomalyProcessor(dbContext, publisher, CreateOptions());

        await processor.DetectAsync(CancellationToken.None);

        Assert.Single(publisher.PublishedReadings);
        Assert.Equal("MTR-100-Elm St", publisher.PublishedReadings[0].MeterId);
    }

    [Fact]
    public async Task DetectAsync_MeterRecentlySeen_DoesNotPublish()
    {
        await using var dbContext = CreateDbContext();
        dbContext.ProcessedReadings.Add(CreateReading("MTR-100-Elm St", "ACC-1", DateTimeOffset.UtcNow.AddSeconds(-5)));
        await dbContext.SaveChangesAsync(CancellationToken.None);

        var publisher = new FakeUsageAnomalyPublisher();
        var processor = new UsageAnomalyProcessor(dbContext, publisher, CreateOptions());

        await processor.DetectAsync(CancellationToken.None);

        Assert.Empty(publisher.PublishedReadings);
    }

    [Fact]
    public async Task DetectAsync_MeterHasNewerReadingAfterOldOne_UsesLatestForThreshold()
    {
        await using var dbContext = CreateDbContext();
        dbContext.ProcessedReadings.Add(CreateReading("MTR-100-Elm St", "ACC-1", DateTimeOffset.UtcNow.AddMinutes(-5)));
        dbContext.ProcessedReadings.Add(CreateReading("MTR-100-Elm St", "ACC-1", DateTimeOffset.UtcNow.AddSeconds(-2)));
        await dbContext.SaveChangesAsync(CancellationToken.None);

        var publisher = new FakeUsageAnomalyPublisher();
        var processor = new UsageAnomalyProcessor(dbContext, publisher, CreateOptions());

        await processor.DetectAsync(CancellationToken.None);

        Assert.Empty(publisher.PublishedReadings);
    }

    [Fact]
    public async Task DetectAsync_OneStaleOneFreshMeter_OnlyPublishesStaleOne()
    {
        await using var dbContext = CreateDbContext();
        dbContext.ProcessedReadings.Add(CreateReading("MTR-100-Elm St", "ACC-1", DateTimeOffset.UtcNow.AddSeconds(-40)));
        dbContext.ProcessedReadings.Add(CreateReading("MTR-200-Elm St", "ACC-2", DateTimeOffset.UtcNow.AddSeconds(-2)));
        await dbContext.SaveChangesAsync(CancellationToken.None);

        var publisher = new FakeUsageAnomalyPublisher();
        var processor = new UsageAnomalyProcessor(dbContext, publisher, CreateOptions());

        await processor.DetectAsync(CancellationToken.None);

        var published = Assert.Single(publisher.PublishedReadings);
        Assert.Equal("MTR-100-Elm St", published.MeterId);
    }

    // Staleness is ExpectedReadingIntervalSeconds(5) * MissedIntervalMultiplier(6) = 30s, and the
    // comparison is LastSeenAt < staleSince. Seeded two seconds either side, so what is being pinned is
    // the product and its strictness: a threshold of the bare 5s or the multiplier alone would report
    // the -28s meter too.
    [Theory]
    [InlineData(-32, true)]
    [InlineData(-28, false)]
    public async Task DetectAsync_LastReadingEitherSideOfTheStalenessWindow_IsReportedOnlyWhenPastIt(int ageSeconds, bool expectPublished)
    {
        await using var dbContext = CreateDbContext();
        dbContext.ProcessedReadings.Add(CreateReading("MTR-100-Elm St", "ACC-1", DateTimeOffset.UtcNow.AddSeconds(ageSeconds)));
        await dbContext.SaveChangesAsync(CancellationToken.None);

        var publisher = new FakeUsageAnomalyPublisher();
        var processor = new UsageAnomalyProcessor(dbContext, publisher, CreateOptions());

        await processor.DetectAsync(CancellationToken.None);

        Assert.Equal(expectPublished, publisher.PublishedReadings.Count == 1);
    }

    // The other bound: MaxAnomalyLookbackSeconds(300) keeps a meter reportable only while its last
    // reading is recent enough to be news. -298s announces it, -302s does not, so a meter that went
    // quiet days ago stops being re-announced on every sweep.
    [Theory]
    [InlineData(-298, true)]
    [InlineData(-302, false)]
    public async Task DetectAsync_StaleReadingEitherSideOfTheLookbackWindow_IsReportedOnlyInsideIt(int ageSeconds, bool expectPublished)
    {
        await using var dbContext = CreateDbContext();
        dbContext.ProcessedReadings.Add(CreateReading("MTR-100-Elm St", "ACC-1", DateTimeOffset.UtcNow.AddSeconds(ageSeconds)));
        await dbContext.SaveChangesAsync(CancellationToken.None);

        var publisher = new FakeUsageAnomalyPublisher();
        var processor = new UsageAnomalyProcessor(dbContext, publisher, CreateOptions());

        await processor.DetectAsync(CancellationToken.None);

        Assert.Equal(expectPublished, publisher.PublishedReadings.Count == 1);
    }

    // A single reading can satisfy both bounds at once: -250s is 220s past the 30s staleness window and
    // 50s inside the lookback. The windows are ANDed on the one LastSeenAt, which is what makes the
    // reported range 30s..300s rather than a single cutoff.
    [Fact]
    public async Task DetectAsync_ReadingBothStaleAndWithinLookback_IsReported()
    {
        await using var dbContext = CreateDbContext();
        dbContext.ProcessedReadings.Add(CreateReading("MTR-100-Elm St", "ACC-1", DateTimeOffset.UtcNow.AddSeconds(-250)));
        await dbContext.SaveChangesAsync(CancellationToken.None);

        var publisher = new FakeUsageAnomalyPublisher();
        var processor = new UsageAnomalyProcessor(dbContext, publisher, CreateOptions());

        await processor.DetectAsync(CancellationToken.None);

        Assert.Single(publisher.PublishedReadings);
    }

    // Narrowing the lookback below the staleness window empties the reportable range, so detection
    // stops reporting anything at all. That is a live misconfiguration risk - a lookback typed smaller
    // than interval * multiplier - and the processor implements it rather than guarding against it.
    [Fact]
    public async Task DetectAsync_LookbackShorterThanTheStalenessWindow_ReportsNothing()
    {
        await using var dbContext = CreateDbContext();
        dbContext.ProcessedReadings.Add(CreateReading("MTR-100-Elm St", "ACC-1", DateTimeOffset.UtcNow.AddSeconds(-40)));
        await dbContext.SaveChangesAsync(CancellationToken.None);

        var publisher = new FakeUsageAnomalyPublisher();
        var processor = new UsageAnomalyProcessor(dbContext, publisher, CreateOptions(maxAnomalyLookbackSeconds: 10));

        await processor.DetectAsync(CancellationToken.None);

        Assert.Empty(publisher.PublishedReadings);
    }

    // The windows are applied to each meter's Max(Timestamp), not to readings one by one. Without the
    // out-of-lookback reading here, this is indistinguishable from filtering each row before grouping -
    // which would hide the newest stale reading behind an old one.
    [Fact]
    public async Task DetectAsync_MeterAlsoHasAnUnreportablyOldReading_StillReportsItsLatestStaleOne()
    {
        await using var dbContext = CreateDbContext();
        var tooOldToReport = DateTimeOffset.UtcNow.AddSeconds(-400);
        var staleButReportable = DateTimeOffset.UtcNow.AddSeconds(-40);
        dbContext.ProcessedReadings.Add(CreateReading("MTR-100-Elm St", "ACC-1", tooOldToReport));
        dbContext.ProcessedReadings.Add(CreateReading("MTR-100-Elm St", "ACC-1", staleButReportable));
        await dbContext.SaveChangesAsync(CancellationToken.None);

        var publisher = new FakeUsageAnomalyPublisher();
        var processor = new UsageAnomalyProcessor(dbContext, publisher, CreateOptions());

        await processor.DetectAsync(CancellationToken.None);

        var published = Assert.Single(publisher.PublishedReadings);
        Assert.Equal("MTR-100-Elm St", published.MeterId);

        // The reading handed to the publisher is the one the thresholds were measured against, so the
        // anomaly says when the meter was last heard from - not when it was first missed. Compared as
        // instants, because the two seeds differ by six minutes and only the stored offset may survive
        // the round trip through the store.
        Assert.True(staleButReportable == published.Timestamp);
    }
}
