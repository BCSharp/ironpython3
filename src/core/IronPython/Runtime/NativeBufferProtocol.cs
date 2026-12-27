// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

using IronPython.Runtime.Exceptions;

namespace IronPython.Runtime {
    /// <summary>
    ///   The buffer protocol of objects whose data can be larger than 2 GB.
    /// </summary>
    /// <remarks>
    /// <para>
    ///   Implement this interface only if the data can exceed <see cref="int.MaxValue"/> bytes. For all other
    ///   exporters <see cref="IBufferProtocol"/> is sufficient: consumers obtain native buffers with
    ///   <see cref="NativeBufferProtocolExtensions.GetNativeBuffer(IBufferProtocol, BufferFlags)"/>, which works with either.
    /// </para>
    /// <para>
    ///   The implementation of the inherited <see cref="IBufferProtocol.GetBuffer"/> can be left to
    ///   <see cref="NativeBufferProtocolExtensions.AsPythonBuffer"/>:
    ///   <code>
    ///   IPythonBuffer? IBufferProtocol.GetBuffer(BufferFlags flags, bool throwOnError)
    ///       => GetNativeBuffer(flags, throwOnError).AsPythonBuffer();
    ///   </code>
    /// </para>
    /// </remarks>
    public interface INativeBufferProtocol : IBufferProtocol {
        /// <summary>
        ///   Exports the object's data as a buffer of any size.
        /// </summary>
        /// <param name="flags">
        ///   Flags specifying the type of buffer the consumer is prepared to deal with.
        /// </param>
        /// <param name="throwOnError">
        ///   This parameter is advisory: if true, the method may throw <c>BufferError</c> instead of returning null
        ///   if the buffer type is not supported, with the exception's message providing more information.
        /// </param>
        /// <returns>
        ///   An instance of <see cref="IPythonNativeBuffer"/> if the requested buffer type is supported, or null if not.
        /// </returns>
        IPythonNativeBuffer? GetNativeBuffer(BufferFlags flags, bool throwOnError);
    }

    /// <summary>
    ///   Provides low-level read-write access to byte data of the underlying object, which can be larger than 2 GB.
    /// </summary>
    /// <remarks>
    /// <para>
    ///   It is a counterpart of <see cref="IPythonBuffer"/> with native-sized lengths and offsets.
    ///   The same rules of usage apply.
    /// </para>
    /// <para>
    ///   Values of <see cref="Shape"/>, <see cref="Strides"/>, and <see cref="SubOffsets"/> may be computed
    ///   on every access, so they should be read once rather than in a loop.
    /// </para>
    /// </remarks>
    public interface IPythonNativeBuffer : IDisposable {
        /// <inheritdoc cref="IPythonBuffer.Object"/>
        object Object { get; }

        /// <inheritdoc cref="IPythonBuffer.IsReadOnly"/>
        bool IsReadOnly { get; }

        /// <summary>
        ///   Read-only access to binary buffer data.
        /// </summary>
        /// <remarks>
        ///   Apart from indirect buffers, all of buffer data lies within the span,
        ///   although if strides are used, not all of span data have to be buffer data.
        /// </remarks>
        ReadOnlyNativeSpan<byte> AsReadOnlyNativeSpan();

        /// <summary>
        ///   Writable access to the same data as provided by <see cref="AsReadOnlyNativeSpan"/>.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        ///   The buffer is read-only (<see cref="IsReadOnly"/> is true).
        /// </exception>
        NativeSpan<byte> AsNativeSpan();

        /// <summary>
        ///   Creates a handle for the buffer memory exposed through <see cref="AsReadOnlyNativeSpan"/>.
        /// </summary>
        /// <remarks>
        ///   If the buffer is backed by managed memory, the garbage collector will not move the memory
        ///   until the returned handle is disposed. The handle has to be disposed before the buffer.
        /// </remarks>
        /// <exception cref="BufferException">
        ///   Buffers backed by memory on the stack cannot be pinned.
        /// </exception>
        MemoryHandle Pin();

        /// <summary>
        ///   Offset (in bytes) of the first logical element in the buffer with respect to the beginning of
        ///   the byte span. For non-strided buffers it is always 0.
        /// </summary>
        nint Offset { get; }

        /// <inheritdoc cref="IPythonBuffer.Format"/>
        string? Format { get; }

        /// <summary>
        ///   Total number of elements in the buffer.
        /// </summary>
        /// <remarks>
        ///   Equal to a product of all dimension lengths as defined by <see cref="Shape"/>, if Shape is not null.
        /// </remarks>
        /// <seealso cref="NativeBufferExtensions.NumBytes(IPythonNativeBuffer)"/>
        nint ItemCount { get; }

        /// <inheritdoc cref="IPythonBuffer.ItemSize"/>
        int ItemSize { get; }

        /// <inheritdoc cref="IPythonBuffer.NumOfDims"/>
        int NumOfDims { get; }

        /// <inheritdoc cref="IPythonBuffer.Shape"/>
        IReadOnlyList<nint>? Shape { get; }

        /// <inheritdoc cref="IPythonBuffer.Strides"/>
        IReadOnlyList<nint>? Strides { get; }

        /// <inheritdoc cref="IPythonBuffer.SubOffsets"/>
        IReadOnlyList<nint>? SubOffsets { get; }
    }

    /// <summary>
    ///   Obtains native buffers from any object, and converts between the two kinds of buffers.
    /// </summary>
    public static class NativeBufferProtocolExtensions {
        /// <summary>
        ///   Exports the object's data as a native buffer.
        /// </summary>
        /// <remarks>
        ///   The method works with every object supporting the buffer protocol,
        ///   whether or not it implements <see cref="INativeBufferProtocol"/>.
        /// </remarks>
        /// <exception cref="BufferException">
        ///   The object does not support the requested type of buffer.
        /// </exception>
        public static IPythonNativeBuffer GetNativeBuffer(this IBufferProtocol bufferProtocol, BufferFlags flags = BufferFlags.Simple)
            => RequestBuffer(bufferProtocol, flags, throwOnError: true) ?? throw new BufferException("Buffer type not supported");

        internal static IPythonNativeBuffer? GetNativeBufferNoThrow(this IBufferProtocol bufferProtocol, BufferFlags flags = BufferFlags.Simple) {
            try {
                return RequestBuffer(bufferProtocol, flags, throwOnError: false);
            } catch (BufferException) {
                return null;
            }
        }

        private static IPythonNativeBuffer? RequestBuffer(IBufferProtocol bufferProtocol, BufferFlags flags, bool throwOnError)
            => bufferProtocol is INativeBufferProtocol native
                ? native.GetNativeBuffer(flags, throwOnError)
                : bufferProtocol.GetBuffer(flags, throwOnError).AsNativeBuffer();

        /// <summary>
        ///   Provides access to a buffer through the native interface.
        /// </summary>
        /// <remarks>
        ///   The result is the same object if it implements both interfaces, otherwise an adapter.
        ///   Either way it replaces the original: disposing it disposes the original buffer.
        /// </remarks>
        [return: NotNullIfNotNull(nameof(buffer))]
        public static IPythonNativeBuffer? AsNativeBuffer(this IPythonBuffer? buffer)
            => buffer is null ? null : buffer as IPythonNativeBuffer ?? new WideningBuffer(buffer);

        /// <summary>
        ///   Provides access to a native buffer through the original interface, provided that its data fit in a regular span.
        /// </summary>
        /// <remarks>
        /// <para>
        ///   The result is the same object if it implements both interfaces, otherwise an adapter.
        ///   Either way it replaces the original: disposing it disposes the original buffer.
        ///   If the method throws, the original buffer is already disposed.
        /// </para>
        /// <para>
        ///   Excessive size is reported with <see cref="OverflowException"/> (Python <c>OverflowError</c>) rather than
        ///   <see cref="BufferException"/> or null, because these two mean that the requested <em>type</em> of buffer is not
        ///   supported, which consumers commonly translate to "a bytes-like object is required".
        /// </para>
        /// </remarks>
        /// <exception cref="OverflowException">
        ///   The memory occupied by the buffer is larger than <see cref="int.MaxValue"/> bytes.
        /// </exception>
        [return: NotNullIfNotNull(nameof(buffer))]
        public static IPythonBuffer? AsPythonBuffer(this IPythonNativeBuffer? buffer) {
            if (buffer is null) return null;

            try {
                nint length = buffer.AsReadOnlyNativeSpan().Length;
                if (length > int.MaxValue) throw BufferTooLarge(length);
                return buffer as IPythonBuffer ?? new NarrowingBuffer(buffer);
            } catch {
                buffer.Dispose();
                throw;
            }
        }

        internal static Exception BufferTooLarge(long length)
            => new OverflowException($"buffer of {length} bytes is too large, this operation is limited to {int.MaxValue} bytes");

        [return: NotNullIfNotNull(nameof(values))]
        internal static nint[]? Widen(IReadOnlyList<int>? values) {
            if (values is null) return null;

            var result = new nint[values.Count];
            for (int i = 0; i < result.Length; i++) {
                result[i] = values[i];
            }
            return result;
        }

        [return: NotNullIfNotNull(nameof(values))]
        internal static int[]? Narrow(IReadOnlyList<nint>? values) {
            if (values is null) return null;

            var result = new int[values.Count];
            for (int i = 0; i < result.Length; i++) {
                result[i] = checked((int)values[i]);
            }
            return result;
        }

        /// <summary>
        ///   Adapts buffers of exporters that know nothing about native buffers.
        /// </summary>
        private sealed class WideningBuffer(IPythonBuffer buffer) : IPythonNativeBuffer {
            public object Object => buffer.Object;
            public bool IsReadOnly => buffer.IsReadOnly;
            public ReadOnlyNativeSpan<byte> AsReadOnlyNativeSpan() => buffer.AsReadOnlySpan();
            public NativeSpan<byte> AsNativeSpan() => buffer.AsSpan();
            public MemoryHandle Pin() => buffer.Pin();
            public nint Offset => buffer.Offset;
            public string? Format => buffer.Format;
            public nint ItemCount => buffer.ItemCount;
            public int ItemSize => buffer.ItemSize;
            public int NumOfDims => buffer.NumOfDims;
            public IReadOnlyList<nint>? Shape => Widen(buffer.Shape);
            public IReadOnlyList<nint>? Strides => Widen(buffer.Strides);
            public IReadOnlyList<nint>? SubOffsets => Widen(buffer.SubOffsets);
            public void Dispose() => buffer.Dispose();
        }

        /// <summary>
        ///   Adapts native buffers of up to 2 GB for consumers that know nothing about native buffers.
        /// </summary>
        private sealed class NarrowingBuffer(IPythonNativeBuffer buffer) : IPythonBuffer {
            public object Object => buffer.Object;
            public bool IsReadOnly => buffer.IsReadOnly;
            public ReadOnlySpan<byte> AsReadOnlySpan() => buffer.AsReadOnlyNativeSpan().AsReadOnlySpan();
            public Span<byte> AsSpan() => buffer.AsNativeSpan().AsSpan();
            public MemoryHandle Pin() => buffer.Pin();
            public int Offset => checked((int)buffer.Offset);
            public string? Format => buffer.Format;
            public int ItemCount => checked((int)buffer.ItemCount);
            public int ItemSize => buffer.ItemSize;
            public int NumOfDims => buffer.NumOfDims;
            public IReadOnlyList<int>? Shape => Narrow(buffer.Shape);
            public IReadOnlyList<int>? Strides => Narrow(buffer.Strides);
            public IReadOnlyList<int>? SubOffsets => Narrow(buffer.SubOffsets);
            public void Dispose() => buffer.Dispose();
        }
    }

    /// <summary>
    ///   Helper methods for consumers of native buffers.
    /// </summary>
    public static class NativeBufferExtensions {
        /// <summary>
        ///   Number of bytes of data in the buffer (len).
        /// </summary>
        /// <seealso href="https://docs.python.org/3/c-api/buffer.html#c.Py_buffer.len"/>
        public static nint NumBytes(this IPythonNativeBuffer buffer)
            => buffer.ItemCount * buffer.ItemSize;

        /// <summary>
        ///   Number of bytes of data in the memoryview.
        /// </summary>
        /// <remarks>
        ///   <see cref="MemoryView"/> implements both kinds of buffers, so without this overload the call would be ambiguous.
        /// </remarks>
        /// <exception cref="OverflowException">
        ///   The memoryview has more than <see cref="int.MaxValue"/> elements.
        /// </exception>
        public static int NumBytes(this MemoryView buffer)
            => PythonBufferExtensions.NumBytes(buffer);

        /// <summary>
        ///   Enumerates data of the buffer, contiguous or not, as contiguous pieces in the logical order.
        /// </summary>
        /// <param name="buffer">
        ///   The buffer. It must not be disposed before the enumeration ends.
        /// </param>
        /// <param name="maxLength">
        ///   The maximal length of a piece in bytes. The default is the largest possible length
        ///   that does not split items of any primitive type.
        /// </param>
        /// <remarks>
        ///   If the buffer was requested as contiguous (e.g. with <see cref="BufferFlags.Simple"/>),
        ///   it is slightly faster to enumerate chunks of <see cref="IPythonNativeBuffer.AsReadOnlyNativeSpan"/>.
        /// </remarks>
        public static BufferChunkEnumerator EnumerateChunks(this IPythonNativeBuffer buffer, int maxLength = NativeSpan.DefaultChunkLength)
            => new BufferChunkEnumerator(buffer, maxLength);

        // Not extension methods, because they would clash with the ones for IPythonBuffer if used on a MemoryView.

        internal static byte[] ToArray(IPythonNativeBuffer buffer) {
            if (buffer.Strides is null) {
                return buffer.AsReadOnlyNativeSpan().ToArray();
            }
            nint length = buffer.NumBytes();
            if (length > int.MaxValue) throw NativeBufferProtocolExtensions.BufferTooLarge(length);

            var bytes = new byte[length];
            CopyTo(buffer, bytes);
            return bytes;
        }

        internal static void CopyTo(IPythonNativeBuffer buffer, Span<byte> dest) {
            foreach (ReadOnlySpan<byte> chunk in buffer.EnumerateChunks()) {
                chunk.CopyTo(dest);
                dest = dest.Slice(chunk.Length);
            }
        }

        /// <inheritdoc cref="PythonBufferExtensions.AsUnsafeArray(IPythonBuffer)"/>
        internal static byte[]? AsUnsafeArray(this IPythonNativeBuffer buffer)
            => buffer.Strides is null && buffer.AsReadOnlyNativeSpan().TryGetReadOnlySpan(out ReadOnlySpan<byte> data)
                ? PythonBufferExtensions.GetUnsafeArray(buffer.Object, data)
                : null;

        /// <inheritdoc cref="PythonBufferExtensions.AsUnsafeWritableArray(IPythonBuffer)"/>
        internal static byte[]? AsUnsafeWritableArray(this IPythonNativeBuffer buffer)
            => buffer.Strides is null && !buffer.IsReadOnly && buffer.AsNativeSpan().TryGetSpan(out Span<byte> data)
                ? PythonBufferExtensions.GetUnsafeWritableArray(buffer.Object, data)
                : null;
    }

    /// <summary>
    ///   Enumerates data of a buffer as contiguous pieces.
    /// </summary>
    /// <remarks>
    ///   The enumeration does not allocate memory, unless the data are non-contiguous in more than one dimension.
    /// </remarks>
    /// <seealso cref="NativeBufferExtensions.EnumerateChunks"/>
    public ref struct BufferChunkEnumerator {
        private readonly ReadOnlyNativeSpan<byte> _span;
        private readonly int _maxLength;

        // A run is a contiguous sequence of items, as long as possible. Runs repeat at regular distances.
        private readonly nint _runLength;
        private readonly nint _runStride;
        private readonly nint _runCount;
        private nint _runsLeft;     // not counting the current one
        private nint _runStart;

        // Remaining part of the current run.
        private nint _position;
        private nint _runEnd;

        // The dimensions in which the sequence of runs repeats, if any.
        private readonly OuterDimension[]? _outer;

        private ReadOnlySpan<byte> _current;

        private struct OuterDimension {
            public nint Index;
            public nint Length;
            public nint Stride;
        }

        internal BufferChunkEnumerator(IPythonNativeBuffer buffer, int maxLength) {
            if (maxLength <= 0) throw new ArgumentOutOfRangeException(nameof(maxLength));
            if (buffer.SubOffsets is not null) throw new NotImplementedException("buffers with suboffsets are not supported");

            _maxLength = maxLength;
            _span = buffer.AsReadOnlyNativeSpan();

            IReadOnlyList<nint>? strides = buffer.Strides;
            if (strides is null || buffer.Shape is not IReadOnlyList<nint> shape) {
                Debug.Assert(buffer.Offset == 0);
                _runEnd = _span.Length;
                return;
            }

            if (buffer.ItemCount == 0) return;

            // Merge the last dimensions as long as they are contiguous.
            int dim = shape.Count - 1;
            _runLength = buffer.ItemSize;
            for (; dim >= 0; dim--) {
                nint length = shape[dim];
                if (length == 1) continue; // the stride is irrelevant
                if (strides[dim] != _runLength) break;
                _runLength *= length;
            }

            if (dim >= 0) {
                _runCount = shape[dim];
                _runStride = strides[dim];
                _runsLeft = _runCount - 1;
                if (dim > 0) {
                    _outer = new OuterDimension[dim];
                    for (int i = 0; i < dim; i++) {
                        _outer[i].Length = shape[i];
                        _outer[i].Stride = strides[i];
                    }
                }
            }
            _runStart = buffer.Offset;
            _position = _runStart;
            _runEnd = _runStart + _runLength;
        }

        public readonly BufferChunkEnumerator GetEnumerator() => this;

        public readonly ReadOnlySpan<byte> Current => _current;

        public bool MoveNext() {
            if (_position == _runEnd && !MoveToNextRun()) return false;

            nint remaining = _runEnd - _position;
            int length = remaining < _maxLength ? (int)remaining : _maxLength;
            _current = _span.AsReadOnlySpan(_position, length);
            _position += length;
            return true;
        }

        private bool MoveToNextRun() {
            if (_runsLeft > 0) {
                _runsLeft--;
                _runStart += _runStride;
            } else if (!MoveToNextSequence()) {
                return false;
            }
            _position = _runStart;
            _runEnd = _runStart + _runLength;
            return _runLength > 0; // items may be of size 0
        }

        private bool MoveToNextSequence() {
            if (_outer is null) return false;

            nint start = _runStart - (_runCount - 1) * _runStride;
            for (int i = _outer.Length - 1; i >= 0; i--) {
                ref OuterDimension dim = ref _outer[i];
                if (++dim.Index < dim.Length) {
                    _runStart = start + dim.Stride;
                    _runsLeft = _runCount - 1;
                    return true;
                }
                start -= (dim.Length - 1) * dim.Stride;
                dim.Index = 0;
            }
            return false;
        }
    }

    /// <summary>
    ///   A base class for buffers over a contiguous one-dimensional block of items.
    /// </summary>
    /// <remarks>
    /// <para>
    ///   The class implements both <see cref="IPythonNativeBuffer"/> and <see cref="IPythonBuffer"/>, so that consumers
    ///   of either kind can use the buffer without an adapter. Consumers of <see cref="IPythonBuffer"/> get
    ///   <see cref="OverflowException"/> if the data exceed 2 GB. It is best to refuse such an export right away, see
    ///   <see cref="NativeBufferProtocolExtensions.AsPythonBuffer"/>.
    /// </para>
    /// <para>
    ///   By default the buffer is a read-only sequence of bytes. Other read-only buffers need to override <see cref="ItemSize"/>
    ///   and <see cref="ItemFormat"/>, and writable buffers <see cref="IsReadOnly"/> and <see cref="AsNativeSpan"/>.
    /// </para>
    /// </remarks>
    public abstract class ContiguousBuffer : IPythonNativeBuffer, IPythonBuffer {
        private readonly BufferFlags _flags;
        private int _disposed;

        /// <summary>
        ///   Creates a buffer that satisfies the given request.
        /// </summary>
        /// <param name="flags">
        ///   Flags received by <see cref="IBufferProtocol.GetBuffer"/> or <see cref="INativeBufferProtocol.GetNativeBuffer"/>.
        /// </param>
        protected ContiguousBuffer(BufferFlags flags) {
            _flags = flags;
        }

        /// <inheritdoc/>
        public abstract object Object { get; }

        /// <inheritdoc/>
        public virtual bool IsReadOnly => true;

        /// <inheritdoc cref="IPythonNativeBuffer.ItemCount"/>
        public abstract nint ItemCount { get; }

        /// <inheritdoc cref="IPythonNativeBuffer.ItemSize"/>
        public virtual int ItemSize => 1;

        /// <summary>
        ///   Format of a single element, reported only to consumers that requested it.
        /// </summary>
        protected virtual string ItemFormat => "B";

        /// <inheritdoc cref="IPythonNativeBuffer.AsReadOnlyNativeSpan"/>
        public abstract ReadOnlyNativeSpan<byte> AsReadOnlyNativeSpan();

        /// <inheritdoc cref="IPythonNativeBuffer.AsNativeSpan"/>
        public virtual NativeSpan<byte> AsNativeSpan() => throw new InvalidOperationException("object is not writable");

        /// <inheritdoc cref="IPythonBuffer.AsReadOnlySpan"/>
        /// <remarks>
        ///   Overriding is optional. It saves a virtual call if a regular span is readily available.
        /// </remarks>
        public virtual ReadOnlySpan<byte> AsReadOnlySpan() => AsReadOnlyNativeSpan().AsReadOnlySpan();

        /// <inheritdoc cref="IPythonBuffer.AsSpan"/>
        /// <inheritdoc cref="AsReadOnlySpan" path="/remarks"/>
        public virtual Span<byte> AsSpan() => AsNativeSpan().AsSpan();

        /// <inheritdoc cref="IPythonNativeBuffer.Pin"/>
        public abstract MemoryHandle Pin();

        /// <summary>
        ///   Lets the exporter know that the data are no longer in use.
        /// </summary>
        /// <remarks>
        ///   The method may be called many times. If only the first call may have an effect, use <see cref="TryMarkDisposed"/>.
        /// </remarks>
        public abstract void Dispose();

        /// <summary>
        ///   Marks the buffer as disposed, and returns whether it is the first call of this method.
        /// </summary>
        protected bool TryMarkDisposed() => Interlocked.Exchange(ref _disposed, 1) == 0;

        /// <summary>
        ///   Indicates whether the buffer has been marked as disposed.
        /// </summary>
        protected bool IsDisposed {
            get => _disposed != 0;
            private protected set => _disposed = value ? 1 : 0; // for use under a lock
        }

        /// <summary>
        ///   Throws an exception if the buffer has been marked as disposed.
        /// </summary>
        /// <exception cref="ObjectDisposedException">
        ///   The buffer has been marked as disposed.
        /// </exception>
        protected void ThrowIfDisposed() {
            if (_disposed != 0) ThrowDisposed(this);

            [DoesNotReturn]
            static void ThrowDisposed(object buffer) => throw new ObjectDisposedException(buffer.GetType().Name);
        }

        /// <inheritdoc cref="IPythonNativeBuffer.Format"/>
        public string? Format => (_flags & BufferFlags.Format) != 0 ? ItemFormat : null;

        /// <inheritdoc cref="IPythonNativeBuffer.NumOfDims"/>
        public int NumOfDims => 1;

        nint IPythonNativeBuffer.Offset => 0;
        IReadOnlyList<nint>? IPythonNativeBuffer.Shape => null;
        IReadOnlyList<nint>? IPythonNativeBuffer.Strides => null;
        IReadOnlyList<nint>? IPythonNativeBuffer.SubOffsets => null;

        int IPythonBuffer.ItemCount => checked((int)ItemCount);
        int IPythonBuffer.Offset => 0;
        IReadOnlyList<int>? IPythonBuffer.Shape => null;
        IReadOnlyList<int>? IPythonBuffer.Strides => null;
        IReadOnlyList<int>? IPythonBuffer.SubOffsets => null;
    }
}
