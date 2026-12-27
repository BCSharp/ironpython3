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
public sealed unsafe class NativeBlock : IBufferProtocol, IDisposable {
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

    public IPythonBuffer? GetBuffer(BufferFlags flags, bool throwOnError) => new View(this, flags);

    private sealed class View : PythonBuffer {
        private NativeBlock? _block;

        public View(NativeBlock block, BufferFlags flags) : base(flags) {
            _block = block;
            Interlocked.Increment(ref block._exports);
        }

        public override void Dispose() {
            NativeBlock? block = Interlocked.Exchange(ref _block, null);
            if (block is not null) Interlocked.Decrement(ref block._exports);
        }

        private NativeBlock Block => _block ?? throw new ObjectDisposedException(nameof(View));

        public override object Object => Block;
        public override bool IsReadOnly => false;
        public override ReadOnlyNativeSpan<byte> AsReadOnlyNativeSpan() => new(Block._pointer, Block._length);
        public override NativeSpan<byte> AsNativeSpan() => new(Block._pointer, Block._length);
        public override MemoryHandle Pin() => new(Block._pointer);
    }
}
