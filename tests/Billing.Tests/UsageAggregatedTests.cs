using GridPulse.Billing.Avro;

namespace GridPulse.Billing.Tests;

// UsageAggregated is the record Billing *reads*: UsageAggregatedConsumer deserializes it from
// "usage.aggregated" and feeds AccountId, the two period bounds and TotalKwh straight into
// InvoiceGenerator. It is the same wire name the UsageAggregation service publishes, and the two
// services each carry their own copy of this class - which is how the schema is shared without a
// common contract project. What has to match is the field order, not the C# type identity, so the
// order is pinned against the schema text here exactly as it is pinned over there.
//
// ("Avro." is written as "global::Avro." throughout: this test namespace sits under GridPulse.Billing,
// which has its own Avro sub-namespace, so the bare name does not resolve to the library.)
public sealed class UsageAggregatedTests
{
    // 2026-09-12T17:00:00Z and the hour after it - the instants the consumer turns into
    // DateTimeOffset.FromUnixTimeMilliseconds(...).
    private const long PeriodStart = 1_789_232_400_000;
    private const long PeriodEnd = 1_789_236_000_000;

    private static UsageAggregated Filled() => new()
    {
        AccountId = "ACC-1",
        PeriodStartUnixMilliseconds = PeriodStart,
        PeriodEndUnixMilliseconds = PeriodEnd,
        TotalKwh = 10.0
    };

    [Fact]
    public void Schema_IsTheSharedStaticInstanceExposedThroughTheInterface()
    {
        var record = new UsageAggregated();

        Assert.Same(UsageAggregated._SCHEMA, record.Schema);
    }

    // The name is the whole point of this class: it is how the producer's record and the consumer's
    // copy are recognised as the same schema, in the same namespace every record in this solution uses.
    [Fact]
    public void Schema_IsNamedInTheSharedGridPulseNamespace()
    {
        var schema = (global::Avro.RecordSchema)UsageAggregated._SCHEMA;

        Assert.Equal("UsageAggregated", schema.Name);
        Assert.Equal("gridpulse.avro", schema.Namespace);
    }

    [Theory]
    [InlineData(0, "accountId")]
    [InlineData(1, "periodStart")]
    [InlineData(2, "periodEnd")]
    [InlineData(3, "totalKwh")]
    public void Schema_DeclaresTheFourFieldsInGetPutIndexOrder(int fieldPos, string expectedName)
    {
        var fields = ((global::Avro.RecordSchema)UsageAggregated._SCHEMA).Fields;

        Assert.Equal(expectedName, fields[fieldPos].Name);
    }

    [Fact]
    public void Get_ReturnsEachPropertyInFieldOrder()
    {
        var record = Filled();

        Assert.Equal("ACC-1", record.Get(0));
        Assert.Equal(PeriodStart, record.Get(1));
        Assert.Equal(PeriodEnd, record.Get(2));
        Assert.Equal(10.0, record.Get(3));
    }

    // The boxed types are what the serializer writes. Both period bounds are longs here, so a Get()
    // that boxed one as an int - a plausible slip when the property is being renamed - would be a
    // schema mismatch at serialization time rather than a compile error.
    [Fact]
    public void Get_BoxesEachValueInItsAvroClrType()
    {
        var record = Filled();

        Assert.IsType<string>(record.Get(0));
        Assert.IsType<long>(record.Get(1));
        Assert.IsType<long>(record.Get(2));
        Assert.IsType<double>(record.Get(3));
    }

    // accountId carries a schema default of "", which is what lets a reader whose schema declares the
    // field tolerate a writer's record that omitted it - and the property is initialised to
    // string.Empty to match. A blank account id then reaches InvoiceGenerator as a blank string, which
    // is why UsageAggregatedConsumer's own guard is on a null payload rather than on the account value.
    [Fact]
    public void UnsetAccountId_IsAnEmptyString_RatherThanNull()
    {
        var record = new UsageAggregated();

        Assert.Equal(string.Empty, record.AccountId);
        Assert.Equal(string.Empty, record.Get(0));
    }

    [Fact]
    public void UnsetNumericFields_AreZero()
    {
        var record = new UsageAggregated();

        Assert.Equal(0L, record.PeriodStartUnixMilliseconds);
        Assert.Equal(0L, record.PeriodEndUnixMilliseconds);
        Assert.Equal(0.0, record.TotalKwh);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void Get_OutOfRangeIndex_ThrowsAvroRuntimeExceptionNamingTheIndex(int fieldPos)
    {
        var record = new UsageAggregated();

        var ex = Assert.Throws<global::Avro.AvroRuntimeException>(() => record.Get(fieldPos));

        Assert.Equal($"Bad index {fieldPos} in Get()", ex.Message);
    }

    [Fact]
    public void Put_SetsEachPropertyFromItsIndex()
    {
        var record = new UsageAggregated();

        record.Put(0, "ACC-1");
        record.Put(1, PeriodStart);
        record.Put(2, PeriodEnd);
        record.Put(3, 10.0);

        Assert.Equal("ACC-1", record.AccountId);
        Assert.Equal(PeriodStart, record.PeriodStartUnixMilliseconds);
        Assert.Equal(PeriodEnd, record.PeriodEndUnixMilliseconds);
        Assert.Equal(10.0, record.TotalKwh);
    }

    // The consumer rebuilds both bounds with DateTimeOffset.FromUnixTimeMilliseconds, so the record's
    // job is to carry the instant verbatim - including a negative one, for a period before the epoch.
    [Fact]
    public void Put_ThenFromUnixTimeMilliseconds_RoundTripsThePeriodBounds()
    {
        var periodStart = new DateTimeOffset(2026, 9, 12, 17, 0, 0, TimeSpan.Zero);
        var record = new UsageAggregated
        {
            PeriodStartUnixMilliseconds = periodStart.ToUnixTimeMilliseconds(),
            PeriodEndUnixMilliseconds = periodStart.AddHours(1).ToUnixTimeMilliseconds()
        };

        Assert.Equal(periodStart, DateTimeOffset.FromUnixTimeMilliseconds((long)record.Get(1)));
        Assert.Equal(periodStart.AddHours(1), DateTimeOffset.FromUnixTimeMilliseconds((long)record.Get(2)));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void Put_OutOfRangeIndex_ThrowsAvroRuntimeExceptionNamingTheIndex(int fieldPos)
    {
        var record = new UsageAggregated();

        var ex = Assert.Throws<global::Avro.AvroRuntimeException>(() => record.Put(fieldPos, "x"));

        Assert.Equal($"Bad index {fieldPos} in Put()", ex.Message);
    }

    [Fact]
    public void Put_AccountIdFieldWithNonStringBoxedValue_ThrowsInvalidCastException()
    {
        var record = new UsageAggregated();

        Assert.Throws<InvalidCastException>(() => record.Put(0, 42));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Put_PeriodFieldWithNonLongBoxedValue_ThrowsInvalidCastException(int fieldPos)
    {
        var record = new UsageAggregated();

        // A boxed int is rejected rather than widened. It matters because a producer that wrote the
        // period bounds as ints would fail here, on the reader's side, instead of quietly arriving as
        // a period a few decades off.
        Assert.Throws<InvalidCastException>(() => record.Put(fieldPos, 123));
        Assert.Throws<InvalidCastException>(() => record.Put(fieldPos, 1.5));
    }

    [Fact]
    public void Put_TotalKwhFieldWithNonDoubleBoxedValue_ThrowsInvalidCastException()
    {
        var record = new UsageAggregated();

        Assert.Throws<InvalidCastException>(() => record.Put(3, 123L));
        Assert.Throws<InvalidCastException>(() => record.Put(3, "10.0"));
    }

    [Fact]
    public void PutThenGet_RoundTripsEveryField()
    {
        var record = new UsageAggregated();

        record.Put(0, "ACC-1");
        record.Put(1, -43242L);
        record.Put(2, 43242L);
        record.Put(3, 4.25);

        Assert.Equal("ACC-1", record.Get(0));
        Assert.Equal(-43242L, record.Get(1));
        Assert.Equal(43242L, record.Get(2));
        Assert.Equal(4.25, record.Get(3));
    }
}
