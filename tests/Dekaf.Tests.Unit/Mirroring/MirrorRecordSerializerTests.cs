using Dekaf.Mirroring;

namespace Dekaf.Tests.Unit.Mirroring;

/// <summary>
/// Fixtures follow MirrorMaker 2's record layouts (Kafka protocol types: big-endian integers,
/// strings with an int16 length): OffsetSync key {topic: STRING, partition: INT32}, value
/// {upstreamOffset: INT64, offset: INT64}; Checkpoint key {group: STRING, topic: STRING,
/// partition: INT32}, value {version: INT16 = 0, upstreamOffset: INT64, offset: INT64,
/// metadata: STRING}.
/// </summary>
public sealed class MirrorRecordSerializerTests
{
    // topic "orders", partition 3
    private const string OffsetSyncKeyHex = "0006" + "6f7264657273" + "00000003";

    // upstreamOffset 100, offset 42
    private const string OffsetSyncValueHex = "0000000000000064" + "000000000000002a";

    // group "app", topic "us-west.orders", partition 1
    private const string CheckpointKeyHex = "0003" + "617070" + "000e" + "75732d776573742e6f7264657273" + "00000001";

    // version 0, upstreamOffset 100, offset 42, metadata "meta1"
    private const string CheckpointValueHex = "0000" + "0000000000000064" + "000000000000002a" + "0005" + "6d65746131";

    [Test]
    public async Task DeserializeOffsetSync_ReadsMirrorMakerLayout()
    {
        MirrorOffsetSync sync = MirrorRecordSerializer.DeserializeOffsetSync(
            Convert.FromHexString(OffsetSyncKeyHex), Convert.FromHexString(OffsetSyncValueHex));

        await Assert.That(sync).IsEqualTo(new MirrorOffsetSync(new TopicPartition("orders", 3), 100, 42));
    }

    [Test]
    public async Task SerializeOffsetSync_WritesMirrorMakerLayout()
    {
        var sync = new MirrorOffsetSync(new TopicPartition("orders", 3), 100, 42);

        await Assert.That(Convert.ToHexStringLower(MirrorRecordSerializer.SerializeOffsetSyncKey(sync))).IsEqualTo(OffsetSyncKeyHex);
        await Assert.That(Convert.ToHexStringLower(MirrorRecordSerializer.SerializeOffsetSyncValue(sync))).IsEqualTo(OffsetSyncValueHex);
    }

    [Test]
    public async Task DeserializeCheckpoint_ReadsMirrorMakerLayout()
    {
        MirrorCheckpoint checkpoint = MirrorRecordSerializer.DeserializeCheckpoint(
            Convert.FromHexString(CheckpointKeyHex), Convert.FromHexString(CheckpointValueHex));

        await Assert.That(checkpoint).IsEqualTo(new MirrorCheckpoint("app", new TopicPartition("us-west.orders", 1), 100, 42, "meta1"));
    }

    [Test]
    public async Task SerializeCheckpoint_WritesMirrorMakerLayout()
    {
        var checkpoint = new MirrorCheckpoint("app", new TopicPartition("us-west.orders", 1), 100, 42, "meta1");

        await Assert.That(Convert.ToHexStringLower(MirrorRecordSerializer.SerializeCheckpointKey(checkpoint))).IsEqualTo(CheckpointKeyHex);
        await Assert.That(Convert.ToHexStringLower(MirrorRecordSerializer.SerializeCheckpointValue(checkpoint))).IsEqualTo(CheckpointValueHex);
    }

    [Test]
    public async Task Checkpoint_RoundTripsMultiByteUtf8AndEmptyMetadata()
    {
        var checkpoint = new MirrorCheckpoint("grüppe-✓", new TopicPartition("eu.zahlungen", 0), 0, 0, "");

        MirrorCheckpoint read = MirrorRecordSerializer.DeserializeCheckpoint(
            MirrorRecordSerializer.SerializeCheckpointKey(checkpoint),
            MirrorRecordSerializer.SerializeCheckpointValue(checkpoint));

        await Assert.That(read).IsEqualTo(checkpoint);
    }

    [Test]
    public async Task DeserializeCheckpoint_RejectsUnknownVersion()
    {
        byte[] value = Convert.FromHexString("0001" + CheckpointValueHex[4..]);

        await Assert.That(() => MirrorRecordSerializer.DeserializeCheckpoint(Convert.FromHexString(CheckpointKeyHex), value))
            .Throws<MirrorRecordFormatException>()
            .WithMessageContaining("version 1");
    }

    [Test]
    [Arguments("0006" + "6f72646572")]
    [Arguments("0006" + "6f7264657273" + "000000")]
    [Arguments("ffff" + "00000003")]
    [Arguments("")]
    public async Task DeserializeOffsetSync_RejectsMalformedKey(string keyHex)
    {
        await Assert.That(() => MirrorRecordSerializer.DeserializeOffsetSync(Convert.FromHexString(keyHex), Convert.FromHexString(OffsetSyncValueHex)))
            .Throws<MirrorRecordFormatException>();
    }

    [Test]
    public async Task DeserializeOffsetSync_RejectsShortValue()
    {
        await Assert.That(() => MirrorRecordSerializer.DeserializeOffsetSync(Convert.FromHexString(OffsetSyncKeyHex), Convert.FromHexString("0000000000000064")))
            .Throws<MirrorRecordFormatException>();
    }

    [Test]
    public async Task DeserializeCheckpoint_RejectsInvalidUtf8()
    {
        byte[] key = Convert.FromHexString("0001" + "ff" + "0001" + "61" + "00000000");

        await Assert.That(() => MirrorRecordSerializer.DeserializeCheckpoint(key, Convert.FromHexString(CheckpointValueHex)))
            .Throws<MirrorRecordFormatException>();
    }

    [Test]
    public async Task Serialize_RejectsStringsLongerThanTheFormatAllows()
    {
        var sync = new MirrorOffsetSync(new TopicPartition(new string('t', short.MaxValue + 1), 0), 0, 0);

        await Assert.That(() => MirrorRecordSerializer.SerializeOffsetSyncKey(sync)).Throws<ArgumentException>();
    }
}
