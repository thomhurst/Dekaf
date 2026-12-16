using Dekaf.SchemaRegistry.Avro.Poco;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public sealed class AvroValueReaderReservationTests
{
    [Test]
    public async Task TryReserveRemainingDecodedPayload_FailedReservation_PreservesBudgetForUnreadBytes()
    {
        AvroValueReader reader = CreateReaderWithEightBytesLeft();

        bool oversized = reader.TryReserveRemainingDecodedPayload(3);
        bool value = reader.ReadBoolean();
        bool exactFit = reader.TryReserveRemainingDecodedPayload(4);

        await Assert.That(oversized).IsFalse();
        await Assert.That(value).IsFalse();
        await Assert.That(exactFit).IsTrue();
    }

    [Test]
    public async Task TryReserveRemainingDecodedPayload_RepeatedReservation_ChargesOnlyOnce()
    {
        AvroValueReader reader = CreateReaderWithEightBytesLeft();

        bool first = reader.TryReserveRemainingDecodedPayload(1);
        bool second = reader.TryReserveRemainingDecodedPayload(1);
        reader.ValidateCollectionAllocation<byte>(5, 5, 0);

        InvalidDataException? error = null;
        try
        {
            reader.ValidateCollectionAllocation<byte>(6, 1, 0);
        }
        catch (InvalidDataException ex)
        {
            error = ex;
        }

        await Assert.That(first).IsTrue();
        await Assert.That(second).IsTrue();
        await Assert.That(error).IsNotNull();
    }

    private static AvroValueReader CreateReaderWithEightBytesLeft()
    {
        var reader = new AvroValueReader(new byte[3]);
        // Charge all but one long of the 8 MiB budget without allocating the collection.
        reader.ValidateCollectionAllocation<long>(1_048_575, 1_048_575, 0);
        return reader;
    }
}
