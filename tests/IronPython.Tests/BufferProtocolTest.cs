// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;

using IronPython.Hosting;
using IronPython.Runtime;
using IronPython.Runtime.Exceptions;

using NUnit.Framework;

namespace IronPythonTest {
    public unsafe class BufferProtocolTest {
        private static readonly long LargeSize = int.MaxValue + (1L << 20);

        #region Helpers

        /// <summary>
        /// A buffer of any structure, valid or not, that counts how many times it has been released.
        /// </summary>
        private sealed class TestBuffer : IBufferProtocol, IPythonBuffer {
            private readonly byte[] _data;

            public TestBuffer(byte[] data) {
                _data = data;
                ItemCount = data.Length;
            }

            public int ReleaseCount { get; private set; }

            public IPythonBuffer GetBuffer(BufferFlags flags, bool throwOnError) => this;

            public void Dispose() => ReleaseCount++;

            public object Object => this;
            public bool IsReadOnly => false;
            public nint MemoryLength => HasGaps ? checked((nint)LargeSize) : _data.Length;
            public ReadOnlySpan<byte> AsReadOnlySpan() => _data;
            public Span<byte> AsSpan() => _data;
            /// <summary>
            /// Whether to violate the protocol: pretend to be large, and provide every other byte as the memory.
            /// </summary>
            public bool HasGaps { get; set; }

#if NET
            public ReadOnlyTensorSpan<byte> AsReadOnlyTensorSpan() => HasGaps ? new(_data, [_data.Length / 2], [2]) : new(_data);
            public TensorSpan<byte> AsTensorSpan() => HasGaps ? new(_data, [_data.Length / 2], [2]) : new(_data);
#else
            public ReadOnlyTensorSpan<byte> AsReadOnlyTensorSpan() => new(_data);
            public TensorSpan<byte> AsTensorSpan() => new(_data);
#endif
            public MemoryHandle Pin() => _data.AsMemory().Pin();
            public nint Offset { get; set; }
            public string Format { get; set; } = "B";
            public nint ItemCount { get; set; }
            public int ItemSize { get; set; } = 1;
            public int NumOfDims => Shape?.Count ?? 1;
            public IReadOnlyList<nint> Shape { get; set; }
            public IReadOnlyList<nint> Strides { get; set; }
            public IReadOnlyList<nint> SubOffsets => null;
        }

        private static TestBuffer Strided(int itemSize, nint offset, nint[] shape, nint[] strides)
            => new([.. Enumerable.Range(0, 256).Select(i => (byte)i)]) {
                ItemSize = itemSize,
                Offset = offset,
                Shape = shape,
                Strides = strides,
                ItemCount = shape.Aggregate((nint)1, (x, y) => x * y),
            };

        // The offset of each item, computed in the most straightforward way.
        private static IEnumerable<nint> ItemOffsets(IPythonBuffer buffer, nint offset, int dim = 0) {
            if (dim == buffer.Shape.Count) return [offset];
            return Enumerable.Range(0, (int)buffer.Shape[dim])
                .SelectMany(i => ItemOffsets(buffer, offset + i * buffer.Strides[dim], dim + 1));
        }

        private sealed class LargeBlock : IBufferProtocol, IDisposable {
            private readonly IntPtr _memory;

            public LargeBlock() {
                if (IntPtr.Size < 8) Assert.Ignore("requires a 64-bit process");
                _memory = Marshal.AllocHGlobal(new IntPtr(LargeSize));
            }

            public void Dispose() => Marshal.FreeHGlobal(_memory);

            public int Exports { get; private set; }

            public byte* Pointer => (byte*)_memory;

            public IPythonBuffer GetBuffer(BufferFlags flags, bool throwOnError) => new View(this, flags);

            private sealed class View : UnmanagedBuffer {
                private readonly LargeBlock _block;

                public View(LargeBlock block, BufferFlags flags) : base(flags) {
                    _block = block;
                    _block.Exports++;
                }

                public override void Dispose() => _block.Exports--;
                public override object Object => _block;
                public override bool IsReadOnly => false;
                public override nint ItemCount => checked((nint)LargeSize);
                protected override nint Address => _block._memory;
            }
        }

        #endregion

        [Test]
        public void Buffer_EnumeratesStructuredData() {
            var buffers = new Dictionary<TestBuffer, int> { // with the expected number of chunks
                [Strided(1, 0, [16], [1])] = 1,
                [Strided(1, 0, [16], [2])] = 16,
                [Strided(1, 15, [16], [-1])] = 16,
                [Strided(4, 8, [5], [12])] = 5,
                [Strided(4, 0, [3, 5], [20, 4])] = 1,           // contiguous
                [Strided(4, 0, [3, 5], [40, 4])] = 3,           // rows
                [Strided(4, 80, [3, 5], [-40, 4])] = 3,
                [Strided(4, 0, [3, 5], [4, 12])] = 15,          // Fortran
                [Strided(1, 0, [2, 3, 4], [24, 8, 1])] = 6,     // two dimensions of rows
                [Strided(1, 0, [2, 3, 4], [48, 12, 2])] = 24,
                [Strided(1, 200, [2, 3, 4, 2], [-100, -20, 4, 1])] = 24,
                [Strided(1, 0, [2, 1, 4], [16, 99, 1])] = 2,    // stride of a dimension of length 1 does not matter
                [Strided(1, 7, [3, 4], [0, 1])] = 3,            // broadcast
                [Strided(2, 6, [], [])] = 1,                    // scalar
                [Strided(1, 0, [3, 0, 4], [4, 4, 1])] = 0,
                [Strided(1, 0, [0], [1])] = 0,
            };

            foreach (var item in buffers) {
                IPythonBuffer buffer = item.Key;
                string name = $"shape [{string.Join(", ", buffer.Shape)}] strides [{string.Join(", ", buffer.Strides)}]";
                List<byte> expected = [];
                foreach (nint offset in ItemOffsets(buffer, buffer.Offset)) {
                    expected.AddRange(buffer.AsReadOnlySpan(offset, buffer.ItemSize).ToArray());
                }

                List<byte> chunks = [], items = [], bytes = [];
                int count = 0;
                foreach (ReadOnlySpan<byte> chunk in buffer.EnumerateChunks()) {
                    chunks.AddRange(chunk.ToArray());
                    count++;
                }
                foreach (ReadOnlySpan<byte> data in buffer.EnumerateItemData()) {
                    Assert.That(data.Length, Is.EqualTo(buffer.ItemSize), name);
                    items.AddRange(data.ToArray());
                }
                foreach (byte b in buffer.EnumerateBytes()) {
                    bytes.Add(b);
                }

                Assert.That(chunks, Is.EqualTo(expected), name);
                Assert.That(items, Is.EqualTo(expected), name);
                Assert.That(bytes, Is.EqualTo(expected), name);
                Assert.That(buffer.ToArray(), Is.EqualTo(expected), name);
                Assert.That(count, Is.EqualTo(item.Value), name);

                BufferChunkEnumerator chunkEnumerator = buffer.EnumerateChunks();
                while (chunkEnumerator.MoveNext()) { }
                Assert.That(chunkEnumerator.MoveNext(), Is.False, name);
            }
        }

        [Test]
        public void Buffer_EnumerationChecksBounds() {
            foreach (TestBuffer buffer in new[] {
                Strided(1, 0, [257], [2]),
                Strided(1, 5, [16], [-1]),
                Strided(4, 254, [1], [4]),
                Strided(1, -1, [2], [4]),
                Strided(1, 300, [2], [4]),
            }) {
                Assert.Throws<ArgumentOutOfRangeException>(() => {
                    foreach (ReadOnlySpan<byte> _ in buffer.EnumerateChunks()) { }
                });
            }
        }

        [Test]
        public void Buffer_FailedMemoryViewReleasesExporter() {
            var invalid = Strided(1, 0, [300], [1]);
            Assert.Throws<BufferException>(() => new MemoryView(invalid));
            Assert.That(invalid.ReleaseCount, Is.EqualTo(1));

            var overflowing = Strided(1, 0, [(nint)(IntPtr.Size == 8 ? long.MaxValue : int.MaxValue), 4], [8, 1]);
            Assert.Throws<OverflowException>(() => new MemoryView(overflowing));
            Assert.That(overflowing.ReleaseCount, Is.EqualTo(1));

            var unformatted = new TestBuffer(new byte[4]) { Format = null };
            Assert.Throws<BufferException>(() => new MemoryView(unformatted));
            Assert.That(unformatted.ReleaseCount, Is.EqualTo(1));
        }

        [Test]
        public void Buffer_LargeMemoryIsAccessibleInParts() {
            using var block = new LargeBlock();
            nint last = checked((nint)LargeSize) - 1;
            block.Pointer[0] = 1;
            block.Pointer[last] = 42;

            using (IPythonBuffer buffer = block.GetBuffer()) {
                Assert.That((long)buffer.NumBytes(), Is.EqualTo(LargeSize));
                Assert.Throws<OverflowException>(() => buffer.NumBytesAsInt32());
                Assert.Throws<OverflowException>(() => buffer.AsReadOnlySpan());
                Assert.Throws<OverflowException>(() => buffer.AsSpan());
                Assert.Throws<OverflowException>(() => buffer.ToArray());

                Assert.That(buffer.AsReadOnlySpan(last, 1)[0], Is.EqualTo(42));
                buffer.AsSpan(last - 1, 2)[0] = 41;
                Assert.That(buffer.AsReadOnlySpan(last - 1, 2).ToArray(), Is.EqualTo(new byte[] { 41, 42 }));
                Assert.That(buffer.AsReadOnlySpan(last + 1, 0).IsEmpty, Is.True);
                Assert.Throws<ArgumentOutOfRangeException>(() => buffer.AsReadOnlySpan(last, 2));
                Assert.Throws<ArgumentOutOfRangeException>(() => buffer.AsReadOnlySpan(last + 1, 1));
                Assert.Throws<ArgumentOutOfRangeException>(() => buffer.AsReadOnlySpan(last + 2, 0));
                Assert.Throws<ArgumentOutOfRangeException>(() => buffer.AsReadOnlySpan(-1, 1));
                Assert.Throws<ArgumentOutOfRangeException>(() => buffer.AsReadOnlySpan(1, -1));
                Assert.That(buffer.AsSpan(last + 1, 0).IsEmpty, Is.True);
                Assert.Throws<ArgumentOutOfRangeException>(() => buffer.AsSpan(last, 2));
                Assert.Throws<ArgumentOutOfRangeException>(() => buffer.AsSpan(-1, 1));
                Assert.Throws<ArgumentOutOfRangeException>(() => buffer.AsSpan(1, -1));

                long total = 0;
                int count = 0;
                foreach (ReadOnlySpan<byte> chunk in buffer.EnumerateChunks()) {
                    if (count++ == 0) Assert.That(chunk[0], Is.EqualTo(1));
                    total += chunk.Length;
                    if (total == LargeSize) Assert.That(chunk[chunk.Length - 1], Is.EqualTo(42));
                }
                Assert.That(total, Is.EqualTo(LargeSize));
            }
            Assert.That(block.Exports, Is.EqualTo(0));
        }

#if NET
        [Test]
        public void Buffer_LargeMemoryWithGapsIsRejected() {
            if (IntPtr.Size < 8) Assert.Ignore("requires a 64-bit process");
            var buffer = new TestBuffer(new byte[256]) { HasGaps = true };
            Assert.Throws<InvalidOperationException>(() => buffer.AsReadOnlySpan(0, 4));
            Assert.Throws<InvalidOperationException>(() => buffer.AsSpan(0, 4));
        }
#endif

        [Test]
        public void Buffer_LargeStridedMemory() {
            Python.CreateEngine(); // conversions done by memoryview need a runtime
            using var block = new LargeBlock();
            const int step = 1 << 28; // a few items, spread over the whole block
            long end = LargeSize / step * step;
            for (long offset = 0; offset <= end; offset += step) {
                block.Pointer[offset] = (byte)(offset / step);
            }

            using (var view = (IDisposable)new MemoryView(block)) {
                using var forward = (IPythonBuffer)((MemoryView)view)[new Slice(null, null, step)];
                Assert.That(forward.ToArray(), Is.EqualTo(Enumerable.Range(0, (int)(end / step) + 1)));

                using var backward = (IPythonBuffer)((MemoryView)view)[new Slice((System.Numerics.BigInteger)end, null, -step)];
                Assert.That(backward.ToArray(), Is.EqualTo(Enumerable.Reverse(forward.ToArray())));
            }
            Assert.That(block.Exports, Is.EqualTo(0));
        }

#if NET
        [Test]
        public void Buffer_LargeManagedMemoryIsNotPinned() {
            if (IntPtr.Size < 8) Assert.Ignore("requires a 64-bit process");

            double[] array = GC.AllocateUninitializedArray<double>((1 << 28) + 16);
            array[^1] = 42;
            using IPythonBuffer buffer = new MemoryBufferProtocolWrapper<double>(array.AsMemory()).GetBuffer();

            Assert.That((long)buffer.MemoryLength, Is.EqualTo(array.LongLength * sizeof(double)));
            Assert.That(buffer.AsTensorSpan().IsPinned, Is.False);
            Assert.That(MemoryMarshal.Read<double>(buffer.AsReadOnlySpan(buffer.MemoryLength - sizeof(double), sizeof(double))), Is.EqualTo(42));
            Assert.Throws<OverflowException>(() => buffer.AsReadOnlySpan());
        }

        [Test]
        public void Buffer_TensorOfMemory() {
            // default implementation, provided by the interface
            byte[] data = [0, 1, 2, 3, 4, 5, 6, 7];
            IPythonBuffer buffer = new TestBuffer(data);
            Assert.That(buffer.AsReadOnlyTensorSpan().GetSpan([2], 3).ToArray(), Is.EqualTo(new byte[] { 2, 3, 4 }));
            buffer.AsTensorSpan()[1] = 42;
            Assert.That(data[1], Is.EqualTo(42));

            // a part of the exporter's memory
            var view = (MemoryView)new MemoryView(buffer.Object as IBufferProtocol)[new Slice(2, 5)];
            using IPythonBuffer part = view.GetBuffer(BufferFlags.Writable);
            Assert.That((long)part.AsReadOnlyTensorSpan().FlattenedLength, Is.EqualTo(3));
            Assert.That(part.AsReadOnlyTensorSpan()[0], Is.EqualTo(2));
            part.AsTensorSpan()[2] = 43;
            Assert.That(data[4], Is.EqualTo(43));

            using IPythonBuffer empty = ((IBufferProtocol)new MemoryView(new TestBuffer([]))).GetBuffer();
            Assert.That(empty.AsReadOnlyTensorSpan().IsEmpty, Is.True);

            using IPythonBuffer readOnly = ((IBufferProtocol)new Bytes(data)).GetBuffer();
            Assert.That((long)readOnly.AsReadOnlyTensorSpan().FlattenedLength, Is.EqualTo(8));
            Assert.Throws<InvalidOperationException>(() => readOnly.AsTensorSpan());
        }

        [Test]
        public void Buffer_TensorOfItems() {
            IPythonBuffer rows = Strided(4, 8, [3, 5], [40, 4]);
            var tensor = rows.AsReadOnlyTensorSpan<int>();
            Assert.That(tensor.Lengths.ToArray(), Is.EqualTo(new nint[] { 3, 5 }));
            Assert.That(tensor[2, 1], Is.EqualTo(BitConverter.ToInt32([92, 93, 94, 95])));
            Assert.Throws<IndexOutOfRangeException>(() => { _ = rows.AsReadOnlyTensorSpan<int>()[0, 5]; });

            rows.AsTensorSpan<int>()[1, 0] = 0;
            Assert.That(rows.AsReadOnlySpan(47, 6).ToArray(), Is.EqualTo(new byte[] { 47, 0, 0, 0, 0, 52 }));

            // not strided, scalar, a dimension of length 1, empty
            Assert.That(new TestBuffer([1, 2, 3]).AsReadOnlyTensorSpan<byte>()[2], Is.EqualTo(3));
            Assert.That(Strided(1, 5, [], []).AsReadOnlyTensorSpan<byte>()[0], Is.EqualTo(5));
            Assert.That(Strided(1, 5, [1, 2], [100, 3]).AsReadOnlyTensorSpan<byte>()[0, 1], Is.EqualTo(8));
            Assert.That(Strided(1, 5, [0], [1]).AsReadOnlyTensorSpan<byte>().IsEmpty, Is.True);

            // what tensors do not support
            Assert.Throws<ArgumentException>(() => Strided(4, 0, [2], [4]).AsReadOnlyTensorSpan<short>());
            Assert.Throws<ArgumentException>(() => Strided(4, 0, [2], [6]).AsReadOnlyTensorSpan<int>());
            Assert.Throws<ArgumentOutOfRangeException>(() => Strided(1, 3, [4], [-1]).AsReadOnlyTensorSpan<byte>());
            Assert.Throws<ArgumentException>(() => Strided(1, 0, [3, 2], [1, 1]).AsReadOnlyTensorSpan<byte>());
        }
#endif
    }
}
