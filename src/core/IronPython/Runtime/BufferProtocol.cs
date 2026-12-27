// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

using IronPython.Runtime.Exceptions;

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
    /// The buffer can be larger than 2 GB. Clients that need all data at once and cannot handle that much
    /// use <see cref="AsReadOnlySpan()"/>. Other clients access the memory through windows, that is, spans of the parts being processed:
    /// <see cref="PythonBufferExtensions.EnumerateChunks"/> to process the data in order,
    /// or <see cref="AsReadOnlySpan(nint, int)"/> for random access.
    /// </item>
    /// </list>
    /// <para>
    /// Exporters should not implement this interface from scratch, but derive from <see cref="UnmanagedPythonBuffer"/>
    /// or <see cref="MemoryPythonBuffer{T}"/>, which check the bounds of every window.
    /// </para>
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
        /// Length in bytes of the contiguous memory block that is accessible through spans.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Apart from indirect buffers, all of buffer data lies within the block. If <see cref="Strides"/> is null, the block
        /// consists of nothing but the data, so its length is equal to <see cref="PythonBufferExtensions.NumBytes"/>.
        /// </para>
        /// <para>
        /// If strides are used, the length is unrelated to the number of bytes of data. The block may contain other bytes too,
        /// also before the first element (see <see cref="Offset"/>), and elements may overlap.
        /// Every element has to lie within the block.
        /// </para>
        /// </remarks>
        nint MemoryLength { get; }

        /// <summary>
        /// Read-only access to the whole memory block at once.
        /// </summary>
        /// <exception cref="OverflowException">
        /// The block is longer than <see cref="int.MaxValue"/> bytes.
        /// </exception>
        ReadOnlySpan<byte> AsReadOnlySpan();

        /// <summary>
        /// Read-only access to a part of the memory block.
        /// </summary>
        /// <param name="start">
        /// Offset (in bytes) from the beginning of the block.
        /// </param>
        /// <param name="length">
        /// Length of the part in bytes.
        /// </param>
        /// <exception cref="ArgumentOutOfRangeException">
        /// The part does not lie within the block.
        /// </exception>
        ReadOnlySpan<byte> AsReadOnlySpan(nint start, int length);

        /// <summary>
        /// Writable access to the same memory as provided by <see cref="AsReadOnlySpan()"/>.
        /// May only be used if <see cref="IsReadOnly"/> is false.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// Thrown if accessed on a read-only buffer (<see cref="IsReadOnly"/> is true).
        /// </exception>
        /// <exception cref="OverflowException">
        /// The block is longer than <see cref="int.MaxValue"/> bytes.
        /// </exception>
        Span<byte> AsSpan();

        /// <summary>
        /// Writable access to the same memory as provided by <see cref="AsReadOnlySpan(nint, int)"/>.
        /// May only be used if <see cref="IsReadOnly"/> is false.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// Thrown if accessed on a read-only buffer (<see cref="IsReadOnly"/> is true).
        /// </exception>
        /// <exception cref="ArgumentOutOfRangeException">
        /// The part does not lie within the block.
        /// </exception>
        Span<byte> AsSpan(nint start, int length);

        /// <summary>
        /// Creates a handle for the buffer memory exposed through <see cref="AsReadOnlySpan()"/>.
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
        /// the memory block. For non-strided buffers it is always 0.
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
        /// If null, it implies that all buffer data lies within the memory block provided by <see cref="AsReadOnlySpan()"/>
        /// and can be accessed by simple offset calculations (no pointer dereferencing).
        /// </summary>
        /// <seealso href="https://docs.python.org/3/c-api/buffer.html#c.Py_buffer.suboffsets"/>
        IReadOnlyList<nint>? SubOffsets { get; }
    }

    public static class PythonBufferExtensions {
        /// <summary>
        /// The default maximum length of a piece of data returned by <see cref="EnumerateChunks"/>.
        /// </summary>
        /// <remarks>
        /// A power of two, so that chunk boundaries do not split words when bytes are processed several at a time.
        /// Being well below the maximum length of a span, it lets the client do simple arithmetic on lengths without overflows.
        /// </remarks>
        public const int DefaultChunkLength = 1 << 30;

#if !NET
        /// <summary>
        /// Maximum length of a chunk to be copied to a pooled array, for APIs that do not support spans.
        /// </summary>
        internal const int CopyChunkLength = 1 << 16;
#endif

        /// <summary>
        /// Number of bytes of data in the buffer (len).
        /// </summary>
        /// <remarks>
        /// Clients that cannot handle more than 2 GB should use <see cref="NumBytesInt32"/> instead of casting the result.
        /// </remarks>
        /// <seealso href="https://docs.python.org/3/c-api/buffer.html#c.Py_buffer.len"/>
        public static nint NumBytes(this IPythonBuffer buffer)
            => checked(buffer.ItemCount * buffer.ItemSize);

        /// <summary>
        /// Number of bytes of data in the buffer (len), for clients that cannot handle more than 2 GB.
        /// </summary>
        /// <exception cref="OverflowException">
        /// The buffer has more than <see cref="int.MaxValue"/> bytes of data.
        /// </exception>
        public static int NumBytesInt32(this IPythonBuffer buffer)
            => checked((int)buffer.NumBytes());

        /// <summary>
        /// Enumerates the buffer data as consecutive pieces of contiguous memory.
        /// </summary>
        /// <param name="buffer">
        /// The buffer, which can be of any size and any structure except for indirect.
        /// </param>
        /// <param name="maxLength">
        /// The maximum length of a chunk in bytes.
        /// </param>
        /// <remarks>
        /// <para>
        /// A C-contiguous buffer is returned as one chunk if it is not longer than <paramref name="maxLength"/>.
        /// Otherwise all chunks but the last one have the same length.
        /// The data of a strided buffer is returned in the logical order of elements, adjacent elements being merged into one chunk.
        /// </para>
        /// <para>
        /// An element is never split between chunks, unless it is itself longer than <paramref name="maxLength"/>.
        /// Chunks are never empty, therefore an empty buffer has none.
        /// </para>
        /// </remarks>
        public static BufferChunks EnumerateChunks(this IPythonBuffer buffer, int maxLength = DefaultChunkLength)
            => new BufferChunks(buffer, maxLength);

        /// <summary>
        /// Enumerates the buffer data as consecutive pieces of contiguous writable memory.
        /// </summary>
        /// <remarks>
        /// The pieces are the same as those returned by <see cref="EnumerateChunks"/>.
        /// </remarks>
        /// <exception cref="InvalidOperationException">
        /// Thrown during the enumeration if the buffer is read-only.
        /// </exception>
        public static WritableBufferChunks EnumerateWritableChunks(this IPythonBuffer buffer, int maxLength = DefaultChunkLength)
            => new WritableBufferChunks(buffer, maxLength);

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
                var bytes = new byte[buffer.NumBytesInt32()];
                buffer.CopyTo(bytes);
                return bytes;
            }
        }

        public static void CopyTo(this IPythonBuffer buffer, Span<byte> dest) {
            if (buffer.IsCContiguous()) {
                buffer.AsReadOnlySpan().CopyTo(dest);
            } else {
                foreach (ReadOnlySpan<byte> chunk in buffer.EnumerateChunks()) {
                    if (chunk.Length == 1) {
                        dest[0] = chunk[0]; // common for bytes with a step
                    } else {
                        chunk.CopyTo(dest);
                    }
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
    }

    /// <summary>
    /// Buffer data to be enumerated as pieces of contiguous memory.
    /// </summary>
    /// <seealso cref="PythonBufferExtensions.EnumerateChunks"/>
    public readonly struct BufferChunks {
        private readonly IPythonBuffer _buffer;
        private readonly int _maxLength;

        internal BufferChunks(IPythonBuffer buffer, int maxLength) {
            _buffer = buffer;
            _maxLength = maxLength;
        }

        public BufferChunkEnumerator GetEnumerator() => new BufferChunkEnumerator(_buffer, _maxLength);
    }

    /// <summary>
    /// Enumerates buffer data as pieces of contiguous memory.
    /// </summary>
    /// <seealso cref="PythonBufferExtensions.EnumerateChunks"/>
    public ref struct BufferChunkEnumerator {
        // Small buffers are read faster if the JIT can keep the enumerator in registers rather than in memory. Therefore
        // the address of the enumerator or of any of its fields must not be passed to a method that may be not inlined.

        private struct Dimension {
            public nint Count;
            public nint Stride;
            public nint Index;
        }

        private readonly IPythonBuffer _buffer;
        private readonly int _maxLength;

        // The buffer consists of runs, being contiguous parts of equal length. A C-contiguous buffer is one run.
        private readonly nint _runLength;
        private nint _runRemaining; // number of bytes from the next chunk to the end of the run
        private nint _position;     // offset of the next chunk
        private ReadOnlySpan<byte> _current;

        // Used by strided buffers only
        private readonly ReadOnlySpan<byte> _memory; // the whole memory block, or empty if it is too long for a span
        private nint _runStart;
        private Dimension[]? _dimensions; // iterated from the first to the last, null if there are no more runs

        internal BufferChunkEnumerator(IPythonBuffer buffer, int maxLength) {
            if (maxLength <= 0) throw new ArgumentOutOfRangeException(nameof(maxLength));

            _buffer = buffer;
            IReadOnlyList<nint>? strides = buffer.Strides;
            if (strides == null) {
                Debug.Assert(buffer.Offset == 0);
                _runRemaining = _runLength = buffer.MemoryLength;
            } else {
                _dimensions = GetDimensions(buffer, strides, out nint runLength);
                _runRemaining = _runLength = runLength;
                _position = _runStart = buffer.Offset;
                if (buffer.MemoryLength <= int.MaxValue) {
                    _memory = buffer.AsReadOnlySpan();
                }
            }

            if (_runLength > maxLength) {
                int itemSize = buffer.ItemSize;
                if (itemSize > 1 && itemSize < maxLength) {
                    maxLength -= maxLength % itemSize;
                }
            }
            _maxLength = maxLength;
        }

        /// <summary>
        /// Gets the dimensions that need to be iterated over, starting from the innermost one, which changes fastest.
        /// </summary>
        /// <returns>
        /// The dimensions, or null if the buffer has no data. The array may be empty if all data is contiguous.
        /// </returns>
        private static Dimension[]? GetDimensions(IPythonBuffer buffer, IReadOnlyList<nint> strides, out nint runLength) {
            if (buffer.SubOffsets != null)
                throw new NotImplementedException("buffers with suboffsets are not supported");

            IReadOnlyList<nint> shape = buffer.Shape ?? throw new BufferException("strides without shape");

            runLength = buffer.ItemSize;
            var dimensions = new Dimension[shape.Count];
            int n = 0;
            for (int i = shape.Count - 1; i >= 0; i--) {
                nint count = shape[i];
                nint stride = strides[i];
                if (count == 0) {
                    runLength = 0;
                } else if (count == 1) {
                    // nothing to iterate over
                } else if (n == 0 && stride == runLength) {
                    runLength *= count;
                } else if (n > 0 && stride == dimensions[n - 1].Count * dimensions[n - 1].Stride) {
                    // continues where the inner dimension ends
                    dimensions[n - 1].Count *= count;
                } else {
                    dimensions[n++] = new Dimension { Count = count, Stride = stride };
                }
            }

            if (runLength == 0) return null;
            Array.Resize(ref dimensions, n);
            return dimensions;
        }

        /// <summary>
        /// The current piece of data. It is never empty.
        /// </summary>
        public readonly ReadOnlySpan<byte> Current => _current;

        public bool MoveNext() {
            if (!MoveNext(out nint start, out int length)) return false;
            // Not a conditional expression, which also makes the JIT keep the enumerator in memory (.NET 10).
            if (_memory.IsEmpty) {
                _current = _buffer.AsReadOnlySpan(start, length);
            } else {
                _current = _memory.Slice(checked((int)start), length);
            }
            return true;
        }

        /// <summary>
        /// Gets the location of the next chunk without accessing the memory.
        /// </summary>
        internal bool MoveNext(out nint start, out int length) {
            start = _position;
            length = 0;
            if (_runRemaining == 0) {
                if (!MoveToNextRun()) return false;
                start = _position;
            }

            length = _runRemaining < _maxLength ? (int)_runRemaining : _maxLength;
            _position += length;
            _runRemaining -= length;
            return true;
        }

        private bool MoveToNextRun() {
            if (_dimensions == null) return false;

            nint runStart = _runStart;
            if (!MoveToNextIndex(_dimensions, ref runStart)) {
                _dimensions = null;
                return false;
            }

            _position = _runStart = runStart;
            _runRemaining = _runLength;
            return true;
        }

        private static bool MoveToNextIndex(Dimension[] dimensions, ref nint runStart) {
            for (int i = 0; i < dimensions.Length; i++) {
                ref Dimension dimension = ref dimensions[i];
                if (++dimension.Index < dimension.Count) {
                    runStart += dimension.Stride;
                    return true;
                }
                // back to the beginning of this dimension and on to the next index of the outer one
                dimension.Index = 0;
                runStart -= (dimension.Count - 1) * dimension.Stride;
            }
            return false;
        }
    }

    /// <summary>
    /// Buffer data to be enumerated as pieces of contiguous writable memory.
    /// </summary>
    /// <seealso cref="PythonBufferExtensions.EnumerateWritableChunks"/>
    public readonly struct WritableBufferChunks {
        private readonly IPythonBuffer _buffer;
        private readonly int _maxLength;

        internal WritableBufferChunks(IPythonBuffer buffer, int maxLength) {
            _buffer = buffer;
            _maxLength = maxLength;
        }

        public WritableBufferChunkEnumerator GetEnumerator() => new WritableBufferChunkEnumerator(_buffer, _maxLength);
    }

    /// <summary>
    /// Enumerates buffer data as pieces of contiguous writable memory.
    /// </summary>
    /// <seealso cref="PythonBufferExtensions.EnumerateWritableChunks"/>
    public ref struct WritableBufferChunkEnumerator {
        private readonly IPythonBuffer _buffer;
        private BufferChunkEnumerator _chunks;
        private Span<byte> _current;

        internal WritableBufferChunkEnumerator(IPythonBuffer buffer, int maxLength) {
            _buffer = buffer;
            _chunks = new BufferChunkEnumerator(buffer, maxLength);
        }

        /// <summary>
        /// The current piece of data. It is never empty.
        /// </summary>
        public readonly Span<byte> Current => _current;

        public bool MoveNext() {
            if (!_chunks.MoveNext(out nint start, out int length)) return false;
            _current = _buffer.AsSpan(start, length);
            return true;
        }
    }

    public ref struct BufferBytesEnumerator {
        private BufferEnumerator _enumerator;

        public BufferBytesEnumerator(IPythonBuffer buffer)
            => _enumerator = new BufferEnumerator(buffer, chunkSize: 1);

        public readonly byte Current => _enumerator.Current[0];
        public bool MoveNext() => _enumerator.MoveNext();

        public readonly BufferBytesEnumerator GetEnumerator() => this;
    }

    /// <summary>
    /// Enumerates buffer data as pieces of the same length.
    /// </summary>
    public ref struct BufferEnumerator {
        private readonly int _chunkSize;
        private BufferChunkEnumerator _runs;
        private ReadOnlySpan<byte> _run;
        private int _position;

        /// <param name="buffer">
        /// The buffer, which can be of any size and any structure except for indirect.
        /// </param>
        /// <param name="chunkSize">
        /// The length of a piece in bytes. The item size of the buffer has to be a multiple of it.
        /// </param>
        public BufferEnumerator(IPythonBuffer buffer, int chunkSize) {
            _chunkSize = chunkSize;
            _runs = new BufferChunkEnumerator(buffer, int.MaxValue);
        }

        public readonly ReadOnlySpan<byte> Current => _run.Slice(_position, _chunkSize);

        public bool MoveNext() {
            int next = _position + _chunkSize;
            if (next < _run.Length) {
                _position = next;
                return true;
            }

            if (!_runs.MoveNext()) return false;
            _run = _runs.Current;
            _position = 0;
            return true;
        }

        public readonly BufferEnumerator GetEnumerator() => this;
    }
}
