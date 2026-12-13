using System.Globalization;

namespace Dekaf.Consumer.DeadLetter;

/// <summary>
/// Configuration for tiered retry topics used before dead-lettering.
/// </summary>
public sealed class RetryTopicOptions
{
    /// <summary>
    /// Ordered retry delays. Attempt 1 uses the first delay, attempt 2 uses the second delay, and so on.
    /// Each delay must be a positive number of whole milliseconds to match the retry header precision.
    /// </summary>
    public IReadOnlyList<TimeSpan> Delays
    {
        get; init;
    } = [];

    /// <summary>
    /// Suffix format appended to the source topic. The <c>{0}</c> placeholder receives a compact delay label.
    /// Default: <c>-retry-{0}</c>, e.g. <c>orders-retry-5s</c>.
    /// </summary>
    public string TopicSuffixFormat
    {
        get; init;
    } = "-retry-{0}";

    /// <summary>
    /// Whether at least one retry tier is configured.
    /// </summary>
    public bool IsEnabled => Delays.Count > 0;

    /// <summary>
    /// Gets the retry topic for a specific delay tier.
    /// </summary>
    /// <param name="sourceTopic">The source topic name.</param>
    /// <param name="delay">A positive delay in whole milliseconds.</param>
    public string GetRetryTopic(string sourceTopic, TimeSpan delay)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceTopic);
        ValidateDelay(delay);
        return sourceTopic + FormatTopicSuffix(TopicSuffixFormat, FormatDelayLabel(delay));
    }

    /// <summary>
    /// Gets all retry topic names for the supplied source topic.
    /// </summary>
    public IEnumerable<string> GetRetryTopics(string sourceTopic)
    {
        foreach (TimeSpan delay in Delays)
        {
            yield return GetRetryTopic(sourceTopic, delay);
        }
    }

    /// <summary>
    /// Gets the retry topic and delay for a 1-based failure count.
    /// </summary>
    internal bool TryGetRetryTopic(string sourceTopic, int failureCount, out string retryTopic, out TimeSpan delay)
    {
        if (failureCount <= 0 || failureCount > Delays.Count)
        {
            retryTopic = string.Empty;
            delay = default;
            return false;
        }

        delay = Delays[failureCount - 1];
        retryTopic = GetRetryTopic(sourceTopic, delay);
        return true;
    }

    internal static void ValidateDelay(TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(delay), delay, "Retry topic delays must be greater than zero.");
        }

        if (delay.Ticks < TimeSpan.TicksPerMillisecond)
        {
            throw new ArgumentOutOfRangeException(nameof(delay), delay, "Retry topic delays must be at least one millisecond.");
        }

        if (delay.Ticks % TimeSpan.TicksPerMillisecond != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(delay), delay, "Retry topic delays must use whole milliseconds.");
        }
    }

    internal static void ValidateTopicSuffixFormat(string suffixFormat)
    {
        // Exercise the same one-argument formatter used when resolving a tier.
        _ = FormatTopicSuffix(suffixFormat, "5s");
    }

    private static string FormatTopicSuffix(string suffixFormat, string delayLabel)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(suffixFormat);

        if (!ContainsDelayPlaceholder(suffixFormat))
        {
            throw new ArgumentException("Retry topic suffix format must contain an unescaped {0} delay placeholder.", nameof(suffixFormat));
        }

        try
        {
            return string.Format(CultureInfo.InvariantCulture, suffixFormat, delayLabel);
        }
        catch (FormatException ex)
        {
            throw new ArgumentException(
                "Retry topic suffix format must be a valid composite format with only the {0} delay argument.",
                nameof(suffixFormat), ex);
        }
    }

    private static bool ContainsDelayPlaceholder(string format)
    {
        for (int i = 0; i < format.Length - 2; i++)
        {
            if (format[i] != '{')
            {
                continue;
            }

            if (format[i + 1] == '{')
            {
                // A doubled opening brace starts a literal, even in {{0}}.
                i++;
            }
            else if (format[i + 1] == '0' && format[i + 2] == '}')
            {
                return true;
            }
        }

        return false;
    }

    private static string FormatDelayLabel(TimeSpan delay)
    {
        if (delay.Ticks % TimeSpan.TicksPerDay == 0)
        {
            return $"{delay.Ticks / TimeSpan.TicksPerDay}d";
        }

        if (delay.Ticks % TimeSpan.TicksPerHour == 0)
        {
            return $"{delay.Ticks / TimeSpan.TicksPerHour}h";
        }

        if (delay.Ticks % TimeSpan.TicksPerMinute == 0)
        {
            return $"{delay.Ticks / TimeSpan.TicksPerMinute}m";
        }

        if (delay.Ticks % TimeSpan.TicksPerSecond == 0)
        {
            return $"{delay.Ticks / TimeSpan.TicksPerSecond}s";
        }

        return $"{delay.Ticks / TimeSpan.TicksPerMillisecond}ms";
    }
}
