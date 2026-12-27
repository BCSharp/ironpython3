// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

#if NET

using System.Numerics.Tensors;
using System.Runtime.CompilerServices;

// Assemblies compiled against IronPython for .NET Standard refer to the types below.
[assembly: TypeForwardedTo(typeof(TensorSpan<>))]
[assembly: TypeForwardedTo(typeof(ReadOnlyTensorSpan<>))]

#else

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace System.Buffers {
    internal readonly struct NRange(nint start, nint end) {
        public nint Start => start;
        public nint End => end;
    }
}

namespace System.Numerics.Tensors {
    using System.Buffers;

    /// <summary>
    /// The part of <c>System.Numerics.Tensors.ReadOnlyTensorSpan</c> used by the buffer protocol.
    /// </summary>
    /// <remarks>
    /// The package does not contain the type for .NET Framework and .NET Standard. This one has only one dimension, without strides.
    /// Memory of more than <see cref="int.MaxValue"/> items has to be unmanaged or pinned, because the garbage collector
    /// tracks only the first part of it. All public members have the same signatures as in the package.
    /// </remarks>
    public readonly unsafe ref struct ReadOnlyTensorSpan<T> where T : unmanaged {
        private readonly ReadOnlySpan<T> _head; // all of the memory, unless it does not fit in a span

        public ReadOnlyTensorSpan(ReadOnlySpan<T> span) {
            _head = span;
            FlattenedLength = span.Length;
        }

        [CLSCompliant(false)]
        public ReadOnlyTensorSpan(T* data, nint dataLength) {
            if (dataLength < 0) throw new ArgumentOutOfRangeException(nameof(dataLength));
            _head = new ReadOnlySpan<T>(data, (int)Math.Min((long)dataLength, int.MaxValue));
            FlattenedLength = dataLength;
        }

        public nint FlattenedLength { get; }

        public bool IsEmpty => FlattenedLength == 0;

        public ReadOnlySpan<T> GetSpan(scoped ReadOnlySpan<nint> startIndexes, int length) {
            nint start = startIndexes[0];
            if (start < 0 || start >= FlattenedLength) throw new IndexOutOfRangeException();
            if (length < 0 || length > FlattenedLength - start) throw new ArgumentOutOfRangeException(nameof(length));
            return FlattenedLength <= int.MaxValue ? _head.Slice((int)start, length) : new ReadOnlySpan<T>(Pointer + start, length);
        }

        internal ReadOnlyTensorSpan<T> Slice(NRange range) {
            nint length = range.End - range.Start;
            if (range.Start < 0 || length < 0 || range.End > FlattenedLength) throw new ArgumentOutOfRangeException(nameof(range));
            return FlattenedLength <= int.MaxValue ? new(_head.Slice((int)range.Start, (int)length)) : new(Pointer + range.Start, length);
        }

        // Only for memory that does not fit in a span, therefore not movable.
        private T* Pointer => (T*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(_head));
    }

    /// <summary>
    /// The part of <c>System.Numerics.Tensors.TensorSpan</c> used by the buffer protocol.
    /// </summary>
    /// <inheritdoc cref="ReadOnlyTensorSpan{T}"/>
    public readonly unsafe ref struct TensorSpan<T> where T : unmanaged {
        private readonly Span<T> _head;

        public TensorSpan(Span<T> span) {
            _head = span;
            FlattenedLength = span.Length;
        }

        [CLSCompliant(false)]
        public TensorSpan(T* data, nint dataLength) {
            if (dataLength < 0) throw new ArgumentOutOfRangeException(nameof(dataLength));
            _head = new Span<T>(data, (int)Math.Min((long)dataLength, int.MaxValue));
            FlattenedLength = dataLength;
        }

        public nint FlattenedLength { get; }

        public bool IsEmpty => FlattenedLength == 0;

        public Span<T> GetSpan(scoped ReadOnlySpan<nint> startIndexes, int length) {
            nint start = startIndexes[0];
            if (start < 0 || start >= FlattenedLength) throw new IndexOutOfRangeException();
            if (length < 0 || length > FlattenedLength - start) throw new ArgumentOutOfRangeException(nameof(length));
            return FlattenedLength <= int.MaxValue ? _head.Slice((int)start, length) : new Span<T>(Pointer + start, length);
        }

        internal TensorSpan<T> Slice(NRange range) {
            nint length = range.End - range.Start;
            if (range.Start < 0 || length < 0 || range.End > FlattenedLength) throw new ArgumentOutOfRangeException(nameof(range));
            return FlattenedLength <= int.MaxValue ? new(_head.Slice((int)range.Start, (int)length)) : new(Pointer + range.Start, length);
        }

        private T* Pointer => (T*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(_head));
    }
}

#endif
