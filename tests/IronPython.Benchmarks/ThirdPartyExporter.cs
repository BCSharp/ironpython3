// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

using IronPython.Runtime;
using IronPython.Runtime.Exceptions;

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

    public IPythonBuffer? GetBuffer(BufferFlags flags, bool throwOnError) {
        if (_length > int.MaxValue) {
            return throwOnError ? throw new BufferException("Object is too large") : null;
        }
        return new View(this, flags);
    }

    private sealed class View : IPythonBuffer {
        private NativeBlock? _block;
        private readonly BufferFlags _flags;

        public View(NativeBlock block, BufferFlags flags) {
            _block = block;
            _flags = flags;
            Interlocked.Increment(ref block._exports);
        }

        public void Dispose() {
            NativeBlock? block = Interlocked.Exchange(ref _block, null);
            if (block is not null) Interlocked.Decrement(ref block._exports);
        }

        private NativeBlock Block => _block ?? throw new ObjectDisposedException(nameof(View));

        public object Object => Block;
        public bool IsReadOnly => false;
        public ReadOnlySpan<byte> AsReadOnlySpan() => new(Block._pointer, (int)Block._length);
        public Span<byte> AsSpan() => new(Block._pointer, (int)Block._length);
        public MemoryHandle Pin() => new(Block._pointer);
        public int Offset => 0;
        public string? Format => _flags.HasFlag(BufferFlags.Format) ? "B" : null;
        public int ItemCount => (int)Block._length;
        public int ItemSize => 1;
        public int NumOfDims => 1;
        public IReadOnlyList<int>? Shape => null;
        public IReadOnlyList<int>? Strides => null;
        public IReadOnlyList<int>? SubOffsets => null;
    }
}
