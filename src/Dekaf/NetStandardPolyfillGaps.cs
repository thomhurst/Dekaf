#if NETSTANDARD2_0
using System.Buffers;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace System.Buffers
{
    [global::Microsoft.CodeAnalysis.EmbeddedAttribute]
    internal ref struct SequenceReader<T>
    {
        private readonly ReadOnlySequence<T> _sequence;
        private SequencePosition _position;
        private long _consumed;

        public SequenceReader(ReadOnlySequence<T> sequence)
        {
            _sequence = sequence;
            _position = sequence.Start;
            _consumed = 0;
        }

        public readonly long Consumed => _consumed;
        public readonly long Remaining => _sequence.Length - _consumed;
        public readonly bool End => Remaining == 0;
        public readonly ReadOnlySequence<T> UnreadSequence => _sequence.Slice(_position);
        public readonly ReadOnlySpan<T> UnreadSpan => GetUnreadSpan(_sequence, _position);

        public bool TryRead(out T value)
        {
            if (End)
            {
                value = default!;
                return false;
            }

            if (!TryMoveToNonEmptySpan(out ReadOnlySpan<T> span))
            {
                value = default!;
                return false;
            }

            value = span[0];
            Advance(1);
            return true;
        }

        public readonly bool TryCopyTo(Span<T> destination)
        {
            if (Remaining < destination.Length)
            {
                return false;
            }

            UnreadSequence.Slice(0, destination.Length).CopyTo(destination);
            return true;
        }

        public void Advance(long count)
        {
            if ((ulong)count > (ulong)Remaining)
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }

            _position = _sequence.GetPosition(count, _position);
            _consumed += count;
        }

        private bool TryMoveToNonEmptySpan(out ReadOnlySpan<T> span)
        {
            SequencePosition current = _position;
            SequencePosition next = current;
            while (_sequence.TryGet(ref next, out ReadOnlyMemory<T> memory))
            {
                if (memory.Length != 0)
                {
                    span = memory.Span;
                    _position = current;
                    return true;
                }

                current = next;
            }

            span = default;
            return false;
        }

        private static ReadOnlySpan<T> GetUnreadSpan(ReadOnlySequence<T> sequence, SequencePosition position)
        {
            while (sequence.TryGet(ref position, out ReadOnlyMemory<T> memory))
            {
                if (memory.Length != 0)
                {
                    return memory.Span;
                }
            }

            return default;
        }
    }
}

namespace System.Threading
{
    internal sealed class PeriodicTimer : IDisposable
    {
        private readonly TimeSpan _period;
        private readonly CancellationTokenSource _disposed = new();
        private int _disposeState;

        public PeriodicTimer(TimeSpan period)
        {
            _period = period;
        }

        public async ValueTask<bool> WaitForNextTickAsync(CancellationToken cancellationToken = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposed.Token);
            try
            {
                await Task.Delay(_period, linked.Token).ConfigureAwait(false);
                return !_disposed.IsCancellationRequested;
            }
            catch (OperationCanceledException) when (_disposed.IsCancellationRequested)
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            {
                return;
            }

            _disposed.Cancel();
        }
    }

    internal static class CancellationCompatibilityExtensions
    {
        public static bool TryReset(this CancellationTokenSource source)
        {
            return !source.IsCancellationRequested;
        }
    }
}

namespace System.Collections.Concurrent
{
    internal static class ConcurrentCollectionCompatibilityExtensions
    {
        public static bool TryRemove<TKey, TValue>(
            this ConcurrentDictionary<TKey, TValue> dictionary,
            KeyValuePair<TKey, TValue> item)
            where TKey : notnull
        {
            return ((ICollection<KeyValuePair<TKey, TValue>>)dictionary).Remove(item);
        }

        /// <summary>
        /// Allocation-free implementation of the factoryArgument overload (netstandard2.0 lacks it).
        /// Callers use this overload with static lambdas precisely to avoid per-call closures on hot
        /// paths, so the polyfill must not reintroduce them by wrapping the BCL two-delegate overload;
        /// it mirrors the BCL retry-loop semantics instead (factories may run more than once on races).
        /// </summary>
        public static TValue AddOrUpdate<TKey, TValue, TArg>(
            this ConcurrentDictionary<TKey, TValue> dictionary,
            TKey key,
            Func<TKey, TArg, TValue> addValueFactory,
            Func<TKey, TValue, TArg, TValue> updateValueFactory,
            TArg factoryArgument)
            where TKey : notnull
        {
            while (true)
            {
                if (dictionary.TryGetValue(key, out TValue existing))
                {
                    TValue? updated = updateValueFactory(key, existing, factoryArgument);
                    if (dictionary.TryUpdate(key, updated, existing))
                    {
                        return updated;
                    }
                }
                else
                {
                    TValue? added = addValueFactory(key, factoryArgument);
                    if (dictionary.TryAdd(key, added))
                    {
                        return added;
                    }
                }
            }
        }
    }
}

namespace System.Net.Sockets
{
    internal static class SocketCompatibilityExtensions
    {
        public static async ValueTask<int> ReceiveAsync(this Socket socket, Memory<byte> buffer, SocketFlags socketFlags)
        {
            if (MemoryMarshal.TryGetArray<byte>(buffer, out ArraySegment<byte> segment))
            {
                return await socket.ReceiveAsync(segment, socketFlags).ConfigureAwait(false);
            }

            byte[] rented = ArrayPool<byte>.Shared.Rent(buffer.Length);
            try
            {
                int read = await socket.ReceiveAsync(new ArraySegment<byte>(rented, 0, buffer.Length), socketFlags)
                    .ConfigureAwait(false);
                rented.AsSpan(0, read).CopyTo(buffer.Span);
                return read;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}

namespace Polyfills
{
    internal static partial class DekafValueTaskPolyfill
    {
        extension(ValueTask)
        {
            public static ValueTask FromCanceled(CancellationToken cancellationToken)
            {
                return new(Task.FromCanceled(cancellationToken));
            }

            public static ValueTask FromException(Exception exception)
            {
                return new(Task.FromException(exception));
            }
        }
    }
}

namespace Dekaf.NetStandard
{
    internal static class ArrayCompat
    {
        public const int MaxLength = 0x7FFFFFC7;

        public static T[] Empty<T>()
        {
            return System.Array.Empty<T>();
        }

        public static void Resize<T>(ref T[] array, int newSize)
        {
            System.Array.Resize(ref array, newSize);
        }

        public static void Copy(System.Array sourceArray, System.Array destinationArray, int length)
        {
            System.Array.Copy(sourceArray, destinationArray, length);
        }

        public static void Copy(System.Array sourceArray, int sourceIndex, System.Array destinationArray, int destinationIndex, int length)
        {
            System.Array.Copy(sourceArray, sourceIndex, destinationArray, destinationIndex, length);
        }

        public static int FindIndex<T>(T[] array, Predicate<T> match)
        {
            return System.Array.FindIndex(array, match);
        }

        public static void Clear(System.Array array)
        {
            System.Array.Clear(array, 0, array.Length);
        }

        public static void Clear(System.Array array, int index, int length)
        {
            System.Array.Clear(array, index, length);
        }

        public static void Fill<T>(T[] array, T value)
        {
            for (int i = 0; i < array.Length; i++)
            {
                array[i] = value;
            }
        }
    }

    internal static class AsciiCompat
    {
        public static bool IsValid(string value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                if (value[i] > 0x7F)
                {
                    return false;
                }
            }

            return true;
        }
    }

    internal static class BitOperationsCompat
    {
        public static int Log2(uint value)
        {
            int result = 0;
            while ((value >>= 1) != 0)
            {
                result++;
            }

            return result;
        }

        public static int Log2(ulong value)
        {
            int result = 0;
            while ((value >>= 1) != 0)
            {
                result++;
            }

            return result;
        }

        public static int RoundUpToPowerOf2(int value)
        {
            if (value <= 1)
            {
                return 1;
            }

            uint current = (uint)value - 1;
            current |= current >> 1;
            current |= current >> 2;
            current |= current >> 4;
            current |= current >> 8;
            current |= current >> 16;
            return (int)(current + 1);
        }

        public static uint RoundUpToPowerOf2(uint value)
        {
            if (value <= 1)
            {
                return 1;
            }

            value--;
            value |= value >> 1;
            value |= value >> 2;
            value |= value >> 4;
            value |= value >> 8;
            value |= value >> 16;
            return value + 1;
        }
    }

    internal static class DnsCompat
    {
        public static Task<IPAddress[]> GetHostAddressesAsync(string hostNameOrAddress, CancellationToken cancellationToken)
        {
            return System.Net.Dns.GetHostAddressesAsync(hostNameOrAddress).WaitAsync(cancellationToken);
        }

        public static Task<IPHostEntry> GetHostEntryAsync(string hostNameOrAddress, CancellationToken cancellationToken)
        {
            return System.Net.Dns.GetHostEntryAsync(hostNameOrAddress).WaitAsync(cancellationToken);
        }
    }

    internal static class GCCompat
    {
        private static readonly Func<long>? s_getRuntimeTotalAvailableMemoryBytes = CreateRuntimeMemoryInfoAccessor();

        public static T[] AllocateUninitializedArray<T>(int length, bool pinned = false)
        {
            return new T[length];
        }

        public static GCMemoryInfoCompat GetGCMemoryInfo()
        {
            return new(s_getRuntimeTotalAvailableMemoryBytes?.Invoke() ?? 0);
        }

        private static Func<long>? CreateRuntimeMemoryInfoAccessor()
        {
            System.Reflection.MethodInfo method = typeof(global::System.GC).GetMethod(
                "GetGCMemoryInfo",
                global::System.Reflection.BindingFlags.Public | global::System.Reflection.BindingFlags.Static,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null);

            System.Reflection.PropertyInfo? property = method?.ReturnType.GetProperty(
                "TotalAvailableMemoryBytes",
                global::System.Reflection.BindingFlags.Public | global::System.Reflection.BindingFlags.Instance);

            if (method is null || property?.PropertyType != typeof(long))
            {
                return null;
            }

            return () =>
            {
                object value = method.Invoke(obj: null, parameters: null);
                return value is null ? 0 : (long)property.GetValue(value)!;
            };
        }
    }

    internal readonly struct GCMemoryInfoCompat
    {
        public GCMemoryInfoCompat(long totalAvailableMemoryBytes)
        {
            TotalAvailableMemoryBytes = totalAvailableMemoryBytes;
        }

        public long TotalAvailableMemoryBytes
        {
            get;
        }
    }

    internal struct HashCodeCompat
    {
        private int _hash;

        public void Add<T>(T value)
        {
            _hash = Combine(_hash, value);
        }

        public readonly int ToHashCode()
        {
            return _hash;
        }

        public static int Combine<T1, T2>(T1 value1, T2 value2)
        {
            return Combine(value1?.GetHashCode() ?? 0, value2);
        }

        private static int Combine<T>(int hash, T value)
        {
            unchecked
            {
                return (hash * 397) ^ (value?.GetHashCode() ?? 0);
            }
        }
    }

    internal static class HMACSHA256Compat
    {
        public static byte[] HashData(byte[] key, byte[] source)
        {
            using var hmac = new System.Security.Cryptography.HMACSHA256(key);
            return hmac.ComputeHash(source);
        }
    }

    internal static class HMACSHA512Compat
    {
        public static byte[] HashData(byte[] key, byte[] source)
        {
            using var hmac = new System.Security.Cryptography.HMACSHA512(key);
            return hmac.ComputeHash(source);
        }
    }

    internal static class Rfc2898DeriveBytesCompat
    {
        public static byte[] Pbkdf2(
            byte[] password,
            byte[] salt,
            int iterations,
            HashAlgorithmName hashAlgorithm,
            int outputLength)
        {
            if (iterations <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(iterations));
            }

            using HMAC hmac = CreateHmac(hashAlgorithm, password);
            byte[] result = new byte[outputLength];
            byte[] block = new byte[hmac.HashSize / 8];
            byte[] saltAndBlock = new byte[salt.Length + 4];
            salt.CopyTo(saltAndBlock, 0);

            int offset = 0;
            for (int blockIndex = 1; offset < outputLength; blockIndex++)
            {
                saltAndBlock[salt.Length] = (byte)(blockIndex >> 24);
                saltAndBlock[salt.Length + 1] = (byte)(blockIndex >> 16);
                saltAndBlock[salt.Length + 2] = (byte)(blockIndex >> 8);
                saltAndBlock[salt.Length + 3] = (byte)blockIndex;

                byte[] u = hmac.ComputeHash(saltAndBlock);
                u.CopyTo(block, 0);
                for (int i = 1; i < iterations; i++)
                {
                    u = hmac.ComputeHash(u);
                    for (int j = 0; j < block.Length; j++)
                    {
                        block[j] ^= u[j];
                    }
                }

                int count = Math.Min(block.Length, outputLength - offset);
                System.Array.Copy(block, 0, result, offset, count);
                offset += count;
            }

            return result;
        }

        private static HMAC CreateHmac(HashAlgorithmName hashAlgorithm, byte[] key)
        {
            if (hashAlgorithm == HashAlgorithmName.SHA256)
            {
                return new System.Security.Cryptography.HMACSHA256(key);
            }

            if (hashAlgorithm == HashAlgorithmName.SHA512)
            {
                return new System.Security.Cryptography.HMACSHA512(key);
            }

            throw new NotSupportedException($"PBKDF2 hash algorithm '{hashAlgorithm.Name}' is not supported.");
        }
    }

    internal static class ThreadCompat
    {
        public static int GetCurrentProcessorId()
        {
            return Environment.CurrentManagedThreadId;
        }
    }
}
#endif
