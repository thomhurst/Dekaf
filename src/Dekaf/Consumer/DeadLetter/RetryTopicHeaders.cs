using System.Globalization;
using Dekaf.Serialization;

namespace Dekaf.Consumer.DeadLetter;

/// <summary>
/// Builds and reads retry-topic metadata headers.
/// </summary>
public static class RetryTopicHeaders
{
    /// <summary>Header key for the original source topic.</summary>
    public const string SourceTopicKey = "retry.source.topic";
    /// <summary>Header key for the original source partition.</summary>
    public const string SourcePartitionKey = "retry.source.partition";
    /// <summary>Header key for the original source offset.</summary>
    public const string SourceOffsetKey = "retry.source.offset";
    /// <summary>Header key for the cumulative processing failure count.</summary>
    public const string FailureCountKey = "retry.failure.count";
    /// <summary>Header key for the retry delay in milliseconds.</summary>
    public const string DelayMsKey = "retry.delay.ms";
    /// <summary>Header key for the UTC due timestamp as Unix milliseconds.</summary>
    public const string DueTimestampMsKey = "retry.due.timestamp.ms";

    /// <summary>
    /// Builds retry-topic headers while preserving non-retry headers from the consumed record.
    /// </summary>
    public static Headers Build<TKey, TValue>(
        ConsumeResult<TKey, TValue> result,
        int failureCount,
        TimeSpan delay,
        DateTimeOffset dueAt)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(failureCount);
        RetryTopicOptions.ValidateDelay(delay);

        // Hoisted: each Headers access on the readonly struct constructs a new lazy wrapper.
        IReadOnlyList<Header> originalHeaders = result.Headers;
        string sourceTopic = GetSourceTopic(originalHeaders) ?? result.Topic;
        int sourcePartition = GetSourcePartition(originalHeaders) ?? result.Partition;
        long sourceOffset = GetSourceOffset(originalHeaders) ?? result.Offset;
        var headers = new Headers(originalHeaders.Count + 6);

        foreach (Header header in originalHeaders)
        {
            if (!IsRetryHeader(header.Key))
            {
                headers.Add(header);
            }
        }

        headers.Add(SourceTopicKey, sourceTopic);
        headers.Add(SourcePartitionKey, DeadLetterHeaderFormatting.FormatInt(sourcePartition));
        headers.Add(SourceOffsetKey, DeadLetterHeaderFormatting.FormatLong(sourceOffset));
        headers.Add(FailureCountKey, DeadLetterHeaderFormatting.FormatInt(failureCount));
        headers.Add(DelayMsKey, DeadLetterHeaderFormatting.FormatLong(delay.Ticks / TimeSpan.TicksPerMillisecond));
        headers.Add(DueTimestampMsKey, DeadLetterHeaderFormatting.FormatLong(dueAt.ToUnixTimeMilliseconds()));
        return headers;
    }

    /// <summary>
    /// Gets the cumulative processing failure count from retry headers, or zero when absent.
    /// </summary>
    public static int GetFailureCount(IReadOnlyList<Header>? headers)
    {
        return TryGetInt(headers, FailureCountKey, out int value) && value > 0 ? value : 0;
    }

    /// <summary>
    /// Gets the retry due timestamp from retry headers.
    /// </summary>
    /// <returns>False when the header is missing, malformed, or outside the DateTimeOffset range.</returns>
    public static bool TryGetDueAt(IReadOnlyList<Header>? headers, out DateTimeOffset dueAt)
    {
        if (TryGetLong(headers, DueTimestampMsKey, out long timestampMs)
            && timestampMs is >= -62135596800000L and <= 253402300799999L)
        {
            dueAt = DateTimeOffset.FromUnixTimeMilliseconds(timestampMs);
            return true;
        }

        dueAt = default;
        return false;
    }

    /// <summary>
    /// Gets the original source topic from retry headers.
    /// </summary>
    public static string? GetSourceTopic(IReadOnlyList<Header>? headers)
    {
        return GetHeaderValue(headers, SourceTopicKey);
    }

    /// <summary>
    /// Gets the original source partition from retry headers.
    /// </summary>
    public static int? GetSourcePartition(IReadOnlyList<Header>? headers)
    {
        return TryGetInt(headers, SourcePartitionKey, out int value) ? value : null;
    }

    /// <summary>
    /// Gets the original source offset from retry headers.
    /// </summary>
    public static long? GetSourceOffset(IReadOnlyList<Header>? headers)
    {
        return TryGetLong(headers, SourceOffsetKey, out long value) ? value : null;
    }

    private static bool IsRetryHeader(string key)
    {
        return key is SourceTopicKey or SourcePartitionKey or SourceOffsetKey or FailureCountKey or DelayMsKey or DueTimestampMsKey;
    }

    private static string? GetHeaderValue(IReadOnlyList<Header>? headers, string key)
    {
        if (headers is null)
        {
            return null;
        }

        for (int i = 0; i < headers.Count; i++)
        {
            Header header = headers[i];
            if (header.Key == key)
            {
                return header.GetValueAsString();
            }
        }

        return null;
    }

    private static bool TryGetInt(IReadOnlyList<Header>? headers, string key, out int value)
    {
        return int.TryParse(GetHeaderValue(headers, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryGetLong(IReadOnlyList<Header>? headers, string key, out long value)
    {
        return long.TryParse(GetHeaderValue(headers, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }
}
