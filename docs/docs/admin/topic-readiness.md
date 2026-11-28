---
sidebar_position: 15
description: "Wait until existing Kafka topics are visible with partition leaders, without creating them."
---

# Topic readiness

`CreateTopicsAsync` returns only after the created topics appear in metadata with a leader for every partition. A client that loses a concurrent create receives `TopicAlreadyExists` instead, and the winner's topic may not be visible to it yet. `WaitForTopicsAsync` waits for existing topics in the same way, without creating anything.

```csharp
await using var admin = Kafka.CreateAdminClient()
    .WithBootstrapServers("localhost:9092")
    .Build();

try
{
    await admin.CreateTopicsAsync([new NewTopic { Name = "orders", NumPartitions = 3 }]);
}
catch (KafkaException error) when (error.ErrorCode == ErrorCode.TopicAlreadyExists)
{
    // Another instance created the topic; wait until it is usable before inspecting it.
    await admin.WaitForTopicsAsync(["orders"], new WaitForTopicsOptions { TimeoutMs = 30_000 });
}

var description = (await admin.DescribeTopicsAsync(["orders"]))["orders"];
```

The wait refreshes topic metadata with broker auto-creation disabled, so it never creates a missing topic. It keeps polling, with the client's `RetryBackoffMs` and `RetryBackoffMaxMs` backoff, while a topic is missing, a partition has no leader, or a broker is temporarily unreachable. A non-retriable topic error, such as `TopicAuthorizationFailed`, ends the wait immediately.

When `WaitForTopicsOptions.TimeoutMs` (default 30 seconds) passes first, the call throws `KafkaTimeoutException` whose inner exception names the topic or partition that was not ready. Zero is an already-expired deadline. Cancelling the token stops the wait with `OperationCanceledException`. Duplicate names are waited for once, and an empty sequence returns immediately. Like `CreateTopicsAsync`, the wait needs broker bootstrap servers; a client built with controller bootstrap endpoints rejects it with `UnsupportedEndpointType`.

The built-in and in-memory admin clients expose this operation through `ITopicReadinessAdminClient`. The `IAdminClient` extension method preserves the normal call shape; custom admin-client implementations must implement the capability interface to support it.
