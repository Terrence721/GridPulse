using GridPulse.UsageAggregation.Avro;

namespace GridPulse.UsageAggregation.Tests;

// This is the consumer half of the same wire contract MeterSimulator writes (its own copy of
// MeterReadingRaw is pinned in GridPulse.MeterSimulator.Tests). Both sides are hand-written
// ISpecificRecord implementations, so the only thing keeping the producer's bytes readable by this
// service is the field order - Get()/Put() are what AvroDeserializer calls, and a drifted index
// mislabels every reading instead of failing at the deserializer.
public sealed class MeterReadingRawTests
{
    private static MeterReadingRaw Filled() => new()
    {
        MeterId = "MTR-100-Elm St",
        AccountId = "3f2c6a10-9b1e-4a1b-8b1f-6d1c2e3f4a5b",
        TimestampUnixMilliseconds = 1_789_232_400_000,
        Kwh = 1.234567,
        ReadingId = "c1a2b3c4-d5e6-f7a8-0b1c-2d3e4f5a6b7c"
    };

    [Fact]
    public void Schema_IsTheSharedStaticInstanceExposedThroughTheInterface()
    {
        var record = new MeterReadingRaw();

        Assert.Same(MeterReadingRaw._SCHEMA, record.Schema);
    }

    [Theory]
    [InlineData(0, "meterId")]
    [InlineData(1, "accountId")]
    [InlineData(2, "timestamp")]
    [InlineData(3, "kwh")]
    [InlineData(4, "readingId")]
    public void Schema_DeclaresTheFiveFieldsInGetPutIndexOrder(int fieldPos, string expectedName)
    {
        var fields = ((global::Avro.RecordSchema)MeterReadingRaw._SCHEMA).Fields;

        Assert.Equal(expectedName, fields[fieldPos].Name);
    }

    [Fact]
    public void Get_ReturnsEachPropertyInFieldOrder()
    {
        var record = Filled();

        Assert.Equal("MTR-100-Elm St", record.Get(0));
        Assert.Equal("3f2c6a10-9b1e-4a1b-8b1f-6d1c2e3f4a5b", record.Get(1));
        Assert.Equal(1_789_232_400_000L, record.Get(2));
        Assert.Equal(1.234567, record.Get(3));
        Assert.Equal("c1a2b3c4-d5e6-f7a8-0b1c-2d3e4f5a6b7c", record.Get(4));
    }

    [Fact]
    public void Get_BoxesEachValueInItsAvroClrType()
    {
        var record = Filled();

        Assert.IsType<string>(record.Get(0));
        Assert.IsType<string>(record.Get(1));
        Assert.IsType<long>(record.Get(2));
        Assert.IsType<double>(record.Get(3));
        Assert.IsType<string>(record.Get(4));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(5)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void Get_OutOfRangeIndex_ThrowsAvroRuntimeExceptionNamingTheIndex(int fieldPos)
    {
        var record = new MeterReadingRaw();

        var ex = Assert.Throws<global::Avro.AvroRuntimeException>(() => record.Get(fieldPos));

        Assert.Equal($"Bad index {fieldPos} in Get()", ex.Message);
    }

    [Fact]
    public void Put_SetsEachPropertyFromItsIndex()
    {
        var record = new MeterReadingRaw();

        record.Put(0, "MTR-11-Elm St");
        record.Put(1, "account-42");
        record.Put(2, 1_789_232_500_000L);
        record.Put(3, 0.5);
        record.Put(4, "reading-42");

        Assert.Equal("MTR-11-Elm St", record.MeterId);
        Assert.Equal("account-42", record.AccountId);
        Assert.Equal(1_789_232_500_000L, record.TimestampUnixMilliseconds);
        Assert.Equal(0.5, record.Kwh);
        Assert.Equal("reading-42", record.ReadingId);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(5)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void Put_OutOfRangeIndex_ThrowsAvroRuntimeExceptionNamingTheIndex(int fieldPos)
    {
        var record = new MeterReadingRaw();

        var ex = Assert.Throws<global::Avro.AvroRuntimeException>(() => record.Put(fieldPos, "x"));

        Assert.Equal($"Bad index {fieldPos} in Put()", ex.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    public void Put_StringFieldWithNonStringBoxedValue_ThrowsInvalidCastException(int fieldPos)
    {
        var record = new MeterReadingRaw();

        Assert.Throws<InvalidCastException>(() => record.Put(fieldPos, 42));
    }

    [Fact]
    public void Put_TimestampFieldWithNonLongBoxedValue_ThrowsInvalidCastException()
    {
        var record = new MeterReadingRaw();

        // Avro "long" is unboxed with an explicit cast, so a boxed int (e.g. from a JSON round trip)
        // is rejected rather than widened.
        Assert.Throws<InvalidCastException>(() => record.Put(2, 123));
        Assert.Throws<InvalidCastException>(() => record.Put(2, 1.5));
    }

    [Fact]
    public void Put_KwhFieldWithNonDoubleBoxedValue_ThrowsInvalidCastException()
    {
        var record = new MeterReadingRaw();

        Assert.Throws<InvalidCastException>(() => record.Put(3, 123L));
        Assert.Throws<InvalidCastException>(() => record.Put(3, "1.5"));
    }

    [Fact]
    public void PutThenGet_RoundTripsEveryField()
    {
        var record = new MeterReadingRaw();

        record.Put(0, "MTR-100-Elm St");
        record.Put(1, "account-1");
        record.Put(2, 42L);
        record.Put(3, 3.25);
        record.Put(4, "reading-1");

        Assert.Equal("MTR-100-Elm St", record.Get(0));
        Assert.Equal("account-1", record.Get(1));
        Assert.Equal(42L, record.Get(2));
        Assert.Equal(3.25, record.Get(3));
        Assert.Equal("reading-1", record.Get(4));
    }
}
