using System.Runtime.CompilerServices;
using Dekaf.Serialization;

namespace Dekaf.Streams.Internal;

/// <summary>
/// Waits for serdes that need asynchronous setup, such as a Schema Registry request, before they are used.
/// </summary>
/// <remarks>
/// Operators, processors and stores are synchronous, so the task waits here, like it does for any other slow
/// operator. Only a serde that is not prepared yet waits; once prepared, it completes synchronously.
/// </remarks>
/// <param name="stopping">Cancelled when the application stops, which ends a pending preparation.</param>
internal sealed class SerdePreparation(CancellationToken stopping)
{
    public CancellationToken Stopping => stopping;

    /// <summary>
    /// Whether stopping the application ended a preparation. The record it was for is then only partly
    /// processed: it is not a failed record, and its output must not be committed.
    /// </summary>
    public bool IsInterrupted
    {
        get; private set;
    }

    public void ThrowIfInterrupted()
    {
        if (IsInterrupted)
        {
            throw new OperationCanceledException(stopping);
        }
    }

    /// <summary>Call when a preparation threw, before the exception reaches code that could catch it.</summary>
    public void OnFailed()
    {
        // Whatever the exception is: while stopping, a cancelled request can surface as another failure.
        IsInterrupted |= stopping.IsCancellationRequested;
    }

    public static void Wait(ValueTask preparation)
    {
        if (preparation.IsCompleted)
        {
            // Also consumes the result, so that a source-backed ValueTask can recycle its source.
            preparation.GetAwaiter().GetResult();
            return;
        }

        preparation.AsTask().GetAwaiter().GetResult();
    }

    public static T Wait<T>(ValueTask<T> preparation)
    {
        return preparation.IsCompleted
            ? preparation.GetAwaiter().GetResult()
            : preparation.AsTask().GetAwaiter().GetResult();
    }
}

/// <summary>A serializer as a node or store uses it: prepared first when it needs that.</summary>
internal readonly struct TaskSerializer<T>(ISerializer<T> serializer, SerdePreparation preparation)
{
    // Cast once here: the casts to variant interfaces are measurable per record.
    private readonly IAsyncSerializerPreparer<T>? _preparer = serializer as IAsyncSerializerPreparer<T>;
    private readonly IPreparedSerializer<T>? _prepared = serializer as IPreparedSerializer<T>;
    private readonly IAsyncSerializerPreparationAdmission<T>? _admitting =
        serializer as IAsyncSerializerPreparationAdmission<T>;

    /// <param name="value">The value, which must not be null.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Serialize(T value, ReusableBufferWriter destination, SerializationContext context)
    {
        if (_preparer is null)
        {
            serializer.Serialize(value, ref destination, context);
            return;
        }

        SerializeWithPreparation(_preparer, value, destination, context);
    }

    // Out of line, and with the context by value, so that a serializer that needs no preparation does not pay
    // for this: taking the context's address in Serialize would keep it out of registers.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void SerializeWithPreparation(
        IAsyncSerializerPreparer<T> preparer,
        T value,
        ReusableBufferWriter destination,
        SerializationContext context)
    {
        if (_prepared is not null && _prepared.TrySerializePrepared(value, ref destination, context))
        {
            return;
        }

        if (_admitting is not null)
        {
            SerializeWithAdmission(_admitting, value, destination, context);
            return;
        }

        Prepare(preparer, value, in context);
        serializer.Serialize(value, ref destination, context);
    }

    private void Prepare(IAsyncSerializerPreparer<T> preparer, T value, in SerializationContext context)
    {
        try
        {
            SerdePreparation.Wait(preparer.PrepareAsync(value, context, preparation.Stopping));
        }
        catch
        {
            preparation.OnFailed();
            throw;
        }
    }

    // Carries the prepared schema into the serializer, which then works even if its cache is invalidated
    // between the two calls.
    private void SerializeWithAdmission(
        IAsyncSerializerPreparationAdmission<T> admitting,
        T value,
        ReusableBufferWriter destination,
        SerializationContext context)
    {
        SerializerPreparationAdmission admission;
        try
        {
            admission = SerdePreparation.Wait(
                admitting.PrepareForSerializationAsync(value, context, preparation.Stopping));
        }
        catch
        {
            preparation.OnFailed();
            throw;
        }

        if (admission.IsPrepared)
        {
            admitting.SerializePrepared(value, ref destination, context, in admission);
            return;
        }

        serializer.Serialize(value, ref destination, context);
    }
}

/// <summary>A deserializer as a node or store uses it: prepared first when it needs that.</summary>
internal readonly struct TaskDeserializer<T>(IDeserializer<T> deserializer, SerdePreparation preparation)
{
    // As in the consumer: prepared state can be invalidated again before it is used.
    private const int MaxPreparations = 2;

    private readonly IAsyncDeserializerPreparer<T>? _preparer = SerdeForwarding.PreparerOf(deserializer);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
    {
        return _preparer is null
            ? deserializer.Deserialize(data, context)
            : PrepareAndDeserialize(_preparer, data, context);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private T PrepareAndDeserialize(
        IAsyncDeserializerPreparer<T> preparer,
        ReadOnlyMemory<byte> data,
        SerializationContext context)
    {
        for (int preparations = 0; ; preparations++)
        {
            if (preparer.TryDeserialize(data, context, out T value))
            {
                return value;
            }

            if (preparations == MaxPreparations)
            {
                throw new InvalidOperationException("Deserializer remained unprepared after PrepareAsync completed.");
            }

            Prepare(preparer, data, in context);
        }
    }

    // Separate, so that reading with a prepared deserializer does not run in a method with a try block.
    private void Prepare(IAsyncDeserializerPreparer<T> preparer, ReadOnlyMemory<byte> data, in SerializationContext context)
    {
        try
        {
            SerdePreparation.Wait(preparer.PrepareAsync(data, context, preparation.Stopping));
        }
        catch
        {
            preparation.OnFailed();
            throw;
        }
    }
}

/// <summary>Passes preparation on from a serde to the serializer or deserializer it wraps.</summary>
internal static class SerdeForwarding
{
    /// <summary>Whether a wrapper has to pass preparation on. A router can still get routes that need it.</summary>
    public static bool CanPrepare<T>(ISerializer<T> serializer, IDeserializer<T> deserializer)
    {
        return serializer is IAsyncSerializerPreparer<T> || deserializer is IAsyncDeserializerPreparer<T>;
    }

    /// <summary>The preparer of a deserializer that needs preparation as it is configured now.</summary>
    public static IAsyncDeserializerPreparer<T>? PreparerOf<T>(IDeserializer<T> deserializer)
    {
        return deserializer is IAsyncDeserializerPreparer<T> preparer
            && deserializer is not IAsyncDeserializerPreparationRequirement { RequiresPreparation: false }
            ? preparer
            : null;
    }

    public static ValueTask PrepareAsync<T>(
        ISerializer<T> serializer,
        T value,
        SerializationContext context,
        CancellationToken cancellationToken)
    {
        return value is not null && serializer is IAsyncSerializerPreparer<T> preparer
            ? preparer.PrepareAsync(value, context, cancellationToken)
            : default;
    }

    public static ValueTask<SerializerPreparationAdmission> PrepareForSerializationAsync<T>(
        ISerializer<T> serializer,
        T value,
        SerializationContext context,
        CancellationToken cancellationToken)
    {
        if (value is not null && serializer is IAsyncSerializerPreparationAdmission<T> admitting)
        {
            return admitting.PrepareForSerializationAsync(value, context, cancellationToken);
        }

        ValueTask preparation = PrepareAsync(serializer, value, context, cancellationToken);
        if (preparation.IsCompletedSuccessfully)
        {
            // Consumes the result, so that a source-backed ValueTask can recycle its source.
            preparation.GetAwaiter().GetResult();
            return default;
        }

        return AwaitAsync(preparation);

        static async ValueTask<SerializerPreparationAdmission> AwaitAsync(ValueTask pending)
        {
            await pending.ConfigureAwait(false);
            return default;
        }
    }

    public static bool TrySerializePrepared<T, TWriter>(
        ISerializer<T> serializer,
        T value,
        ref TWriter destination,
        SerializationContext context)
        where TWriter : System.Buffers.IBufferWriter<byte>, allows ref struct
    {
        if (value is not null && serializer is IPreparedSerializer<T> prepared)
        {
            return prepared.TrySerializePrepared(value, ref destination, context);
        }

        if (value is not null && serializer is IAsyncSerializerPreparer<T>)
        {
            return false;
        }

        serializer.Serialize(value, ref destination, context);
        return true;
    }

    public static void SerializePrepared<T, TWriter>(
        ISerializer<T> serializer,
        T value,
        ref TWriter destination,
        SerializationContext context,
        in SerializerPreparationAdmission admission)
        where TWriter : System.Buffers.IBufferWriter<byte>, allows ref struct
    {
        if (admission.IsPrepared && serializer is IAsyncSerializerPreparationAdmission<T> admitting)
        {
            admitting.SerializePrepared(value, ref destination, context, in admission);
            return;
        }

        serializer.Serialize(value, ref destination, context);
    }
}
