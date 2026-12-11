using Amazon;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Amazon.Runtime.Internal;

namespace Dekaf.Tests.Unit.Outbox;

/// <summary>
/// A DynamoDB client that answers each request type with a handler the test registers, and is
/// safe to call from several threads at once.
/// </summary>
/// <remarks>
/// <para>
/// The store sends gap probes, per-bucket reads and lease writes concurrently. An NSubstitute
/// substitute invoked from several threads at once can answer a call with an auto value
/// instead of the configured callback, so a test that counts or numbers concurrent calls
/// loses one now and then. Handlers here are plain delegates: every call reaches one.
/// </para>
/// <para>
/// Not a <see cref="System.Reflection.DispatchProxy"/> over <see cref="IAmazonDynamoDB"/>:
/// the interface has static abstract members, which the proxy generator cannot implement.
/// Register every handler before the first call. Handlers cover the operations overridden
/// here; any other request, or one without a handler, fails in the SDK pipeline before
/// anything is sent.
/// </para>
/// </remarks>
internal sealed class HandlerDynamoDbClient()
    : AmazonDynamoDBClient(new BasicAWSCredentials("test", "test"), new AmazonDynamoDBConfig { RegionEndpoint = RegionEndpoint.USEast1 })
{
    private readonly Dictionary<Type, Delegate> _handlers = [];

    public HandlerDynamoDbClient On<TRequest, TResponse>(Func<TRequest, TResponse> handler)
        where TRequest : AmazonWebServiceRequest
    {
        return On<TRequest, TResponse>((request, _) => Task.FromResult(handler(request)));
    }

    public HandlerDynamoDbClient On<TRequest, TResponse>(Func<TRequest, CancellationToken, Task<TResponse>> handler)
        where TRequest : AmazonWebServiceRequest
    {
        _handlers[typeof(TRequest)] = handler;
        return this;
    }

    public override Task<QueryResponse> QueryAsync(QueryRequest request, CancellationToken cancellationToken = default)
    {
        return Handle<QueryRequest, QueryResponse>(request, cancellationToken)
            ?? base.QueryAsync(request, cancellationToken);
    }

    public override Task<PutItemResponse> PutItemAsync(PutItemRequest request, CancellationToken cancellationToken = default)
    {
        return Handle<PutItemRequest, PutItemResponse>(request, cancellationToken)
            ?? base.PutItemAsync(request, cancellationToken);
    }

    public override Task<UpdateItemResponse> UpdateItemAsync(UpdateItemRequest request, CancellationToken cancellationToken = default)
    {
        return Handle<UpdateItemRequest, UpdateItemResponse>(request, cancellationToken)
            ?? base.UpdateItemAsync(request, cancellationToken);
    }

    public override Task<BatchWriteItemResponse> BatchWriteItemAsync(
        BatchWriteItemRequest request, CancellationToken cancellationToken = default)
    {
        return Handle<BatchWriteItemRequest, BatchWriteItemResponse>(request, cancellationToken)
            ?? base.BatchWriteItemAsync(request, cancellationToken);
    }

    protected override void CustomizeRuntimePipeline(RuntimePipeline pipeline)
    {
        base.CustomizeRuntimePipeline(pipeline);
        pipeline.AddHandler(new UnhandledRequest());
    }

    private Task<TResponse>? Handle<TRequest, TResponse>(TRequest request, CancellationToken cancellationToken)
    {
        return _handlers.TryGetValue(typeof(TRequest), out Delegate? handler)
            ? ((Func<TRequest, CancellationToken, Task<TResponse>>)handler)(request, cancellationToken)
            : null;
    }

    /// <summary>The outermost pipeline handler: a request that gets this far had no handler.</summary>
    private sealed class UnhandledRequest : PipelineHandler
    {
        public override Task<T> InvokeAsync<T>(IExecutionContext executionContext)
        {
            throw new NotSupportedException(
                $"The test registered no handler for {executionContext.RequestContext.OriginalRequest.GetType().Name}.");
        }
    }
}
