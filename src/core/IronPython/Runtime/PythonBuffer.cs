// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace IronPython.Runtime {
    /// <summary>
    /// Base class for implementations of <see cref="IPythonBuffer"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// By default, the buffer is a writable, one-dimensional, contiguous array of unsigned bytes.
    /// Override the properties that are different.
    /// </para>
    /// <para>
    /// The class cannot be derived from directly. Use <see cref="UnmanagedPythonBuffer"/> or <see cref="MemoryPythonBuffer{T}"/>,
    /// depending on where the data is stored.
    /// </para>
    /// </remarks>
    public abstract class PythonBuffer : IPythonBuffer {
        /// <param name="flags">
        /// The flags with which the buffer has been requested.
        /// </param>
        private protected PythonBuffer(BufferFlags flags) => Flags = flags;

        /// <summary>
        /// The flags with which the buffer has been requested.
        /// </summary>
        protected BufferFlags Flags { get; }

        /// <inheritdoc/>
        public abstract object Object { get; }

        /// <inheritdoc/>
        public virtual bool IsReadOnly => false;

        /// <inheritdoc/>
        public abstract nint MemoryLength { get; }

        /// <inheritdoc/>
        public abstract ReadOnlySpan<byte> AsReadOnlySpan();

        /// <inheritdoc/>
        public abstract ReadOnlySpan<byte> AsReadOnlySpan(nint start, int length);

        /// <inheritdoc/>
        public abstract Span<byte> AsSpan();

        /// <inheritdoc/>
        public abstract Span<byte> AsSpan(nint start, int length);

        /// <inheritdoc/>
        public abstract MemoryHandle Pin();

        /// <inheritdoc/>
        public virtual nint Offset => 0;

        /// <inheritdoc/>
        public virtual string? Format => Flags.HasFlag(BufferFlags.Format) ? "B" : null;

        /// <inheritdoc/>
        public abstract nint ItemCount { get; }

        /// <inheritdoc/>
        public virtual int ItemSize => 1;

        /// <inheritdoc/>
        public virtual int NumOfDims => 1;

        /// <inheritdoc/>
        public virtual IReadOnlyList<nint>? Shape => null;

        /// <inheritdoc/>
        public virtual IReadOnlyList<nint>? Strides => null;

        /// <inheritdoc/>
        public virtual IReadOnlyList<nint>? SubOffsets => null;

        /// <inheritdoc/>
        public abstract void Dispose();
    }

    /// <summary>
    /// Base class for buffers that export a block of unmanaged or permanently pinned memory of any size.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The derived class has to implement <see cref="PythonBuffer.Object"/> and <see cref="Release"/>.
    /// If items are not bytes, override <see cref="PythonBuffer.ItemSize"/> and <see cref="PythonBuffer.Format"/>.
    /// If the buffer is strided, override also <see cref="ItemCount"/>, <see cref="PythonBuffer.Shape"/>,
    /// <see cref="PythonBuffer.Strides"/>, and possibly <see cref="PythonBuffer.Offset"/> and <see cref="PythonBuffer.NumOfDims"/>.
    /// </para>
    /// <para>
    /// The memory must remain valid, at the same address, from before the buffer is created until <see cref="Release"/> is called.
    /// Therefore the exporter should lock the memory first, then get its address and create the buffer,
    /// and unlock the memory if the creation fails.
    /// </para>
    /// </remarks>
    public abstract unsafe class UnmanagedPythonBuffer : PythonBuffer {
        private readonly byte* _pointer;
        private readonly nint _length;
        private int _disposed;

        /// <param name="pointer">
        /// Address of the memory block.
        /// </param>
        /// <param name="length">
        /// Length of the memory block in bytes.
        /// </param>
        /// <param name="flags">
        /// The flags with which the buffer has been requested.
        /// </param>
        [CLSCompliant(false)]
        protected UnmanagedPythonBuffer(void* pointer, nint length, BufferFlags flags) : base(flags) {
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
            _pointer = (byte*)pointer;
            _length = length;
        }

        /// <summary>
        /// Called once, when the buffer is disposed, to let the exporter free, move or resize the memory.
        /// </summary>
        protected abstract void Release();

        /// <inheritdoc/>
        public sealed override void Dispose() {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Release();
        }

        private byte* Pointer {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get {
                if (_disposed != 0) BufferWindow.ThrowDisposed(this);
                return _pointer;
            }
        }

        /// <inheritdoc/>
        public sealed override nint MemoryLength => _length;

        /// <inheritdoc/>
        public sealed override ReadOnlySpan<byte> AsReadOnlySpan() => BufferWindow.Create(Pointer, _length);

        /// <inheritdoc/>
        public sealed override ReadOnlySpan<byte> AsReadOnlySpan(nint start, int length) => BufferWindow.Create(Pointer, _length, start, length);

        /// <inheritdoc/>
        public sealed override Span<byte> AsSpan() {
            if (IsReadOnly) BufferWindow.ThrowReadOnly();
            return BufferWindow.Create(Pointer, _length);
        }

        /// <inheritdoc/>
        public sealed override Span<byte> AsSpan(nint start, int length) {
            if (IsReadOnly) BufferWindow.ThrowReadOnly();
            return BufferWindow.Create(Pointer, _length, start, length);
        }

        /// <inheritdoc/>
        public sealed override MemoryHandle Pin() => new MemoryHandle(Pointer);

        /// <summary>
        /// Total number of elements in the buffer. By default, as many as fit in the memory block.
        /// </summary>
        public override nint ItemCount {
            get {
                int itemSize = ItemSize;
                return itemSize == 1 ? _length : _length / itemSize;
            }
        }
    }

    /// <summary>
    /// Base class for buffers that export <see cref="Memory{T}"/> or <see cref="ReadOnlyMemory{T}"/>, for instance an array.
    /// </summary>
    /// <typeparam name="T">
    /// The type of buffer elements. If it is not one of the primitive types, the derived class has to override <see cref="Format"/>.
    /// It can also be the type of parts that elements consist of, if the derived class overrides <see cref="ItemSize"/> too.
    /// </typeparam>
    /// <remarks>
    /// <para>
    /// The derived class has to implement <see cref="PythonBuffer.Object"/>.
    /// If the buffer is strided, override also <see cref="ItemCount"/>, <see cref="PythonBuffer.Shape"/>,
    /// <see cref="PythonBuffer.Strides"/>, and possibly <see cref="PythonBuffer.Offset"/> and <see cref="PythonBuffer.NumOfDims"/>.
    /// </para>
    /// <para>
    /// The number of elements is limited by <see cref="Memory{T}.Length"/>, but together they may take more than 2 GB.
    /// </para>
    /// </remarks>
    public abstract class MemoryPythonBuffer<T> : PythonBuffer where T : unmanaged {
        private readonly Memory<T> _memory;
        private readonly bool _isReadOnly;
        private int _disposed;

        protected MemoryPythonBuffer(Memory<T> memory, BufferFlags flags) : base(flags) {
            _memory = memory;
        }

        protected MemoryPythonBuffer(ReadOnlyMemory<T> memory, BufferFlags flags) : base(flags) {
            _memory = MemoryMarshal.AsMemory(memory);
            _isReadOnly = true;
        }

        /// <summary>
        /// Called once, when the buffer is disposed. Override it if the exporter tracks its extant buffers.
        /// </summary>
        protected virtual void Release() { }

        /// <inheritdoc/>
        public sealed override void Dispose() {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Release();
        }

        /// <inheritdoc/>
        public sealed override bool IsReadOnly => _isReadOnly;

        /// <inheritdoc/>
        public sealed override nint MemoryLength => (nint)_memory.Length * Unsafe.SizeOf<T>();

        /// <inheritdoc/>
        public sealed override ReadOnlySpan<byte> AsReadOnlySpan() => MemoryMarshal.AsBytes(_memory.Span);

        /// <inheritdoc/>
        public sealed override ReadOnlySpan<byte> AsReadOnlySpan(nint start, int length) => BufferWindow.Create(_memory.Span, start, length);

        /// <inheritdoc/>
        public sealed override Span<byte> AsSpan() {
            if (_isReadOnly) BufferWindow.ThrowReadOnly();
            return MemoryMarshal.AsBytes(_memory.Span);
        }

        /// <inheritdoc/>
        public sealed override Span<byte> AsSpan(nint start, int length) {
            if (_isReadOnly) BufferWindow.ThrowReadOnly();
            return BufferWindow.Create(_memory.Span, start, length);
        }

        /// <inheritdoc/>
        public sealed override MemoryHandle Pin() => _memory.Pin();

        /// <inheritdoc/>
        public override string? Format => Flags.HasFlag(BufferFlags.Format) ? DefaultFormat : null;

        /// <summary>
        /// Total number of elements in the buffer. By default, as many as fit in the memory.
        /// </summary>
        public override nint ItemCount {
            get {
                int itemSize = ItemSize;
                return itemSize == Unsafe.SizeOf<T>() ? _memory.Length : MemoryLength / itemSize;
            }
        }

        /// <inheritdoc/>
        public override int ItemSize => Unsafe.SizeOf<T>();

        /// <exception cref="ArgumentException">
        /// Type <typeparamref name="T"/> does not correspond to any element code.
        /// </exception>
        internal static string DefaultFormat => _defaultFormat ?? throw new ArgumentException("Unsupported type");

        private static readonly string? _defaultFormat = Type.GetTypeCode(typeof(T)) switch {
            TypeCode.Boolean => "?",
            TypeCode.SByte   => "b",
            TypeCode.Byte    => "B",
            TypeCode.Char    => "u",
            TypeCode.Int16   => "h",
            TypeCode.UInt16  => "H",
            TypeCode.Int32   => "i",
            TypeCode.UInt32  => "I",
            TypeCode.Int64   => "q",
            TypeCode.UInt64  => "Q",
            TypeCode.Single  => "f",
            TypeCode.Double  => "d",
#if NET6_0_OR_GREATER
            _ => typeof(T) == typeof(Half) ? "e" : null,
#else
            _ => null,
#endif
        };
    }

    /// <summary>
    /// Creates spans over parts of memory blocks that may be longer than 2 GB.
    /// </summary>
    /// <remarks>
    /// All arithmetic on addresses of exported memory is done here, so this is the place where the bounds are checked.
    /// </remarks>
    internal static unsafe class BufferWindow {
        /// <summary>
        /// Returns the whole block of unmanaged memory.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Span<byte> Create(void* pointer, nint memoryLength) {
            if (memoryLength > int.MaxValue) ThrowTooLarge();
            return new Span<byte>(pointer, (int)memoryLength);
        }

        /// <summary>
        /// Returns a part of a block of unmanaged memory.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Span<byte> Create(void* pointer, nint memoryLength, nint start, int length) {
            CheckRange(memoryLength, start, length);
            return new Span<byte>((byte*)pointer + start, length);
        }

        /// <summary>
        /// Returns a part of memory given as a span of items, with <paramref name="start"/> and <paramref name="length"/> in bytes.
        /// </summary>
        /// <remarks>
        /// To get the whole memory, use <see cref="MemoryMarshal.AsBytes{T}(Span{T})"/>.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Span<byte> Create<T>(Span<T> memory, nint start, int length) where T : struct {
            CheckRange((nint)memory.Length * Unsafe.SizeOf<T>(), start, length);
#if NET
            return MemoryMarshal.CreateSpan(ref Unsafe.AddByteOffset(ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(memory)), start), length);
#else
            // Take the smallest range of items that covers the window. The conversion to bytes throws OverflowException if the range is
            // over 2 GB, which is possible only if the window is almost that long and does not start at an item boundary.
            int first = (int)(start / Unsafe.SizeOf<T>());
            int skip = (int)(start % Unsafe.SizeOf<T>());
            int count = (int)(((long)skip + length + Unsafe.SizeOf<T>() - 1) / Unsafe.SizeOf<T>());
            return MemoryMarshal.AsBytes(memory.Slice(first, count)).Slice(skip, length);
#endif
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void CheckRange(nint memoryLength, nint start, int length) {
            // The conversions to unsigned types turn negative values into very large ones.
            if ((nuint)start > (nuint)memoryLength) ThrowArgumentOutOfRange(nameof(start));
            if ((uint)length > (nuint)(memoryLength - start)) ThrowArgumentOutOfRange(nameof(length));
        }

        [DoesNotReturn]
        public static void ThrowReadOnly()
            => throw new InvalidOperationException("object is not writable");

        [DoesNotReturn]
        public static void ThrowDisposed(object obj)
            => throw new ObjectDisposedException(obj.GetType().Name);

        [DoesNotReturn]
        private static void ThrowTooLarge()
            => throw new OverflowException("The buffer is too large to be accessed as a single span.");

        [DoesNotReturn]
        private static void ThrowArgumentOutOfRange(string paramName)
            => throw new ArgumentOutOfRangeException(paramName);
    }
}
