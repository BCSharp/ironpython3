// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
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
    /// The buffer can be larger than 2 GB. A client that is not prepared for it uses the extension methods that return regular spans
    /// (<see cref="PythonBufferExtensions.AsReadOnlySpan"/>, <see cref="PythonBufferExtensions.AsSpan"/>),
    /// which throw <see cref="OverflowException"/> if the data does not fit in.
    /// </item>
    /// <item>
    /// Class <see cref="PythonBuffer"/> is a convenient base for implementations of this interface.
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
        /// Read-only access to binary buffer data. Apart from indirect buffers, all of buffer data lies within the span,
        /// although if strides are used, not all of span data have to be buffer data.
        /// </summary>
        ReadOnlyNativeSpan<byte> AsReadOnlyNativeSpan();

        /// <summary>
        /// Writable access to the same data as provided by <see cref="AsReadOnlyNativeSpan"/>.
        /// May only be used if <see cref="IsReadOnly"/> is false.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// Thrown if accessed on a read-only buffer (<see cref="IsReadOnly"/> is true).
        /// </exception>
        NativeSpan<byte> AsNativeSpan();

        /// <summary>
        /// Creates a handle for the buffer memory exposed through <see cref="AsReadOnlyNativeSpan"/>.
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
        /// Equal to a product of all dimension lengths as defined by <see cref="Shape"/>, if Shape is not empty.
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
        /// If empty, it implies a scalar or a simple 1-dimensional array, depending on <see cref="NumOfDims"/>.
        /// </summary>
        /// <seealso href="https://docs.python.org/3/c-api/buffer.html#c.Py_buffer.shape"/>
        ReadOnlySpan<nint> Shape { get; }

        /// <summary>
        /// For each dimension, a value indicating how many bytes to skip to get to the next element.
        /// If empty, it implies a scalar or a contiguous n-dimensional array.
        /// </summary>
        /// <remarks>
        /// If strides are provided, <see cref="Shape"/> has to be provided too.
        /// </remarks>
        /// <seealso href="https://docs.python.org/3/c-api/buffer.html#c.Py_buffer.strides"/>
        ReadOnlySpan<nint> Strides { get; }

        /// <summary>
        /// For each dimension, it provides information how to find the start of data in its subdimension.
        /// If empty, it implies that all buffer data lies within the span provided by <see cref="AsReadOnlyNativeSpan()"/>
        /// and can be accessed by simple offset calculations (no pointer dereferencing).
        /// </summary>
        /// <remarks>
        /// If suboffsets are provided, <see cref="Strides"/> have to be provided too.
        /// </remarks>
        /// <seealso href="https://docs.python.org/3/c-api/buffer.html#c.Py_buffer.suboffsets"/>
        ReadOnlySpan<nint> SubOffsets { get; }
    }


    /// <summary>
    /// A base class for buffers, with the defaults of a simple 1-dimensional contiguous array of bytes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An implementation for a read-only object has to provide only <see cref="Object"/>, <see cref="AsReadOnlyNativeSpan"/>,
    /// <see cref="Pin"/>, and <see cref="Dispose"/>. A writable object overrides also <see cref="IsReadOnly"/> and <see cref="AsNativeSpan"/>.
    /// The other members are to be overridden only if the data is not a simple array of bytes, or if they can be calculated faster.
    /// </para>
    /// <para>
    /// <see cref="IBufferProtocol.GetBuffer"/> of the exporter is responsible for rejecting requests
    /// for <see cref="BufferFlags.Writable"/> buffers if the object is read-only.
    /// </para>
    /// </remarks>
    public abstract class PythonBuffer : IPythonBuffer {
        /// <summary>
        /// Initializes the buffer.
        /// </summary>
        /// <param name="flags">
        /// Flags passed to <see cref="IBufferProtocol.GetBuffer"/>. They decide whether <see cref="Format"/> is reported.
        /// </param>
        /// <param name="format">
        /// The format of a single element, with the size of <see cref="ItemSize"/>.
        /// </param>
        protected PythonBuffer(BufferFlags flags, string format = "B") {
            Format = flags.HasFlag(BufferFlags.Format) ? format : null;
        }

        /// <inheritdoc/>
        public abstract object Object { get; }

        /// <inheritdoc/>
        /// <remarks>
        /// The default is true.
        /// </remarks>
        public virtual bool IsReadOnly => true;

        /// <inheritdoc/>
        public abstract ReadOnlyNativeSpan<byte> AsReadOnlyNativeSpan();

        /// <inheritdoc/>
        /// <remarks>
        /// The default implementation always throws, as appropriate for a read-only buffer.
        /// </remarks>
        public virtual NativeSpan<byte> AsNativeSpan()
            => throw new InvalidOperationException("object is not writable");

        /// <inheritdoc/>
        public abstract MemoryHandle Pin();

        /// <inheritdoc/>
        public virtual string? Format { get; }

        /// <inheritdoc/>
        /// <remarks>
        /// The default is calculated from the length of the memory block.
        /// </remarks>
        public virtual nint ItemCount {
            get {
                nint length = AsReadOnlyNativeSpan().Length;
                int size = ItemSize;
                return size == 1 ? length : length / size;
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The default is 1.
        /// </remarks>
        public virtual int ItemSize => 1;

        /// <inheritdoc/>
        /// <remarks>
        /// The default is 1.
        /// </remarks>
        public virtual int NumOfDims => 1;

        /// <inheritdoc/>
        /// <remarks>
        /// The default is 0.
        /// </remarks>
        public virtual nint Offset => 0;

        /// <inheritdoc/>
        /// <remarks>
        /// The default is an empty span.
        /// </remarks>
        public virtual ReadOnlySpan<nint> Shape => default;

        /// <inheritdoc/>
        /// <remarks>
        /// The default is an empty span.
        /// </remarks>
        public virtual ReadOnlySpan<nint> Strides => default;

        /// <inheritdoc/>
        /// <remarks>
        /// The default is an empty span.
        /// </remarks>
        public virtual ReadOnlySpan<nint> SubOffsets => default;

        /// <summary>
        /// Releases the buffer.
        /// </summary>
        /// <remarks>
        /// If the exporter counts its buffers, or otherwise protects the memory while it is being exported,
        /// this is the place to undo it, but only once: the method can be called multiple times.
        /// </remarks>
        public abstract void Dispose();
    }


    public static class PythonBufferExtensions {
        /// <summary>
        /// Read-only access to binary buffer data as a regular span, for clients that do not support data larger than 2 GB.
        /// </summary>
        /// <exception cref="OverflowException">
        /// The memory block of the buffer is larger than <see cref="int.MaxValue"/> bytes.
        /// </exception>
        /// <seealso cref="IPythonBuffer.AsReadOnlyNativeSpan"/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ReadOnlySpan<byte> AsReadOnlySpan(this IPythonBuffer buffer)
            => buffer.AsReadOnlyNativeSpan().AsReadOnlySpan();

        /// <summary>
        /// Writable access to binary buffer data as a regular span, for clients that do not support data larger than 2 GB.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// The buffer is read-only.
        /// </exception>
        /// <exception cref="OverflowException">
        /// The memory block of the buffer is larger than <see cref="int.MaxValue"/> bytes.
        /// </exception>
        /// <seealso cref="IPythonBuffer.AsNativeSpan"/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Span<byte> AsSpan(this IPythonBuffer buffer)
            => buffer.AsNativeSpan().AsSpan();

        /// <summary>
        /// Number of bytes of data in the buffer (len).
        /// </summary>
        /// <remarks>
        /// Beware that a value of type <see cref="IntPtr"/> is not a Python int, so it must not be returned to Python code as is.
        /// </remarks>
        /// <seealso href="https://docs.python.org/3/c-api/buffer.html#c.Py_buffer.len"/>
        public static nint NumBytes(this IPythonBuffer buffer)
            => buffer.ItemCount * buffer.ItemSize;

        /// <summary>
        /// Number of bytes of data in the buffer (len), for clients that do not support data larger than 2 GB.
        /// </summary>
        /// <exception cref="OverflowException">
        /// The number is larger than <see cref="int.MaxValue"/>.
        /// </exception>
        public static int NumBytesAsInt32(this IPythonBuffer buffer)
            => checked((int)buffer.NumBytes());

        /// <summary>
        /// Enumerates the data of the buffer as contiguous pieces that are as long as possible, but shorter than 2 GB.
        /// </summary>
        /// <remarks>
        /// The pieces come in the order of the C multi-dimensional array layout. Every piece consists of whole elements.
        /// </remarks>
        public static BufferChunkEnumerator EnumerateChunks(this IPythonBuffer buffer)
            => new BufferChunkEnumerator(buffer);

        /// <summary>
        /// Enumerates the data of the buffer byte by byte.
        /// </summary>
        /// <remarks>
        /// Processing the pieces provided by <see cref="EnumerateChunks"/> is more efficient.
        /// </remarks>
        public static BufferBytesEnumerator EnumerateBytes(this IPythonBuffer buffer)
            => new BufferBytesEnumerator(buffer);

        /// <summary>
        /// Enumerates the data of the buffer element by element.
        /// </summary>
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
            Debug.Assert(!buffer.Strides.IsEmpty || buffer.Offset == 0);
            return buffer.Strides.IsEmpty;
        }

        /// <summary>
        /// Copies the data of the buffer to a new array.
        /// </summary>
        /// <exception cref="OverflowException">
        /// The number of bytes is larger than <see cref="int.MaxValue"/>.
        /// </exception>
        public static byte[] ToArray(this IPythonBuffer buffer) {
            if (buffer.IsCContiguous()) {
                return buffer.AsReadOnlySpan().ToArray();
            } else {
                var bytes = new byte[buffer.NumBytesAsInt32()];
                buffer.CopyTo(bytes);
                return bytes;
            }
        }

        /// <summary>
        /// Copies the data of the buffer to a contiguous memory block, which must not overlap the buffer unless the buffer is contiguous too.
        /// </summary>
        /// <exception cref="ArgumentException">
        /// The destination is too short.
        /// </exception>
        public static void CopyTo(this IPythonBuffer buffer, NativeSpan<byte> dest) {
            if (buffer.IsCContiguous()) {
                buffer.AsReadOnlyNativeSpan().CopyTo(dest);
            } else {
                if (buffer.NumBytes() > dest.Length) throw new ArgumentException("Destination is too short.", nameof(dest));

                nint pos = 0;
                foreach (ReadOnlySpan<byte> chunk in buffer.EnumerateChunks()) {
                    chunk.CopyTo(dest.AsSpan(pos, chunk.Length));
                    pos += chunk.Length;
                }
            }
        }

#if !NET
        /// <summary>
        /// Enumerates contiguous data of any size as segments of arrays, for use with APIs that do not accept spans.
        /// </summary>
        /// <remarks>
        /// The data has to be processed before moving to the next segment, because the array may be reused.
        /// </remarks>
        internal static IEnumerable<ArraySegment<byte>> EnumerateArraySegments(this IPythonBuffer buffer) {
            const int maxLength = 1 << 20; // the largest array kept by the shared pool

            nint length = buffer.NumBytes();
            byte[]? array = buffer.AsUnsafeArray() ?? buffer.AsUnsafeWritableArray();
            if (array is not null) {
                yield return new ArraySegment<byte>(array, 0, (int)length);
                yield break;
            }

            array = ArrayPool<byte>.Shared.Rent(length < maxLength ? (int)length : maxLength);
            try {
                nint offset = 0;
                while (offset < length) {
                    int count = length - offset < array.Length ? (int)(length - offset) : array.Length;
                    buffer.AsReadOnlyNativeSpan().AsReadOnlySpan(offset, count).CopyTo(array);
                    yield return new ArraySegment<byte>(array, 0, count);
                    offset += count;
                }
            } finally {
                ArrayPool<byte>.Shared.Return(array);
            }
        }
#endif

        /// <summary>
        /// Obtain the underlying array, if possible.
        /// The returned array is unsafe because it should not be written to.
        /// </summary>
        internal static byte[]? AsUnsafeArray(this IPythonBuffer buffer) {
            if (!buffer.IsCContiguous() || !buffer.AsReadOnlyNativeSpan().TryGetReadOnlySpan(out ReadOnlySpan<byte> bufdata))
                return null;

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
            if (!buffer.IsCContiguous() || buffer.IsReadOnly || !buffer.AsNativeSpan().TryGetSpan(out Span<byte> bufdata))
                return null;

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
    /// Enumerates the data of a buffer as contiguous pieces.
    /// </summary>
    /// <seealso cref="PythonBufferExtensions.EnumerateChunks"/>
    public ref struct BufferChunkEnumerator {
        // A run is a contiguous piece of data. All runs have the same length, and usually fit in one chunk.
        private readonly ReadOnlyNativeSpan<byte> _data;
        private readonly nint _runLength;
        private readonly int _maxChunkLength;

        // Dimensions that separate the runs. The ones within a run are not included.
        private readonly ReadOnlySpan<nint> _shape;
        private readonly ReadOnlySpan<nint> _strides;
        private readonly nint _innerStride;     // distance between consecutive runs in the innermost dimension
        private nint[]? _outerIndices;          // current position in all dimensions except for the innermost one; null if there are none

        private nint _runsLeft;                 // in the innermost dimension
        private nint _nextRun;                  // offset of the next run
        private nint _outerOffset;              // offset of the first run at _outerIndices
        private nint _runBytesLeft;             // bytes of the current run that follow the current chunk

        private nint _chunkOffset;
        private int _chunkLength;

        internal BufferChunkEnumerator(IPythonBuffer buffer) {
            _data = buffer.AsReadOnlyNativeSpan();
            _maxChunkLength = NativeSpan.DefaultChunkLength;

            ReadOnlySpan<nint> strides = buffer.Strides;
            if (strides.IsEmpty) {
                Debug.Assert(buffer.Offset == 0);
                _runLength = _data.Length;
                _runsLeft = _runLength > 0 ? 1 : 0;
            } else {
                if (!buffer.SubOffsets.IsEmpty)
                    throw new NotImplementedException("buffers with suboffsets are not supported");

                ReadOnlySpan<nint> shape = buffer.Shape;
                Debug.Assert(shape.Length == strides.Length);

                _runLength = buffer.ItemSize;
                int numDims = shape.Length;
                while (numDims > 0 && (strides[numDims - 1] == _runLength || shape[numDims - 1] == 1)) {
                    _runLength *= shape[--numDims];
                }

                bool isEmpty = _runLength == 0;
                for (int i = 0; i < numDims; i++) {
                    isEmpty |= shape[i] == 0;
                }

                if (!isEmpty) {
                    _nextRun = _outerOffset = buffer.Offset;
                    _runsLeft = 1;
                    if (numDims > 0) {
                        _shape = shape.Slice(0, numDims);
                        _strides = strides.Slice(0, numDims);
                        _innerStride = _strides[numDims - 1];
                        _runsLeft = _shape[numDims - 1];
                        if (numDims > 1) _outerIndices = new nint[numDims - 1];
                    }
                }
            }

            if (_runLength > _maxChunkLength) {
                // do not split elements between chunks
                int itemSize = buffer.ItemSize;
                _maxChunkLength = itemSize > _maxChunkLength ? itemSize : _maxChunkLength - _maxChunkLength % itemSize;
            }
        }

        public readonly ReadOnlySpan<byte> Current => _data.AsReadOnlySpan(_chunkOffset, _chunkLength);

        public bool MoveNext() {
            if (_runBytesLeft == 0) {
                if (_runsLeft == 0 && !MoveToNextOuterIndex()) return false;

                _runsLeft--;
                _chunkOffset = _nextRun;
                _nextRun += _innerStride;
                if (_runLength <= _maxChunkLength) {
                    _chunkLength = (int)_runLength;
                    return true;
                }
                _runBytesLeft = _runLength;
            } else {
                _chunkOffset += _chunkLength;
            }

            _chunkLength = _runBytesLeft < _maxChunkLength ? (int)_runBytesLeft : _maxChunkLength;
            _runBytesLeft -= _chunkLength;
            return true;
        }

        private bool MoveToNextOuterIndex() {
            if (_outerIndices is null) return false;

            for (int dim = _outerIndices.Length - 1; dim >= 0; dim--) {
                if (++_outerIndices[dim] < _shape[dim]) {
                    _outerOffset += _strides[dim];
                    _nextRun = _outerOffset;
                    _runsLeft = _shape[_shape.Length - 1];
                    return true;
                }
                _outerOffset -= _strides[dim] * (_shape[dim] - 1);
                _outerIndices[dim] = 0;
            }

            _outerIndices = null; // the end
            return false;
        }

        public readonly BufferChunkEnumerator GetEnumerator() => this;
    }

    /// <summary>
    /// Enumerates the data of a buffer byte by byte.
    /// </summary>
    public ref struct BufferBytesEnumerator {
        private BufferEnumerator _enumerator;

        public BufferBytesEnumerator(IPythonBuffer buffer)
            => _enumerator = new BufferEnumerator(buffer, chunkSize: 1);

        public readonly byte Current => _enumerator.Current[0];
        public bool MoveNext() => _enumerator.MoveNext();

        public readonly BufferBytesEnumerator GetEnumerator() => this;
    }

    /// <summary>
    /// Enumerates the data of a buffer as pieces of the same small size.
    /// </summary>
    public ref struct BufferEnumerator {
        private readonly int _chunksize;
        private BufferChunkEnumerator _spans;
        private ReadOnlySpan<byte> _span;
        private int _position; // of the current piece in _span

        /// <param name="buffer">The source of the data.</param>
        /// <param name="chunkSize">Size in bytes of a single piece. The size of an element has to be a multiple of it.</param>
        public BufferEnumerator(IPythonBuffer buffer, int chunkSize) {
            Debug.Assert(buffer.ItemSize == 0 || buffer.ItemSize % chunkSize == 0);

            _chunksize = chunkSize;
            _spans = buffer.EnumerateChunks();
        }

        public readonly ReadOnlySpan<byte> Current => _span.Slice(_position, _chunksize);

        public bool MoveNext() {
            if (_span.Length - _position > _chunksize) {
                _position += _chunksize;
                return true;
            }

            if (!_spans.MoveNext()) return false;

            _span = _spans.Current;
            _position = 0;
            return true;
        }

        public readonly BufferEnumerator GetEnumerator() => this;
    }
}
