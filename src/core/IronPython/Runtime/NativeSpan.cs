// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace IronPython.Runtime {
    /// <summary>
    ///   A contiguous region of memory, like <see cref="Span{T}"/>, but with a native-sized length.
    /// </summary>
    /// <remarks>
    /// <para>
    ///   The type is meant for <em>addressing</em> large memory. To <em>process</em> the data, obtain a regular span with
    ///   <see cref="AsSpan()"/>, <see cref="AsSpan(nint, int)"/>, or <see cref="EnumerateChunks"/>,
    ///   so that vectorized helpers and bounds check elimination remain available.
    /// </para>
    /// <para>
    ///   On runtimes without support for ref fields (.NET Framework, .NET Standard 2.0),
    ///   a region longer than <see cref="int.MaxValue"/> items has to be unmanaged or pinned memory.
    /// </para>
    /// </remarks>
    [DebuggerDisplay("Length = {Length}")]
    public readonly ref struct NativeSpan<T> where T : unmanaged {
#if NET
        private readonly ref T _reference;
#else
        // The whole region if it fits in a span, otherwise the start of a region that the GC cannot move.
        private readonly Span<T> _head;
#endif
        private readonly nint _length;

        /// <summary>
        ///   Creates a native span over the same memory as a regular span.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NativeSpan(Span<T> span) {
#if NET
            _reference = ref MemoryMarshal.GetReference(span);
#else
            _head = span;
#endif
            _length = span.Length;
        }

        /// <summary>
        ///   Creates a native span over unmanaged or pinned memory.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   The length is negative.
        /// </exception>
        [CLSCompliant(false)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public unsafe NativeSpan(void* pointer, nint length) {
            if (length < 0) NativeSpan.ThrowArgumentOutOfRange(nameof(length));
#if NET
            _reference = ref Unsafe.AsRef<T>(pointer);
#else
            _head = new Span<T>(pointer, NativeSpan.ClampToInt32(length));
#endif
            _length = length;
        }

#if NET
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal NativeSpan(ref T reference, nint length) {
            Debug.Assert(length >= 0);
            _reference = ref reference;
            _length = length;
        }
#endif

        /// <summary>
        ///   An empty native span.
        /// </summary>
        public static NativeSpan<T> Empty => default;

        /// <summary>
        ///   Number of items in the span.
        /// </summary>
        public nint Length => _length;

        /// <summary>
        ///   Indicates whether the span has no items.
        /// </summary>
        public bool IsEmpty => _length == 0;

        /// <summary>
        ///   Returns a reference to the item at the given index.
        /// </summary>
        /// <exception cref="IndexOutOfRangeException">
        ///   The index is negative, or not less than <see cref="Length"/>.
        /// </exception>
        public ref T this[nint index] {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get {
                if ((nuint)index >= (nuint)_length) NativeSpan.ThrowIndexOutOfRange();
                return ref Unsafe.Add(ref GetReference(), index);
            }
        }

        /// <summary>
        ///   Forms a slice from the given start to the end of the span.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   The start lies outside of the span.
        /// </exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NativeSpan<T> Slice(nint start) {
            if ((nuint)start > (nuint)_length) NativeSpan.ThrowArgumentOutOfRange(nameof(start));
            return SliceUnchecked(start, _length - start);
        }

        /// <summary>
        ///   Forms a slice of the given start and length.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   The slice does not fit in the span.
        /// </exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public NativeSpan<T> Slice(nint start, nint length) {
            NativeSpan.CheckRange(start, length, _length);
            return SliceUnchecked(start, length);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe NativeSpan<T> SliceUnchecked(nint start, nint length) {
#if NET
            return new NativeSpan<T>(ref Unsafe.Add(ref _reference, start), length);
#else
            return _length <= int.MaxValue
                ? new NativeSpan<T>(_head.Slice((int)start, (int)length))
                : new NativeSpan<T>(Unsafe.AsPointer(ref Unsafe.Add(ref GetReference(), start)), length);
#endif
        }

        /// <summary>
        ///   Returns the whole memory region as a regular span.
        /// </summary>
        /// <exception cref="OverflowException">
        ///   The region has more than <see cref="int.MaxValue"/> items.
        /// </exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Span<T> AsSpan() {
            if (_length > int.MaxValue) NativeSpan.ThrowTooLarge();
#if NET
            return MemoryMarshal.CreateSpan(ref _reference, (int)_length);
#else
            return _head;
#endif
        }

        /// <summary>
        ///   Returns a part of the memory region as a regular span.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   The requested part does not fit in the span.
        /// </exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Span<T> AsSpan(nint start, int length) {
            NativeSpan.CheckRange(start, length, _length);
#if NET
            return MemoryMarshal.CreateSpan(ref Unsafe.Add(ref _reference, start), length);
#else
            return SliceUnchecked(start, length)._head;
#endif
        }

        /// <summary>
        ///   Returns the whole memory region as a regular span, if it is small enough.
        /// </summary>
        public bool TryGetSpan(out Span<T> span) {
            if (_length > int.MaxValue) {
                span = default;
                return false;
            }
            span = AsSpan();
            return true;
        }

        /// <summary>
        ///   Enumerates the memory region as consecutive regular spans.
        /// </summary>
        /// <param name="maxLength">
        ///   The length of every chunk except the last one, which may be shorter.
        /// </param>
        public ChunkEnumerator EnumerateChunks(int maxLength = NativeSpan.DefaultChunkLength)
            => new ChunkEnumerator(this, maxLength);

        /// <summary>
        ///   Sets all items to the given value.
        /// </summary>
        public void Fill(T value) {
            foreach (Span<T> chunk in EnumerateChunks()) {
                chunk.Fill(value);
            }
        }

        /// <summary>
        ///   Copies the items to the destination, which may overlap with this span.
        /// </summary>
        /// <exception cref="ArgumentException">
        ///   The destination is shorter than this span.
        /// </exception>
        public void CopyTo(NativeSpan<T> destination)
            => ((ReadOnlyNativeSpan<T>)this).CopyTo(destination);

        /// <summary>
        ///   Copies the items to a new array.
        /// </summary>
        /// <exception cref="OverflowException">
        ///   The region has more than <see cref="int.MaxValue"/> items.
        /// </exception>
        public T[] ToArray() => AsSpan().ToArray();

        /// <summary>
        ///   Supports pinning of the span with the <c>fixed</c> statement.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public unsafe ref T GetPinnableReference() {
            if (_length == 0) return ref Unsafe.AsRef<T>(null);
            return ref GetReference();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ref T GetReference()
#if NET
            => ref _reference;
#else
            => ref MemoryMarshal.GetReference(_head);
#endif

        public static implicit operator NativeSpan<T>(Span<T> span) => new(span);

        public static implicit operator NativeSpan<T>(T[]? array) => new(array.AsSpan());

        public static implicit operator ReadOnlyNativeSpan<T>(NativeSpan<T> span)
#if NET
            => new(ref span._reference, span._length);
#else
            => new(span._head, span._length);
#endif

        /// <summary>
        ///   Equivalent to <see cref="AsSpan()"/>.
        /// </summary>
        public static explicit operator Span<T>(NativeSpan<T> span) => span.AsSpan();

        /// <summary>
        ///   Enumerates a native span as consecutive regular spans.
        /// </summary>
        public ref struct ChunkEnumerator {
            private NativeSpan<T> _remaining;
            private Span<T> _current;
            private readonly int _maxLength;

            internal ChunkEnumerator(NativeSpan<T> span, int maxLength) {
                if (maxLength <= 0) NativeSpan.ThrowArgumentOutOfRange(nameof(maxLength));
                _remaining = span;
                _current = default;
                _maxLength = maxLength;
            }

            public readonly ChunkEnumerator GetEnumerator() => this;

            public readonly Span<T> Current => _current;

            public bool MoveNext() {
                if (_remaining.IsEmpty) return false;

                int length = _remaining.Length < _maxLength ? (int)_remaining.Length : _maxLength;
                _current = _remaining.AsSpan(0, length);
                _remaining = _remaining.Slice(length);
                return true;
            }
        }
    }

    /// <summary>
    ///   A contiguous read-only region of memory, like <see cref="ReadOnlySpan{T}"/>, but with a native-sized length.
    /// </summary>
    /// <remarks>
    ///   See <see cref="NativeSpan{T}"/> for usage guidelines and limitations.
    /// </remarks>
    [DebuggerDisplay("Length = {Length}")]
    public readonly ref struct ReadOnlyNativeSpan<T> where T : unmanaged {
#if NET
        private readonly ref readonly T _reference;
#else
        // The whole region if it fits in a span, otherwise the start of a region that the GC cannot move.
        private readonly ReadOnlySpan<T> _head;
#endif
        private readonly nint _length;

        /// <summary>
        ///   Creates a native span over the same memory as a regular span.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlyNativeSpan(ReadOnlySpan<T> span) {
#if NET
            _reference = ref MemoryMarshal.GetReference(span);
#else
            _head = span;
#endif
            _length = span.Length;
        }

        /// <summary>
        ///   Creates a native span over unmanaged or pinned memory.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   The length is negative.
        /// </exception>
        [CLSCompliant(false)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public unsafe ReadOnlyNativeSpan(void* pointer, nint length) {
            if (length < 0) NativeSpan.ThrowArgumentOutOfRange(nameof(length));
#if NET
            _reference = ref Unsafe.AsRef<T>(pointer);
#else
            _head = new ReadOnlySpan<T>(pointer, NativeSpan.ClampToInt32(length));
#endif
            _length = length;
        }

#if NET
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ReadOnlyNativeSpan(ref readonly T reference, nint length) {
            Debug.Assert(length >= 0);
            _reference = ref reference;
            _length = length;
        }
#else
        internal ReadOnlyNativeSpan(ReadOnlySpan<T> head, nint length) {
            Debug.Assert(head.Length == NativeSpan.ClampToInt32(length));
            _head = head;
            _length = length;
        }
#endif

        /// <summary>
        ///   An empty native span.
        /// </summary>
        public static ReadOnlyNativeSpan<T> Empty => default;

        /// <summary>
        ///   Number of items in the span.
        /// </summary>
        public nint Length => _length;

        /// <summary>
        ///   Indicates whether the span has no items.
        /// </summary>
        public bool IsEmpty => _length == 0;

        /// <summary>
        ///   Returns a read-only reference to the item at the given index.
        /// </summary>
        /// <exception cref="IndexOutOfRangeException">
        ///   The index is negative, or not less than <see cref="Length"/>.
        /// </exception>
        public ref readonly T this[nint index] {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get {
                if ((nuint)index >= (nuint)_length) NativeSpan.ThrowIndexOutOfRange();
                return ref Unsafe.Add(ref GetReference(), index);
            }
        }

        /// <summary>
        ///   Forms a slice from the given start to the end of the span.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   The start lies outside of the span.
        /// </exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlyNativeSpan<T> Slice(nint start) {
            if ((nuint)start > (nuint)_length) NativeSpan.ThrowArgumentOutOfRange(nameof(start));
            return SliceUnchecked(start, _length - start);
        }

        /// <summary>
        ///   Forms a slice of the given start and length.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   The slice does not fit in the span.
        /// </exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlyNativeSpan<T> Slice(nint start, nint length) {
            NativeSpan.CheckRange(start, length, _length);
            return SliceUnchecked(start, length);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe ReadOnlyNativeSpan<T> SliceUnchecked(nint start, nint length) {
#if NET
            return new ReadOnlyNativeSpan<T>(ref Unsafe.Add(ref GetReference(), start), length);
#else
            return _length <= int.MaxValue
                ? new ReadOnlyNativeSpan<T>(_head.Slice((int)start, (int)length))
                : new ReadOnlyNativeSpan<T>(Unsafe.AsPointer(ref Unsafe.Add(ref GetReference(), start)), length);
#endif
        }

        /// <summary>
        ///   Returns the whole memory region as a regular span.
        /// </summary>
        /// <exception cref="OverflowException">
        ///   The region has more than <see cref="int.MaxValue"/> items.
        /// </exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<T> AsReadOnlySpan() {
            if (_length > int.MaxValue) NativeSpan.ThrowTooLarge();
#if NET
            return MemoryMarshal.CreateReadOnlySpan(in _reference, (int)_length);
#else
            return _head;
#endif
        }

        /// <summary>
        ///   Returns a part of the memory region as a regular span.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   The requested part does not fit in the span.
        /// </exception>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ReadOnlySpan<T> AsReadOnlySpan(nint start, int length) {
            NativeSpan.CheckRange(start, length, _length);
#if NET
            return MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref GetReference(), start), length);
#else
            return SliceUnchecked(start, length)._head;
#endif
        }

        /// <summary>
        ///   Returns the whole memory region as a regular span, if it is small enough.
        /// </summary>
        public bool TryGetReadOnlySpan(out ReadOnlySpan<T> span) {
            if (_length > int.MaxValue) {
                span = default;
                return false;
            }
            span = AsReadOnlySpan();
            return true;
        }

        /// <summary>
        ///   Enumerates the memory region as consecutive regular spans.
        /// </summary>
        /// <param name="maxLength">
        ///   The length of every chunk except the last one, which may be shorter.
        /// </param>
        public ChunkEnumerator EnumerateChunks(int maxLength = NativeSpan.DefaultChunkLength)
            => new ChunkEnumerator(this, maxLength);

        /// <summary>
        ///   Copies the items to the destination, which may overlap with this span.
        /// </summary>
        /// <exception cref="ArgumentException">
        ///   The destination is shorter than this span.
        /// </exception>
        public unsafe void CopyTo(NativeSpan<T> destination) {
            if (_length > destination.Length) NativeSpan.ThrowDestinationTooShort();

            if (_length <= int.MaxValue) {
                AsReadOnlySpan().CopyTo(destination.AsSpan(0, (int)_length));
                return;
            }

            // Copying chunk by chunk would corrupt the data if the regions overlap.
            fixed (T* src = &GetReference())
            fixed (T* dst = &destination.GetReference()) {
                long byteCount = checked((long)_length * sizeof(T));
                Buffer.MemoryCopy(src, dst, byteCount, byteCount);
            }
        }

        /// <summary>
        ///   Copies the items to a new array.
        /// </summary>
        /// <exception cref="OverflowException">
        ///   The region has more than <see cref="int.MaxValue"/> items.
        /// </exception>
        public T[] ToArray() => AsReadOnlySpan().ToArray();

        /// <summary>
        ///   Supports pinning of the span with the <c>fixed</c> statement.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public unsafe ref readonly T GetPinnableReference() {
            if (_length == 0) return ref Unsafe.AsRef<T>(null);
            return ref GetReference();
        }

        // Returns a writable reference for use with Unsafe; it must not be used for writing.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ref T GetReference()
#if NET
            => ref Unsafe.AsRef(in _reference);
#else
            => ref MemoryMarshal.GetReference(_head);
#endif

        public static implicit operator ReadOnlyNativeSpan<T>(ReadOnlySpan<T> span) => new(span);

        public static implicit operator ReadOnlyNativeSpan<T>(Span<T> span) => new((ReadOnlySpan<T>)span);

        public static implicit operator ReadOnlyNativeSpan<T>(T[]? array) => new(array.AsSpan());

        /// <summary>
        ///   Equivalent to <see cref="AsReadOnlySpan()"/>.
        /// </summary>
        public static explicit operator ReadOnlySpan<T>(ReadOnlyNativeSpan<T> span) => span.AsReadOnlySpan();

        /// <summary>
        ///   Enumerates a native span as consecutive regular spans.
        /// </summary>
        public ref struct ChunkEnumerator {
            private ReadOnlyNativeSpan<T> _remaining;
            private ReadOnlySpan<T> _current;
            private readonly int _maxLength;

            internal ChunkEnumerator(ReadOnlyNativeSpan<T> span, int maxLength) {
                if (maxLength <= 0) NativeSpan.ThrowArgumentOutOfRange(nameof(maxLength));
                _remaining = span;
                _current = default;
                _maxLength = maxLength;
            }

            public readonly ChunkEnumerator GetEnumerator() => this;

            public readonly ReadOnlySpan<T> Current => _current;

            public bool MoveNext() {
                if (_remaining.IsEmpty) return false;

                int length = _remaining.Length < _maxLength ? (int)_remaining.Length : _maxLength;
                _current = _remaining.AsReadOnlySpan(0, length);
                _remaining = _remaining.Slice(length);
                return true;
            }
        }
    }

    /// <summary>
    ///   Helper methods for <see cref="NativeSpan{T}"/> and <see cref="ReadOnlyNativeSpan{T}"/>.
    /// </summary>
    public static class NativeSpan {
        /// <summary>
        ///   The default chunk length used when a native span is enumerated as regular spans.
        /// </summary>
        /// <remarks>
        ///   It is the largest multiple of 4096 that is a valid array length, so that
        ///   chunk boundaries do not split items of any primitive type.
        /// </remarks>
        public const int DefaultChunkLength = 0x7FFF_F000;

        /// <summary>
        ///   Reinterprets a span of any unmanaged type as a native span of bytes.
        /// </summary>
        /// <remarks>
        ///   In contrast to <see cref="MemoryMarshal.AsBytes{T}(Span{T})"/>, the result can be longer than
        ///   <see cref="int.MaxValue"/> bytes, except for runtimes without support for ref fields.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static NativeSpan<byte> AsBytes<T>(Span<T> span) where T : unmanaged
#if NET
            => new(ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(span)), checked((nint)span.Length * Unsafe.SizeOf<T>()));
#else
            => new(MemoryMarshal.AsBytes(span));
#endif

        /// <summary>
        ///   Reinterprets a read-only span of any unmanaged type as a read-only native span of bytes.
        /// </summary>
        /// <remarks>
        ///   In contrast to <see cref="MemoryMarshal.AsBytes{T}(ReadOnlySpan{T})"/>, the result can be longer than
        ///   <see cref="int.MaxValue"/> bytes, except for runtimes without support for ref fields.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ReadOnlyNativeSpan<byte> AsBytes<T>(ReadOnlySpan<T> span) where T : unmanaged
#if NET
            => new(ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(span)), checked((nint)span.Length * Unsafe.SizeOf<T>()));
#else
            => new(MemoryMarshal.AsBytes(span));
#endif

        /// <summary>
        ///   Determines whether two regions have the same length and equal content.
        /// </summary>
        public static bool SequenceEqual<T>(this ReadOnlyNativeSpan<T> span, ReadOnlyNativeSpan<T> other) where T : unmanaged, IEquatable<T> {
            if (span.Length != other.Length) return false;

            // The loop over chunks is kept out of this method. If the comparison is inlined inside of that loop,
            // the JIT of .NET 11 generates substantially slower code for it.
            return span.Length <= int.MaxValue
                ? span.AsReadOnlySpan().SequenceEqual(other.AsReadOnlySpan())
                : SequenceEqualInChunks(span, other);

            [MethodImpl(MethodImplOptions.NoInlining)]
            static bool SequenceEqualInChunks(ReadOnlyNativeSpan<T> span, ReadOnlyNativeSpan<T> other) {
                nint offset = 0;
                foreach (ReadOnlySpan<T> chunk in span.EnumerateChunks()) {
                    if (!chunk.SequenceEqual(other.AsReadOnlySpan(offset, chunk.Length))) return false;
                    offset += chunk.Length;
                }
                return true;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void CheckRange(nint start, nint length, nint total) {
            if ((nuint)start > (nuint)total) ThrowArgumentOutOfRange(nameof(start));
            if ((nuint)length > (nuint)(total - start)) ThrowArgumentOutOfRange(nameof(length));
        }

        internal static int ClampToInt32(nint length)
            => length > int.MaxValue ? int.MaxValue : (int)length;

        [DoesNotReturn]
        internal static void ThrowArgumentOutOfRange(string paramName)
            => throw new ArgumentOutOfRangeException(paramName);

        [DoesNotReturn]
        internal static void ThrowIndexOutOfRange()
            => throw new IndexOutOfRangeException();

        [DoesNotReturn]
        internal static void ThrowDestinationTooShort()
            => throw new ArgumentException("Destination is too short.", "destination");

        [DoesNotReturn]
        internal static void ThrowTooLarge()
            => throw new OverflowException("The memory region is too large to be accessed as a single span.");
    }
}
