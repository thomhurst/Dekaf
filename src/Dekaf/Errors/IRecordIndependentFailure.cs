namespace Dekaf.Errors;

/// <summary>
/// Implemented by exceptions a deserializer can throw for a reason other than the record's bytes,
/// for example a schema registry that does not answer. Such a record may be readable later.
/// </summary>
internal interface IRecordIndependentFailure
{
    bool IsRecordIndependent
    {
        get;
    }
}
