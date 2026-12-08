namespace Dekaf.Errors;

/// <summary>
/// Implemented by exceptions a deserializer can throw for a reason other than the record's bytes,
/// for example a schema registry that does not answer. Such a record may be readable later.
/// </summary>
internal interface IRecordIndependentFailure
{
    /// <summary>
    /// False when the record caused the failure. Null when the exception cannot tell, so its inner exception decides.
    /// </summary>
    bool? IsRecordIndependent
    {
        get;
    }

    /// <summary>
    /// Whether the failure may heal without operator action, so reading the record again can succeed.
    /// Null when the exception cannot tell, so its inner exception decides.
    /// </summary>
    bool? IsTransient
    {
        get;
    }
}
