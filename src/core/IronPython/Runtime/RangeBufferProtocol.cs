// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using IronPython.Runtime.Exceptions;

namespace IronPython.Runtime {
    /// <summary>
    ///   Optional extension of the buffer protocol for objects that may hold more than 2 GB of data.
    /// </summary>
    /// <remarks>
    /// <para>
    ///   A single buffer never exceeds <see cref="int.MaxValue"/> bytes. Data beyond this limit is accessed by requesting buffers
    ///   for parts of it. Consumers should not call this interface directly, but use the extension methods in
    ///   <see cref="RangeBufferProtocolExtensions"/>, which work with every <see cref="IBufferProtocol"/>.
    /// </para>
    /// <para>
    ///   If the object is larger than the limit, <see cref="IBufferProtocol.GetBuffer"/> must throw <see cref="OverflowException"/>
    ///   regardless of its parameter <c>throwOnError</c>, because null would mean that a different type of buffer may be available.
    /// </para>
    /// </remarks>
    public interface IRangeBufferProtocol : IBufferProtocol {
        /// <summary>
        ///   Size of all data of the object in bytes.
        /// </summary>
        nint ByteLength { get; }

        /// <summary>
        ///   Exports a part of the object's data as a contiguous buffer.
        /// </summary>
        /// <remarks>
        /// <para>
        ///   The data is exported as a one-dimensional sequence of unsigned bytes (format 'B'), whatever the type of the object's items.
        ///   Hence the range does not have to be aligned to the items.
        /// </para>
        /// <para>
        ///   As long as any buffer is extant, neither the location nor the length of the object's data may change,
        ///   including the data outside of the exported range.
        /// </para>
        /// </remarks>
        /// <param name="flags">
        ///   Flags specifying the type of buffer the consumer is prepared to deal with.
        /// </param>
        /// <param name="start">
        ///   Offset of the first byte of the range.
        /// </param>
        /// <param name="count">
        ///   Number of bytes in the range. It may be 0.
        /// </param>
        /// <param name="throwOnError">
        ///   See <see cref="IBufferProtocol.GetBuffer"/>.
        /// </param>
        /// <returns>
        ///   A buffer of <paramref name="count"/> bytes, or null if the requested buffer type is not supported.
        /// </returns>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   The range is not within the object's data.
        /// </exception>
        IPythonBuffer? GetBuffer(BufferFlags flags, nint start, int count, bool throwOnError);
    }

    /// <summary>
    ///   Access to data of any size exported by any object that supports the buffer protocol.
    /// </summary>
    public static class RangeBufferProtocolExtensions {
        /// <summary>
        ///   Default limit of the size of a buffer obtained from <see cref="EnumerateBufferChunks"/>.
        /// </summary>
        /// <remarks>
        ///   It is a multiple of the size of every primitive type. The consumers may have to copy a chunk, so it is well below 2 GB.
        /// </remarks>
        public const int DefaultChunkSize = 1 << 28; // 256 MiB

        /// <summary>
        ///   Gets the size of all data of the object in bytes.
        /// </summary>
        /// <remarks>
        ///   The size of a mutable object may change as soon as the method returns.
        /// </remarks>
        public static long GetByteLength(this IBufferProtocol obj) {
            if (obj is IRangeBufferProtocol ranges) return ranges.ByteLength;

            using IPythonBuffer buffer = obj.GetBuffer(BufferFlags.StridedRO);
            return buffer.NumBytes();
        }

        /// <summary>
        ///   Obtains access to a range of bytes of the object, for consumers that need a part of the data at a known location.
        /// </summary>
        /// <param name="obj">
        ///   The exporting object. Its data must be contiguous.
        /// </param>
        /// <param name="start">
        ///   Offset of the first byte of the range.
        /// </param>
        /// <param name="count">
        ///   Number of bytes in the range.
        /// </param>
        /// <param name="writable">
        ///   Whether the data is going to be modified.
        /// </param>
        /// <returns>
        ///   The range, which has to be disposed after usage, or null if the range is not within the object's data.
        /// </returns>
        /// <exception cref="BufferException">
        ///   The object cannot export its data as a contiguous buffer, or as a writable one if requested.
        /// </exception>
        public static BufferRange? GetBufferRange(this IBufferProtocol obj, long start, int count, bool writable = false) {
            BufferFlags flags = writable ? BufferFlags.Writable : BufferFlags.Simple;

            if (obj is IRangeBufferProtocol ranges) {
                if (!IsInRange(start, count, ranges.ByteLength)) return null;
                return new BufferRange(ranges.GetRequiredBuffer(flags, (nint)start, count), 0, count);
            }

            IPythonBuffer buffer = obj.GetBuffer(flags);
            if (!IsInRange(start, count, buffer.NumBytes())) {
                buffer.Dispose();
                return null;
            }
            return new BufferRange(buffer, (int)start, count);
        }

        /// <summary>
        ///   Enumerates all data of the object as a sequence of contiguous buffers, for consumers that process the data piece by piece.
        /// </summary>
        /// <remarks>
        /// <para>
        ///   There is always at least one buffer, possibly an empty one. The enumerator owns the buffers: each is released when the
        ///   enumeration moves on to the next one, except for the first buffer, which is held until the end of the enumeration.
        ///   This prevents a mutable object from being resized between the requests, but not from being modified or closed.
        /// </para>
        /// <para>
        ///   An object that does not support <see cref="IRangeBufferProtocol"/> is exported as a single buffer of any size.
        /// </para>
        /// </remarks>
        /// <param name="obj">
        ///   The exporting object. Its data must be contiguous.
        /// </param>
        /// <param name="writable">
        ///   Whether the data is going to be modified.
        /// </param>
        /// <param name="chunkSize">
        ///   Size in bytes of every buffer but the last one, if the object supports <see cref="IRangeBufferProtocol"/>.
        /// </param>
        /// <exception cref="BufferException">
        ///   The object cannot export its data as a contiguous buffer, or as a writable one if requested. Thrown during the enumeration.
        /// </exception>
        public static BufferChunkEnumerator EnumerateBufferChunks(this IBufferProtocol obj, bool writable = false, int chunkSize = DefaultChunkSize) {
            if (chunkSize <= 0) throw new ArgumentOutOfRangeException(nameof(chunkSize));
            return new BufferChunkEnumerator(obj, writable ? BufferFlags.Writable : BufferFlags.Simple, chunkSize);
        }

        internal static IPythonBuffer GetRequiredBuffer(this IRangeBufferProtocol obj, BufferFlags flags, nint start, int count)
            => obj.GetBuffer(flags, start, count, throwOnError: true) ?? throw new BufferException("Buffer type not supported");

        internal static bool IsInRange(long start, int count, long length)
            => start >= 0 && count >= 0 && start <= length - count;

        /// <summary>
        ///   Reinterprets a range of items as bytes, also if all items together take more than 2 GB.
        /// </summary>
        /// <exception cref="OverflowException">
        ///   The items that overlap the range take more than 2 GB. It may only happen if <paramref name="count"/>
        ///   is within two items from <see cref="int.MaxValue"/>.
        /// </exception>
        internal static Span<byte> AsByteSpan<T>(this Span<T> items, nint start, int count) where T : struct {
            FindOverlappingItems<T>(items.Length, start, count, out int first, out int itemCount, out int skip);
            return MemoryMarshal.AsBytes(items.Slice(first, itemCount)).Slice(skip, count);
        }

        /// <inheritdoc cref="AsByteSpan{T}(Span{T}, nint, int)"/>
        internal static ReadOnlySpan<byte> AsByteSpan<T>(this ReadOnlySpan<T> items, nint start, int count) where T : struct {
            FindOverlappingItems<T>(items.Length, start, count, out int first, out int itemCount, out int skip);
            return MemoryMarshal.AsBytes(items.Slice(first, itemCount)).Slice(skip, count);
        }

        private static void FindOverlappingItems<T>(int length, nint start, int count, out int first, out int itemCount, out int skip) where T : struct {
            int size = Unsafe.SizeOf<T>();
            if (!IsInRange(start, count, (long)length * size)) throw new ArgumentOutOfRangeException(nameof(start));

            first = (int)(start / size);
            skip = (int)(start % size);
            itemCount = (int)(((long)skip + count + size - 1) / size);
        }

        /// <summary>
        ///   Moves the pointer of a memory handle, which still unpins the same memory.
        /// </summary>
        internal static unsafe MemoryHandle AddOffset(this MemoryHandle handle, nint offset)
            => new MemoryHandle((byte*)handle.Pointer + offset, pinnable: new Unpinner(handle));

        private sealed class Unpinner : IPinnable {
            private MemoryHandle _handle;
            public Unpinner(MemoryHandle handle) => _handle = handle;
            public MemoryHandle Pin(int elementIndex) => throw new NotSupportedException();
            public void Unpin() => _handle.Dispose();
        }
    }

    /// <summary>
    ///   Contiguous range of bytes exported by an object, obtained from <see cref="RangeBufferProtocolExtensions.GetBufferRange"/>.
    /// </summary>
    /// <remarks>
    ///   The range should be disposed after usage, because it holds a buffer. See <see cref="IPythonBuffer"/> for the rules.
    /// </remarks>
    public readonly struct BufferRange : IDisposable {
        private readonly IPythonBuffer _buffer; // may be larger than the range
        private readonly int _start;
        private readonly int _count;

        internal BufferRange(IPythonBuffer buffer, int start, int count) {
            _buffer = buffer;
            _start = start;
            _count = count;
        }

        /// <summary>
        ///   Read-only access to the bytes in the range.
        /// </summary>
        public ReadOnlySpan<byte> AsReadOnlySpan() => _buffer.AsReadOnlySpan().Slice(_start, _count);

        /// <summary>
        ///   Writable access to the bytes in the range.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        ///   The object is read-only.
        /// </exception>
        public Span<byte> AsSpan() => _buffer.AsSpan().Slice(_start, _count);

        /// <summary>
        ///   Releases the underlying buffer.
        /// </summary>
        public void Dispose() => _buffer?.Dispose(); // null in a default instance
    }

    /// <summary>
    ///   Enumerator returned by <see cref="RangeBufferProtocolExtensions.EnumerateBufferChunks"/>.
    /// </summary>
    /// <remarks>
    ///   This is a mutable struct that owns buffers, so it should not be copied after the enumeration has started.
    /// </remarks>
    public struct BufferChunkEnumerator : IDisposable {
        private readonly IBufferProtocol _exporter;
        private readonly BufferFlags _flags;
        private readonly int _chunkSize;

        private IPythonBuffer? _first; // held until the end, so that the exporter cannot be resized
        private IPythonBuffer? _current;
        private long _position; // number of bytes in all buffers enumerated so far
        private long _length;   // negative if not started

        internal BufferChunkEnumerator(IBufferProtocol exporter, BufferFlags flags, int chunkSize) {
            _exporter = exporter;
            _flags = flags;
            _chunkSize = chunkSize;
            _first = _current = null;
            _position = 0;
            _length = -1;
        }

        /// <summary>
        ///   The buffer with the current piece of data. It must not be used after the enumeration has moved on.
        /// </summary>
        public readonly IPythonBuffer Current => _current ?? throw new InvalidOperationException();

        /// <summary>
        ///   Size of all data in bytes. Available after the first call to <see cref="MoveNext"/>.
        /// </summary>
        public readonly long ByteLength => _length >= 0 ? _length : throw new InvalidOperationException();

        /// <summary>
        ///   Releases the current buffer and obtains the next one.
        /// </summary>
        public bool MoveNext() {
            if (_length < 0) return MoveToFirst();
            if (_position >= _length) return false;

            // Not a single buffer, hence the exporter supports ranges.
            ReleaseCurrent();
            var ranges = (IRangeBufferProtocol)_exporter;
            int count = (int)Math.Min(_length - _position, _chunkSize);
            _current = ranges.GetRequiredBuffer(_flags, (nint)_position, count);
            _position += count;
            return true;
        }

        private bool MoveToFirst() {
            if (_exporter is IRangeBufferProtocol ranges) {
                int count = (int)Math.Min(ranges.ByteLength, _chunkSize);
                _current = _first = ranges.GetRequiredBuffer(_flags, 0, count);
                _position = count;
                // The length may have changed before the first buffer was obtained, but it cannot change any more.
                _length = count < _chunkSize ? count : ranges.ByteLength;
            } else {
                _current = _first = _exporter.GetBuffer(_flags);
                _length = _position = _current.NumBytes();
            }
            return true;
        }

        private void ReleaseCurrent() {
            if (!ReferenceEquals(_current, _first)) _current?.Dispose();
            _current = null;
        }

        /// <summary>
        ///   Releases all buffers and ends the enumeration.
        /// </summary>
        public void Dispose() {
            ReleaseCurrent();
            _first?.Dispose();
            _first = null;
            _position = _length = Math.Max(_length, 0);
        }

        /// <summary>
        ///   Enables the use of the enumerator in a <c>foreach</c> statement.
        /// </summary>
        public readonly BufferChunkEnumerator GetEnumerator() => this;
    }
}
