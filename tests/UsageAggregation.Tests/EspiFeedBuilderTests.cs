using System.Xml.Linq;
using GridPulse.UsageAggregation.Espi;
using static GridPulse.UsageAggregation.Espi.EspiConstants;

namespace GridPulse.UsageAggregation.Tests;

public sealed class EspiFeedBuilderTests
{
    private static readonly DateTimeOffset GeneratedAt = new(2026, 9, 15, 14, 0, 0, TimeSpan.Zero);
    private const string BaseUrl = "https://host";

    [Fact]
    public void BuildUsagePointCollectionFeed_TwoAccounts_HasOneEntryPerAccountWithCorrectKindAndSelfLink()
    {
        var feed = EspiFeedBuilder.BuildUsagePointCollectionFeed(BaseUrl, ["ACC-1", "ACC-2"], GeneratedAt);

        var entries = feed.Root!.Elements(AtomNamespace + "entry").ToList();
        Assert.Equal(2, entries.Count);

        Assert.Equal("urn:gridpulse:usage-point:ACC-1", entries[0].Element(AtomNamespace + "id")!.Value);
        Assert.Equal("urn:gridpulse:usage-point:ACC-2", entries[1].Element(AtomNamespace + "id")!.Value);
        foreach (var entry in entries)
        {
            Assert.Equal("0", entry.Descendants(EspiNamespace + "kind").Single().Value);
        }

        var selfLink = feed.Root!.Elements(AtomNamespace + "link").Single(l => l.Attribute("rel")!.Value == "self");
        Assert.Equal($"{BaseUrl}{RoutePrefix}/UsagePoint", selfLink.Attribute("href")!.Value);
    }

    [Fact]
    public void BuildUsagePointFeed_SingleAccount_HasCorrectContentAndSelfLink()
    {
        var feed = EspiFeedBuilder.BuildUsagePointFeed(BaseUrl, "ACC-1", GeneratedAt);

        var entry = feed.Root!.Elements(AtomNamespace + "entry").Single();
        Assert.Equal("0", entry.Descendants(EspiNamespace + "kind").Single().Value);

        var selfLink = feed.Root!.Elements(AtomNamespace + "link").Single(l => l.Attribute("rel")!.Value == "self");
        Assert.Equal($"{BaseUrl}{RoutePrefix}/UsagePoint/ACC-1", selfLink.Attribute("href")!.Value);
    }

    [Fact]
    public void BuildMeterReadingFeed_SingleAccount_HasRelatedLinksToReadingTypeAndIntervalBlock()
    {
        var feed = EspiFeedBuilder.BuildMeterReadingFeed(BaseUrl, "ACC-1", GeneratedAt);

        var entry = feed.Root!.Elements(AtomNamespace + "entry").Single();
        var relatedLinks = entry.Elements(AtomNamespace + "link")
            .Where(l => l.Attribute("rel")!.Value == "related")
            .Select(l => l.Attribute("href")!.Value)
            .ToList();

        var meterReadingBase = $"{BaseUrl}{RoutePrefix}/UsagePoint/ACC-1/MeterReading/{MeterReadingId}";
        Assert.Contains($"{meterReadingBase}/ReadingType", relatedLinks);
        Assert.Contains($"{meterReadingBase}/IntervalBlock", relatedLinks);

        var content = entry.Element(AtomNamespace + "content")!;
        Assert.NotNull(content.Element(EspiNamespace + "MeterReading"));
    }

    [Fact]
    public void BuildReadingTypeFeed_ReturnsAllSevenFieldsInRealSchemaOrderWithCorrectValues()
    {
        var feed = EspiFeedBuilder.BuildReadingTypeFeed(BaseUrl, "ACC-1", GeneratedAt);

        var readingType = feed.Root!.Descendants(EspiNamespace + "ReadingType").Single();
        var fieldNames = readingType.Elements().Select(e => e.Name.LocalName).ToList();

        Assert.Equal(
            ["accumulationBehaviour", "commodity", "flowDirection", "intervalLength", "kind", "powerOfTenMultiplier", "uom"],
            fieldNames);

        Assert.Equal("4", readingType.Element(EspiNamespace + "accumulationBehaviour")!.Value);
        Assert.Equal("1", readingType.Element(EspiNamespace + "commodity")!.Value);
        Assert.Equal("1", readingType.Element(EspiNamespace + "flowDirection")!.Value);
        Assert.Equal("3600", readingType.Element(EspiNamespace + "intervalLength")!.Value);
        Assert.Equal("12", readingType.Element(EspiNamespace + "kind")!.Value);
        Assert.Equal("0", readingType.Element(EspiNamespace + "powerOfTenMultiplier")!.Value);
        Assert.Equal("72", readingType.Element(EspiNamespace + "uom")!.Value);
    }

    [Fact]
    public void BuildIntervalBlockFeed_ThreeReadings_ProducesOneBlockWithThreeReadingsInOrderAndCorrectValues()
    {
        var start = new DateTimeOffset(2026, 9, 12, 17, 0, 0, TimeSpan.Zero);
        var readings = new List<HourlyUsage>
        {
            new() { AccountId = "ACC-1", PeriodStart = start, PeriodEnd = start.AddHours(1), TotalKwh = 4.25 },
            new() { AccountId = "ACC-1", PeriodStart = start.AddHours(1), PeriodEnd = start.AddHours(2), TotalKwh = 0.3 },
            new() { AccountId = "ACC-1", PeriodStart = start.AddHours(2), PeriodEnd = start.AddHours(3), TotalKwh = 1.0 }
        };

        var feed = EspiFeedBuilder.BuildIntervalBlockFeed(BaseUrl, "ACC-1", readings, GeneratedAt);

        var blocks = feed.Root!.Descendants(EspiNamespace + "IntervalBlock").ToList();
        var intervalReadings = blocks.Single().Elements(EspiNamespace + "IntervalReading").ToList();
        Assert.Single(blocks);
        Assert.Equal(3, intervalReadings.Count);

        var values = intervalReadings.Select(r => long.Parse(r.Element(EspiNamespace + "value")!.Value)).ToList();
        Assert.Equal([4250, 300, 1000], values);
    }

    [Fact]
    public void BuildIntervalBlockFeed_FloatingPointNoiseInTotalKwh_RoundsToExpectedWattHours()
    {
        var start = new DateTimeOffset(2026, 9, 12, 17, 0, 0, TimeSpan.Zero);
        var readings = new List<HourlyUsage>
        {
            new() { AccountId = "ACC-1", PeriodStart = start, PeriodEnd = start.AddHours(1), TotalKwh = 0.1 + 0.2 }
        };

        var feed = EspiFeedBuilder.BuildIntervalBlockFeed(BaseUrl, "ACC-1", readings, GeneratedAt);

        var value = feed.Root!.Descendants(EspiNamespace + "value").Single().Value;
        Assert.Equal("300", value);
    }

    [Fact]
    public void BuildIntervalBlockFeed_OutOfOrderReadings_IntervalSpansFullRangeAndReadingsAreOrdered()
    {
        var start = new DateTimeOffset(2026, 9, 12, 17, 0, 0, TimeSpan.Zero);
        var readings = new List<HourlyUsage>
        {
            new() { AccountId = "ACC-1", PeriodStart = start.AddHours(2), PeriodEnd = start.AddHours(3), TotalKwh = 1.0 },
            new() { AccountId = "ACC-1", PeriodStart = start, PeriodEnd = start.AddHours(1), TotalKwh = 4.25 },
            new() { AccountId = "ACC-1", PeriodStart = start.AddHours(1), PeriodEnd = start.AddHours(2), TotalKwh = 0.3 }
        };

        var feed = EspiFeedBuilder.BuildIntervalBlockFeed(BaseUrl, "ACC-1", readings, GeneratedAt);

        var interval = feed.Root!.Descendants(EspiNamespace + "interval").Single();
        Assert.Equal(start.ToUnixTimeSeconds().ToString(), interval.Element(EspiNamespace + "start")!.Value);
        Assert.Equal("10800", interval.Element(EspiNamespace + "duration")!.Value);

        var orderedStarts = feed.Root!.Descendants(EspiNamespace + "IntervalReading")
            .Select(r => long.Parse(r.Descendants(EspiNamespace + "start").Single().Value))
            .ToList();
        Assert.Equal(
            [start.ToUnixTimeSeconds(), start.AddHours(1).ToUnixTimeSeconds(), start.AddHours(2).ToUnixTimeSeconds()],
            orderedStarts);
    }

    [Fact]
    public void BuildIntervalBlockFeed_KnownTimestamp_MatchesIndependentlyComputedUnixSeconds()
    {
        // 2026-09-12T17:00:00Z, verified independently via `date -u -d "2026-09-12T17:00:00Z" +%s`
        // rather than trusted from DateTimeOffset.ToUnixTimeSeconds() itself, which would be circular.
        var start = new DateTimeOffset(2026, 9, 12, 17, 0, 0, TimeSpan.Zero);
        var readings = new List<HourlyUsage>
        {
            new() { AccountId = "ACC-1", PeriodStart = start, PeriodEnd = start.AddHours(1), TotalKwh = 1.0 }
        };

        var feed = EspiFeedBuilder.BuildIntervalBlockFeed(BaseUrl, "ACC-1", readings, GeneratedAt);

        var timePeriodStart = feed.Root!.Descendants(EspiNamespace + "timePeriod").Single().Element(EspiNamespace + "start")!.Value;
        Assert.Equal("1789232400", timePeriodStart);
    }

    // Every ESPI response is handed out through ToXmlString, so this is the one place the wire format is
    // decided. XDocument.ToString() emits the element tree with no declaration at all, and an XmlWriter
    // would have declared utf-16 for the StringWriter it was given - the hand-written prefix is what puts
    // an encoding on the wire that matches the bytes a client actually reads.
    [Fact]
    public void ToXmlString_DeclaresUtf8Once_AndLeavesTheDocumentItselfUntouched()
    {
        var feed = EspiFeedBuilder.BuildUsagePointFeed(BaseUrl, "ACC-1", GeneratedAt);

        var xml = EspiFeedBuilder.ToXmlString(feed);

        var newline = xml.IndexOf('\n');
        Assert.Equal("""<?xml version="1.0" encoding="utf-8"?>""", xml[..newline]);
        Assert.DoesNotContain("<?xml", xml[(newline + 1)..]);

        // The document is passed through verbatim - re-serializing it here would silently change
        // indentation or namespace prefixes without failing any of the tree assertions.
        Assert.Equal(feed.ToString(), xml[(newline + 1)..]);

        // And what comes back out is the same tree, so the declaration is not just cosmetic text glued on
        // front of something unparseable.
        var parsed = XDocument.Parse(xml);
        Assert.Equal(feed.Root!.Name, parsed.Root!.Name);
        Assert.Equal(feed.Root!.Elements(AtomNamespace + "entry").Single().Element(AtomNamespace + "id")!.Value,
            parsed.Root!.Elements(AtomNamespace + "entry").Single().Element(AtomNamespace + "id")!.Value);
    }

    // An account with no hourly rows yet still gets a well-formed IntervalBlock: the interval element is
    // present with zeroed duration and start rather than being dropped, and no phantom reading appears. A
    // client that reads interval.duration unconditionally gets 0 instead of a missing node.
    [Fact]
    public void BuildIntervalBlockFeed_NoReadings_KeepsTheIntervalElementWithZeroDurationAndStart()
    {
        var feed = EspiFeedBuilder.BuildIntervalBlockFeed(BaseUrl, "ACC-1", [], GeneratedAt);

        var block = feed.Root!.Descendants(EspiNamespace + "IntervalBlock").Single();
        var interval = block.Element(EspiNamespace + "interval")!;

        Assert.Equal("0", interval.Element(EspiNamespace + "duration")!.Value);
        Assert.Equal("0", interval.Element(EspiNamespace + "start")!.Value);
        Assert.Empty(block.Elements(EspiNamespace + "IntervalReading"));
    }

    // The empty case is reachable through the endpoint - the service answers 200 with an empty collection
    // rather than 404 when it has processed nothing, so the builder has to produce a feed, not fail. The
    // feed keeps its own identity and self link; only the entries are missing.
    [Fact]
    public void BuildUsagePointCollectionFeed_NoAccounts_StillAFeedWithIdentityAndSelfLinkAndNoEntries()
    {
        var feed = EspiFeedBuilder.BuildUsagePointCollectionFeed(BaseUrl, [], GeneratedAt);

        Assert.Empty(feed.Root!.Elements(AtomNamespace + "entry"));
        Assert.Equal("urn:gridpulse:usage-point-collection", feed.Root!.Element(AtomNamespace + "id")!.Value);

        var selfLink = feed.Root!.Elements(AtomNamespace + "link").Single(l => l.Attribute("rel")!.Value == "self");
        Assert.Equal($"{BaseUrl}{RoutePrefix}/UsagePoint", selfLink.Attribute("href")!.Value);
    }
}
