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
public sealed unsafe class NativeBlock : INativeBufferProtocol, IDisposable {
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

    public IPythonNativeBuffer? GetNativeBuffer(BufferFlags flags, bool throwOnError) => new View(this, flags);

    // For consumers that do not support large buffers. Throws if the block is larger than 2 GB.
    public IPythonBuffer? GetBuffer(BufferFlags flags, bool throwOnError) => GetNativeBuffer(flags, throwOnError).AsPythonBuffer();

    private sealed class View : ContiguousBuffer {
        private readonly NativeBlock _block;

        public View(NativeBlock block, BufferFlags flags) : base(flags) {
            _block = block;
            Interlocked.Increment(ref block._exports);
        }

        public override void Dispose() {
            if (TryMarkDisposed()) Interlocked.Decrement(ref _block._exports);
        }

        private byte* Pointer {
            get {
                ThrowIfDisposed();
                return _block._pointer;
            }
        }

        public override object Object => _block;
        public override bool IsReadOnly => false;
        public override nint ItemCount => _block._length;
        public override ReadOnlyNativeSpan<byte> AsReadOnlyNativeSpan() => new(Pointer, _block._length);
        public override NativeSpan<byte> AsNativeSpan() => new(Pointer, _block._length);
        public override MemoryHandle Pin() => new(Pointer);
    }
}
