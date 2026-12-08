namespace Dekaf.Retry;

/// <summary>
/// Gives a hosted consumer service the retry policy that was set on the consumer's builder.
/// The consumer itself does not use the policy.
/// </summary>
internal interface IProcessingRetryPolicySource
{
    IRetryPolicy? RetryPolicy
    {
        get;
    }
}
