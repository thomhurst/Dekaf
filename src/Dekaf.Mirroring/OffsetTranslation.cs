namespace Dekaf.Mirroring;

/// <summary>
/// How a source offset was translated to the target cluster.
/// </summary>
public enum OffsetTranslationStatus
{
    /// <summary>
    /// No offset sync exists for the source partition, so the offset cannot be translated. The
    /// partition is not replicated, MirrorMaker 2 has not replicated a record of it yet, or the
    /// offset-syncs topic belongs to another replication flow.
    /// </summary>
    NoSync,

    /// <summary>
    /// The offset is older than the oldest offset sync that is still known for the partition, so it
    /// cannot be translated. MirrorMaker 2 compacts its offset-syncs topic, so only recent offsets
    /// can be translated; start such a partition by its reset policy instead.
    /// </summary>
    BeforeOldestSync,

    /// <summary>
    /// An offset sync exists for exactly this offset, so the translation is exact.
    /// </summary>
    Exact,

    /// <summary>
    /// The offset is after the nearest preceding offset sync. The translation is one past that
    /// sync's target offset: never after the true position, so a consumer that resumes there skips
    /// no record but can receive again records that it already processed on the source cluster.
    /// </summary>
    AfterSync
}

/// <summary>
/// The result of translating a source-cluster offset to the target cluster.
/// </summary>
/// <param name="Status">How the offset was translated.</param>
/// <param name="DownstreamOffset">
/// The offset on the target cluster, or <c>-1</c> when <see cref="IsTranslated"/> is <see langword="false"/>.
/// </param>
/// <param name="Sync">
/// The offset sync the translation used: the nearest preceding one, or for
/// <see cref="OffsetTranslationStatus.BeforeOldestSync"/> the oldest one known. <see langword="null"/>
/// for <see cref="OffsetTranslationStatus.NoSync"/>.
/// </param>
public readonly record struct OffsetTranslation(OffsetTranslationStatus Status, long DownstreamOffset, MirrorOffsetSync? Sync)
{
    /// <summary>
    /// Gets whether the offset was translated.
    /// </summary>
    public bool IsTranslated => Status is OffsetTranslationStatus.Exact or OffsetTranslationStatus.AfterSync;
}
