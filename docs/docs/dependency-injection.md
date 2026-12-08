---
sidebar_position: 11
description: "Register Dekaf producers and consumers in the ASP.NET Core container, including multiple clients, global interceptors, appsettings binding, and NativeAOT."
---

# Dependency Injection

Dekaf plays nicely with ASP.NET Core's DI container. Here's how to wire it up.

DI registration owns each registered client for you. For manual wiring outside DI, prefer `Kafka.Connect(...)` when multiple clients should share a connection pool and memory budget.

## Installation

```bash
dotnet add package Dekaf.Extensions.DependencyInjection
```

## Basic Registration

Use `AddDekaf` to register producers and consumers:

```csharp
using Dekaf.Extensions.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDekaf(dekaf =>
{
    dekaf.AddProducer<string, string>(producer => producer
        .WithBootstrapServers(builder.Configuration["Kafka:BootstrapServers"]!)
        .WithLinger(TimeSpan.FromMilliseconds(5))
        .WithBatchSize(64 * 1024)
        .ForReliability());

    dekaf.AddConsumer<string, string>(consumer => consumer
        .WithBootstrapServers(builder.Configuration["Kafka:BootstrapServers"]!)
        .WithGroupId("my-service")
        .WithFetchMinBytes(1024));
});
```

## Resolving Configuration from DI

Producer, consumer, and admin client registrations provide overloads whose callbacks receive
`IServiceProvider`. Use them when configuration objects such as serializers, deserializers,
retry policies, or credentials are themselves registered services:

```csharp
builder.Services.AddSingleton<IKafkaSettings, KafkaSettings>();
builder.Services.AddSingleton<ISerializer<Order>, OrderSerializer>();

builder.Services.AddDekaf(dekaf =>
{
    dekaf.AddProducer<string, Order>((serviceProvider, producer) =>
    {
        var settings = serviceProvider.GetRequiredService<IKafkaSettings>();
        var serializer = serviceProvider.GetRequiredService<ISerializer<Order>>();

        producer
            .WithBootstrapServers(settings.BootstrapServers)
            .WithValueSerializer(serializer);
    });
});
```

Service-provider callbacks run once when their singleton client is first resolved. Existing
single-parameter callbacks continue to run immediately during registration. Because clients are
singletons, dependencies resolved by these callbacks should also be safe to retain for the
application lifetime.

## Full Builder Surface

The DI callback receives the same `ProducerBuilder<TKey,TValue>` and `ConsumerBuilder<TKey,TValue>` used by the non-DI API. Any option available during manual construction is available during registration too.

Before:

```csharp
builder.Services.AddDekaf(dekaf =>
{
    dekaf.AddProducer<string, string>(producer => producer
        .WithBootstrapServers("localhost:9092")
        .WithAcks(Acks.All));
});
```

After:

```csharp
using Dekaf.Compression;
using Dekaf.Compression.Lz4;

// Install Dekaf.Compression.Lz4 and register it before configuring clients.
CompressionCodecRegistry.Default.AddLz4();

var retryPolicy = new FixedDelayRetryPolicy
{
    Delay = TimeSpan.FromMilliseconds(100),
    MaxAttempts = 3
};

builder.Services.AddDekaf(dekaf =>
{
    dekaf.AddProducer<string, string>(producer => producer
        .WithBootstrapServers("localhost:9092")
        .WithLinger(TimeSpan.FromMilliseconds(5))
        .WithBatchSize(64 * 1024)
        .WithBufferMemory(256 * 1024 * 1024)
        .WithSaslScramSha512("user", "password")
        .WithRetryPolicy(retryPolicy)
        .ForHighThroughput());

    dekaf.AddConsumer<string, string>(consumer => consumer
        .WithBootstrapServers("localhost:9092")
        .WithGroupId("orders")
        .WithFetchMinBytes(1024)
        .WithFetchMaxBytes(50 * 1024 * 1024)
        .WithPrefetchPipelineDepth(4)
        .WithRetryPolicy(retryPolicy)
        .SubscribeTo("orders"));
});
```

## Using in Services

Inject the interfaces:

```csharp
public class OrderService
{
    private readonly IKafkaProducer<string, string> _producer;

    public OrderService(IKafkaProducer<string, string> producer)
    {
        _producer = producer;
    }

    public async Task PublishOrderAsync(Order order)
    {
        await _producer.ProduceAsync("orders", order.Id, JsonSerializer.Serialize(order));
    }
}
```

## Multiple Producers/Consumers

Register multiple producers or consumers with different type parameters normally:

```csharp
using Dekaf.Compression;
using Dekaf.Compression.Lz4;

// Install Dekaf.Compression.Lz4 and register it before configuring clients.
CompressionCodecRegistry.Default.AddLz4();

builder.Services.AddDekaf(dekaf =>
{
    dekaf.AddProducer<string, string>(producer => producer
        .WithBootstrapServers(config["Kafka:BootstrapServers"]!)
        .WithLinger(TimeSpan.FromMilliseconds(5))
        .ForReliability());

    dekaf.AddProducer<string, byte[]>(producer => producer
        .WithBootstrapServers(config["Kafka:BootstrapServers"]!)
        .WithBatchSize(128 * 1024)
        .ForHighThroughput());
});
```

If two clients use the same `<TKey, TValue>` pair, register them with service keys.

Before:

```csharp
builder.Services.AddDekaf(dekaf =>
{
    dekaf.AddProducer<string, string>(producer => producer
        .WithBootstrapServers(config["Kafka:Orders:BootstrapServers"]!)
        .WithClientId("orders-producer"));

    dekaf.AddProducer<string, string>(producer => producer
        .WithBootstrapServers(config["Kafka:Payments:BootstrapServers"]!)
        .WithClientId("payments-producer"));
});

public class OrderHandler(IKafkaProducer<string, string> producer)
{
    // Ambiguous: both registrations use the same service type.
}
```

After:

```csharp
using Microsoft.Extensions.DependencyInjection;

builder.Services.AddDekaf(dekaf =>
{
    dekaf.AddProducer<string, string>("orders", producer => producer
        .WithBootstrapServers(config["Kafka:Orders:BootstrapServers"]!)
        .WithClientId("orders-producer"));

    dekaf.AddProducer<string, string>("payments", producer => producer
        .WithBootstrapServers(config["Kafka:Payments:BootstrapServers"]!)
        .WithClientId("payments-producer"));

    dekaf.AddConsumer<string, string>("orders", consumer => consumer
        .WithBootstrapServers(config["Kafka:Orders:BootstrapServers"]!)
        .WithGroupId("orders-service"));
});

public class OrderHandler(
    [FromKeyedServices("orders")] IKafkaProducer<string, string> producer)
{
    // Receives the orders producer.
}

public class PaymentHandler(
    [FromKeyedServices("payments")] IKafkaProducer<string, string> producer)
{
    // Receives the payments producer.
}
```

The existing unkeyed overload remains the default-client registration. You can use one
unkeyed producer or consumer for the common case, then add keyed clients for additional
clusters, tenants, or workloads that share the same generic type.

Keyed clients also support configuration sections:

```csharp
builder.Services.AddDekaf(dekaf =>
{
    dekaf.AddProducer<string, Order>(
        "orders",
        builder.Configuration.GetSection("Kafka:Producers:Orders"),
        producer => producer.WithValueSerializer(new JsonSerializer<Order>()));

    dekaf.AddConsumer<string, Order>(
        "orders",
        builder.Configuration.GetSection("Kafka:Consumers:Orders"),
        consumer => consumer
            .WithValueDeserializer(new JsonSerializer<Order>())
            .SubscribeTo("orders"));
});
```

Admin clients accept the same service keys. Admin configuration sections also bind
`BootstrapControllers` for direct KRaft controller administration (KIP-919); set either
`BootstrapServers` or `BootstrapControllers`, not both:

```csharp
builder.Services.AddDekaf(dekaf =>
{
    dekaf.AddAdminClient("orders", admin => admin
        .WithBootstrapServers(config["Kafka:Orders:BootstrapServers"]!));

    dekaf.AddAdminClient("controllers", admin => admin
        .WithBootstrapControllers("controller-1:9093,controller-2:9093"));
});
```

## Global Interceptors

Register cross-cutting interceptors (tracing, metrics, audit logging) that apply to all producers or consumers automatically:

```csharp
builder.Services.AddDekaf(dekaf =>
{
    // Global interceptors apply to every producer/consumer
    dekaf.AddGlobalProducerInterceptor(typeof(TracingInterceptor<,>));
    dekaf.AddGlobalConsumerInterceptor(typeof(MetricsInterceptor<,>));

    dekaf.AddProducer<string, string>(producer => producer
        .WithBootstrapServers("localhost:9092"));

    dekaf.AddConsumer<string, string>(consumer => consumer
        .WithBootstrapServers("localhost:9092")
        .WithGroupId("my-service"));
});
```

Global interceptors execute before per-instance interceptors, in registration order. They are constructed via `ActivatorUtilities`, so their dependencies are resolved from the DI container.

Open generic interceptor types (e.g., `typeof(TracingInterceptor<,>)`) are automatically closed with the producer's or consumer's `TKey`/`TValue` type arguments. Concrete types that implement the interface for specific type combinations are also supported.

### Per-Instance Interceptors

You can also add interceptors to individual producers or consumers:

```csharp
builder.Services.AddDekaf(dekaf =>
{
    dekaf.AddGlobalProducerInterceptor(typeof(TracingInterceptor<,>));

    dekaf.AddProducer<string, string>(producer => producer
        .WithBootstrapServers("localhost:9092")
        .AddInterceptor(new AuditInterceptor()));  // Runs after global interceptors
});
```

## Background Consumer Service

For continuous consumption, subclass `KafkaConsumerService<TKey, TValue>` from `Dekaf.Extensions.Hosting` rather than hand-rolling a `BackgroundService` — see [Hosted Consumer Services](hosted-services.md) for the subclass shape, failure handling, and shutdown options. `AddConsumerService` registers the consumer and the hosted service in one call:

```csharp
builder.Services.AddDekaf(dekaf =>
{
    dekaf.AddConsumerService<OrderConsumerService, string, string>(consumer => consumer
        .WithBootstrapServers("localhost:9092")
        .WithGroupId("orders-service"));
});
```

## Configuration from appsettings.json

```json
{
  "Kafka": {
    "Producers": {
      "Orders": {
        "BootstrapServers": "broker1:9092,broker2:9092",
        "ClientId": "orders-producer",
        "Acks": "All",
        "LingerMs": 5,
        "CompressionType": "Lz4"
      }
    },
    "Consumers": {
      "Orders": {
        "BootstrapServers": [
          "broker1:9092",
          "broker2:9092"
        ],
        "ClientId": "orders-consumer",
        "GroupId": "orders",
        "AutoOffsetReset": "Earliest",
        "FetchMinBytes": 1024
      }
    },
    "Admin": {
      "BootstrapServers": "broker1:9092,broker2:9092",
      "ClientId": "orders-admin"
    }
  }
}
```

```csharp
builder.Services.AddDekaf(dekaf =>
{
    var kafka = builder.Configuration.GetSection("Kafka");

    dekaf.AddProducer<string, Order>(
        kafka.GetSection("Producers:Orders"),
        producer => producer.WithValueSerializer(new JsonSerializer<Order>()));

    dekaf.AddConsumer<string, Order>(
        kafka.GetSection("Consumers:Orders"),
        consumer => consumer
            .WithValueDeserializer(new JsonSerializer<Order>())
            .SubscribeTo("orders"));

    dekaf.AddAdminClient(kafka.GetSection("Admin"));
});
```

The section keys match `ProducerOptions`, `ConsumerOptions`, and `AdminClientOptions` property names. Configuration is applied first; the optional fluent callback runs after binding, so it can override values or attach objects that cannot be represented in JSON, such as serializers, deserializers, interceptors, retry policies, and rebalance listeners.

The `Proxy` key is a URI string for all client types, including share consumers. See [SOCKS5 proxy](./configuration/proxy.md#configuration-binding).

## NativeAOT Registration

NativeAOT apps should avoid the `IConfiguration` overloads because `Microsoft.Extensions.Configuration.Binder` uses dynamic binding for complex option graphs. Use fluent configuration or typed options instead:

```csharp
builder.Services.AddDekaf(dekaf =>
{
    dekaf.AddProducer<string, Order>(
        new ProducerOptions
        {
            BootstrapServers = ["broker1:9092", "broker2:9092"],
            ClientId = "orders-producer"
        },
        producer => producer.WithValueSerializer(new JsonSerializer<Order>()));

    dekaf.AddConsumer<string, Order>(
        new ConsumerOptions
        {
            BootstrapServers = ["broker1:9092", "broker2:9092"],
            ClientId = "orders-consumer",
            GroupId = "orders"
        },
        consumer => consumer
            .WithValueDeserializer(new JsonSerializer<Order>())
            .SubscribeTo("orders"));

    dekaf.AddAdminClient(
        new AdminClientOptions
        {
            BootstrapServers = ["broker1:9092", "broker2:9092"],
            ClientId = "orders-admin"
        });
});
```

Type-based global interceptors support open generic registrations, but they rely on dynamic activation. NativeAOT apps should register closed interceptor factories or instances for each producer/consumer key and value pair:

```csharp
builder.Services.AddDekaf(dekaf =>
{
    dekaf.AddGlobalProducerInterceptor<string, Order>(serviceProvider =>
        serviceProvider.GetRequiredService<OrderProducerInterceptor>());

    dekaf.AddGlobalConsumerInterceptor<string, Order>(
        new OrderConsumerInterceptor());
});
```

## Lifetime Management

Both producers and consumers are registered as singletons. This is intentional—they're expensive to create and meant to be reused. They'll be disposed automatically when your app shuts down.

A producer is thread-safe, so any number of services can share it. A consumer supports one read at a time, and calls such as `Seek`, `Assign` and `CommitAsync()` are not safe while a read is pending. Let one service own each consumer, and see [Using a Consumer from Several Threads](consumer/basics.md#using-a-consumer-from-several-threads) before you call it from anywhere else.

Hosted consumer services are singletons too, so scoped services like a `DbContext` can't be constructor-injected into them — see [Lifetime and Scoped Dependencies](hosted-services.md#lifetime-and-scoped-dependencies) for the scope-per-message pattern.

Hosted consumer services should use the async disposal path provided by the generic host. `KafkaConsumerService<TKey, TValue>` implements `IAsyncDisposable`, so shutdown can flush and dispose its consumer and optional dead-letter producer without blocking a thread.

Before:

```csharp
service.Dispose(); // synchronous fallback; blocks while cleanup completes
```

After:

```csharp
await service.DisposeAsync(); // awaits consumer and DLQ producer disposal
```

When the service is registered with `AddHostedService`, the host calls the async path during normal shutdown.

## Complete Example

```csharp
// Program.cs
var builder = WebApplication.CreateBuilder(args);

var kafkaConfig = builder.Configuration.GetSection("Kafka");

builder.Services.AddDekaf(dekaf =>
{
    // Register producer
    dekaf.AddProducer<string, Order>(producer => producer
        .WithBootstrapServers(kafkaConfig["BootstrapServers"]!)
        .WithValueSerializer(new JsonSerializer<Order>())
        .ForReliability());

    // Register consumer + background service
    dekaf.AddConsumerService<OrderProcessorService, string, Order>(consumer => consumer
        .WithBootstrapServers(kafkaConfig["BootstrapServers"]!)
        .WithGroupId(kafkaConfig["GroupId"]!)
        .WithValueDeserializer(new JsonSerializer<Order>()));
});

var app = builder.Build();
app.MapControllers();
app.Run();

// OrderController.cs
[ApiController]
[Route("api/[controller]")]
public class OrdersController : ControllerBase
{
    private readonly IKafkaProducer<string, Order> _producer;

    public OrdersController(IKafkaProducer<string, Order> producer)
    {
        _producer = producer;
    }

    [HttpPost]
    public async Task<IActionResult> CreateOrder(Order order)
    {
        await _producer.ProduceAsync("orders", order.Id, order);
        return Accepted();
    }
}

// OrderProcessorService.cs
public sealed class OrderProcessorService : KafkaConsumerService<string, Order>
{
    private readonly IOrderRepository _repository;

    public OrderProcessorService(
        IKafkaConsumer<string, Order> consumer,
        ILogger<OrderProcessorService> logger,
        IOrderRepository repository)
        : base(consumer, logger)
    {
        _repository = repository;
    }

    protected override IEnumerable<string> Topics => ["orders"];

    protected override async ValueTask ProcessAsync(
        ConsumeResult<string, Order> result, CancellationToken cancellationToken)
    {
        await _repository.SaveAsync(result.Value);
    }
}
```

## Share Consumer Registration

`AddShareConsumer<TKey, TValue>` registers `IKafkaShareConsumer<TKey, TValue>` as a singleton and
includes it in automatic client initialization. It accepts fluent callbacks, callbacks receiving
`IServiceProvider`, typed `ShareConsumerOptions`, and `IConfiguration`. Each form has an overload
with an `object serviceKey` and optional `DeadLetterQueueBuilder` configuration. Direct registrations
preserve the share consumer's default implicit acknowledgement mode.

```csharp
services.AddDekaf(dekaf => dekaf
    .AddShareConsumer<string, string>("orders", (provider, consumer) => consumer
        .WithBootstrapServers(provider.GetRequiredService<KafkaSettings>().BootstrapServers)
        .WithGroupId("order-workers")
        .WithAcknowledgementMode(ShareAcknowledgementMode.Explicit))
    .AddShareConsumer<string, string>("audit", new ShareConsumerOptions
    {
        BootstrapServers = ["localhost:9092"],
        GroupId = "order-audit",
        AcknowledgementMode = ShareAcknowledgementMode.Explicit
    }));

await using var provider = services.BuildServiceProvider();
var consumer = provider.GetRequiredKeyedService<IKafkaShareConsumer<string, string>>("orders");
```

Configuration sections bind only the keys they contain, using `ShareConsumerOptions` property
names. Combine a section with an `IServiceProvider` callback to resolve deserializers or other
application services; the section is applied first, so the callback can override bound values:

```csharp
services.AddDekaf(dekaf => dekaf
    .AddShareConsumerFromConfiguration<string, Order>(
        "orders",
        configuration.GetSection("Kafka:ShareConsumers:Orders"),
        (provider, consumer) => consumer
            .WithValueDeserializer(provider.GetRequiredService<OrderSerializer>())
            .SubscribeTo("orders")));
```

Use `AddShareConsumerService<TService, TKey, TValue>` from `Dekaf.Extensions.Hosting` to start a
polling loop. It injects the registration's own consumer and optional DLQ options without keyed
constructor attributes. Repeated service classes with distinct keys all start; duplicate class/key
pairs are rejected before modifying existing registrations. Share DLQ options use a separate key
namespace from ordinary consumers, even when both use the same service key. The helper forwards
options automatically; it does not register an unkeyed `DeadLetterOptions` that could leak into
another service.

DI keys distinguish local service instances. Kafka share group IDs determine which workers compete
and which consume independently. See [hosted share consumers](hosted-services.md#hosted-share-consumers)
for minimal and repeated-service examples, delivery semantics, acquisition renewal, shutdown, and
scoped dependency guidance. Do not concurrently use an injected share consumer from application code
while its hosted service owns it.

Typed options and fluent overloads preserve static configuration for trimming/NativeAOT. Configuration
binding overloads carry the same `RequiresDynamicCode` and `RequiresUnreferencedCode` annotations as
other Dekaf registrations. Hosted service type parameters preserve public constructors for activation.
