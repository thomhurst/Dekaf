using System.Reflection;

namespace Dekaf.Tests.Unit.Admin;

/// <summary>
/// Expires an admin call's own deadline from inside a mocked request, so a test reaches the
/// stage it asserts on before the deadline fires. A short real-time <c>TimeoutMs</c> races
/// request setup instead: under load it can expire before the stage is entered.
/// </summary>
internal static class AdminDeadline
{
    private static readonly FieldInfo s_source = typeof(CancellationToken).GetField("_source", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(nameof(CancellationToken), "_source");

    private static readonly FieldInfo s_timer = typeof(CancellationTokenSource).GetField("_timer", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(nameof(CancellationTokenSource), "_timer");

    /// <summary>
    /// Cancels the source behind <paramref name="token"/>: the deadline source an admin call
    /// links to its caller's token and passes to the request. The caller's token stays
    /// uncancelled, so the call sees an expired deadline, not a caller cancellation.
    /// </summary>
    public static void Expire(CancellationToken token)
    {
        ((CancellationTokenSource)s_source.GetValue(token)!).Cancel();
    }

    /// <summary>
    /// Cancels the nearest source with a running timer, starting at <paramref name="token"/> and
    /// following the tokens it is linked to. Client initialization passes on a token linked to
    /// the call's deadline, and cancelling that token would leave the call itself running.
    /// Throws when no timer bounds the token, so a call that lost its deadline fails the test.
    /// </summary>
    public static void ExpireTimer(CancellationToken token)
    {
        while (s_source.GetValue(token) is CancellationTokenSource source)
        {
            if (s_timer.GetValue(source) is not null)
            {
                source.Cancel();
                return;
            }

            // The deadline is the first token a source is linked to; a second is client disposal.
            FieldInfo? link = source.GetType().GetField("_reg1", BindingFlags.Instance | BindingFlags.NonPublic);
            token = link is null ? default : ((CancellationTokenRegistration)link.GetValue(source)!).Token;
        }

        throw new InvalidOperationException("No running deadline timer bounds the token.");
    }
}
