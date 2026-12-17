using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Serialization;

public class HeadersTests
{
    #region Constructor Tests

    [Test]
    public async Task Constructor_Default_CreatesEmptyCollection()
    {
        var headers = new Headers();
        await Assert.That(headers.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Constructor_WithCapacity_CreatesEmptyCollection()
    {
        var headers = new Headers(10);
        await Assert.That(headers.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Constructor_FromCollection_CopiesHeaders()
    {
        Header[] source = new[] { new Header("key1", "value1"u8.ToArray()), new Header("key2", "value2"u8.ToArray()) };
        var headers = new Headers(source);
        await Assert.That(headers.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Constructor_FromCollection_IndexesLastSchemaIdentity()
    {
        var headers = new Headers([
            new Header("__value_schema_id", "first"u8.ToArray()),
            new Header("noise", ReadOnlyMemory<byte>.Empty),
            new Header("__value_schema_id", "last"u8.ToArray())
        ]);

        bool found = headers.TryGetLastSchemaIdentity(SerializationComponent.Value, out Header header);

        await Assert.That(found).IsTrue();
        await Assert.That(header.GetValueAsString()).IsEqualTo("last");
    }

    #endregion

    #region Factory Tests

    [Test]
    public async Task Create_ReturnsEmptyHeaders()
    {
        var headers = Headers.Create();
        await Assert.That(headers.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Create_WithKeyAndStringValue_ReturnsHeadersWithOneItem()
    {
        var headers = Headers.Create("key", "value");
        await Assert.That(headers.Count).IsEqualTo(1);
        await Assert.That(headers[0].Key).IsEqualTo("key");
        await Assert.That(headers[0].GetValueAsString()).IsEqualTo("value");
    }

    [Test]
    public async Task Create_WithKeyAndByteArrayValue_ReturnsHeadersWithOneItem()
    {
        byte[] value = "value"u8.ToArray();
        var headers = Headers.Create("key", value);
        await Assert.That(headers.Count).IsEqualTo(1);
        await Assert.That(headers[0].Key).IsEqualTo("key");
    }

    [Test]
    public async Task Create_WithNullByteArray_ReturnsHeadersWithNullValue()
    {
        var headers = Headers.Create("key", (byte[]?)null);
        await Assert.That(headers.Count).IsEqualTo(1);
        await Assert.That(headers[0].IsValueNull).IsTrue();
    }

    #endregion

    #region Count and Indexer Tests

    [Test]
    public async Task Count_ReflectsAddedHeaders()
    {
        var headers = new Headers();
        headers.Add("key1", "value1");
        headers.Add("key2", "value2");
        headers.Add("key3", "value3");
        await Assert.That(headers.Count).IsEqualTo(3);
    }

    [Arguments(null)]
    [Arguments("vendor=value")]
    [Test]
    public async Task CountWithoutDeferredTraceContext_ExcludesTracingHeaders(string? traceState)
    {
        var headers = Headers.Create("caller", "value");
        headers.AddDeferredTraceContext(new object(), traceState);

        await Assert.That(headers.Count).IsEqualTo(traceState is null ? 2 : 3);
        await Assert.That(headers.CountWithoutDeferredTraceContext).IsEqualTo(1);
    }

    [Test]
    public async Task TryGetLastSchemaIdentity_DuplicateHeaders_ReturnsLastPerComponent()
    {
        Headers headers = new Headers()
            .Add("__key_schema_id", "old-key")
            .Add("__value_schema_id", "value")
            .Add("__key_schema_id", "new-key");

        bool foundKey = headers.TryGetLastSchemaIdentity(SerializationComponent.Key, out Header keyHeader);
        bool foundValue = headers.TryGetLastSchemaIdentity(SerializationComponent.Value, out Header valueHeader);

        await Assert.That(foundKey).IsTrue();
        await Assert.That(keyHeader.GetValueAsString()).IsEqualTo("new-key");
        await Assert.That(foundValue).IsTrue();
        await Assert.That(valueHeader.GetValueAsString()).IsEqualTo("value");
    }

    [Test]
    public async Task TryGetLastSchemaIdentity_AfterOrdinaryRemoval_PreservesShiftedIndex()
    {
        Headers headers = new Headers()
            .Add("noise", "value")
            .Add("__value_schema_id", "identity");

        headers.Remove("noise");

        bool found = headers.TryGetLastSchemaIdentity(SerializationComponent.Value, out Header header);
        await Assert.That(found).IsTrue();
        await Assert.That(header.GetValueAsString()).IsEqualTo("identity");
    }

    [Test]
    public async Task TryGetLastSchemaIdentity_AfterTruncate_FallsBackToPreviousIdentity()
    {
        Headers headers = new Headers()
            .Add("__value_schema_id", "first")
            .Add("noise", "value")
            .Add("__value_schema_id", "last");

        headers.Truncate(2);

        bool found = headers.TryGetLastSchemaIdentity(SerializationComponent.Value, out Header header);
        await Assert.That(found).IsTrue();
        await Assert.That(header.GetValueAsString()).IsEqualTo("first");
    }

    [Arguments(null)]
    [Arguments("vendor=value")]
    [Test]
    public async Task TryGetLastSchemaIdentity_AddedAfterDeferredTraceContext_UsesInsertedIndex(string? traceState)
    {
        var headers = new Headers();
        headers.AddDeferredTraceContext(new object(), traceState);
        headers.Add("__value_schema_id", "identity");

        bool foundBeforeRemoval = headers.TryGetLastSchemaIdentity(SerializationComponent.Value, out Header beforeRemoval);
        headers.RemoveDeferredTraceContext();
        bool foundAfterRemoval = headers.TryGetLastSchemaIdentity(SerializationComponent.Value, out Header afterRemoval);

        await Assert.That(foundBeforeRemoval).IsTrue();
        await Assert.That(beforeRemoval.GetValueAsString()).IsEqualTo("identity");
        await Assert.That(foundAfterRemoval).IsTrue();
        await Assert.That(afterRemoval.GetValueAsString()).IsEqualTo("identity");
    }

    [Arguments(null)]
    [Arguments("vendor=value")]
    [Test]
    public async Task Restore_CheckpointRestoresIdentityIndexesWithoutDeferredTraceContext(string? traceState)
    {
        Headers headers = new Headers()
            .Add("__key_schema_id", "original-key")
            .Add("__value_schema_id", "original-value");
        headers.AddDeferredTraceContext(new object(), traceState);
        Headers.Checkpoint checkpoint = headers.CaptureCheckpoint();
        headers.Add("__key_schema_id", "temporary-key");
        headers.Add("__value_schema_id", "temporary-value");

        headers.Restore(in checkpoint);

        bool foundKey = headers.TryGetLastSchemaIdentity(SerializationComponent.Key, out Header keyHeader);
        bool foundValue = headers.TryGetLastSchemaIdentity(SerializationComponent.Value, out Header valueHeader);
        await Assert.That(headers.Count).IsEqualTo(2);
        await Assert.That(foundKey).IsTrue();
        await Assert.That(keyHeader.GetValueAsString()).IsEqualTo("original-key");
        await Assert.That(foundValue).IsTrue();
        await Assert.That(valueHeader.GetValueAsString()).IsEqualTo("original-value");
    }

    [Test]
    public async Task Restore_NestedCheckpointRestoresOuterDeferredTraceContext()
    {
        Headers headers = new Headers().Add("caller", "value");
        headers.AddDeferredTraceContext(new object(), "outer=state");
        Header outerTraceparent = headers[1];
        Header outerTracestate = headers[2];
        headers.BeginRecordHeaderStaging();
        headers.Add(new Header("identity", "outer"u8.ToArray()));

        headers.AddDeferredTraceContext(new object(), "inner=state");
        Headers.Checkpoint checkpoint = headers.CaptureCheckpoint();
        headers.BeginRecordHeaderStaging();
        headers.Add(new Header("identity", "inner"u8.ToArray()));
        headers.Remove("traceparent");
        headers.Restore(in checkpoint);

        await Assert.That(headers.Count).IsEqualTo(4);
        await Assert.That(headers[1].Key).IsEqualTo("identity");
        await Assert.That(headers[1].GetValueAsString()).IsEqualTo("outer");
        await Assert.That(headers[2]).IsEqualTo(outerTraceparent);
        await Assert.That(headers[3]).IsEqualTo(outerTracestate);
    }

    [Test]
    public async Task NestedStateStacks_ResizeAndRestoreFiveLevels()
    {
        var stagedHeaders = new Headers();
        var checkpoints = new Headers.Checkpoint[4];
        stagedHeaders.BeginRecordHeaderStaging();
        stagedHeaders.Add("__value_schema_id", "stage-0");
        for (int level = 1; level <= checkpoints.Length; level++)
        {
            checkpoints[level - 1] = stagedHeaders.CaptureCheckpoint();
            stagedHeaders.BeginRecordHeaderStaging();
            stagedHeaders.Add("__value_schema_id", $"stage-{level}");
        }

        for (int level = checkpoints.Length; level >= 1; level--)
        {
            Headers.Checkpoint checkpoint = checkpoints[level - 1];
            stagedHeaders.Restore(in checkpoint);
            await Assert.That(stagedHeaders.TryGetLastSchemaIdentity(
                SerializationComponent.Value,
                out Header restored)).IsTrue();
            await Assert.That(restored.GetValueAsString()).IsEqualTo($"stage-{level - 1}");
        }

        Headers traceHeaders = new Headers().Add("caller", "value");
        object[] traceTokens = new object[5];
        for (int level = 0; level < traceTokens.Length; level++)
        {
            traceTokens[level] = new object();
            traceHeaders.AddDeferredTraceContext(traceTokens[level], $"level={level}");
        }

        for (int level = traceTokens.Length - 1; level >= 0; level--)
        {
            await Assert.That(traceHeaders[1].DeferredTraceparentToken)
                .IsSameReferenceAs(traceTokens[level]);
            traceHeaders.RemoveDeferredTraceContext();
        }

        await Assert.That(traceHeaders.Count).IsEqualTo(1);
        await Assert.That(traceHeaders[0].Key).IsEqualTo("caller");
    }

    [Test]
    public async Task RecordHeaderStaging_MoreThanTwoHeadersAppearInPublicViews()
    {
        Headers source = new Headers().Add("caller", "source");
        var headers = new Headers();
        headers.BeginRecordHeaderStaging(source);
        for (int index = 0; index < 20; index++)
        {
            headers.Add(new Header($"staged-{index}", new byte[] { (byte)index }));
        }

        await Assert.That(headers.Count).IsEqualTo(21);
        await Assert.That(headers[0].Key).IsEqualTo("caller");
        await Assert.That(headers[1].Key).IsEqualTo("staged-0");
        await Assert.That(headers[20].Key).IsEqualTo("staged-19");
        Header? stagedHeader = headers.GetFirst("staged-10");
        await Assert.That(stagedHeader).IsNotNull();
        await Assert.That(stagedHeader!.Value.Value.Span[0]).IsEqualTo((byte)10);
        await Assert.That(headers.GetAll("staged-10").Count()).IsEqualTo(1);
        await Assert.That(headers.ToList().Count).IsEqualTo(21);
        await Assert.That(headers.Select(static header => header.Key).ToArray())
            .IsEquivalentTo(
            [
                "caller",
                .. Enumerable.Range(0, 20).Select(static index => $"staged-{index}")
            ]);

        var serializationHeaders = new Header[headers.SerializationCount];
        headers.CopySerializationHeadersTo(serializationHeaders);
        await Assert.That(serializationHeaders.Select(static header => header.Key).ToArray())
            .IsEquivalentTo(headers.Select(static header => header.Key).ToArray());
    }

    [Test]
    public async Task RecordHeaderStaging_NestedOverflowRestoresOuterHeaders()
    {
        var headers = new Headers();
        Headers.Checkpoint outerCheckpoint = headers.CaptureCheckpoint();
        headers.BeginRecordHeaderStaging();
        for (int index = 0; index < 4; index++)
        {
            headers.Add(new Header($"outer-{index}", new byte[] { (byte)index }));
        }

        Headers.Checkpoint innerCheckpoint = headers.CaptureCheckpoint();
        headers.BeginRecordHeaderStaging();
        for (int index = 0; index < 5; index++)
        {
            headers.Add(new Header($"inner-{index}", new byte[] { (byte)index }));
        }

        headers.Restore(in innerCheckpoint);

        await Assert.That(headers.Count).IsEqualTo(4);
        await Assert.That(headers.Select(static header => header.Key).ToArray())
            .IsEquivalentTo(["outer-0", "outer-1", "outer-2", "outer-3"]);

        headers.Restore(in outerCheckpoint);
        await Assert.That(headers.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Indexer_ReturnsCorrectHeader()
    {
        var headers = new Headers();
        headers.Add("key1", "value1");
        headers.Add("key2", "value2");
        await Assert.That(headers[0].Key).IsEqualTo("key1");
        await Assert.That(headers[1].Key).IsEqualTo("key2");
    }

    [Test]
    public async Task Indexer_OutOfRange_ThrowsException()
    {
        var headers = new Headers();
        Func<Header> act = () => headers[0];
        await Assert.That(act).ThrowsException();
    }

    #endregion

    #region Add Tests

    [Test]
    public async Task Add_StringValue_AddsHeader()
    {
        var headers = new Headers();
        headers.Add("key", "value");
        await Assert.That(headers.Count).IsEqualTo(1);
        await Assert.That(headers[0].GetValueAsString()).IsEqualTo("value");
    }

    [Test]
    public async Task Add_ByteArrayValue_AddsHeader()
    {
        var headers = new Headers();
        byte[] value = new byte[] { 1, 2, 3 };
        headers.Add("key", value);
        await Assert.That(headers.Count).IsEqualTo(1);
        await Assert.That(headers[0].GetValueAsArray()).IsEquivalentTo(value);
    }

    [Test]
    public async Task Add_HeaderStruct_AddsHeader()
    {
        var headers = new Headers();
        var header = new Header("key", "value"u8.ToArray());
        headers.Add(header);
        await Assert.That(headers.Count).IsEqualTo(1);
        await Assert.That(headers[0].Key).IsEqualTo("key");
    }

    [Test]
    public async Task Add_ReturnsThisForChaining()
    {
        var headers = new Headers();
        Headers result = headers.Add("key", "value");
        await Assert.That(result).IsSameReferenceAs(headers);
    }

    [Test]
    public async Task Add_ByteArray_ReturnsThisForChaining()
    {
        var headers = new Headers();
        Headers result = headers.Add("key", new byte[] { 1 });
        await Assert.That(result).IsSameReferenceAs(headers);
    }

    [Test]
    public async Task Add_Header_ReturnsThisForChaining()
    {
        var headers = new Headers();
        Headers result = headers.Add(new Header("key", "value"u8.ToArray()));
        await Assert.That(result).IsSameReferenceAs(headers);
    }

    #endregion

    #region GetFirst Tests

    [Test]
    public async Task GetFirst_ExistingKey_ReturnsHeader()
    {
        var headers = new Headers();
        headers.Add("key", "value");
        Header? result = headers.GetFirst("key");
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Value.Key).IsEqualTo("key");
    }

    [Test]
    public async Task GetFirst_NonExistentKey_ReturnsNull()
    {
        var headers = new Headers();
        headers.Add("key", "value");
        Header? result = headers.GetFirst("nonexistent");
        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task GetFirst_MultipleWithSameKey_ReturnsFirst()
    {
        var headers = new Headers();
        headers.Add("key", "first");
        headers.Add("key", "second");
        headers.Add("key", "third");
        Header? result = headers.GetFirst("key");
        await Assert.That(result!.Value.GetValueAsString()).IsEqualTo("first");
    }

    #endregion

    #region GetAll Tests

    [Test]
    public async Task GetAll_ExistingKey_ReturnsAllMatching()
    {
        var headers = new Headers();
        headers.Add("key", "first");
        headers.Add("other", "other");
        headers.Add("key", "second");
        var result = headers.GetAll("key").ToList();
        await Assert.That(result.Count).IsEqualTo(2);
        await Assert.That(result[0].GetValueAsString()).IsEqualTo("first");
        await Assert.That(result[1].GetValueAsString()).IsEqualTo("second");
    }

    [Test]
    public async Task GetAll_NonExistentKey_ReturnsEmpty()
    {
        var headers = new Headers();
        headers.Add("key", "value");
        var result = headers.GetAll("nonexistent").ToList();
        await Assert.That(result.Count).IsEqualTo(0);
    }

    #endregion

    #region GetFirstAsString Tests

    [Test]
    public async Task GetFirstAsString_ExistingKey_ReturnsString()
    {
        var headers = new Headers();
        headers.Add("key", "value");
        string? result = headers.GetFirstAsString("key");
        await Assert.That(result).IsEqualTo("value");
    }

    [Test]
    public async Task GetFirstAsString_NonExistentKey_ReturnsNull()
    {
        var headers = new Headers();
        string? result = headers.GetFirstAsString("nonexistent");
        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task GetFirstAsString_NullValue_ReturnsNull()
    {
        var headers = new Headers();
        headers.Add("key", (byte[]?)null);
        string? result = headers.GetFirstAsString("key");
        await Assert.That(result).IsNull();
    }

    #endregion

    #region Remove Tests

    [Test]
    public async Task Remove_ExistingKey_RemovesAllWithThatKey()
    {
        var headers = new Headers();
        headers.Add("key", "first");
        headers.Add("other", "other");
        headers.Add("key", "second");
        headers.Remove("key");
        await Assert.That(headers.Count).IsEqualTo(1);
        await Assert.That(headers[0].Key).IsEqualTo("other");
    }

    [Test]
    public async Task Remove_SchemaIdentity_RemovesTrackedHeader()
    {
        Headers headers = new Headers()
            .Add("__value_schema_id", "first")
            .Add("__value_schema_id", "last");

        headers.Remove("__value_schema_id");

        await Assert.That(headers.TryGetLastSchemaIdentity(SerializationComponent.Value, out _)).IsFalse();
    }

    [Test]
    public async Task Remove_NonExistentKey_DoesNothing()
    {
        var headers = new Headers();
        headers.Add("key", "value");
        headers.Remove("nonexistent");
        await Assert.That(headers.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Remove_ReturnsThisForChaining()
    {
        var headers = new Headers();
        Headers result = headers.Remove("key");
        await Assert.That(result).IsSameReferenceAs(headers);
    }

    [Test]
    public async Task Remove_StagedViewRemovesSourceAndExistingStagedHeadersWithoutMutatingSource()
    {
        Headers source = new Headers()
            .Add("remove", "source")
            .Add("source-keep", "value");
        var headers = new Headers();
        headers.BeginRecordHeaderStaging(source);
        headers.Add("remove", "staged");
        headers.Add("staged-keep", "value");

        headers.Remove("remove");
        headers.Add("remove", "added-after-removal");

        await Assert.That(headers.Select(static header => header.Key).ToArray())
            .IsEquivalentTo(["source-keep", "staged-keep", "remove"]);
        await Assert.That(source.Select(static header => header.Key).ToArray())
            .IsEquivalentTo(["remove", "source-keep"]);
    }

    [Test]
    public async Task RemoveAll_ReplacementKeys_RemovesConflictsAndPreservesOrderAndNullValues()
    {
        Headers headers = new Headers()
            .Add("interceptor", "keep")
            .Add("tenant", "old")
            .Add("nullable", (byte[]?)null)
            .Add("duplicate", "old")
            .Add("tail", "keep");
        Headers replacement = new Headers()
            .Add("tenant", "new")
            .Add("duplicate", "first")
            .Add("duplicate", "second");

        headers.RemoveAll(static (header, keys) => keys.GetFirst(header.Key) is not null, replacement);
        for (int i = 0; i < replacement.Count; i++)
        {
            headers.Add(replacement[i]);
        }

        await Assert.That(Keys(headers))
            .IsEqualTo("interceptor,nullable,tail,tenant,duplicate,duplicate");
        await Assert.That(headers[1].IsValueNull).IsTrue();
        await Assert.That(headers[4].GetValueAsString()).IsEqualTo("first");
        await Assert.That(headers[5].GetValueAsString()).IsEqualTo("second");
    }

    [Test]
    public async Task RemoveAll_CallsPredicateOncePerHeaderAndReturnsThis()
    {
        Headers headers = new Headers().Add("a", "1").Add("b", "2").Add("c", "3");
        var calls = new List<string>();

        Headers result = headers.RemoveAll(static (header, seen) =>
        {
            seen.Add(header.Key);
            return header.Key == "b";
        }, calls);

        await Assert.That(result).IsSameReferenceAs(headers);
        await Assert.That(string.Join(",", calls)).IsEqualTo("a,b,c");
        await Assert.That(Keys(headers))
            .IsEqualTo("a,c");
    }

    [Test]
    public async Task RemoveAll_NullPredicate_Throws()
    {
        var headers = new Headers();
        await Assert.That(() => headers.RemoveAll<object?>(null!, null)).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task RemoveAll_SchemaIdentity_FallsBackToRetainedEarlierIdentity()
    {
        Headers headers = new Headers()
            .Add("__value_schema_id", "first")
            .Add("noise", "value")
            .Add("__value_schema_id", "last")
            .Add("__key_schema_id", "key");

        headers.RemoveAll(static (header, _) => header.Key == "noise" || header.GetValueAsString() == "last", 0);

        bool foundValue = headers.TryGetLastSchemaIdentity(SerializationComponent.Value, out Header valueHeader);
        bool foundKey = headers.TryGetLastSchemaIdentity(SerializationComponent.Key, out Header keyHeader);
        await Assert.That(foundValue).IsTrue();
        await Assert.That(valueHeader.GetValueAsString()).IsEqualTo("first");
        await Assert.That(foundKey).IsTrue();
        await Assert.That(keyHeader.GetValueAsString()).IsEqualTo("key");
    }

    [Arguments(null)]
    [Arguments("vendor=value")]
    [Test]
    public async Task RemoveAll_PreservesDeferredTraceContextPosition(string? traceState)
    {
        object activity = new object();
        Headers headers = new Headers().Add("remove", "1").Add("keep", "2");
        headers.AddDeferredTraceContext(activity, traceState);

        headers.RemoveAll(static (header, key) => header.Key == key, "remove");
        headers.Add("added", "3");

        string expected = traceState is null ? "keep,added,traceparent" : "keep,added,traceparent,tracestate";
        await Assert.That(Keys(headers))
            .IsEqualTo(expected);
        await Assert.That(headers.CountWithoutDeferredTraceContext).IsEqualTo(2);

        headers.RemoveDeferredTraceContext(activity);

        await Assert.That(Keys(headers))
            .IsEqualTo("keep,added");
    }

    [Test]
    public async Task RemoveAll_StagedViewRemovesSourceAndStagedHeadersWithoutMutatingSource()
    {
        Headers source = new Headers()
            .Add("remove", "source")
            .Add("source-keep", "value");
        var headers = new Headers();
        headers.BeginRecordHeaderStaging(source);
        headers.Add("remove", "staged");
        headers.Add("staged-keep", "value");

        headers.RemoveAll(static (header, key) => header.Key == key, "remove");
        headers.Add("remove", "added-after-removal");

        await Assert.That(Keys(headers))
            .IsEqualTo("source-keep,staged-keep,remove");
        await Assert.That(Keys(source))
            .IsEqualTo("remove,source-keep");
    }

    [Test]
    public async Task RemoveAll_StagedHeadersWithoutSource_RemovesOnlyMatches()
    {
        Headers headers = new Headers().Add("remove", "1").Add("keep", "2");
        headers.BeginRecordHeaderStaging();
        headers.Add("remove", "staged");
        headers.Add("staged-keep", "value");
        headers.Add("remove", "staged-overflow");

        headers.RemoveAll(static (header, key) => header.Key == key, "remove");

        await Assert.That(Keys(headers))
            .IsEqualTo("keep,staged-keep");
    }

    [Test]
    public async Task RemoveAll_ThrowingPredicate_RemovesEarlierMatchesAndKeepsStateConsistent()
    {
        Headers headers = new Headers()
            .Add("remove", "1")
            .Add("__value_schema_id", "schema")
            .Add("tail", "2");

        await Assert.That(() => headers.RemoveAll(static (header, _) => header.Key switch
        {
            "remove" => true,
            "__value_schema_id" => throw new InvalidOperationException("boom"),
            _ => true,
        }, 0)).Throws<InvalidOperationException>();

        await Assert.That(Keys(headers)).IsEqualTo("__value_schema_id,tail");
        bool found = headers.TryGetLastSchemaIdentity(SerializationComponent.Value, out Header valueHeader);
        await Assert.That(found).IsTrue();
        await Assert.That(valueHeader.GetValueAsString()).IsEqualTo("schema");
    }

    [Test]
    public async Task RemoveAll_ThrowingPredicateOnStagedHeaders_KeepsUnvisitedStagedHeaders()
    {
        Headers headers = new Headers().Add("remove", "1");
        headers.BeginRecordHeaderStaging();
        headers.Add("remove", "staged");
        headers.Add("throw", "staged");
        headers.Add("remove", "staged-overflow");

        await Assert.That(() => headers.RemoveAll(static (header, _) => header.Key == "throw"
            ? throw new InvalidOperationException("boom")
            : header.Key == "remove", 0)).Throws<InvalidOperationException>();

        await Assert.That(Keys(headers)).IsEqualTo("throw,remove");
    }

    [Test]
    public async Task RemoveAll_ThrowingPredicateOnStagedView_KeepsUnvisitedHeadersAndSource()
    {
        Headers source = new Headers()
            .Add("remove", "source")
            .Add("throw", "source")
            .Add("remove", "source-tail");
        var headers = new Headers();
        headers.BeginRecordHeaderStaging(source);
        headers.Add("staged-keep", "value");

        await Assert.That(() => headers.RemoveAll(static (header, _) => header.Key == "throw"
            ? throw new InvalidOperationException("boom")
            : header.Key == "remove", 0)).Throws<InvalidOperationException>();
        headers.Add("added", "value");

        await Assert.That(Keys(headers)).IsEqualTo("throw,remove,staged-keep,added");
        await Assert.That(Keys(source)).IsEqualTo("remove,throw,remove");
    }

    [Test]
    public async Task RemoveAll_StaticPredicate_DoesNotAllocate()
    {
        var headers = new Headers(8);
        Headers replacement = new Headers().Add("tenant", "new");
        var header = new Header("tenant", "old"u8.ToArray());
        var keep = new Header("keep", "value"u8.ToArray());

        static void Run(Headers headers, Headers replacement, Header header, Header keep)
        {
            headers.Add(keep).Add(header).Add(keep);
            headers.RemoveAll(static (h, keys) => keys.GetFirst(h.Key) is not null, replacement);
            headers.Clear();
        }

        Run(headers, replacement, header, keep);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            Run(headers, replacement, header, keep);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    private static string Keys(IEnumerable<Header> headers)
    {
        return string.Join(",", headers.Select(static header => header.Key));
    }

    #endregion

    #region Clear Tests

    [Test]
    public async Task Clear_RemovesAllHeaders()
    {
        var headers = new Headers();
        headers.Add("key1", "value1");
        headers.Add("key2", "value2");
        headers.Clear();
        await Assert.That(headers.Count).IsEqualTo(0);
        await Assert.That(headers.TryGetLastSchemaIdentity(SerializationComponent.Value, out _)).IsFalse();
    }

    [Test]
    public async Task Clear_SerializationWorkspaceRemovesDeferredTraceContextFromReusedSource()
    {
        Headers source = new Headers(3).Add("caller", "owned");
        var workspace = new Headers();

        for (int index = 0; index < 2; index++)
        {
            source.AddDeferredTraceContext(new object(), "vendor=value");
            workspace.BeginRecordHeaderStaging(source);

            workspace.Clear();

            await Assert.That(workspace.Count).IsEqualTo(0);
            await Assert.That(source.Count).IsEqualTo(1);
            await Assert.That(source[0].Key).IsEqualTo("caller");
            workspace.ResetSerializationWorkspace();
        }
    }

    #endregion

    #region AddRange Tests

    [Test]
    public async Task AddRange_AddsAllFromCollection()
    {
        var headers = new Headers();
        var kvps = new Dictionary<string, string>
        {
            ["key1"] = "value1",
            ["key2"] = "value2"
        };
        headers.AddRange(kvps);
        await Assert.That(headers.Count).IsEqualTo(2);
    }

    [Test]
    public async Task AddRange_ReturnsThisForChaining()
    {
        var headers = new Headers();
        Headers result = headers.AddRange([]);
        await Assert.That(result).IsSameReferenceAs(headers);
    }

    #endregion

    #region AddIf Tests

    [Test]
    public async Task AddIf_ConditionTrue_AddsHeader()
    {
        var headers = new Headers();
        headers.AddIf(true, "key", "value");
        await Assert.That(headers.Count).IsEqualTo(1);
    }

    [Test]
    public async Task AddIf_ConditionFalse_DoesNotAddHeader()
    {
        var headers = new Headers();
        headers.AddIf(false, "key", "value");
        await Assert.That(headers.Count).IsEqualTo(0);
    }

    [Test]
    public async Task AddIf_ReturnsThisForChaining()
    {
        var headers = new Headers();
        Headers result = headers.AddIf(true, "key", "value");
        await Assert.That(result).IsSameReferenceAs(headers);
    }

    #endregion

    #region AddIfNotNull Tests

    [Test]
    public async Task AddIfNotNull_NonNullValue_AddsHeader()
    {
        var headers = new Headers();
        headers.AddIfNotNull("key", "value");
        await Assert.That(headers.Count).IsEqualTo(1);
    }

    [Test]
    public async Task AddIfNotNull_EmptyValue_AddsNonNullEmptyHeader()
    {
        var headers = new Headers();

        headers.AddIfNotNull("key", "");

        await Assert.That(headers.Count).IsEqualTo(1);
        await Assert.That(headers[0].Key).IsEqualTo("key");
        await Assert.That(headers[0].IsValueNull).IsFalse();
        await Assert.That(headers[0].Value.Length).IsEqualTo(0);
    }

    [Test]
    public async Task AddIfNotNull_NullValue_DoesNotAddHeader()
    {
        var headers = new Headers();
        headers.AddIfNotNull("key", null);
        await Assert.That(headers.Count).IsEqualTo(0);
    }

    [Test]
    public async Task AddIfNotNull_ReturnsThisForChaining()
    {
        var headers = new Headers();
        Headers result = headers.AddIfNotNull("key", "value");
        await Assert.That(result).IsSameReferenceAs(headers);
    }

    #endregion

    #region AddIfNotNullOrEmpty Tests

    [Test]
    public async Task AddIfNotNullOrEmpty_NonEmptyValue_AddsHeader()
    {
        var headers = new Headers();
        headers.AddIfNotNullOrEmpty("key", "value");
        await Assert.That(headers.Count).IsEqualTo(1);
    }

    [Test]
    public async Task AddIfNotNullOrEmpty_WhitespaceValue_PreservesWhitespace()
    {
        const string Whitespace = " \t ";
        var headers = new Headers();

        headers.AddIfNotNullOrEmpty("key", Whitespace);

        await Assert.That(headers.Count).IsEqualTo(1);
        await Assert.That(headers[0].Key).IsEqualTo("key");
        await Assert.That(headers[0].GetValueAsString()).IsEqualTo(Whitespace);
    }

    [Test]
    public async Task AddIfNotNullOrEmpty_NullValue_DoesNotAddHeader()
    {
        var headers = new Headers();
        headers.AddIfNotNullOrEmpty("key", null);
        await Assert.That(headers.Count).IsEqualTo(0);
    }

    [Test]
    public async Task AddIfNotNullOrEmpty_EmptyValue_DoesNotAddHeader()
    {
        var headers = new Headers();
        headers.AddIfNotNullOrEmpty("key", "");
        await Assert.That(headers.Count).IsEqualTo(0);
    }

    [Test]
    public async Task AddIfNotNullOrEmpty_ReturnsThisForChaining()
    {
        var headers = new Headers();
        Headers result = headers.AddIfNotNullOrEmpty("key", "value");
        await Assert.That(result).IsSameReferenceAs(headers);
    }

    #endregion

    #region ToList Tests

    [Test]
    public async Task ToList_CollectionChanges_ReflectsAppendAndClear()
    {
        var headers = new Headers();
        headers.Add("first", "one");
        IReadOnlyList<Header> list = headers.ToList();

        headers.Add("second", "two");

        await Assert.That(list.Count).IsEqualTo(2);
        await Assert.That(list[0].Key).IsEqualTo("first");
        await Assert.That(list[1].Key).IsEqualTo("second");

        headers.Clear();

        await Assert.That(list.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ToList_ReturnsReadOnlyList()
    {
        var headers = new Headers();
        headers.Add("key1", "value1");
        headers.Add("key2", "value2");
        IReadOnlyList<Header> list = headers.ToList();
        await Assert.That(list.Count).IsEqualTo(2);
        await Assert.That(list).IsAssignableTo<IReadOnlyList<Header>>();
    }

    #endregion

    #region GetEnumerator Tests

    [Test]
    public async Task GetEnumerator_IteratesAllHeaders()
    {
        var headers = new Headers();
        headers.Add("key1", "value1");
        headers.Add("key2", "value2");
        headers.Add("key3", "value3");

        var keys = new List<string>();
        foreach (Header header in headers)
        {
            keys.Add(header.Key);
        }

        await Assert.That(keys.Count).IsEqualTo(3);
        await Assert.That(keys).Contains("key1");
        await Assert.That(keys).Contains("key2");
        await Assert.That(keys).Contains("key3");
    }

    #endregion
}
