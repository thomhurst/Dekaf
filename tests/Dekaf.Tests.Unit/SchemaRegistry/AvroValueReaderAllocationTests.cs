using Dekaf.SchemaRegistry.Avro.Poco;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public sealed class AvroValueReaderAllocationTests
{
    private const int AllocationLimit = 8 * 1024 * 1024;

    [Test]
    public async Task ValidateCollectionAllocation_LongValues_ChargesDecodedBytesPerItem()
    {
        const int MaxCount = AllocationLimit / sizeof(long);
        const int MaxChargedCount = AllocationLimit / (sizeof(long) + 1);

        AvroValueReader.ValidateCollectionAllocation<long>(MaxCount);
        AvroValueReader.ValidateCollectionAllocation<long>(MaxChargedCount, 1);

        await Assert.That(() => AvroValueReader.ValidateCollectionAllocation<long>(MaxCount + 1))
            .Throws<InvalidDataException>();
        await Assert.That(() => AvroValueReader.ValidateCollectionAllocation<long>(MaxChargedCount + 1, 1))
            .Throws<InvalidDataException>();
        await Assert.That(() => AvroValueReader.ValidateCollectionAllocation<long>(MaxCount, 1))
            .Throws<InvalidDataException>();
    }

    [Test]
    public async Task ValidateMapAllocation_IntValues_ChargesKeyMetadataAndDecodedBytesPerEntry()
    {
        const int DictionaryMetadataBytes = 12;
        const int KeyObjectAndPayloadBytes = 24 + 16;
        int entryBytes = DictionaryMetadataBytes + IntPtr.Size + KeyObjectAndPayloadBytes + sizeof(int);
        int maxCount = AllocationLimit / entryBytes;
        int maxChargedCount = AllocationLimit / (entryBytes + 1);

        AvroValueReader.ValidateMapAllocation<int>(maxCount);
        AvroValueReader.ValidateMapAllocation<int>(maxChargedCount, 1);

        await Assert.That(() => AvroValueReader.ValidateMapAllocation<int>(maxCount + 1))
            .Throws<InvalidDataException>();
        await Assert.That(() => AvroValueReader.ValidateMapAllocation<int>(maxChargedCount + 1, 1))
            .Throws<InvalidDataException>();
        await Assert.That(() => AvroValueReader.ValidateMapAllocation<int>(maxCount, 1))
            .Throws<InvalidDataException>();
    }
}
