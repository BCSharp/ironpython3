// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using IronPython.Runtime.Exceptions;
using IronPython.Runtime.Operations;

namespace IronPython.Runtime {
    /// <summary>
    /// Equivalent functionality of CPython's <a href="https://docs.python.org/3/c-api/buffer.html">Buffer Protocol</a>.
    /// </summary>
    public interface IBufferProtocol {
        /// <summary>
        /// Exports the object's data as a buffer.
        /// </summary>
        /// <param name="flags">
        /// Flags specifying the type of buffer the consumer is prepared to deal with.
        /// </param>
        /// <param name="throwOnError">
        /// This parameter is advisory: if true, the method may throw <c>BufferError</c> instead of returning null if the buffer type is not supported,
        /// with the exception's message providing more information.
        /// </param>
        /// <returns>
        /// An instance of <see cref="IPythonBuffer"/> if the requested buffer type is supported, or null if not.
        /// </returns>
        IPythonBuffer? GetBuffer(BufferFlags flags, bool throwOnError);
    }

    /// <summary>
    /// Used to specify what kind of buffer the consumer is prepared to deal with
    /// and therefore what kind of buffer the exporter is allowed to return.
    /// </summary>
    /// <seealso href="https://docs.python.org/3/c-api/buffer.html#buffer-request-types"/>
    [Flags]
    public enum BufferFlags {
        /// <summary>
        /// The buffer must be writable. The consumer cannot handle read-only buffers.
        /// </summary>
        Writable      = 0x0001,

        /// <summary>
        /// The consumer expects the item format to be reported and is prepared to deal with items that are more complex than a byte.
        /// </summary>
        /// <remarks>
        /// If format is requested, the consumer must also indicate preparedness to handle shape (<see cref="ND"/> flag set).
        /// </remarks>
        Format        = 0x0004,

        /// <summary>
        /// An N-dimensional array, 0 &lt;= N &lt;= 64. The dimensions are reported as shape.
        /// </summary>
        ND            = 0x0008,

        /// <summary>
        /// An N-dimensional array with strides, so data may not be memory contiguous.
        /// However, it will fit in a contiguous memory range. 
        /// </summary>
        Strides       = 0x0010 | ND,

        /// <summary>
        /// An N-dimensional array with strides, so it may not be memory contiguous.
        /// The last dimension is contiguous.
        /// </summary>
        CContiguous   = 0x0020 | Strides,

        /// <summary>
        /// An N-dimensional array with strides, so it may not be memory contiguous.
        /// The first dimension is contiguous.
        /// </summary>
        FContiguous   = 0x0040 | Strides,

        /// <summary>
        /// The client is prepared to deal with either <see cref="CContiguous"/> or <see cref="FContiguous"/>.
        /// </summary>
        AnyContiguous = 0x0080 | Strides,

        /// <summary>
        /// An N-dimensional array that has a complex structure, where higher dimensions
        /// may contains pointers to memory blocks holding lower dimensions.
        /// </summary>
        Indirect      = 0x0100 | Strides,

        #region Flag combinations for common requests

        /// <summary>
        /// Unformatted (i.e. byte-oriented) read-only blob with no structure.
        /// </summary>
        Simple    = 0,

        /// <summary>
        /// Contiguous writable buffer of any dimension.
        /// </summary>
        Contig    = ND | Writable,

        /// <summary>
        /// Contiguous buffer of any dimension.
        /// </summary>
        ContigRO  = ND,

        /// <summary>
        /// Writable byte buffer of any dimension, possibly non-contiguous, but with no embedded pointers.
        /// </summary>
        Strided   = Strides | Writable,

        /// <summary>
        /// Byte buffer of any dimension, possibly non-contiguous, but with no embedded pointers.
        /// </summary>
        StridedRO = Strides,

        /// <summary>
        /// Writable buffer of any dimension, possibly non-contiguous, but with no embedded pointers.
        /// Elements can be any struct type.
        /// </summary>
        Records   = Strides | Writable | Format,

        /// <summary>
        /// Buffer of any dimension, possibly non-contiguous, but with no embedded pointers.
        /// Elements can be any struct type.
        /// </summary>
        RecordsRO = Strides | Format,

        Full      = Indirect | Writable | Format,
        FullRO    = Indirect | Format,

        #endregion
    }


    public static class BufferProtocolExtensions {
        public static IPythonBuffer GetBuffer(this IBufferProtocol bufferProtocol, BufferFlags flags = BufferFlags.Simple)
            => bufferProtocol.GetBuffer(flags, throwOnError: true) ?? throw new BufferException("Buffer type not supported");

        internal static IPythonBuffer? GetBufferNoThrow(this IBufferProtocol bufferProtocol, BufferFlags flags = BufferFlags.Simple) {
            try {
                return bufferProtocol.GetBuffer(flags, throwOnError: false);
            } catch (BufferException) {
                return null;
            }
        }

        internal static bool TryGetBuffer(this IBufferProtocol bufferProtocol, BufferFlags flags, [NotNullWhen(true)] out IPythonBuffer? buffer) {
            try {
                buffer = bufferProtocol.GetBuffer(flags, throwOnError: false);
                return buffer is not null;
            } catch (BufferException) {
                buffer = null;
                return false;
            }
        }
    }


    /// <summary>
    /// Provides low-level read-write access to byte data of the underlying object.
    /// </summary>
    /// <remarks>
    /// <list type="number">
    /// <item>
    /// The buffer should be disposed after usage. Failing to dispose a buffer
    /// instance will render the underlying object permanently locked in an export state.
    /// </item>
    /// <item>
    /// <see cref="IDisposable.Dispose()"/> can be called multiple times (subsequent calls being no-op).
    /// In multi-thread use scenarios, the client has to ensure that the call to Dispose()
    /// happens only after all calls to other methods are terminated.
    /// </item>
    /// <item>
    /// The buffer provides low-level byte access to the exported data
    /// that may not be synchronized for multiple read-write threads
    /// even if the exporter itself is a synchronized object.
    /// The client can ensure proper synchronization by locking on <see cref="IPythonBuffer.Object"/>.
    /// </item>
    /// <item>
    /// The buffer can be pinned (fixed) by obtaining a memory handle by calling method <see cref="Pin"/>.
    /// The client should make sure that all obtained memory handles are disposed before the buffer itself is disposed.
    /// </item>
    /// <item>
    /// The buffer may be larger than 2 GB. The whole of such a buffer is accessible as a tensor span.
    /// Clients that process the data piece by piece should use <see cref="PythonBufferExtensions.EnumerateChunks"/>,
    /// and those that need random access, <see cref="PythonBufferExtensions.AsReadOnlySpan(IPythonBuffer, nint, int)"/>.
    /// </item>
    /// <item>
    /// Exporters can derive from <see cref="ContiguousBuffer"/> or <see cref="UnmanagedBuffer"/>
    /// rather than implement the interface from scratch.
    /// </item>
    /// </list>
    /// </remarks>
    public interface IPythonBuffer : IDisposable {
        /// <summary>
        /// A reference to the exporting object.
        /// </summary>
        object Object { get; }

        /// <summary>
        /// Indicates whether only read access is permitted.
        /// For writable buffers this is false.
        /// </summary>
        bool IsReadOnly { get; }

        /// <summary>
        /// Length in bytes of the memory exposed by the buffer.
        /// </summary>
        /// <remarks>
        /// If the buffer is contiguous (<see cref="Strides"/> is null), it is equal to the number of bytes of data in the buffer.
        /// If it is greater than <see cref="int.MaxValue"/>, the memory is not accessible through <see cref="AsReadOnlySpan"/>.
        /// </remarks>
        nint MemoryLength { get; }

        /// <summary>
        /// Read-only access to binary buffer data. Apart from indirect buffers, all of buffer data lies within the span,
        /// although if strides are used, not all of span data have to be buffer data.
        /// </summary>
        /// <exception cref="OverflowException">
        /// The memory is too large for a span (<see cref="MemoryLength"/> is greater than <see cref="int.MaxValue"/>).
        /// </exception>
        ReadOnlySpan<byte> AsReadOnlySpan();

        /// <summary>
        /// Writable access to the same data as provided by <see cref="AsReadOnlySpan"/>.
        /// May only be used if <see cref="IsReadOnly"/> is false.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// Thrown if accessed on a read-only buffer (<see cref="IsReadOnly"/> is true).
        /// </exception>
        /// <exception cref="OverflowException">
        /// The memory is too large for a span (<see cref="MemoryLength"/> is greater than <see cref="int.MaxValue"/>).
        /// </exception>
        Span<byte> AsSpan();

        /// <summary>
        /// Read-only access to the same memory as provided by <see cref="AsReadOnlySpan"/>, but without the limit of its size.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The tensor is always one-dimensional and dense: it represents the raw memory, not the structure of the data in it,
        /// which is described only by <see cref="Offset"/>, <see cref="Shape"/>, and <see cref="Strides"/>.
        /// To obtain a tensor of buffer items, use <c>AsReadOnlyTensorSpan&lt;T&gt;</c>, available on .NET.
        /// </para>
        /// <para>
        /// A tensor span is much larger than a regular span and more expensive to create, therefore it should be avoided for small buffers.
        /// The default implementation is sufficient for the exporters whose memory always fits in a regular span.
        /// </para>
        /// </remarks>
#if NET
        ReadOnlyTensorSpan<byte> AsReadOnlyTensorSpan() => new(AsReadOnlySpan());
#else
        ReadOnlyTensorSpan<byte> AsReadOnlyTensorSpan();
#endif

        /// <summary>
        /// Writable access to the same memory as provided by <see cref="AsReadOnlyTensorSpan"/>.
        /// May only be used if <see cref="IsReadOnly"/> is false.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// Thrown if accessed on a read-only buffer (<see cref="IsReadOnly"/> is true).
        /// </exception>
#if NET
        TensorSpan<byte> AsTensorSpan() => new(AsSpan());
#else
        TensorSpan<byte> AsTensorSpan();
#endif

        /// <summary>
        /// Creates a handle for the buffer memory exposed through <see cref="AsReadOnlySpan"/>.
        /// If the buffer is backed by managed memory, the garbage collector will not move the memory
        /// until the returned handle is disposed. This enables you to retrieve and use the buffers's address.
        /// </summary>
        /// <returns>A handle for the <see cref="IPythonBuffer"/> object.</returns>
        /// <exception cref="BufferException">
        /// Buffers backed by memory on the stack cannot be pinned.
        /// </exception>
        MemoryHandle Pin();

        /// <summary>
        /// Offset (in bytes) of the first logical element in the buffer with respect to the beginning of
        /// the byte span. For non-strided buffers it is always 0.
        /// </summary>
        nint Offset { get; }

        /// <summary>
        /// String describing the format of a single element, using element codes as defined in the 'struct' module.
        /// Value null implies unformatted, byte-oriented data access.
        /// </summary>
        /// <seealso href="https://docs.python.org/3/c-api/buffer.html#c.Py_buffer.format"/>
        /// <seealso href="https://docs.python.org/3/library/struct.html#format-strings"/>
        string? Format { get; }

        /// <summary>
        /// Total number of elements in the buffer.
        /// Equal to a product of all dimension lengths as defined by <see cref="Shape"/>, if Shape is not null.
        /// </summary>
        /// <remarks>
        /// Can be used to calculate number of bytes of data in the buffer (len).
        /// (equal to ItemCount * ItemSize).
        /// </remarks>
        /// <seealso href="https://docs.python.org/3/c-api/buffer.html#c.Py_buffer.len"/>
        nint ItemCount { get; }

        /// <summary>
        /// Size in bytes of one element. It matches the element <see cref="Format"/>.
        /// If Format is null (indicating unformatted access), it matches the original element type.
        /// </summary>
        /// <seealso href="https://docs.python.org/3/c-api/buffer.html#c.Py_buffer.itemsize"/>
        int ItemSize { get; }

        /// <summary>
        /// Number of dimensions of the buffer (e.g. array rank).
        /// 0 for single values, 1 for simple arrays, 2 and more for ND-arrays.
        /// Maximum number of dimensions is 64.
        /// </summary>
        /// <seealso href="https://docs.python.org/3/c-api/buffer.html#c.Py_buffer.ndim"/>
        int NumOfDims { get; }

        /// <summary>
        /// A list of number of elements in each dimension.
        /// If null, it implies a scalar or a simple 1-dimensional array.
        /// </summary>
        /// <seealso href="https://docs.python.org/3/c-api/buffer.html#c.Py_buffer.shape"/>
        IReadOnlyList<nint>? Shape { get; }

        /// <summary>
        /// For each dimension, a value indicating how many bytes to skip to get to the next element.
        /// If null, it implies a scalar or a contiguous n-dimensional array.
        /// </summary>
        /// <seealso href="https://docs.python.org/3/c-api/buffer.html#c.Py_buffer.strides"/>
        IReadOnlyList<nint>? Strides { get; }

        /// <summary>
        /// For each dimension, it provides information how to find the start of data in its subdimension.
        /// If null, it implies that all buffer data lies within the span provided by <see cref="AsReadOnlySpan()"/>
        /// and can be accessed by simple offset calculations (no pointer dereferencing).
        /// </summary>
        /// <seealso href="https://docs.python.org/3/c-api/buffer.html#c.Py_buffer.suboffsets"/>
        IReadOnlyList<nint>? SubOffsets { get; }
    }

    public static class PythonBufferExtensions {
        /// <summary>
        /// Number of bytes of data in the buffer (len).
        /// </summary>
        /// <seealso href="https://docs.python.org/3/c-api/buffer.html#c.Py_buffer.len"/>
        public static nint NumBytes(this IPythonBuffer buffer)
            => buffer.ItemCount * buffer.ItemSize;

        /// <summary>
        /// Number of bytes of data in the buffer (len), for clients that cannot handle more than 2 GB.
        /// </summary>
        /// <exception cref="OverflowException">
        /// The buffer has more than <see cref="int.MaxValue"/> bytes of data.
        /// </exception>
        public static int NumBytesAsInt32(this IPythonBuffer buffer)
            => checked((int)buffer.NumBytes());

        /// <summary>
        /// Read-only access to a part of buffer memory, which may lie beyond the first 2 GB.
        /// </summary>
        /// <param name="buffer">The buffer to access.</param>
        /// <param name="offset">Offset in bytes from the beginning of buffer memory, not from <see cref="IPythonBuffer.Offset"/>.</param>
        /// <param name="length">Length of the part in bytes.</param>
        public static ReadOnlySpan<byte> AsReadOnlySpan(this IPythonBuffer buffer, nint offset, int length) {
            if (buffer.MemoryLength > int.MaxValue) return GetLargeSpan(buffer, offset, length);
            return buffer.AsReadOnlySpan().Slice(checked((int)offset), length);
        }

        /// <summary>
        /// Writable access to a part of buffer memory, which may lie beyond the first 2 GB.
        /// </summary>
        /// <inheritdoc cref="AsReadOnlySpan(IPythonBuffer, nint, int)"/>
        public static Span<byte> AsSpan(this IPythonBuffer buffer, nint offset, int length) {
            if (buffer.MemoryLength > int.MaxValue) return GetLargeWritableSpan(buffer, offset, length);
            return buffer.AsSpan().Slice(checked((int)offset), length);
        }

        // Separate methods, so that the callers do not reserve and clear stack space for a tensor span if the buffer is small.

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ReadOnlySpan<byte> GetLargeSpan(IPythonBuffer buffer, nint offset, int length) {
            ReadOnlyTensorSpan<byte> memory = buffer.AsReadOnlyTensorSpan();
            CheckRange(offset, length, memory.FlattenedLength);
#if NET
            // Not memory.GetSpan([offset], length), which takes much longer, because it supports tensors of any shape.
            if (!memory.IsDense) ThrowNotContiguous();
            return MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref Unsafe.AsRef(in TensorMarshal.GetReference(memory)), offset), length);
#else
            return length == 0 ? default : memory.GetSpan([offset], length);
#endif
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Span<byte> GetLargeWritableSpan(IPythonBuffer buffer, nint offset, int length) {
            TensorSpan<byte> memory = buffer.AsTensorSpan();
            CheckRange(offset, length, memory.FlattenedLength);
#if NET
            if (!memory.IsDense) ThrowNotContiguous();
            return MemoryMarshal.CreateSpan(ref Unsafe.Add(ref TensorMarshal.GetReference(memory), offset), length);
#else
            return length == 0 ? default : memory.GetSpan([offset], length);
#endif
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CheckRange(nint offset, int length, nint total) {
            if ((nuint)offset > (nuint)total) ThrowArgumentOutOfRange(nameof(offset));
            if ((nuint)length > (nuint)(total - offset)) ThrowArgumentOutOfRange(nameof(length));
        }

        [DoesNotReturn]
        private static void ThrowArgumentOutOfRange(string paramName)
            => throw new ArgumentOutOfRangeException(paramName);

#if NET
        [DoesNotReturn]
        private static void ThrowNotContiguous()
            => throw new InvalidOperationException("buffer memory is not contiguous");
#endif

#if NET
        /// <summary>
        /// Read-only access to buffer items as a tensor of the same shape as the buffer.
        /// </summary>
        /// <typeparam name="T">
        /// Type of the items. Its size must be equal to <see cref="IPythonBuffer.ItemSize"/>;
        /// it is up to the client to verify that the type corresponds to <see cref="IPythonBuffer.Format"/>.
        /// </typeparam>
        /// <remarks>
        /// The buffer must be requested with <see cref="BufferFlags.StridedRO"/>, or else its shape is not reported.
        /// A scalar is represented as a tensor with one dimension of length 1.
        /// </remarks>
        /// <exception cref="ArgumentException">
        /// The layout of the data is not supported by tensors: negative or overlapping strides,
        /// or strides that are not a multiple of the item size.
        /// </exception>
        public static ReadOnlyTensorSpan<T> AsReadOnlyTensorSpan<T>(this IPythonBuffer buffer) where T : unmanaged {
            ReadOnlyTensorSpan<byte> memory = buffer.AsReadOnlyTensorSpan();
            return CreateItemTensorSpan<T>(buffer, ref Unsafe.AsRef(in TensorMarshal.GetReference(memory)), memory.IsPinned);
        }

        /// <summary>
        /// Writable access to buffer items as a tensor of the same shape as the buffer.
        /// </summary>
        /// <inheritdoc cref="AsReadOnlyTensorSpan{T}"/>
        public static TensorSpan<T> AsTensorSpan<T>(this IPythonBuffer buffer) where T : unmanaged {
            TensorSpan<byte> memory = buffer.AsTensorSpan();
            return CreateItemTensorSpan<T>(buffer, ref Unsafe.AsRef(in TensorMarshal.GetReference(memory)), memory.IsPinned);
        }

        private static TensorSpan<T> CreateItemTensorSpan<T>(IPythonBuffer buffer, ref byte memory, bool pinned) where T : unmanaged {
            int itemSize = buffer.ItemSize;
            if (itemSize != Unsafe.SizeOf<T>()) throw new ArgumentException($"size of {typeof(T)} does not match the item size {itemSize}");
            if (buffer.SubOffsets is not null) throw new NotImplementedException("buffers with suboffsets are not supported");
            if (buffer.ItemCount == 0) return default;

            IReadOnlyList<nint>? shape = buffer.Shape;
            nint[] lengths = shape is null || shape.Count == 0 ? [buffer.ItemCount] : [.. shape];
            nint[] strides = [];
            if (buffer.Strides is IReadOnlyList<nint> byteStrides) {
                strides = new nint[lengths.Length];
                for (int i = 0; i < strides.Length; i++) {
                    if (lengths[i] == 1) continue; // tensors require 0 here; protocol buffers may have any value
                    (strides[i], nint remainder) = Math.DivRem(byteStrides[i], itemSize);
                    if (remainder != 0) throw new ArgumentException("strides are not a multiple of the item size");
                }
            }

            nint available = (buffer.MemoryLength - buffer.Offset) / itemSize;
            ref T first = ref Unsafe.As<byte, T>(ref Unsafe.Add(ref memory, buffer.Offset));
            return TensorMarshal.CreateTensorSpan(ref first, available, lengths, strides, pinned);
        }
#else
        /// <summary>
        /// Passes the data to a consumer that accepts only arrays, in blocks of limited length.
        /// </summary>
        internal static void CopyInBlocks(this IPythonBuffer buffer, Action<byte[], int> consume) {
            byte[] block = new byte[(int)Math.Min((long)buffer.NumBytes(), 0x10000)];
            foreach (ReadOnlySpan<byte> chunk in buffer.EnumerateChunks()) {
                for (int start = 0; start < chunk.Length; start += block.Length) {
                    int length = Math.Min(block.Length, chunk.Length - start);
                    chunk.Slice(start, length).CopyTo(block);
                    consume(block, length);
                }
            }
        }
#endif

        /// <summary>
        /// Enumerates buffer data as spans of contiguous bytes, each as long as possible.
        /// </summary>
        /// <remarks>
        /// This is the preferred way of processing data that may be larger than 2 GB, or not contiguous.
        /// If the buffer is contiguous and its memory fits in a regular span, all the data is provided as a single span.
        /// Buffer items are never divided between spans. The spans are not empty.
        /// </remarks>
        public static BufferChunkEnumerator EnumerateChunks(this IPythonBuffer buffer)
            => new BufferChunkEnumerator(buffer);

        public static BufferBytesEnumerator EnumerateBytes(this IPythonBuffer buffer)
            => new BufferBytesEnumerator(buffer);

        public static BufferEnumerator EnumerateItemData(this IPythonBuffer buffer)
            => new BufferEnumerator(buffer, chunkSize: buffer.ItemSize);

        /// <summary>
        /// Checks if the data in buffer uses a contiguous memory block. If the buffer uses more than one dimension,
        /// the data is organized according to the C multi-dimensional array layout.
        /// </summary>
        /// <remarks>
        /// This does not directly correspond to the <see cref="BufferFlags.CContiguous"/> flag.
        /// Buffers requested with purely such flag are only guaranteed to have contiguous data in the lowest dimension.
        /// Flag <see cref="BufferFlags.Contig"/>, on the other hand, does guarante a fully C-contiguous data block.
        /// </remarks>
        public static bool IsCContiguous(this IPythonBuffer buffer) {
            Debug.Assert(buffer.Strides != null || buffer.Offset == 0);
            return buffer.Strides == null;
        }

        public static byte[] ToArray(this IPythonBuffer buffer) {
            if (buffer.IsCContiguous()) {
                return buffer.AsReadOnlySpan().ToArray();
            } else {
                var bytes = new byte[buffer.NumBytesAsInt32()];
                buffer.CopyTo(bytes);
                return bytes;
            }
        }

        public static void CopyTo(this IPythonBuffer buffer, Span<byte> dest) {
            if (buffer.IsCContiguous()) {
                buffer.AsReadOnlySpan().CopyTo(dest);
            } else {
                foreach (ReadOnlySpan<byte> chunk in buffer.EnumerateChunks()) {
                    chunk.CopyTo(dest);
                    dest = dest.Slice(chunk.Length);
                }
            }
        }

        /// <summary>
        /// Obtain the underlying array, if possible.
        /// The returned array is unsafe because it should not be written to.
        /// </summary>
        internal static byte[]? AsUnsafeArray(this IPythonBuffer buffer) {
            if (!buffer.IsCContiguous() || buffer.MemoryLength > int.MaxValue)
                return null;

            ReadOnlySpan<byte> bufdata = buffer.AsReadOnlySpan();
            if (buffer.Object is Bytes b) {
                if (b.UnsafeByteArray.AsSpan() == bufdata)
                    return b.UnsafeByteArray;
            } else if (buffer.Object is ByteArray ba) {
                byte[] arrdata = ba.UnsafeByteList.Data;
                if (arrdata.AsSpan() == bufdata)
                    return arrdata;
            } else if (buffer.Object is Memory<byte> mem) {
                if (MemoryMarshal.TryGetArray(mem, out ArraySegment<byte> seg) && seg.Array is not null && seg.Array.AsSpan() == bufdata)
                    return seg.Array;
            } else if (buffer.Object is ReadOnlyMemory<byte> rom) {
                if (MemoryMarshal.TryGetArray(rom, out ArraySegment<byte> seg) && seg.Array is not null && seg.Array.AsSpan() == bufdata)
                    return seg.Array;
            }

            return null;
        }

        /// <summary>
        /// Obtain the underlying writable array, if possible.
        /// The returned array is unsafe because it can be longer than the buffer.
        /// </summary>
        internal static byte[]? AsUnsafeWritableArray(this IPythonBuffer buffer) {
            if (!buffer.IsCContiguous() || buffer.IsReadOnly || buffer.MemoryLength > int.MaxValue)
                return null;

            Span<byte> bufdata = buffer.AsSpan();
            if (buffer.Object is ByteArray ba) {
                byte[] arrdata = ba.UnsafeByteList.Data;
                if (UseSameMemory(arrdata, bufdata))
                    return arrdata;
            } else if (buffer.Object is Memory<byte> mem) {
                if (MemoryMarshal.TryGetArray(mem, out ArraySegment<byte> seg) && seg.Array is not null && UseSameMemory(seg.Array, bufdata))
                    return seg.Array;
            }

            return null;
        }

        private static bool UseSameMemory(byte[] arr, ReadOnlySpan<byte> span)
            => arr.Length >= span.Length && arr.AsSpan(0, span.Length) == span;

        /// <summary>
        /// Converts <see cref="IPythonBuffer.Shape"/> or <see cref="IPythonBuffer.Strides"/> to a tuple of Python integers.
        /// </summary>
        internal static PythonTuple ToPythonTuple(this IReadOnlyList<nint> values) {
            var items = new object[values.Count];
            for (int i = 0; i < items.Length; i++) {
                items[i] = PythonOps.ToPython(values[i]);
            }
            return PythonTuple.MakeTuple(items);
        }
    }

    /// <summary>
    /// Enumerates buffer data in the logical order as spans of contiguous bytes, each as long as possible.
    /// </summary>
    /// <seealso cref="PythonBufferExtensions.EnumerateChunks"/>
    public ref struct BufferChunkEnumerator {
        // The address of the enumerator or of any of its fields must not be passed to a method that may be not inlined.
        // Otherwise the JIT keeps the whole enumerator in memory rather than in registers, which makes it considerably slower.

        // Contiguous data of large buffers is divided into chunks of about this length.
        // A power of two, so that a chunk is a whole number of vectors, hash blocks, etc.
        private const int LargeChunkLength = 1 << 30;

        private readonly IPythonBuffer _buffer;
        private readonly int _maxChunkLength;

        // A part of buffer memory that contains the current chunk. It is all of the memory, unless that does not fit in a span.
        private ReadOnlySpan<byte> _window;
        private nint _windowOffset;

        // The data consists of runs of contiguous bytes, repeated in the innermost dimension that is not contiguous,
        // and possibly in the outer dimensions.
        private readonly nint _runLength;
        private readonly nint _runStride;
        private readonly nint _runCount;
        private OuterDimensions? _outer;
        private nint _nextRunOffset;
        private nint _runsLeft;

        private nint _nextOffset;
        private nint _bytesLeft; // in the current run
        private ReadOnlySpan<byte> _current;

        public BufferChunkEnumerator(IPythonBuffer buffer) {
            _buffer = buffer;

            nint memoryLength = buffer.MemoryLength;
            if (memoryLength <= int.MaxValue) {
                _maxChunkLength = int.MaxValue;
                _window = buffer.AsReadOnlySpan();
            } else {
                int itemSize = buffer.ItemSize;
                _maxChunkLength = Math.Max(itemSize, LargeChunkLength / itemSize * itemSize);
            }

            IReadOnlyList<nint>? strides = buffer.Strides;
            if (strides is null) {
                Debug.Assert(buffer.Offset == 0);
                _runLength = memoryLength;
                _runsLeft = memoryLength > 0 ? 1 : 0;
                return;
            }

            if (buffer.SubOffsets is not null)
                throw new NotImplementedException("buffers with suboffsets are not supported");

            _runLength = buffer.ItemSize;
            if (_runLength == 0 || buffer.ItemCount == 0) return;

            IReadOnlyList<nint> shape = buffer.Shape ?? throw new BufferException("buffer has strides but no shape");
            int dim = shape.Count - 1;
            while (dim >= 0 && (shape[dim] == 1 || strides[dim] == _runLength)) {
                _runLength *= shape[dim--];
            }

            _nextRunOffset = buffer.Offset;
            if (dim >= 0) {
                _runCount = shape[dim];
                _runStride = strides[dim];
                if (dim > 0) _outer = new OuterDimensions(shape, strides, dim, buffer.Offset);
            } else {
                _runCount = 1;
            }
            _runsLeft = _runCount;
        }

        public readonly ReadOnlySpan<byte> Current => _current;

        public bool MoveNext() {
            if (_bytesLeft == 0 && !MoveToNextRun()) return false;

            int length = (int)Math.Min(_bytesLeft, _maxChunkLength);
            nint start = _nextOffset - _windowOffset;
            if (start < 0 || start > _window.Length - length) {
                _window = GetWindow(_buffer, _nextOffset, length, backwards: _runStride < 0, out nint windowOffset);
                _windowOffset = windowOffset;
                start = _nextOffset - windowOffset;
            }
            _current = _window.Slice((int)start, length);

            _nextOffset += length;
            _bytesLeft -= length;
            return true;
        }

        private bool MoveToNextRun() {
            if (_runsLeft == 0) {
                if (_outer is null) return false;
                if (!_outer.MoveNext(out nint offset)) {
                    _outer = null;
                    return false;
                }
                _nextRunOffset = offset;
                _runsLeft = _runCount;
            }
            _runsLeft--;
            _nextOffset = _nextRunOffset;
            _nextRunOffset += _runStride;
            _bytesLeft = _runLength;
            return true;
        }

        // Obtaining a part of a large buffer is expensive in comparison to slicing a span, so the window should serve
        // as many chunks as possible: it extends to the maximum length in the direction of the enumeration.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ReadOnlySpan<byte> GetWindow(IPythonBuffer buffer, nint chunkOffset, int chunkLength, bool backwards, out nint windowOffset) {
            windowOffset = backwards ? (nint)Math.Max(0, chunkOffset - (int.MaxValue - chunkLength)) : chunkOffset;
            int length = (int)Math.Min(buffer.MemoryLength - windowOffset, int.MaxValue);
            return buffer.AsReadOnlySpan(windowOffset, length); // throws if the structure of the buffer is not valid
        }

        public readonly BufferChunkEnumerator GetEnumerator() => this;

        /// <summary>
        /// Position in the dimensions other than the one handled by the enumerator itself. Needed rarely, so not a part of it.
        /// </summary>
        private sealed class OuterDimensions {
            private readonly IReadOnlyList<nint> _shape;
            private readonly IReadOnlyList<nint> _strides;
            private readonly nint[] _index;
            private nint _offset;

            public OuterDimensions(IReadOnlyList<nint> shape, IReadOnlyList<nint> strides, int count, nint offset) {
                _shape = shape;
                _strides = strides;
                _index = new nint[count];
                _offset = offset;
            }

            public bool MoveNext(out nint offset) {
                for (int dim = _index.Length - 1; dim >= 0; dim--) {
                    _offset += _strides[dim];
                    if (++_index[dim] < _shape[dim]) {
                        offset = _offset;
                        return true;
                    }
                    _offset -= _index[dim] * _strides[dim];
                    _index[dim] = 0;
                }
                offset = _offset;
                return false;
            }
        }
    }

    /// <summary>
    /// Enumerates buffer data in the logical order as individual bytes.
    /// </summary>
    public ref struct BufferBytesEnumerator {
        private BufferChunkEnumerator _chunks;
        private ReadOnlySpan<byte> _chunk;
        private int _position;

        public BufferBytesEnumerator(IPythonBuffer buffer) {
            _chunks = new BufferChunkEnumerator(buffer);
            _position = -1;
        }

        public readonly byte Current => _chunk[_position];

        public bool MoveNext() {
            if (++_position < _chunk.Length) return true;
            return MoveToNextChunk();
        }

        private bool MoveToNextChunk() {
            _position = -1;
            _chunk = default;
            if (!_chunks.MoveNext()) return false;
            _position = 0;
            _chunk = _chunks.Current;
            return true;
        }

        public readonly BufferBytesEnumerator GetEnumerator() => this;
    }

    /// <summary>
    /// Enumerates buffer data in the logical order as spans of equal length.
    /// </summary>
    public ref struct BufferEnumerator {
        private readonly int _chunkSize;
        private BufferChunkEnumerator _chunks;
        private ReadOnlySpan<byte> _rest; // starts with the current item

        /// <param name="buffer">The buffer to enumerate.</param>
        /// <param name="chunkSize">Length of the spans in bytes; a divisor of <see cref="IPythonBuffer.ItemSize"/>.</param>
        public BufferEnumerator(IPythonBuffer buffer, int chunkSize) {
            _chunkSize = chunkSize;
            _chunks = new BufferChunkEnumerator(buffer);
        }

        public readonly ReadOnlySpan<byte> Current => _rest.Slice(0, _chunkSize);

        public bool MoveNext() {
            if (_rest.Length > _chunkSize) {
                _rest = _rest.Slice(_chunkSize);
                return true;
            }
            bool found = _chunks.MoveNext();
            _rest = found ? _chunks.Current : default;
            return found;
        }

        public readonly BufferEnumerator GetEnumerator() => this;
    }
}
