using Avro;
using GridPulse.CustomerBillingGateway.Avro;

namespace GridPulse.CustomerBillingGateway.Tests;

// The relay consumer never touches this type's Get()/Put() directly - Confluent's specific-record deserializer
// does, walking the schema's field order to fill the record and reading it back out to publish. That makes the
// index mapping the contract: a field reordered here, or a boxed type changed, deserializes silently into the
// wrong property and every anomaly on the customer dashboard gets the wrong meter. These tests pin the mapping
// against the schema instead of against a running broker.
public sealed class UsageAnomalyDetectedTests
{
    [Fact]
    public void Schema_IsTheRecordTheAggregatorPublishes()
    {
        var json = UsageAnomalyDetected._SCHEMA.ToString();

        Assert.Contains("\"name\":\"UsageAnomalyDetected\"", json);
        Assert.Contains("\"namespace\":\"gridpulse.avro\"", json);
        Assert.Contains("\"name\":\"meterId\"", json);
        Assert.Contains("\"name\":\"accountId\"", json);
        Assert.Contains("\"name\":\"lastSeenAt\"", json);
    }

    [Fact]
    public void Schema_ReportsItselfFromEveryRecord()
    {
        Assert.Same(UsageAnomalyDetected._SCHEMA, new UsageAnomalyDetected().Schema);
    }

    [Fact]
    public void Get_ReturnsEachPropertyInFieldOrder()
    {
        var anomaly = Filled();

        Assert.Same(anomaly.MeterId, anomaly.Get(0));
        Assert.Same(anomaly.AccountId, anomaly.Get(1));
        Assert.Equal(anomaly.LastSeenAtUnixMilliseconds, anomaly.Get(2));
    }

    [Fact]
    public void Get_BoxesEachValueInItsAvroClrType()
    {
        var anomaly = Filled();

        Assert.IsType<string>(anomaly.Get(0));
        Assert.IsType<string>(anomaly.Get(1));
        Assert.IsType<long>(anomaly.Get(2));
    }

    [Fact]
    public void Get_UnsetStringFieldsReportTheEmptyDefaultNotNull()
    {
        // Both string fields carry "default": "" in the schema, so a record produced by the deserializer from a
        // writer that omitted them must hand back "" and not null - the hub payload would otherwise carry a null
        // meterId straight into the console.
        var anomaly = new UsageAnomalyDetected();

        Assert.Equal("", anomaly.Get(0));
        Assert.Equal("", anomaly.Get(1));
        Assert.Equal(0L, anomaly.Get(2));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    [InlineData(99)]
    public void Get_IndexOutsideTheThreeFields_ThrowsNamingTheIndex(int fieldPos)
    {
        var anomaly = Filled();

        var exception = Assert.Throws<AvroRuntimeException>(() => anomaly.Get(fieldPos));
        Assert.Contains($"Bad index {fieldPos} in Get()", exception.Message);
    }

    [Fact]
    public void Put_SetsEachPropertyFromItsIndex()
    {
        var anomaly = new UsageAnomalyDetected();

        anomaly.Put(0, "meter-101");
        anomaly.Put(1, "acct-202");
        anomaly.Put(2, 1_735_689_600_000L);

        Assert.Equal("meter-101", anomaly.MeterId);
        Assert.Equal("acct-202", anomaly.AccountId);
        Assert.Equal(1_735_689_600_000L, anomaly.LastSeenAtUnixMilliseconds);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    public void Put_IndexOutsideTheThreeFields_ThrowsNamingTheIndex(int fieldPos)
    {
        var anomaly = Filled();

        var exception = Assert.Throws<AvroRuntimeException>(() => anomaly.Put(fieldPos, "x"));
        Assert.Contains($"Bad index {fieldPos} in Put()", exception.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Put_StringFieldWithANonStringBoxedValue_Throws(int fieldPos)
    {
        // The cast is what turns a schema drift into a hard failure: if the aggregator ever writes meterId as a
        // union or the record is reused for another schema, the deserializer surfaces it here rather than
        // quietly storing a number in a string property.
        var anomaly = new UsageAnomalyDetected();

        Assert.Throws<InvalidCastException>(() => anomaly.Put(fieldPos, 42));
    }

    [Fact]
    public void Put_LastSeenAtFieldWithANonLongBoxedValue_Throws()
    {
        var anomaly = new UsageAnomalyDetected();

        Assert.Throws<InvalidCastException>(() => anomaly.Put(2, "1735689600000"));
    }

    [Fact]
    public void PutThenGet_RoundTripsEveryField()
    {
        var source = Filled();
        var target = new UsageAnomalyDetected();

        for (var fieldPos = 0; fieldPos < 3; fieldPos++)
        {
            target.Put(fieldPos, source.Get(fieldPos));
        }

        Assert.Equal(source.MeterId, target.MeterId);
        Assert.Equal(source.AccountId, target.AccountId);
        Assert.Equal(source.LastSeenAtUnixMilliseconds, target.LastSeenAtUnixMilliseconds);
    }

    private static UsageAnomalyDetected Filled() => new()
    {
        MeterId = "meter-101",
        AccountId = "acct-202",
        LastSeenAtUnixMilliseconds = 1_735_689_600_000L
    };
}
