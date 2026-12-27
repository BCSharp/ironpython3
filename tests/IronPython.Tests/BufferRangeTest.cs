// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;

using IronPython.Modules;
using IronPython.Runtime;
using IronPython.Runtime.Exceptions;

using NUnit.Framework;

namespace IronPythonTest {
    /// <summary>
    ///   Tests access to parts of data exported through the buffer protocol. Small data is sufficient,
    ///   because exporters that support <see cref="IRangeBufferProtocol"/> do not depend on the size.
    /// </summary>
    public class BufferRangeTest {
        private static readonly byte[] _data = Enumerable.Range(1, 24).Select(i => (byte)i).ToArray();

        private static IEnumerable<IBufferProtocol> Exporters() {
            var ints = new int[_data.Length / sizeof(int)];
            Buffer.BlockCopy(_data, 0, ints, 0, _data.Length);

            yield return new Bytes(_data);
            yield return new ByteArray(_data);
            yield return new MemoryView(new Bytes(_data));
            yield return NewArray("B");
            yield return NewArray("d"); // items wider than a byte
            yield return new MemoryBufferProtocolWrapper<byte>(_data.ToArray().AsMemory());
            yield return new MemoryBufferProtocolWrapper<int>(ints.AsMemory());
            yield return new MemoryBufferProtocolWrapper<int>((ReadOnlyMemory<int>)ints);
        }

        private static ArrayModule.array NewArray(string typecode) {
            var array = new ArrayModule.array(typecode);
            array.frombytes(new Bytes(_data));
            return array;
        }

        [TestCaseSource(nameof(Exporters))]
        public unsafe void Buffer_Range(IBufferProtocol obj) {
            Assert.That(obj.GetByteLength(), Is.EqualTo(_data.Length));

            for (int start = 0; start <= _data.Length; start++) {
                for (int count = 0; start + count <= _data.Length; count++) {
                    using BufferRange range = obj.GetBufferRange(start, count) ?? throw new NUnit.Framework.AssertionException("no range");
                    Assert.That(range.AsReadOnlySpan().SequenceEqual(_data.AsSpan(start, count)), Is.True);
                }
            }

            Assert.That(obj.GetBufferRange(-1, 1), Is.Null);
            Assert.That(obj.GetBufferRange(0, _data.Length + 1), Is.Null);
            Assert.That(obj.GetBufferRange(_data.Length, 1), Is.Null);
            Assert.That(obj.GetBufferRange(long.MaxValue, int.MaxValue), Is.Null);
            Assert.That(obj.GetBufferRange(long.MinValue, 1), Is.Null);
        }

        [Test]
        public unsafe void Buffer_RangeIsFlatAndPinnable() {
            foreach (IRangeBufferProtocol obj in Exporters().OfType<IRangeBufferProtocol>()) {
                using IPythonBuffer buffer = obj.GetBuffer(BufferFlags.FullRO, 5, 7, throwOnError: true);
                Assert.That(buffer.Format, Is.EqualTo("B"));
                Assert.That(buffer.ItemSize, Is.EqualTo(1));
                Assert.That(buffer.ItemCount, Is.EqualTo(7));
                Assert.That(buffer.NumOfDims, Is.EqualTo(1));
                Assert.That(buffer.ToArray(), Is.EqualTo(_data.AsSpan(5, 7).ToArray()));

                using MemoryHandle handle = buffer.Pin();
                Assert.That(new ReadOnlySpan<byte>(handle.Pointer, 7).SequenceEqual(buffer.AsReadOnlySpan()), Is.True);

                Assert.Throws<ArgumentOutOfRangeException>(() => obj.GetBuffer(BufferFlags.Simple, 20, 5, throwOnError: false));
                Assert.Throws<ArgumentOutOfRangeException>(() => obj.GetBuffer(BufferFlags.Simple, -1, 1, throwOnError: false));
            }
        }

        [Test]
        public void Buffer_RangeIsWritable() {
            foreach (IBufferProtocol obj in new IBufferProtocol[] { new ByteArray(_data), NewArray("i") }) {
                using (BufferRange range = obj.GetBufferRange(6, 3, writable: true) ?? throw new NUnit.Framework.AssertionException("no range")) {
                    range.AsSpan().Fill(0xFF);
                }
                byte[] expected = _data.ToArray();
                expected.AsSpan(6, 3).Fill(0xFF);
                using IPythonBuffer buffer = obj.GetBuffer();
                Assert.That(buffer.ToArray(), Is.EqualTo(expected));
            }

            foreach (IBufferProtocol obj in new IBufferProtocol[] { new Bytes(_data), new MemoryBufferProtocolWrapper<byte>((ReadOnlyMemory<byte>)_data) }) {
                Assert.Throws<BufferException>(() => obj.GetBufferRange(6, 3, writable: true));
                Assert.Throws<BufferException>(() => obj.EnumerateBufferChunks(writable: true).MoveNext());
            }
        }

        [Test]
        public void Buffer_RangeLocksExporter() {
            var bytes = new ByteArray(_data);
            var array = NewArray("i");

            foreach (IBufferProtocol obj in new IBufferProtocol[] { bytes, array }) {
                Action resize = () => { if (obj == bytes) bytes.append(1); else array.append(1); };

                Assert.That(obj.GetBufferRange(_data.Length, 1), Is.Null);
                Assert.DoesNotThrow(() => resize(), "locked by a request out of range");

                BufferRange range = obj.GetBufferRange(6, 3) ?? throw new NUnit.Framework.AssertionException("no range");
                Assert.Throws<BufferException>(() => resize());
                range.Dispose();
                Assert.DoesNotThrow(() => resize());
                range.Dispose(); // can be repeated
                Assert.DoesNotThrow(() => resize());
            }
        }

        [TestCaseSource(nameof(Exporters))]
        public void Buffer_Chunks(IBufferProtocol obj) {
            foreach (int chunkSize in new[] { 1, 5, 8, _data.Length, int.MaxValue }) {
                var data = new List<byte>();
                int chunks = 0;
                foreach (IPythonBuffer chunk in obj.EnumerateBufferChunks(chunkSize: chunkSize)) {
                    data.AddRange(chunk.ToArray());
                    chunks++;
                }
                Assert.That(data, Is.EqualTo(_data));

                int expected = obj is IRangeBufferProtocol ? (_data.Length - 1) / chunkSize + 1 : 1;
                Assert.That(chunks, Is.EqualTo(expected));
            }
            Assert.Throws<ArgumentOutOfRangeException>(() => obj.EnumerateBufferChunks(chunkSize: 0));
        }

        [Test]
        public void Buffer_ChunksLockExporter() {
            var array = NewArray("B");

            foreach (IPythonBuffer chunk in ((IBufferProtocol)array).EnumerateBufferChunks(chunkSize: 5)) {
                Assert.Throws<BufferException>(() => array.append((byte)1));
            }
            Assert.DoesNotThrow(() => array.append((byte)1));

            foreach (IPythonBuffer chunk in ((IBufferProtocol)array).EnumerateBufferChunks(chunkSize: 5)) {
                if (chunk.AsReadOnlySpan()[0] == 11) break;
            }
            Assert.DoesNotThrow(() => array.append((byte)1));

            // explicit use
            BufferChunkEnumerator chunks = ((IBufferProtocol)array).EnumerateBufferChunks(chunkSize: 5);
            Assert.That(chunks.MoveNext(), Is.True);
            Assert.That(chunks.ByteLength, Is.EqualTo(_data.Length + 2));
            Assert.That(chunks.MoveNext(), Is.True);
            chunks.Dispose();
            Assert.That(chunks.MoveNext(), Is.False);
            Assert.DoesNotThrow(() => array.append((byte)1));
        }

        [Test]
        public void Buffer_ChunksOfEmptyObject() {
            foreach (IBufferProtocol obj in new IBufferProtocol[] { new Bytes(), new ArrayModule.array("i") }) {
                int chunks = 0;
                foreach (IPythonBuffer chunk in obj.EnumerateBufferChunks()) {
                    Assert.That(chunk.AsReadOnlySpan().IsEmpty, Is.True);
                    chunks++;
                }
                Assert.That(chunks, Is.EqualTo(1));
            }
        }

        [Test]
        public void Buffer_Runs() {
            byte[] memory = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();

            void Check(int offset, int itemSize, int[] shape, int[] strides, int runLength) {
                var buffer = new StridedBuffer(memory, offset, itemSize, shape, strides);
                var expected = new List<byte>();
                CollectBytes(offset, 0);

                var runs = new List<byte>();
                foreach (ReadOnlySpan<byte> run in buffer.EnumerateRuns()) {
                    Assert.That(run.Length, Is.EqualTo(runLength));
                    runs.AddRange(run.ToArray());
                }
                Assert.That(runs, Is.EqualTo(expected));

                var items = new List<byte>();
                foreach (ReadOnlySpan<byte> item in buffer.EnumerateItemData()) {
                    Assert.That(item.Length, Is.EqualTo(itemSize));
                    items.AddRange(item.ToArray());
                }
                Assert.That(items, Is.EqualTo(expected));

                var bytes = new List<byte>();
                foreach (byte b in buffer.EnumerateBytes()) bytes.Add(b);
                Assert.That(bytes, Is.EqualTo(expected));

                Assert.That(buffer.ToArray(), Is.EqualTo(expected));

                void CollectBytes(int position, int dim) {
                    if (dim == shape.Length) {
                        for (int i = 0; i < itemSize; i++) expected.Add(memory[position + i]);
                    } else {
                        for (int i = 0; i < shape[dim]; i++) CollectBytes(position + i * strides[dim], dim + 1);
                    }
                }
            }

            Check(0, 1, [256], [1], runLength: 256);                // contiguous
            Check(8, 4, [8], [4], runLength: 32);
            Check(3, 1, [10], [7], runLength: 1);                   // every seventh byte
            Check(255, 1, [256], [-1], runLength: 1);               // reversed
            Check(248, 4, [16], [-8], runLength: 4);
            Check(0, 2, [4, 8], [16, 2], runLength: 64);            // contiguous
            Check(0, 2, [4, 8], [32, 2], runLength: 16);            // every other row
            Check(0, 2, [4, 8], [16, 4], runLength: 2);             // overlapping rows of every other item
            Check(224, 2, [4, 8], [-32, 2], runLength: 16);
            Check(0, 1, [4, 4], [1, 4], runLength: 1);              // transposed
            Check(0, 1, [2, 3, 4], [128, 32, 1], runLength: 4);
            Check(0, 1, [2, 3, 4], [128, 4, 1], runLength: 12);
            Check(5, 1, [2, 3, 2, 2], [120, 30, 9, 2], runLength: 1);
            Check(180, 2, [2, 3, 2, 2], [-100, 30, -8, 4], runLength: 2);
            Check(7, 1, [3, 1, 4], [50, 77, 1], runLength: 4);      // the stride of a dimension of length 1 does not matter
            Check(9, 1, [1], [100], runLength: 1);
            Check(9, 1, [3], [0], runLength: 1);                    // repeated item
            Check(9, 2, [], [], runLength: 2);                      // scalar
            Check(0, 1, [0], [3], runLength: 0);                    // empty
            Check(0, 1, [0, 4], [16, 1], runLength: 0);
            Check(0, 1, [4, 0], [16, 2], runLength: 0);
            Check(0, 1, [4, 0, 3], [16, 2, 1], runLength: 0);
        }

        [Test]
        public void Buffer_ReleasedByFailedMemoryView() {
            var exporter = new BrokenExporter();
            Assert.Throws<BufferException>(() => new MemoryView(exporter));
            Assert.That(exporter.Buffer.IsDisposed, Is.True);
        }

#if NET
        [Test]
        public void Buffer_RangeOfManagedMemoryOver2GB() {
            if (Environment.GetEnvironmentVariable("IPY_LARGE_BUFFER_TESTS") is null) Assert.Ignore("large buffer tests not requested");

            var items = new long[(1 << 28) + 2];
            items[items.Length - 1] = 0x0102030405060708;
            var obj = new MemoryBufferProtocolWrapper<long>(items.AsMemory());

            Assert.That(obj.GetByteLength(), Is.EqualTo((1L << 31) + 16));
            using (BufferRange range = obj.GetBufferRange((1L << 31) + 7, 9) ?? throw new NUnit.Framework.AssertionException("no range")) {
                Assert.That(range.AsReadOnlySpan().ToArray(), Is.EqualTo(new byte[] { 0, 8, 7, 6, 5, 4, 3, 2, 1 }));
            }
            Assert.Throws<OverflowException>(() => obj.GetBuffer());
            Assert.Throws<OverflowException>(() => obj.GetBuffer(BufferFlags.Simple, throwOnError: false));
        }
#endif

        private class StridedBuffer(byte[] memory, int offset, int itemSize, int[] shape, int[] strides) : IPythonBuffer {
            public bool IsDisposed { get; private set; }
            public void Dispose() => IsDisposed = true;
            public object Object => memory;
            public bool IsReadOnly => true;
            public ReadOnlySpan<byte> AsReadOnlySpan() => memory;
            public Span<byte> AsSpan() => throw new InvalidOperationException();
            public MemoryHandle Pin() => throw new NotSupportedException();
            public int Offset => offset;
            public string Format => "B";
            public int ItemCount => shape.Aggregate(1, (x, y) => x * y);
            public int ItemSize => itemSize;
            public int NumOfDims => shape.Length;
            public IReadOnlyList<int> Shape => shape;
            public IReadOnlyList<int> Strides => strides;
            public IReadOnlyList<int> SubOffsets => null;
        }

        private class BrokenExporter : IBufferProtocol {
            public StridedBuffer Buffer { get; } = new StridedBuffer(new byte[4], 0, 1, [8], [1]); // shape exceeds memory
            public IPythonBuffer GetBuffer(BufferFlags flags, bool throwOnError) => Buffer;
        }
    }
}
