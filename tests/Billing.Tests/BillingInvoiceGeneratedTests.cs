using GridPulse.Billing.Avro;

namespace GridPulse.Billing.Tests;

// BillingInvoiceGenerated is the wire contract Billing writes for every invoice it generates, and the
// record InvoicePaymentConsumer reads back before it asks Stripe for a checkout session. Get()/Put()
// are the reflection-free accessors Apache.Avro's AvroSerializer uses, so an index drift here does not
// fail at the serializer - it swaps amountDue for dueDate and produces an invoice whose total is a
// plausible-looking timestamp. That is why the field order is pinned against the schema itself, not
// just against the properties.
//
// ("Avro." is written as "global::Avro." throughout: this test namespace sits under GridPulse.Billing,
// which has its own Avro sub-namespace, so the bare name does not resolve to the library.)
public sealed class BillingInvoiceGeneratedTests
{
    private static BillingInvoiceGenerated Filled() => new()
    {
        InvoiceId = "3f2c6a10-9b1e-4a1b-8b1f-6d1c2e3f4a5b",
        AccountId = "ACC-1",
        AmountDue = 1.60,
        DueDateUnixMilliseconds = 1_789_232_400_000
    };

    [Fact]
    public void Schema_IsTheSharedStaticInstanceExposedThroughTheInterface()
    {
        var record = new BillingInvoiceGenerated();

        Assert.Same(BillingInvoiceGenerated._SCHEMA, record.Schema);
    }

    // The full name is what Avro matches a record on, and every record in this solution uses the same
    // "gridpulse.avro" namespace so one registry schema serves producer and consumer alike.
    [Fact]
    public void Schema_IsNamedInTheSharedGridPulseNamespace()
    {
        var schema = (global::Avro.RecordSchema)BillingInvoiceGenerated._SCHEMA;

        Assert.Equal("BillingInvoiceGenerated", schema.Name);
        Assert.Equal("gridpulse.avro", schema.Namespace);
    }

    [Theory]
    [InlineData(0, "invoiceId")]
    [InlineData(1, "accountId")]
    [InlineData(2, "amountDue")]
    [InlineData(3, "dueDate")]
    public void Schema_DeclaresTheFourFieldsInGetPutIndexOrder(int fieldPos, string expectedName)
    {
        var fields = ((global::Avro.RecordSchema)BillingInvoiceGenerated._SCHEMA).Fields;

        Assert.Equal(expectedName, fields[fieldPos].Name);
    }

    [Fact]
    public void Get_ReturnsEachPropertyInFieldOrder()
    {
        var record = Filled();

        Assert.Equal("3f2c6a10-9b1e-4a1b-8b1f-6d1c2e3f4a5b", record.Get(0));
        Assert.Equal("ACC-1", record.Get(1));
        Assert.Equal(1.60, record.Get(2));
        Assert.Equal(1_789_232_400_000L, record.Get(3));
    }

    // The boxed types are what the serializer writes, so a Get() that handed back an int for the long
    // dueDate field would be a schema mismatch rather than a compile error.
    [Fact]
    public void Get_BoxesEachValueInItsAvroClrType()
    {
        var record = Filled();

        Assert.IsType<string>(record.Get(0));
        Assert.IsType<string>(record.Get(1));
        Assert.IsType<double>(record.Get(2));
        Assert.IsType<long>(record.Get(3));
    }

    // The schema gives accountId a default of "" and invoiceId none, but both properties are
    // initialised to string.Empty in C#. A half-filled record therefore serializes as an empty string
    // rather than throwing on the producer side - and an empty invoiceId is exactly what
    // InvoicePaymentConsumer's Guid.TryParse rejects downstream.
    [Fact]
    public void UnsetStringFields_AreEmptyStrings_RatherThanNull()
    {
        var record = new BillingInvoiceGenerated();

        Assert.Equal(string.Empty, record.InvoiceId);
        Assert.Equal(string.Empty, record.AccountId);
        Assert.Equal(string.Empty, record.Get(0));
        Assert.Equal(string.Empty, record.Get(1));
    }

    // Numeric fields have no default in C#, so an unset amount is zero rather than a missing field -
    // worth knowing because a zero-amount invoice is a real state here (a 0 kWh period bills 0m).
    [Fact]
    public void UnsetNumericFields_AreZero()
    {
        var record = new BillingInvoiceGenerated();

        Assert.Equal(0.0, record.AmountDue);
        Assert.Equal(0L, record.DueDateUnixMilliseconds);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void Get_OutOfRangeIndex_ThrowsAvroRuntimeExceptionNamingTheIndex(int fieldPos)
    {
        var record = new BillingInvoiceGenerated();

        var ex = Assert.Throws<global::Avro.AvroRuntimeException>(() => record.Get(fieldPos));

        Assert.Equal($"Bad index {fieldPos} in Get()", ex.Message);
    }

    [Fact]
    public void Put_SetsEachPropertyFromItsIndex()
    {
        var record = new BillingInvoiceGenerated();

        record.Put(0, "3f2c6a10-9b1e-4a1b-8b1f-6d1c2e3f4a5b");
        record.Put(1, "ACC-1");
        record.Put(2, 1.60);
        record.Put(3, 1_789_232_400_000L);

        Assert.Equal("3f2c6a10-9b1e-4a1b-8b1f-6d1c2e3f4a5b", record.InvoiceId);
        Assert.Equal("ACC-1", record.AccountId);
        Assert.Equal(1.60, record.AmountDue);
        Assert.Equal(1_789_232_400_000L, record.DueDateUnixMilliseconds);
    }

    // The invoice id arrives as a string and is read back with Guid.TryParse, so the record's job is to
    // carry it verbatim - including the lowercase-hyphen form ToString() produces.
    [Fact]
    public void Put_ThenGuidParse_RoundTripsTheInvoiceId()
    {
        var invoiceId = Guid.NewGuid();
        var record = new BillingInvoiceGenerated { InvoiceId = invoiceId.ToString() };

        Assert.Equal(invoiceId, Guid.Parse((string)record.Get(0)));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void Put_OutOfRangeIndex_ThrowsAvroRuntimeExceptionNamingTheIndex(int fieldPos)
    {
        var record = new BillingInvoiceGenerated();

        var ex = Assert.Throws<global::Avro.AvroRuntimeException>(() => record.Put(fieldPos, "x"));

        Assert.Equal($"Bad index {fieldPos} in Put()", ex.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Put_StringFieldWithNonStringBoxedValue_ThrowsInvalidCastException(int fieldPos)
    {
        var record = new BillingInvoiceGenerated();

        Assert.Throws<InvalidCastException>(() => record.Put(fieldPos, 42));
    }

    [Fact]
    public void Put_AmountDueFieldWithNonDoubleBoxedValue_ThrowsInvalidCastException()
    {
        var record = new BillingInvoiceGenerated();

        // amountDue is unboxed with an explicit cast, so a boxed long (the shape a decimal would
        // arrive as from a JSON round trip) is rejected rather than widened, and so is a string.
        Assert.Throws<InvalidCastException>(() => record.Put(2, 123L));
        Assert.Throws<InvalidCastException>(() => record.Put(2, "1.60"));
    }

    [Fact]
    public void Put_DueDateFieldWithNonLongBoxedValue_ThrowsInvalidCastException()
    {
        var record = new BillingInvoiceGenerated();

        Assert.Throws<InvalidCastException>(() => record.Put(3, 123));
        Assert.Throws<InvalidCastException>(() => record.Put(3, 1.5));
    }

    [Fact]
    public void PutThenGet_RoundTripsEveryField()
    {
        var record = new BillingInvoiceGenerated();

        record.Put(0, "3f2c6a10-9b1e-4a1b-8b1f-6d1c2e3f4a5b");
        record.Put(1, "ACC-1");
        record.Put(2, 4.25);
        record.Put(3, 43242L);

        Assert.Equal("3f2c6a10-9b1e-4a1b-8b1f-6d1c2e3f4a5b", record.Get(0));
        Assert.Equal("ACC-1", record.Get(1));
        Assert.Equal(4.25, record.Get(2));
        Assert.Equal(43242L, record.Get(3));
    }
}
