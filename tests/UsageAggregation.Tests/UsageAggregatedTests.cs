using GridPulse.UsageAggregation.Avro;

namespace GridPulse.UsageAggregation.Tests;

// UsageAggregated is the wire contract the aggregation service writes for every updated hourly
// bucket. Get()/Put() are the reflection-free accessors Apache.Avro's AvroSerializer uses, so an
// index drift here corrupts every record silently rather than failing at the serializer - which is
// why the field order is pinned against the schema itself, not just against the properties.
public sealed class UsageAggregatedTests
{
    private static UsageAggregated Filled() => new()
    {
        AccountId = "3f2c6a10-9b1e-4a1b-8b1f-6d1c2e3f4a5b",
        PeriodStartUnixMilliseconds = 1_789_232_400_000,
        PeriodEndUnixMilliseconds = 1_789_236_000_000,
        TotalKwh = 4.25
    };

    [Fact]
    public void Schema_IsTheSharedStaticInstanceExposedThroughTheInterface()
    {
        var record = new UsageAggregated();

        Assert.Same(UsageAggregated._SCHEMA, record.Schema);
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

        Assert.Equal("3f2c6a10-9b1e-4a1b-8b1f-6d1c2e3f4a5b", record.Get(0));
        Assert.Equal(1_789_232_400_000L, record.Get(1));
        Assert.Equal(1_789_236_000_000L, record.Get(2));
        Assert.Equal(4.25, record.Get(3));
    }

    [Fact]
    public void Get_BoxesEachValueInItsAvroClrType()
    {
        var record = Filled();

        Assert.IsType<string>(record.Get(0));
        Assert.IsType<long>(record.Get(1));
        Assert.IsType<long>(record.Get(2));
        Assert.IsType<double>(record.Get(3));
    }

    [Fact]
    public void UnsetAccountId_IsTheSchemaDefaultEmptyString_RatherThanNull()
    {
        // The schema gives accountId a default of "", and a null would fail serialization on the
        // producer side rather than arrive as an empty key.
        var record = new UsageAggregated();

        Assert.Equal(string.Empty, record.AccountId);
        Assert.Equal(string.Empty, record.Get(0));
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

        record.Put(0, "account-42");
        record.Put(1, 1_789_232_400_000L);
        record.Put(2, 1_789_236_000_000L);
        record.Put(3, 0.5);

        Assert.Equal("account-42", record.AccountId);
        Assert.Equal(1_789_232_400_000L, record.PeriodStartUnixMilliseconds);
        Assert.Equal(1_789_236_000_000L, record.PeriodEndUnixMilliseconds);
        Assert.Equal(0.5, record.TotalKwh);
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

        // Avro "long" is unboxed with an explicit cast, so a boxed int (e.g. from a JSON round trip)
        // is rejected rather than widened.
        Assert.Throws<InvalidCastException>(() => record.Put(fieldPos, 123));
        Assert.Throws<InvalidCastException>(() => record.Put(fieldPos, 1.5));
    }

    [Fact]
    public void Put_TotalKwhFieldWithNonDoubleBoxedValue_ThrowsInvalidCastException()
    {
        var record = new UsageAggregated();

        Assert.Throws<InvalidCastException>(() => record.Put(3, 123L));
        Assert.Throws<InvalidCastException>(() => record.Put(3, "4.25"));
    }

    [Fact]
    public void PutThenGet_RoundTripsEveryField()
    {
        var record = new UsageAggregated();

        record.Put(0, "account-1");
        record.Put(1, 42L);
        record.Put(2, 43242L);
        record.Put(3, 3.25);

        Assert.Equal("account-1", record.Get(0));
        Assert.Equal(42L, record.Get(1));
        Assert.Equal(43242L, record.Get(2));
        Assert.Equal(3.25, record.Get(3));
    }
}
