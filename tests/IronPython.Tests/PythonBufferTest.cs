// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Collections.Generic;

using IronPython.Runtime;

using NUnit.Framework;

namespace IronPythonTest {
    public unsafe class PythonBufferTest {
        /// <summary>
        ///   A minimal exporter of read-only bytes.
        /// </summary>
        private sealed class SimpleBuffer : PythonBuffer {
            private readonly byte[] _data;

            public SimpleBuffer(byte[] data, BufferFlags flags = BufferFlags.Simple) : base(flags) => _data = data;

            public override object Object => _data;
            public override ReadOnlyNativeSpan<byte> AsReadOnlyNativeSpan() => _data;
            public override MemoryHandle Pin() => _data.AsMemory().Pin();
            public override void Dispose() { }
        }

        /// <summary>
        ///   A buffer of any layout over a block of memory that does not have to exist.
        /// </summary>
        private sealed class LayoutBuffer : PythonBuffer {
            private readonly void* _pointer;
            private readonly nint _length;
            private readonly nint[] _shape;
            private readonly nint[] _strides;

            public LayoutBuffer(void* pointer, nint length, int itemSize, nint[] shape = null, nint[] strides = null, nint offset = 0) : base(BufferFlags.Simple) {
                _pointer = pointer;
                _length = length;
                _shape = shape;
                _strides = strides;
                ItemSize = itemSize;
                Offset = offset;
            }

            public override object Object => this;
            public override ReadOnlyNativeSpan<byte> AsReadOnlyNativeSpan() => new(_pointer, _length);
            public override MemoryHandle Pin() => new(_pointer);
            public override void Dispose() { }

            public override nint ItemCount {
                get {
                    if (_shape is null) return base.ItemCount;
                    nint count = 1;
                    foreach (nint dim in _shape) count *= dim;
                    return count;
                }
            }
            public override int ItemSize { get; }
            public override nint Offset { get; }
            public override int NumOfDims => _shape?.Length ?? 1;
            public override ReadOnlySpan<nint> Shape => _shape;
            public override ReadOnlySpan<nint> Strides => _strides;
        }

        [Test]
        public void PythonBuffer_Defaults() {
            byte[] data = [1, 2, 3, 4];
            using IPythonBuffer buffer = new SimpleBuffer(data);

            Assert.That(buffer.IsReadOnly, Is.True);
            Assert.That(buffer.Format, Is.Null);
            Assert.That((long)buffer.ItemCount, Is.EqualTo(4));
            Assert.That(buffer.ItemSize, Is.EqualTo(1));
            Assert.That(buffer.NumOfDims, Is.EqualTo(1));
            Assert.That((long)buffer.Offset, Is.EqualTo(0));
            Assert.That(buffer.Shape.IsEmpty && buffer.Strides.IsEmpty && buffer.SubOffsets.IsEmpty, Is.True);
            Assert.That(buffer.IsCContiguous(), Is.True);
            Assert.That((long)buffer.NumBytes(), Is.EqualTo(4));
            Assert.That(buffer.NumBytesAsInt32(), Is.EqualTo(4));
            Assert.That(buffer.AsReadOnlySpan() == data.AsSpan(), Is.True);
            Assert.That(buffer.ToArray(), Is.EqualTo(data));
            Assert.Throws<InvalidOperationException>(() => buffer.AsNativeSpan());
            Assert.Throws<InvalidOperationException>(() => buffer.AsSpan());

            using IPythonBuffer formatted = new SimpleBuffer(data, BufferFlags.RecordsRO);
            Assert.That(formatted.Format, Is.EqualTo("B"));
        }

        [Test]
        public void PythonBuffer_NarrowingOfLargeBuffer() {
            IPythonBuffer buffer = new LayoutBuffer((void*)0x1000, int.MaxValue, itemSize: 1);
            Assert.That(buffer.AsReadOnlySpan().Length, Is.EqualTo(int.MaxValue));
            Assert.That(buffer.NumBytesAsInt32(), Is.EqualTo(int.MaxValue));

            if (IntPtr.Size < 8) return;

            nint length = unchecked((nint)((1L << 31) + 4));
            buffer = new LayoutBuffer((void*)0x1000, length, itemSize: 4);
            Assert.That((long)buffer.ItemCount, Is.EqualTo((long)length / 4));
            Assert.That((long)buffer.NumBytes(), Is.EqualTo((long)length));
            Assert.Throws<OverflowException>(() => buffer.AsReadOnlySpan());
            Assert.Throws<OverflowException>(() => buffer.NumBytesAsInt32());
            Assert.Throws<OverflowException>(() => buffer.ToArray());
        }

        [Test]
        public void PythonBuffer_EnumeratesContiguousData() {
            foreach (int length in new[] { 0, 12, 120 }) {
                byte[] data = CreateData(length);
                IPythonBuffer buffer = new SimpleBuffer(data);
                List<byte[]> chunks = GetChunks(buffer);
                Assert.That(chunks.Count, Is.EqualTo(length == 0 ? 0 : 1));
                if (length > 0) Assert.That(chunks[0], Is.EqualTo(data));

                var bytes = new List<byte>();
                foreach (byte b in buffer.EnumerateBytes()) bytes.Add(b);
                Assert.That(bytes, Is.EqualTo(data));
            }
        }

        [Test]
        public void PythonBuffer_EnumeratesLargeDataByWholeItems() {
            if (IntPtr.Size < 8) return;

            foreach (int itemSize in new[] { 1, 8, 12, 4096 * 3, 0x7FFF_F000, int.MaxValue }) {
                nint length = (nint)(5L * int.MaxValue / itemSize * itemSize);
                var buffer = new LayoutBuffer((void*)0x1000, length, itemSize);
                nint total = 0;
                foreach (ReadOnlySpan<byte> chunk in buffer.EnumerateChunks()) {
                    Assert.That(chunk.Length, Is.GreaterThan(0));
                    Assert.That(chunk.Length % itemSize, Is.EqualTo(0));
                    fixed (byte* p = chunk) Assert.That((long)p, Is.EqualTo(0x1000 + (long)total));
                    total += chunk.Length;
                }
                Assert.That((long)total, Is.EqualTo((long)length));
            }
        }

        [Test]
        public void PythonBuffer_EnumeratesLargeStridedRuns() {
            if (IntPtr.Size < 8) return;

            // 2 rows of 3 GB in the reverse order, 4 GB apart
            nint width = unchecked((nint)(3L << 30)), stride = unchecked((nint)(4L << 30));
            var buffer = new LayoutBuffer((void*)0x1000, 2 * stride, itemSize: 1, [2, width], [-stride, 1], offset: stride);
            var starts = new List<long>();
            nint total = 0;
            foreach (ReadOnlySpan<byte> chunk in buffer.EnumerateChunks()) {
                fixed (byte* p = chunk) starts.Add((long)p - 0x1000);
                total += chunk.Length;
            }
            Assert.That(starts, Is.EqualTo(new[] { (long)stride, stride + NativeSpan.DefaultChunkLength, 0, NativeSpan.DefaultChunkLength }));
            Assert.That((long)total, Is.EqualTo(2 * (long)width));
        }

        [Test]
        public void PythonBuffer_EnumeratesStridedData() {
            byte[] data = CreateData(240);
            fixed (byte* p = data) {
                // shape, strides, offset, number of contiguous runs
                CheckLayout(p, [5], [2], 0, runs: 5);
                CheckLayout(p, [5], [-2], 8, runs: 5);
                CheckLayout(p, [5], [1], 3, runs: 1);
                CheckLayout(p, [1], [7], 3, runs: 1);
                CheckLayout(p, [0], [2], 0, runs: 0);
                CheckLayout(p, [4, 6], [6, 1], 0, runs: 1);
                CheckLayout(p, [4, 6], [12, 1], 0, runs: 4);
                CheckLayout(p, [4, 6], [-6, 1], 18, runs: 4);
                CheckLayout(p, [4, 6], [1, 4], 0, runs: 24);
                CheckLayout(p, [3, 0], [6, 1], 0, runs: 0);
                CheckLayout(p, [0, 3], [6, 2], 0, runs: 0);
                CheckLayout(p, [4, 1, 6], [12, 99, 1], 0, runs: 4);
                CheckLayout(p, [2, 3, 4], [24, 8, 2], 0, runs: 24);
                CheckLayout(p, [2, 3, 4], [-24, 8, 1], 24, runs: 6);
                CheckLayout(p, [2, 3, 2, 2], [50, 9, 4, 2], 1, runs: 24);
            }
        }

        private static void CheckLayout(byte* p, nint[] shape, nint[] strides, nint offset, int runs) {
            foreach (int itemSize in new[] { 1, 2 }) {
                nint[] byteStrides = Array.ConvertAll(strides, s => s * itemSize);
                IPythonBuffer buffer = new LayoutBuffer(p, 240, itemSize, shape, byteStrides, offset * itemSize);

                var expected = new List<byte[]>();
                AddItems(expected, p + offset * itemSize, 0);

                void AddItems(List<byte[]> items, byte* start, int dim) {
                    if (dim == shape.Length) {
                        items.Add(new ReadOnlySpan<byte>(start, itemSize).ToArray());
                    } else {
                        for (nint i = 0; i < shape[dim]; i++) AddItems(items, start + i * byteStrides[dim], dim + 1);
                    }
                }

                byte[] expectedBytes = Concat(expected);
                List<byte[]> chunks = GetChunks(buffer);
                Assert.That(chunks.Count, Is.EqualTo(runs));
                Assert.That(Concat(chunks), Is.EqualTo(expectedBytes));
                Assert.That(buffer.ToArray(), Is.EqualTo(expectedBytes));

                var items = new List<byte[]>();
                foreach (ReadOnlySpan<byte> item in buffer.EnumerateItemData()) items.Add(item.ToArray());
                Assert.That(items, Is.EqualTo(expected));

                var bytes = new List<byte>();
                foreach (byte b in buffer.EnumerateBytes()) bytes.Add(b);
                Assert.That(bytes, Is.EqualTo(expectedBytes));

                // stays at the end
                BufferChunkEnumerator chunkEnumerator = buffer.EnumerateChunks();
                while (chunkEnumerator.MoveNext()) { }
                Assert.That(chunkEnumerator.MoveNext(), Is.False);
            }
        }

        private static List<byte[]> GetChunks(IPythonBuffer buffer) {
            var chunks = new List<byte[]>();
            foreach (ReadOnlySpan<byte> chunk in buffer.EnumerateChunks()) chunks.Add(chunk.ToArray());
            return chunks;
        }

        private static byte[] Concat(List<byte[]> pieces) {
            var result = new List<byte>();
            foreach (byte[] piece in pieces) result.AddRange(piece);
            return result.ToArray();
        }

        private static byte[] CreateData(int length) {
            var data = new byte[length];
            for (int i = 0; i < length; i++) data[i] = (byte)i;
            return data;
        }
    }
}
