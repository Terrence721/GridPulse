using GridPulse.GridOperationsGateway.Avro;
using Microsoft.Extensions.Options;

namespace GridPulse.GridOperationsGateway.Tests;

// This test mirrors tests/GridOperations.Tests/UsageAnomalyDetectedTests.cs exactly, with one
// difference: the UsageAnomalyDetected record lives in GridOperationsGateway.Avro (namespace
// gridpulse.avro) rather than GridOperations.Avro (namespace gridpulse.avro). The schema
// declarations are byte-identical across all three services that emit/consume it, so only the
// namespace assertion differs. Every record below spells `global::Avro.` types because GridPulse's
// own Avro namespace (GridPulse.GridOperationsGateway.Avro) shadows the Avro namespace itself, as
// the top-level comment in the GridOperations version explains.

public sealed class UsageAnomalyDetectedTests
{
    private static UsageAnomalyDetected Filled() => new()
    {
        MeterId = "MTR-100-Elm St",
        AccountId = "3f2c6a10-9b1e-4a1b-8b1f-6d1c2e3f4a5b",
        LastSeenAtUnixMilliseconds = 1_789_232_400_000
    };

    [Fact]
    public void Schema_IsTheSharedStaticInstanceExposedThroughTheInterface()
    {
        var record = new UsageAnomalyDetected();

        // One parsed schema for the whole process: the deserializer reads Schema to find the fields, and a
        // record that built its own would parse the same text into a different instance every message.
        Assert.Same(UsageAnomalyDetected._SCHEMA, record.Schema);
    }

    [Theory]
    [InlineData(0, "meterId")]
    [InlineData(1, "accountId")]
    [InlineData(2, "lastSeenAt")]
    public void Schema_DeclaresTheThreeFieldsInGetPutIndexOrder(int fieldPos, string expectedName)
    {
        var fields = ((global::Avro.RecordSchema)UsageAnomalyDetected._SCHEMA).Fields;

        Assert.Equal(expectedName, fields[fieldPos].Name);
    }

    // The schema declares no namespace prefix on the field names but does declare "gridpulse.avro" for the
    // record, which is what the Schema Registry stores the full name under.
    [Fact]
    public void Schema_IsNamedInTheSharedGridPulseAvroNamespace()
    {
        var schema = (global::Avro.RecordSchema)UsageAnomalyDetected._SCHEMA;

        Assert.Equal("gridpulse.avro", schema.Namespace);
        Assert.Equal("UsageAnomalyDetected", schema.Name);
    }

    [Fact]
    public void Get_ReturnsEachPropertyInFieldOrder()
    {
        var record = Filled();

        Assert.Equal("MTR-100-Elm St", record.Get(0));
        Assert.Equal("3f2c6a10-9b1e-4a1b-8b1f-6d1c2e3f4a5b", record.Get(1));
        Assert.Equal(1_789_232_400_000L, record.Get(2));
    }

    [Fact]
    public void Get_BoxesEachValueInItsAvroClrType()
    {
        var record = Filled();

        Assert.IsType<string>(record.Get(0));
        Assert.IsType<string>(record.Get(1));
        Assert.IsType<long>(record.Get(2));
    }

    [Fact]
    public void UnsetStringFields_AreTheSchemaDefaultEmptyStrings_RatherThanNull()
    {
        // Both string fields carry a default of "" in the schema; a null would fail serialization on the
        // producer side rather than arrive here as an empty key.
        var record = new UsageAnomalyDetected();

        Assert.Equal(string.Empty, record.MeterId);
        Assert.Equal(string.Empty, record.AccountId);
        Assert.Equal(string.Empty, record.Get(0));
        Assert.Equal(string.Empty, record.Get(1));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void Get_OutOfRangeIndex_ThrowsAvroRuntimeExceptionNamingTheIndex(int fieldPos)
    {
        var record = new UsageAnomalyDetected();

        var ex = Assert.Throws<global::Avro.AvroRuntimeException>(() => record.Get(fieldPos));

        Assert.Equal($"Bad index {fieldPos} in Get()", ex.Message);
    }

    [Fact]
    public void Put_SetsEachPropertyFromItsIndex()
    {
        var record = new UsageAnomalyDetected();

        record.Put(0, "MTR-11-Elm St");
        record.Put(1, "account-42");
        record.Put(2, 1_789_232_500_000L);

        Assert.Equal("MTR-11-Elm St", record.MeterId);
        Assert.Equal("account-42", record.AccountId);
        Assert.Equal(1_789_232_500_000L, record.LastSeenAtUnixMilliseconds);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void Put_OutOfRangeIndex_ThrowsAvroRuntimeExceptionNamingTheIndex(int fieldPos)
    {
        var record = new UsageAnomalyDetected();

        var ex = Assert.Throws<global::Avro.AvroRuntimeException>(() => record.Put(fieldPos, "x"));

        Assert.Equal($"Bad index {fieldPos} in Put()", ex.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Put_StringFieldWithNonStringBoxedValue_ThrowsInvalidCastException(int fieldPos)
    {
        var record = new UsageAnomalyDetected();

        Assert.Throws<InvalidCastException>(() => record.Put(fieldPos, 42));
    }

    [Fact]
    public void Put_LastSeenAtFieldWithNonLongBoxedValue_ThrowsInvalidCastException()
    {
        var record = new UsageAnomalyDetected();

        // Avro "long" is unboxed with an explicit cast, so a boxed int (e.g. from a JSON round trip) is
        // rejected rather than widened.
        Assert.Throws<InvalidCastException>(() => record.Put(2, 123));
        Assert.Throws<InvalidCastException>(() => record.Put(2, 1.5));
    }

    [Fact]
    public void PutThenGet_RoundTripsEveryField()
    {
        var record = new UsageAnomalyDetected();

        record.Put(0, "MTR-1");
        record.Put(1, "account-1");
        record.Put(2, 42L);

        Assert.Equal("MTR-1", record.Get(0));
        Assert.Equal("account-1", record.Get(1));
        Assert.Equal(42L, record.Get(2));
    }
}
