---
sidebar_position: 2
description: "Describe Kafka topics by name without creating missing topics."
---

# Describing topics by name

`DescribeTopicsAsync(IEnumerable<string>)` refreshes metadata for the named topics. That metadata
request follows the client's `AllowAutoTopicCreation` metadata setting, which defaults to `true`.

:::warning
On a broker with `auto.create.topics.enable=true`, Apache Kafka's default, and a principal allowed
to create topics, describing a missing topic creates it, with the broker's default partition count.
The broker creates it in the background, so a describe can still report the topic as
`UnknownTopicOrPartition` until creation finishes. Once it has, every check finds the topic: a
startup check of configured topics hides the missing topic, and a mistyped name becomes a new
topic. Pass
`AllowAutoTopicCreation = false`, as below, or turn the setting off where it is owned:
`WithAllowAutoTopicCreation(false)` on `AdminClientBuilder`, or, for an admin client from
`KafkaClient.CreateAdminClient()`, `WithAllowAutoCreateTopics(false)` on the `KafkaClientBuilder`.
:::

Pass `DescribeTopicsOptions` to choose per call. With `AllowAutoTopicCreation = false`, the broker
reports each problem topic in `TopicDescription.ErrorCode` and creates nothing, so a
describe-only principal can check topic declarations:

```csharp
using Dekaf;
using Dekaf.Admin;
using Dekaf.Protocol;

await using IAdminClient admin = Kafka.CreateAdminClient()
    .WithBootstrapServers("localhost:9092")
    .Build();

var descriptions = await admin.DescribeTopicsAsync(
    ["orders", "payments"],
    new DescribeTopicsOptions { AllowAutoTopicCreation = false });

foreach (var (name, description) in descriptions)
{
    switch (description.ErrorCode)
    {
        case ErrorCode.None:
            Console.WriteLine($"{name}: {description.Partitions.Count} partitions");
            break;
        case ErrorCode.UnknownTopicOrPartition:
            Console.WriteLine($"{name}: missing");
            break;
        case ErrorCode.InvalidTopicException:
            Console.WriteLine($"{name}: invalid name");
            break;
        default:
            Console.WriteLine($"{name}: {description.ErrorCode}");
            break;
    }
}
```

`AllowAutoTopicCreation = null`, the default, uses the client's metadata setting. Setting it to
`true` asks the broker to create missing topics; the broker still creates one only when its
`auto.create.topics.enable` is also true.

To change the client's metadata setting, call `WithAllowAutoTopicCreation(false)` on
`AdminClientBuilder`. Every name-based describe that does not pass its own preference then
leaves missing topics alone. `IAdminClientConfigurationInfo.AllowAutoTopicCreation` reports the
setting a built client uses. A builder from `KafkaClient.CreateAdminClient()` shares the
`KafkaClient`'s metadata, so it rejects this override.

The built-in and in-memory admin clients expose this overload through `ITopicDescriptionAdminClient`.
The `IAdminClient` extension method keeps the normal call shape. A custom admin client must implement
the capability interface, or the extension throws `NotSupportedException`. With
`AllowAutoTopicCreation = false`, `InMemoryAdminClient` throws `InvalidOperationException` for a
missing topic even when `InMemoryKafkaClusterOptions.AutoCreateTopics` is enabled, as it does for a
cluster with auto-creation turned off.
