// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Threading;

using IronPython.Runtime;

namespace IronPython.Benchmarks;

/// <summary>
///   A block of unmanaged memory exported through the buffer protocol,
///   written the way an author of a .NET library would write it, using public APIs only.
/// </summary>
/// <remarks>
///   The memory must not be freed while there are extant buffers.
/// </remarks>
public sealed unsafe class NativeBlock : IRangeBufferProtocol, IDisposable {
    private byte* _pointer;
    private readonly nint _length;
    private int _exports;

    public NativeBlock(nint length) {
        _pointer = (byte*)NativeMemory.AllocZeroed((nuint)length);
        _length = length;
    }

    public void Dispose() {
        if (_exports > 0) throw new InvalidOperationException("Existing exports of data");
        NativeMemory.Free(_pointer);
        _pointer = null;
    }

    public nint ByteLength => _length;

    public IPythonBuffer? GetBuffer(BufferFlags flags, bool throwOnError)
        => GetBuffer(flags, 0, checked((int)_length), throwOnError);

    public IPythonBuffer? GetBuffer(BufferFlags flags, nint start, int count, bool throwOnError) {
        if (start < 0 || count < 0 || start > _length - count) throw new ArgumentOutOfRangeException(nameof(start));
        return new View(this, flags, start, count);
    }

    private sealed class View : ContiguousBuffer {
        private NativeBlock? _block;
        private readonly nint _start;

        public View(NativeBlock block, BufferFlags flags, nint start, int count) : base(flags) {
            _block = block;
            _start = start;
            ItemCount = count;
            Interlocked.Increment(ref block._exports);
        }

        public override void Dispose() {
            NativeBlock? block = Interlocked.Exchange(ref _block, null);
            if (block is not null) Interlocked.Decrement(ref block._exports);
        }

        private NativeBlock Block => _block ?? throw new ObjectDisposedException(nameof(View));

        public override object Object => Block;
        public override bool IsReadOnly => false;
        public override int ItemCount { get; }
        public override ReadOnlySpan<byte> AsReadOnlySpan() => AsSpan();
        public override Span<byte> AsSpan() => new(Block._pointer + _start, ItemCount);
        public override MemoryHandle Pin() => new(Block._pointer + _start);
    }
}
