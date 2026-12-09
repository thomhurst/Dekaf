namespace Dekaf.Testing;

/// <summary>
/// The identity an offset commit uses, which decides whether the group accepts it.
/// </summary>
internal readonly record struct OffsetCommitter
{
    private OffsetCommitter(OffsetCommitterKind kind, string? memberId = null, long registrationId = 0)
    {
        Kind = kind;
        MemberId = memberId;
        RegistrationId = registrationId;
    }

    /// <summary>The group accepts the commit without a membership check.</summary>
    public static OffsetCommitter Unchecked => default;

    /// <summary>The group accepts the commit only while it has no members.</summary>
    public static OffsetCommitter NonMember => new(OffsetCommitterKind.NonMember);

    public OffsetCommitterKind Kind
    {
        get;
    }

    public string? MemberId
    {
        get;
    }

    public long RegistrationId
    {
        get;
    }

    /// <summary>The group accepts the commit only while it still has this member.</summary>
    public static OffsetCommitter Member(string memberId, long registrationId)
    {
        return new OffsetCommitter(OffsetCommitterKind.Member, memberId, registrationId);
    }
}

internal enum OffsetCommitterKind
{
    Unchecked,
    Member,
    NonMember
}
