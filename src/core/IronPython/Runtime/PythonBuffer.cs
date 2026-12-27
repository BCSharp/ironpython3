// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

using IronPython.Runtime.Operations;

namespace IronPython.Runtime {
    /// <summary>
    ///   Provides low-level read-write access to byte data of an object that implements <see cref="IBufferProtocol"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    ///   This is the counterpart of CPython's <c>Py_buffer</c>: exporters only fill it with data, using one of the factory methods
    ///   <see cref="FromArray{T}(object, T[], BufferFlags, bool, bool, BufferLayout, IBufferOwner)"/>,
    ///   <see cref="FromMemory{T}(object, Memory{T}, BufferFlags, bool, BufferLayout, IBufferOwner)"/>, or <see cref="FromPointer"/>.
    /// </para>
    /// <list type="number">
    /// <item>
    ///   The buffer should be disposed after usage. Failing to dispose a buffer
    ///   instance may render the underlying object permanently locked in an export state.
    /// </item>
    /// <item>
    ///   <see cref="Dispose"/> can be called multiple times, also concurrently (subsequent calls being no-op).
    ///   In multi-thread use scenarios, the client has to ensure that the call to Dispose()
    ///   happens only after all calls to other methods are terminated and no obtained span is in use.
    /// </item>
    /// <item>
    ///   The buffer provides low-level byte access to the exported data
    ///   that may not be synchronized for multiple read-write threads
    ///   even if the exporter itself is a synchronized object.
    ///   The client can ensure proper synchronization by locking on <see cref="Object"/>.
    /// </item>
    /// <item>
    ///   The buffer can be pinned (fixed) by obtaining a memory handle by calling method <see cref="Pin"/>.
    ///   The client should make sure that all obtained memory handles are disposed before the buffer itself is disposed.
    /// </item>
    /// </list>
    /// </remarks>
    /// <seealso href="https://docs.python.org/3/c-api/buffer.html#c.Py_buffer"/>
    [DebuggerDisplay("Object = {Object}, Length = {_length}")]
    public sealed class PythonBuffer : IDisposable {
        private readonly object _exporter;

        // Who to notify when the memory is no longer in use: an IBufferOwner; the PythonBuffer
        // that this one has been derived from; or null if nobody needs to know.
        private readonly object? _owner;

        private readonly Array? _array;     // null for unmanaged memory
        private readonly nint _address;     // pointer to unmanaged memory, or offset in bytes from the start of the array data
        private nint _length;               // length in bytes of the memory block, or negative after disposal
        private BufferLayout _layout;
        private int _numDerived;            // number of undisposed buffers derived from this one; -1 after the memory has been released
        private readonly bool _isReadOnly;
        private readonly bool _hasFormat;
#if !NET
        private readonly ArrayAccessor? _accessor; // null if _array is null or an array of bytes
#endif

        #region Factories

        /// <summary>
        ///   Creates a buffer that gives access to a managed array.
        /// </summary>
        /// <inheritdoc cref="FromArray{T}(object, T[], int, int, BufferFlags, bool, bool, BufferLayout, IBufferOwner)"/>
        public static PythonBuffer? FromArray<T>(object exporter, T[] array, BufferFlags flags, bool throwOnError,
                bool readOnly = false, BufferLayout? layout = null, IBufferOwner? owner = null) where T : unmanaged {
            if (array is null) throw new ArgumentNullException(nameof(array));
            return FromArray(exporter, array, 0, array.Length, flags, throwOnError, readOnly, layout, owner);
        }

        /// <summary>
        ///   Creates a buffer that gives access to a part of a managed array.
        /// </summary>
        /// <remarks>
        ///   The array can be larger than 2 GB, except for .NET Framework and .NET Standard 2.0, where only parts of
        ///   such an array that are smaller than 2 GB can be accessed.
        /// </remarks>
        /// <param name="exporter">
        ///   The object to be reported as the source of the buffer.
        /// </param>
        /// <param name="array">
        ///   The array with the data. The exporter must not replace it with another one while there are extant buffers.
        /// </param>
        /// <param name="start">
        ///   Index of the first item of the array to be exported.
        /// </param>
        /// <param name="count">
        ///   Number of items to be exported.
        /// </param>
        /// <param name="flags">
        ///   Flags passed to <see cref="IBufferProtocol.GetBuffer"/>.
        /// </param>
        /// <param name="throwOnError">
        ///   Flag passed to <see cref="IBufferProtocol.GetBuffer"/>.
        /// </param>
        /// <param name="readOnly">
        ///   Whether the consumer is forbidden to write to the memory.
        /// </param>
        /// <param name="layout">
        ///   How the memory is divided into items. By default, it is a one-dimensional array of <typeparamref name="T"/>.
        /// </param>
        /// <param name="owner">
        ///   The object to be notified when the memory is no longer in use.
        ///   By default, it is the exporter, if it implements <see cref="IBufferOwner"/>.
        /// </param>
        /// <returns>
        ///   A buffer, or null if <paramref name="throwOnError"/> is false and the memory cannot be exported
        ///   the way requested by <paramref name="flags"/>. If it is null, no notification will be sent to the owner.
        /// </returns>
        /// <exception cref="Exceptions.BufferException">
        ///   The memory cannot be exported the way requested by <paramref name="flags"/>.
        /// </exception>
        public static PythonBuffer? FromArray<T>(object exporter, T[] array, int start, int count, BufferFlags flags, bool throwOnError,
                bool readOnly = false, BufferLayout? layout = null, IBufferOwner? owner = null) where T : unmanaged {
            if (array is null) throw new ArgumentNullException(nameof(array));
            if ((uint)start > (uint)array.Length) throw new ArgumentOutOfRangeException(nameof(start));
            if ((uint)count > (uint)(array.Length - start)) throw new ArgumentOutOfRangeException(nameof(count));

            return FromArrayUnchecked(exporter, owner ?? exporter as IBufferOwner, array, start, count, layout ?? InferLayout<T>(), readOnly, flags, throwOnError);
        }

        /// <summary>
        ///   Creates a buffer that gives access to a managed array, without any overhead for exporters that need no notification.
        /// </summary>
        internal static PythonBuffer? FromArrayUnchecked<T>(object exporter, IBufferOwner? owner, T[] array, int start, int count,
                BufferLayout layout, bool readOnly, BufferFlags flags, bool throwOnError) where T : struct {
            Debug.Assert(start >= 0 && count >= 0 && count <= array.Length - start);
            nint itemSize = Unsafe.SizeOf<T>();
#if NET
            return Create(exporter, owner, array, start * itemSize, count * itemSize, layout, readOnly, flags, throwOnError);
#else
            return Create(exporter, owner, array, start * itemSize, count * itemSize, layout, readOnly, flags, throwOnError, ArrayAccessor<T>.Instance);
#endif
        }

        /// <summary>
        ///   Creates a writable buffer that gives access to memory described by <see cref="Memory{T}"/>.
        /// </summary>
        /// <inheritdoc cref="FromMemory{T}(object, ReadOnlyMemory{T}, BufferFlags, bool, BufferLayout, IBufferOwner)"/>
        public static PythonBuffer? FromMemory<T>(object exporter, Memory<T> memory, BufferFlags flags, bool throwOnError,
                BufferLayout? layout = null, IBufferOwner? owner = null) where T : unmanaged
            => FromMemory<T>(exporter, memory, readOnly: false, layout, owner, flags, throwOnError);

        /// <summary>
        ///   Creates a read-only buffer that gives access to memory described by <see cref="ReadOnlyMemory{T}"/>.
        /// </summary>
        /// <remarks>
        ///   Memory that is not an array (that is provided by a <see cref="MemoryManager{T}"/> or a string)
        ///   is pinned until the buffer is released.
        /// </remarks>
        /// <param name="exporter">
        ///   The object to be reported as the source of the buffer.
        /// </param>
        /// <param name="memory">
        ///   The memory with the data.
        /// </param>
        /// <param name="flags">
        ///   Flags passed to <see cref="IBufferProtocol.GetBuffer"/>.
        /// </param>
        /// <param name="throwOnError">
        ///   Flag passed to <see cref="IBufferProtocol.GetBuffer"/>.
        /// </param>
        /// <param name="layout">
        ///   How the memory is divided into items. By default, it is a one-dimensional array of <typeparamref name="T"/>.
        /// </param>
        /// <param name="owner">
        ///   The object to be notified when the memory is no longer in use.
        ///   By default, it is the exporter, if it implements <see cref="IBufferOwner"/>.
        /// </param>
        /// <returns>
        ///   A buffer, or null if <paramref name="throwOnError"/> is false and the memory cannot be exported
        ///   the way requested by <paramref name="flags"/>. If it is null, no notification will be sent to the owner.
        /// </returns>
        /// <exception cref="Exceptions.BufferException">
        ///   The memory cannot be exported the way requested by <paramref name="flags"/>.
        /// </exception>
        public static PythonBuffer? FromMemory<T>(object exporter, ReadOnlyMemory<T> memory, BufferFlags flags, bool throwOnError,
                BufferLayout? layout = null, IBufferOwner? owner = null) where T : unmanaged
            => FromMemory(exporter, memory, readOnly: true, layout, owner, flags, throwOnError);

        private static unsafe PythonBuffer? FromMemory<T>(object exporter, ReadOnlyMemory<T> memory, bool readOnly,
                BufferLayout? layout, IBufferOwner? owner, BufferFlags flags, bool throwOnError) where T : unmanaged {
            layout ??= InferLayout<T>();
            owner ??= exporter as IBufferOwner;

            if (MemoryMarshal.TryGetArray(memory, out ArraySegment<T> segment) && segment.Array is not null) {
                return FromArrayUnchecked(exporter, owner, segment.Array, segment.Offset, segment.Count, layout, readOnly, flags, throwOnError);
            }

            var pinned = new PinnedMemory(memory.Pin(), owner);
            PythonBuffer? buffer = null;
            try {
                return buffer = Create(exporter, pinned, null, (nint)pinned.Handle.Pointer, (nint)memory.Length * sizeof(T), layout, readOnly, flags, throwOnError);
            } finally {
                if (buffer is null) pinned.Handle.Dispose();
            }
        }

        /// <summary>
        ///   Creates a buffer that gives access to unmanaged or pinned memory of any size.
        /// </summary>
        /// <param name="exporter">
        ///   The object to be reported as the source of the buffer.
        /// </param>
        /// <param name="pointer">
        ///   Address of the memory. The memory must neither move nor be freed while there are extant buffers.
        /// </param>
        /// <param name="length">
        ///   Length of the memory in bytes.
        /// </param>
        /// <param name="flags">
        ///   Flags passed to <see cref="IBufferProtocol.GetBuffer"/>.
        /// </param>
        /// <param name="throwOnError">
        ///   Flag passed to <see cref="IBufferProtocol.GetBuffer"/>.
        /// </param>
        /// <param name="readOnly">
        ///   Whether the consumer is forbidden to write to the memory.
        /// </param>
        /// <param name="layout">
        ///   How the memory is divided into items. By default, it is a one-dimensional array of bytes.
        /// </param>
        /// <param name="owner">
        ///   The object to be notified when the memory is no longer in use.
        ///   By default, it is the exporter, if it implements <see cref="IBufferOwner"/>.
        /// </param>
        /// <returns>
        ///   A buffer, or null if <paramref name="throwOnError"/> is false and the memory cannot be exported
        ///   the way requested by <paramref name="flags"/>. If it is null, no notification will be sent to the owner.
        /// </returns>
        /// <exception cref="Exceptions.BufferException">
        ///   The memory cannot be exported the way requested by <paramref name="flags"/>.
        /// </exception>
        [CLSCompliant(false)]
        public static unsafe PythonBuffer? FromPointer(object exporter, void* pointer, nint length, BufferFlags flags, bool throwOnError,
                bool readOnly = false, BufferLayout? layout = null, IBufferOwner? owner = null) {
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
            if (pointer is null && length != 0) throw new ArgumentNullException(nameof(pointer));

            return Create(exporter, owner ?? exporter as IBufferOwner, null, (nint)pointer, length, layout ?? BufferLayout.Bytes, readOnly, flags, throwOnError);
        }

        private static BufferLayout InferLayout<T>() where T : struct
            => BufferLayout.Of<T>() ?? throw new ArgumentException($"There is no format code for type {typeof(T)}, so a layout has to be given.");

        private static PythonBuffer? Create(object exporter, IBufferOwner? owner, Array? array, nint address, nint length,
                BufferLayout layout, bool readOnly, BufferFlags flags, bool throwOnError
#if !NET
                , ArrayAccessor? accessor = null
#endif
            ) {
            if (exporter is null) throw new ArgumentNullException(nameof(exporter));

            if (layout.HasShape) {
                if (layout.BlockStart > length || layout.BlockLength > length - layout.BlockStart) {
                    throw new ArgumentException("The memory is too small for the layout.", nameof(layout));
                }
                address += layout.BlockStart;
                length = layout.BlockLength;
            } else if (layout.ItemSize != 1 && length % layout.ItemSize != 0) {
                throw new ArgumentException("The length of the memory is not a multiple of the item size.", nameof(layout));
            }

            if (!IsRequestSupported(exporter, layout, readOnly, flags, throwOnError)) return null;

            return new PythonBuffer(exporter, owner, array, address, length, layout, readOnly, (flags & BufferFlags.Format) != 0
#if !NET
                , accessor
#endif
            );
        }

        /// <summary>
        ///   Checks that the consumer is prepared to deal with the buffer.
        /// </summary>
        private static bool IsRequestSupported(object exporter, BufferLayout layout, bool isReadOnly, BufferFlags flags, bool throwOnError) {
            string? error = null;
            if (isReadOnly && (flags & BufferFlags.Writable) != 0) {
                error = "writable";
            } else if (!layout.IsCContiguous) {
                error = (flags & BufferFlags.FContiguous) == BufferFlags.FContiguous && !layout.IsFContiguous ? "Fortran contiguous"
                    : (flags & BufferFlags.AnyContiguous) == BufferFlags.AnyContiguous && !layout.IsFContiguous ? "contiguous"
                    : (flags & BufferFlags.CContiguous) == BufferFlags.CContiguous || (flags & BufferFlags.Strides) != BufferFlags.Strides ? "C-contiguous"
                    : null;
            } else if ((flags & BufferFlags.FContiguous) == BufferFlags.FContiguous && !layout.IsFContiguous) {
                error = "Fortran contiguous";
            }

            if (error is null) return true;
            if (throwOnError) throw PythonOps.BufferError("{0}: underlying buffer is not {1}", PythonOps.GetPythonTypeName(exporter), error);
            return false;
        }

        private PythonBuffer(object exporter, object? owner, Array? array, nint address, nint length, BufferLayout layout, bool isReadOnly, bool hasFormat
#if !NET
                , ArrayAccessor? accessor
#endif
            ) {
            _exporter = exporter;
            _owner = owner;
            _array = array;
            _address = address;
            _length = length;
            _layout = layout;
            _isReadOnly = isReadOnly;
            _hasFormat = hasFormat;
#if !NET
            _accessor = accessor;
#endif
        }

        #endregion

        #region Lifetime

        /// <summary>
        ///   Releases the buffer. Its memory must not be accessed afterwards.
        /// </summary>
        public void Dispose() {
            if (_owner is null) {
                // there is nobody to notify, hence no need for synchronization
                _length = -1;
                return;
            }
            nint length = Interlocked.Exchange(ref _length, (nint)(-1));
            if (length >= 0) (_owner as PythonBuffer ?? this).ReleaseOnce();
        }

        // Called once for this buffer, and once for each buffer derived from it, in any order.
        private void ReleaseOnce() {
            if (Interlocked.Decrement(ref _numDerived) < 0) {
                ((IBufferOwner)_owner!).ReleaseBuffer(this); // _owner is neither null nor a PythonBuffer, see Dispose and the constructor below
            }
        }

        /// <summary>
        ///   Creates a buffer that gives access to a part of the memory of another buffer.
        /// </summary>
        /// <remarks>
        ///   The exporter is not involved. Its memory is released after both buffers are disposed, in any order.
        /// </remarks>
        private PythonBuffer(PythonBuffer source, nint start, nint length, BufferLayout layout, bool isReadOnly, bool hasFormat) {
            nint sourceLength = source._length;
            if (sourceLength < 0) ThrowDisposed();
            Debug.Assert(start >= 0 && length >= 0 && start <= sourceLength - length);

            _exporter = source._exporter;
            _array = source._array;
            _address = source._address + start;
            _length = length;
            _layout = layout;
            _isReadOnly = isReadOnly;
            _hasFormat = hasFormat;
#if !NET
            _accessor = source._accessor;
#endif
            if (source._owner is not null) {
                PythonBuffer origin = source._owner as PythonBuffer ?? source;
                Interlocked.Increment(ref origin._numDerived);
                _owner = origin;
            }
        }

        /// <summary>
        ///   Creates another buffer with the same data, for a consumer that has requested it from an object that holds this one.
        /// </summary>
        /// <returns>
        ///   A buffer, or null if the data cannot be exported the way requested by <paramref name="flags"/>.
        /// </returns>
        internal PythonBuffer? Share(object exporter, BufferFlags flags, bool throwOnError) {
            BufferLayout layout = _layout;
            if (!IsRequestSupported(exporter, layout, _isReadOnly, flags, throwOnError)) return null;

            if ((flags & BufferFlags.ND) == 0) layout = layout.Flatten(ItemCount);
            return new PythonBuffer(this, 0, _length, layout, _isReadOnly, (flags & BufferFlags.Format) != 0);
        }

        /// <summary>
        ///   Creates another buffer with the same data and layout.
        /// </summary>
        internal PythonBuffer Share(bool readOnly = false)
            => new(this, 0, _length, _layout, _isReadOnly || readOnly, _hasFormat);

        /// <summary>
        ///   Creates a buffer with items selected along the first dimension.
        /// </summary>
        internal PythonBuffer Slice(nint start, nint step, nint count) {
            Debug.Assert(NumOfDims > 0);
            Debug.Assert(count == 0 || start >= 0 && start < GetLength(0) && start + step * (count - 1) >= 0 && start + step * (count - 1) < GetLength(0));

            BufferLayout layout = _layout;
            if (!layout.HasShape && (step == 1 || count <= 1)) {
                return new PythonBuffer(this, count == 0 ? 0 : start * layout.ItemSize, count * layout.ItemSize, layout, _isReadOnly, _hasFormat);
            }
            layout = layout.Slice(start, step, count);
            return new PythonBuffer(this, layout.BlockStart, layout.BlockLength, layout, _isReadOnly, _hasFormat);
        }

        /// <summary>
        ///   Creates a buffer with the same contiguous data divided into items in a different way.
        /// </summary>
        internal PythonBuffer Cast(BufferLayout layout) {
            Debug.Assert(IsCContiguous);
            Debug.Assert(layout.IsCContiguous && layout.BlockStart == 0 && (layout.HasShape ? layout.BlockLength == _length : _length % layout.ItemSize == 0));
            return new PythonBuffer(this, 0, _length, layout, _isReadOnly, _hasFormat);
        }

        /// <summary>
        ///   Keeps memory pinned until the buffer is released.
        /// </summary>
        private sealed class PinnedMemory(MemoryHandle handle, IBufferOwner? next) : IBufferOwner {
            public MemoryHandle Handle = handle; // not readonly, because Dispose is mutating

            public void ReleaseBuffer(PythonBuffer buffer) {
                Handle.Dispose();
                next?.ReleaseBuffer(buffer);
            }
        }

        #endregion

        #region Structure

        /// <summary>
        ///   A reference to the exporting object.
        /// </summary>
        public object Object => _exporter;

        /// <summary>
        ///   Indicates whether only read access is permitted.
        /// </summary>
        public bool IsReadOnly => _isReadOnly;

        /// <summary>
        ///   Description of an item, using element codes as defined in the 'struct' module,
        ///   or null if the consumer has not requested it with <see cref="BufferFlags.Format"/>.
        /// </summary>
        /// <seealso href="https://docs.python.org/3/c-api/buffer.html#c.Py_buffer.format"/>
        /// <seealso href="https://docs.python.org/3/library/struct.html#format-strings"/>
        public string? Format => _hasFormat ? _layout.Format : null;

        /// <summary>
        ///   Size of an item in bytes, even if the format has not been requested.
        /// </summary>
        /// <seealso href="https://docs.python.org/3/c-api/buffer.html#c.Py_buffer.itemsize"/>
        public int ItemSize => _layout.ItemSize;

        /// <summary>
        ///   Total number of items in the buffer.
        /// </summary>
        public nint ItemCount {
            get {
                if (_length < 0) ThrowDisposed();
                return _layout.HasShape ? _layout.ItemCount : _layout.ItemSize == 1 ? _length : _length / _layout.ItemSize;
            }
        }

        /// <summary>
        ///   Number of bytes of data in the buffer, equal to the product of <see cref="ItemCount"/> and <see cref="ItemSize"/>.
        /// </summary>
        /// <remarks>
        ///   If the buffer is not contiguous, it is different from the length of the span.
        /// </remarks>
        /// <seealso href="https://docs.python.org/3/c-api/buffer.html#c.Py_buffer.len"/>
        public nint NumBytes {
            get {
                if (_length < 0) ThrowDisposed();
                return _layout.IsCContiguous ? _length : _layout.ItemCount * _layout.ItemSize;
            }
        }

        /// <summary>
        ///   Number of dimensions: 0 for single values, 1 for simple arrays, 2 and more for multi-dimensional arrays.
        /// </summary>
        /// <seealso href="https://docs.python.org/3/c-api/buffer.html#c.Py_buffer.ndim"/>
        public int NumOfDims => _layout.NumOfDims;

        /// <summary>
        ///   Indicates whether the span consists of buffer data only, in the order of a C multi-dimensional array.
        /// </summary>
        /// <remarks>
        ///   It is always true, unless the consumer has requested the buffer with <see cref="BufferFlags.Strides"/>.
        /// </remarks>
        public bool IsCContiguous => _layout.IsCContiguous;

        /// <summary>
        ///   Offset in bytes of the first item from the start of the span.
        /// </summary>
        /// <remarks>
        ///   It is always 0 if the buffer is contiguous.
        /// </remarks>
        public nint Offset => _layout.Offset;

        /// <summary>
        ///   Number of items in each dimension. It is never omitted.
        /// </summary>
        /// <remarks>
        ///   Prefer <see cref="GetLength"/> for simple arrays, because this property may allocate memory on the first use.
        /// </remarks>
        /// <seealso href="https://docs.python.org/3/c-api/buffer.html#c.Py_buffer.shape"/>
        public ReadOnlySpan<nint> Shape => LayoutWithShape.Shape;

        /// <summary>
        ///   For each dimension, how many bytes to skip to get to the next item. It is never omitted.
        /// </summary>
        /// <remarks>
        ///   Prefer <see cref="GetStride"/> for simple arrays, because this property may allocate memory on the first use.
        /// </remarks>
        /// <seealso href="https://docs.python.org/3/c-api/buffer.html#c.Py_buffer.strides"/>
        public ReadOnlySpan<nint> Strides => LayoutWithShape.Strides;

        /// <summary>
        ///   Gets the number of items in a dimension.
        /// </summary>
        public nint GetLength(int dimension) {
            if (_layout.HasShape) return _layout.Shape[dimension];
            if (dimension != 0) throw new IndexOutOfRangeException();
            return ItemCount;
        }

        /// <summary>
        ///   Gets the number of bytes to skip to get to the next item in a dimension.
        /// </summary>
        public nint GetStride(int dimension) {
            if (_layout.HasShape) return _layout.Strides[dimension];
            if (dimension != 0) throw new IndexOutOfRangeException();
            return _layout.ItemSize;
        }

        internal BufferLayout Layout => _layout;

        // The replaced layout is equivalent, so a race does no harm.
        private BufferLayout LayoutWithShape => _layout.HasShape ? _layout : _layout = _layout.WithShape(ItemCount);

        #endregion

        #region Access to memory

        /// <summary>
        ///   Gets read-only access to the memory as a regular span.
        /// </summary>
        /// <remarks>
        ///   All data of the buffer lies within the span. If the buffer is not contiguous
        ///   (see <see cref="IsCContiguous"/>), not all of the span is buffer data.
        /// </remarks>
        /// <exception cref="OverflowException">
        ///   The memory is larger than 2 GB.
        /// </exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<byte> AsReadOnlySpan() {
            // a single comparison detects both a released buffer and a large one
            if ((nuint)_length > int.MaxValue) ThrowDisposedOrTooLarge();
            return CreateSpan(0, (int)_length);
        }

        /// <summary>
        ///   Gets writable access to the same memory as provided by <see cref="AsReadOnlySpan()"/>.
        /// </summary>
        /// <inheritdoc cref="AsReadOnlySpan()"/>
        /// <exception cref="InvalidOperationException">
        ///   The buffer is read-only.
        /// </exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Span<byte> AsSpan() {
            if (_isReadOnly) ThrowReadOnly();
            if ((nuint)_length > int.MaxValue) ThrowDisposedOrTooLarge();
            return CreateSpan(0, (int)_length);
        }

        /// <summary>
        ///   Gets read-only access to a part of the memory, which itself can be of any size.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   The requested part lies outside of the memory.
        /// </exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<byte> AsReadOnlySpan(nint start, int length) {
            // always true if the buffer has been released, because then _length is negative
            if (start < 0 || length < 0 || start > _length - length) ThrowDisposedOrOutOfRange();
            return CreateSpan(start, length);
        }

        /// <summary>
        ///   Gets writable access to a part of the memory, which itself can be of any size.
        /// </summary>
        /// <inheritdoc cref="AsReadOnlySpan(nint, int)"/>
        /// <exception cref="InvalidOperationException">
        ///   The buffer is read-only.
        /// </exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Span<byte> AsSpan(nint start, int length) {
            if (_isReadOnly) ThrowReadOnly();
            if (start < 0 || length < 0 || start > _length - length) ThrowDisposedOrOutOfRange();
            return CreateSpan(start, length);
        }

        /// <summary>
        ///   Gets read-only access to the memory of any size.
        /// </summary>
        /// <remarks>
        ///   See <see cref="AsReadOnlySpan()"/> about the data of buffers that are not contiguous.
        /// </remarks>
        /// <exception cref="OverflowException">
        ///   The memory is a managed array larger than 2 GB, and the runtime does not support ref fields
        ///   (.NET Framework, .NET Standard 2.0).
        /// </exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlyNativeSpan<byte> AsReadOnlyNativeSpan() => CreateNativeSpan();

        /// <summary>
        ///   Gets writable access to the same memory as provided by <see cref="AsReadOnlyNativeSpan"/>.
        /// </summary>
        /// <inheritdoc cref="AsReadOnlyNativeSpan"/>
        /// <exception cref="InvalidOperationException">
        ///   The buffer is read-only.
        /// </exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NativeSpan<byte> AsNativeSpan() {
            if (_isReadOnly) ThrowReadOnly();
            return CreateNativeSpan();
        }

        /// <summary>
        ///   Enumerates the data of the buffer, in the order of a C multi-dimensional array, as contiguous segments that are as long as possible.
        /// </summary>
        /// <remarks>
        ///   Segments never split an item. A buffer that is contiguous and smaller than 2 GB has one segment, or none if it is empty.
        /// </remarks>
        public BufferEnumerator EnumerateSegments() => new(this, mergeItems: true);

        /// <summary>
        ///   Enumerates the items of the buffer, in the order of a C multi-dimensional array.
        /// </summary>
        public BufferEnumerator EnumerateItems() => new(this, mergeItems: false);

        /// <summary>
        ///   Copies the data of the buffer, in the order of a C multi-dimensional array.
        /// </summary>
        public void CopyTo(Span<byte> destination) {
            if (IsCContiguous) {
                AsReadOnlySpan().CopyTo(destination);
                return;
            }

            foreach (ReadOnlySpan<byte> segment in EnumerateSegments()) {
                if (segment.Length == 1) {
                    destination[0] = segment[0]; // much cheaper than a call to copy a block
                } else {
                    segment.CopyTo(destination);
                }
                destination = destination.Slice(segment.Length);
            }
        }

        /// <summary>
        ///   Copies the data of the buffer, in the order of a C multi-dimensional array, to a new array.
        /// </summary>
        /// <exception cref="OverflowException">
        ///   There is more than 2 GB of data.
        /// </exception>
        public byte[] ToArray() {
            if (IsCContiguous) return AsReadOnlySpan().ToArray();

            var bytes = new byte[checked((int)NumBytes)];
            CopyTo(bytes);
            return bytes;
        }

        /// <summary>
        ///   Creates a handle for the memory exposed through <see cref="AsReadOnlySpan()"/>.
        /// </summary>
        /// <remarks>
        ///   If the buffer is backed by managed memory, the garbage collector will not move the memory
        ///   until the returned handle is disposed. This enables you to retrieve and use the buffers's address.
        /// </remarks>
        public unsafe MemoryHandle Pin() {
            if (_length < 0) ThrowDisposed();
            if (_array is null) return new MemoryHandle((void*)_address);

            GCHandle handle = GCHandle.Alloc(_array, GCHandleType.Pinned);
            return new MemoryHandle((byte*)handle.AddrOfPinnedObject() + _address, handle);
        }

        /// <summary>
        ///   Obtains the underlying array, if it is an array of bytes that consists of buffer data only.
        /// </summary>
        /// <remarks>
        ///   The returned array is unsafe because it should not be written to.
        /// </remarks>
        internal byte[]? AsUnsafeArray()
            => TryGetUnsafeArray(out byte[]? array) && array.Length == _length ? array : null;

        /// <summary>
        ///   Obtains the underlying writable array, if it is an array of bytes that starts with buffer data.
        /// </summary>
        /// <remarks>
        ///   The returned array is unsafe because it can be longer than the buffer.
        /// </remarks>
        internal byte[]? AsUnsafeWritableArray()
            => !_isReadOnly && TryGetUnsafeArray(out byte[]? array) ? array : null;

        private bool TryGetUnsafeArray([NotNullWhen(true)] out byte[]? array) {
            if (_length < 0) ThrowDisposed();
            // not the 'is' operator, because the runtime considers an array of sbyte to be an array of byte too
            array = IsCContiguous && _address == 0 && _array?.GetType() == typeof(byte[]) ? (byte[])_array : null;
            return array is not null;
        }

#if NET
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe ref byte GetReference() {
            Array? array = _array;
            return ref array is null
                ? ref Unsafe.AsRef<byte>((void*)_address)
                : ref Unsafe.AddByteOffset(ref MemoryMarshal.GetArrayDataReference(array), _address);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Span<byte> CreateSpan(nint start, int length)
            => MemoryMarshal.CreateSpan(ref Unsafe.AddByteOffset(ref GetReference(), start), length);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private NativeSpan<byte> CreateNativeSpan() {
            nint length = _length;
            if (length < 0) ThrowDisposed();
            return new NativeSpan<byte>(ref GetReference(), length);
        }
#else
        private unsafe Span<byte> CreateSpan(nint start, int length) {
            nint address = _address + start;
            if (_array is null) return new Span<byte>((void*)address, length);
            if (_accessor is null) return new Span<byte>((byte[])_array, (int)address, length);
            return _accessor.AsBytes(_array, address, length);
        }

        private unsafe NativeSpan<byte> CreateNativeSpan() {
            nint length = _length;
            if (length < 0) ThrowDisposed();
            return _array is null ? new NativeSpan<byte>((void*)_address, length) : new NativeSpan<byte>(AsSpanUnchecked());

            Span<byte> AsSpanUnchecked() {
                if (length > int.MaxValue) ThrowDisposedOrTooLarge();
                return CreateSpan(0, (int)length);
            }
        }

        /// <summary>
        ///   Reinterprets an array of any primitive type as bytes.
        /// </summary>
        /// <remarks>
        ///   It is a replacement for <c>MemoryMarshal.GetArrayDataReference</c> and spans created from a reference.
        /// </remarks>
        private abstract class ArrayAccessor {
            public abstract Span<byte> AsBytes(Array array, nint start, int length);
        }

        private sealed class ArrayAccessor<T> : ArrayAccessor where T : struct {
            public static readonly ArrayAccessor? Instance = typeof(T) == typeof(byte) ? null : new ArrayAccessor<T>();

            public override Span<byte> AsBytes(Array array, nint start, int length) {
                // only the affected items are converted, because the whole array may have more than 2 GB
                int itemSize = Unsafe.SizeOf<T>();
                int firstItem = (int)(start / itemSize);
                int skip = (int)(start % itemSize);
                int itemCount = (int)(((long)skip + length + itemSize - 1) / itemSize);
                return MemoryMarshal.AsBytes(new Span<T>((T[])array, firstItem, itemCount)).Slice(skip, length);
            }
        }
#endif

        #endregion

        #region Errors

        // Kept out of line, so that the methods above are small enough to be inlined.

        [DoesNotReturn]
        private static void ThrowDisposed()
            => throw new ObjectDisposedException(nameof(PythonBuffer));

        [DoesNotReturn]
        private static void ThrowReadOnly()
            => throw new InvalidOperationException("The buffer is not writable.");

        [DoesNotReturn]
        private void ThrowDisposedOrTooLarge() {
            if (_length < 0) ThrowDisposed();
            throw new OverflowException("The buffer is too large to be accessed as a single span.");
        }

        [DoesNotReturn]
        private void ThrowDisposedOrOutOfRange() {
            if (_length < 0) ThrowDisposed();
            throw new ArgumentOutOfRangeException(null, "The requested range lies outside of the buffer.");
        }

        #endregion
    }
}
