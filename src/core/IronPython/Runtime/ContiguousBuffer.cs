// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
#if NET
using System.Numerics.Tensors;
#endif
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace IronPython.Runtime {
    /// <summary>
    /// Base class for buffers of contiguous data, by default a read-only one-dimensional array of bytes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// If the memory of the buffer is unmanaged, <see cref="UnmanagedBuffer"/> is a better choice.
    /// </para>
    /// <para>
    /// A writable buffer has to override <see cref="IsReadOnly"/> and <see cref="AsSpan"/>.
    /// </para>
    /// <para>
    /// On .NET, a buffer that may be larger than 2 GB has to override <c>AsReadOnlyTensorSpan</c>, and <c>AsTensorSpan</c> if writable.
    /// If the memory is a managed array of items larger than one byte, use <c>AsBytes</c> to do so.
    /// </para>
    /// </remarks>
    public abstract class ContiguousBuffer : IPythonBuffer {
        private readonly BufferFlags _flags;

        /// <param name="flags">
        /// Flags of the request, as given to <see cref="IBufferProtocol.GetBuffer"/>.
        /// </param>
        protected ContiguousBuffer(BufferFlags flags) {
            _flags = flags;
        }

        /// <inheritdoc/>
        public abstract object Object { get; }

        /// <inheritdoc/>
        public virtual bool IsReadOnly => true;

        /// <inheritdoc/>
        public virtual nint MemoryLength => ItemCount * ItemSize;

        /// <inheritdoc/>
        public abstract ReadOnlySpan<byte> AsReadOnlySpan();

        /// <inheritdoc/>
        public virtual Span<byte> AsSpan() => throw new InvalidOperationException("buffer is not writable");

#if NET
        /// <inheritdoc/>
        public virtual ReadOnlyTensorSpan<byte> AsReadOnlyTensorSpan() => new(AsReadOnlySpan());

        /// <inheritdoc/>
        public virtual TensorSpan<byte> AsTensorSpan() => new(AsSpan());

        /// <summary>
        /// Reinterprets a span of items as a tensor span of bytes, whose length may exceed the limit of a regular span.
        /// </summary>
        /// <remarks>
        /// A counterpart of <see cref="MemoryMarshal.AsBytes{T}(ReadOnlySpan{T})"/>. The memory does not have to be pinned.
        /// </remarks>
        protected static ReadOnlyTensorSpan<byte> AsBytes<T>(ReadOnlySpan<T> items) where T : struct
            => AsBytes(MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(items), items.Length));

        /// <inheritdoc cref="AsBytes{T}(ReadOnlySpan{T})"/>
        protected static TensorSpan<byte> AsBytes<T>(Span<T> items) where T : struct {
            if (RuntimeHelpers.IsReferenceOrContainsReferences<T>()) throw new ArgumentException($"{typeof(T)} contains references");
            if (items.IsEmpty) return default;
            nint length = (nint)items.Length * Unsafe.SizeOf<T>();
            return TensorMarshal.CreateTensorSpan(ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(items)), length, [length], [], pinned: false);
        }
#endif

        /// <inheritdoc/>
        public abstract MemoryHandle Pin();

        /// <inheritdoc/>
        public string? Format => (_flags & BufferFlags.Format) != 0 ? ItemFormat : null;

        /// <summary>
        /// Format of a single element, to be reported by <see cref="Format"/> if the client requested it.
        /// </summary>
        protected virtual string ItemFormat => "B";

        /// <inheritdoc/>
        public abstract nint ItemCount { get; }

        /// <inheritdoc/>
        public virtual int ItemSize => 1;

        /// <inheritdoc/>
        public virtual int NumOfDims => 1;

        /// <inheritdoc/>
        public virtual IReadOnlyList<nint>? Shape => null;

        nint IPythonBuffer.Offset => 0;

        IReadOnlyList<nint>? IPythonBuffer.Strides => null;

        IReadOnlyList<nint>? IPythonBuffer.SubOffsets => null;

        /// <summary>
        /// Releases the exporting object, if it was locked when the buffer was created.
        /// </summary>
        /// <remarks>
        /// The method can be called multiple times, so it must keep track of whether the object has been already released.
        /// </remarks>
        public abstract void Dispose();
    }

    /// <summary>
    /// Base class for buffers of contiguous data in unmanaged or permanently pinned memory of any size.
    /// </summary>
    /// <remarks>
    /// The derived class provides only the address and the length of the memory; the code is the same for all target frameworks.
    /// However, the frameworks without support for tensor spans do not give access to the memory of buffers larger than 2 GB,
    /// other than by using <see cref="Pin"/>.
    /// </remarks>
    public abstract unsafe class UnmanagedBuffer : ContiguousBuffer {
        /// <inheritdoc cref="ContiguousBuffer(BufferFlags)"/>
        protected UnmanagedBuffer(BufferFlags flags) : base(flags) { }

        /// <summary>
        /// Address of the first byte of the memory.
        /// </summary>
        /// <exception cref="ObjectDisposedException">
        /// The buffer has been disposed. This is the only protection from accessing released memory.
        /// </exception>
        protected abstract nint Address { get; }

        /// <inheritdoc/>
        public sealed override ReadOnlySpan<byte> AsReadOnlySpan()
            => new((void*)Address, checked((int)MemoryLength));

        /// <inheritdoc/>
        public sealed override Span<byte> AsSpan()
            => !IsReadOnly ? new((void*)Address, checked((int)MemoryLength)) : base.AsSpan();

#if NET
        /// <inheritdoc/>
        public sealed override ReadOnlyTensorSpan<byte> AsReadOnlyTensorSpan()
            => new((byte*)Address, MemoryLength);

        /// <inheritdoc/>
        public sealed override TensorSpan<byte> AsTensorSpan()
            => !IsReadOnly ? new((byte*)Address, MemoryLength) : base.AsTensorSpan();
#endif

        /// <inheritdoc/>
        public sealed override MemoryHandle Pin() => new((void*)Address);
    }
}
