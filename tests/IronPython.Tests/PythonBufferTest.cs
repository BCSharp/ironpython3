// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using IronPython.Hosting;
using IronPython.Runtime;
using IronPython.Runtime.Exceptions;

using NUnit.Framework;

namespace IronPythonTest {
    public unsafe class PythonBufferTest {
        private static readonly long GB = 1L << 30;

        // Slicing of a memoryview requires that a Python runtime exists.
        [OneTimeSetUp]
        public void OneTimeSetUp() => Python.CreateEngine();

        /// <summary>
        ///   Unmanaged memory, not necessarily existing, to test the addresses only.
        /// </summary>
        private class UnmanagedBuffer : UnmanagedPythonBuffer {
            public UnmanagedBuffer(void* pointer, long length, int itemSize = 1, bool isReadOnly = false)
                : base(pointer, checked((nint)length), BufferFlags.FullRO) {
                ItemSize = itemSize;
                IsReadOnly = isReadOnly;
            }

            public int ReleaseCount { get; private set; }

            public override object Object => this;
            public override bool IsReadOnly { get; }
            public override int ItemSize { get; }
            protected override void Release() => ReleaseCount++;
        }

        private class MemoryBuffer<T> : MemoryPythonBuffer<T> where T : unmanaged {
            public MemoryBuffer(Memory<T> memory) : base(memory, BufferFlags.FullRO) { }
            public MemoryBuffer(ReadOnlyMemory<T> memory) : base(memory, BufferFlags.FullRO) { }

            public int ReleaseCount { get; private set; }

            public override object Object => this;
            protected override void Release() => ReleaseCount++;
        }

        private class StridedBuffer : MemoryBuffer<byte> {
            public StridedBuffer(byte[] data, int itemSize, nint offset, nint[] shape, nint[] strides) : base(data.AsMemory()) {
                ItemSize = itemSize;
                Offset = offset;
                Shape = shape;
                Strides = strides;
            }

            public override string? Format => ItemSize == 1 ? "B" : "H";
            public override int ItemSize { get; }
            public override nint ItemCount => Shape!.Aggregate((nint)1, (x, y) => x * y);
            public override int NumOfDims => Shape!.Count;
            public override nint Offset { get; }
            public override IReadOnlyList<nint>? Shape { get; }
            public override IReadOnlyList<nint>? Strides { get; }
        }

        private class Exporter : IBufferProtocol {
            private readonly IPythonBuffer _buffer;
            public Exporter(IPythonBuffer buffer) => _buffer = buffer;
            public IPythonBuffer? GetBuffer(BufferFlags flags, bool throwOnError) => _buffer;
        }

        private static byte[] Data(int length) => Enumerable.Range(0, length).Select(i => (byte)i).ToArray();

        private static List<byte[]> Chunks(IPythonBuffer buffer, int maxLength = PythonBufferExtensions.DefaultChunkLength) {
            var result = new List<byte[]>();
            foreach (ReadOnlySpan<byte> chunk in buffer.EnumerateChunks(maxLength)) {
                result.Add(chunk.ToArray());
            }
            return result;
        }

        private static long OffsetOf(ReadOnlySpan<byte> span, void* pointer)
            => (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(span)) - (byte*)pointer;

        [Test]
        public void PythonBuffer_MemoryWindows() {
            var items = new int[] { 0x03020100, 0x07060504, 0x0B0A0908 };
            var buffer = new MemoryBuffer<int>(items);

            Assert.That((long)buffer.MemoryLength, Is.EqualTo(12));
            Assert.That((long)buffer.NumBytes(), Is.EqualTo(12));
            Assert.That((long)buffer.ItemCount, Is.EqualTo(3));
            Assert.That(buffer.Format, Is.EqualTo("i"));
            Assert.That(buffer.AsReadOnlySpan().ToArray(), Is.EqualTo(Data(12)));

            for (int start = 0; start <= 12; start++) {
                for (int length = 0; length <= 12 - start; length++) {
                    byte[] expected = Data(12).Skip(start).Take(length).ToArray();
                    Assert.That(buffer.AsReadOnlySpan(start, length).ToArray(), Is.EqualTo(expected));
                    Assert.That(buffer.AsSpan(start, length).ToArray(), Is.EqualTo(expected));
                }
            }

            buffer.AsSpan(5, 1)[0] = 0xFF;
            Assert.That(items[1], Is.EqualTo(0x0706FF04));
        }

        [Test]
        public void PythonBuffer_ChecksBounds() {
            byte* memory = stackalloc byte[12];
            var buffers = new IPythonBuffer[] {
                new MemoryBuffer<int>(new int[3]),
                new UnmanagedBuffer(memory, 12),
                (IPythonBuffer)new MemoryView(new Exporter(new UnmanagedBuffer(memory, 12))),
                ((IBufferProtocol)new MemoryView(new Bytes(Data(16)))[new Slice(2, 14)]!).GetBuffer(),
                ((IBufferProtocol)new Bytes(Data(12))).GetBuffer(),
            };
            foreach (IPythonBuffer buffer in buffers) {
                Assert.That((long)buffer.MemoryLength, Is.EqualTo(12));
                Assert.That(buffer.AsReadOnlySpan(12, 0).IsEmpty, Is.True);
                foreach (var (start, length) in new (long, int)[] { (-1, 1), (0, -1), (13, 0), (12, 1), (4, 9), (1, int.MaxValue), (int.MinValue, 0) }) {
                    Assert.Throws<ArgumentOutOfRangeException>(() => buffer.AsReadOnlySpan((nint)start, length), $"{buffer} {start} {length}");
                    if (!buffer.IsReadOnly) {
                        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.AsSpan((nint)start, length), $"{buffer} {start} {length}");
                    }
                }
            }
        }

        [Test]
        public void PythonBuffer_ReadOnly() {
            byte* memory = stackalloc byte[12];
            var buffers = new IPythonBuffer[] {
                new MemoryBuffer<int>((ReadOnlyMemory<int>)new int[3]),
                new UnmanagedBuffer(memory, 12, isReadOnly: true),
                ((IBufferProtocol)new Bytes(Data(12))).GetBuffer(),
            };
            foreach (IPythonBuffer buffer in buffers) {
                Assert.That(buffer.IsReadOnly, Is.True);
                Assert.That(buffer.AsReadOnlySpan(4, 4).Length, Is.EqualTo(4));
                Assert.Throws<InvalidOperationException>(() => buffer.AsSpan());
                Assert.Throws<InvalidOperationException>(() => buffer.AsSpan(4, 4));
                Assert.Throws<InvalidOperationException>(() => { foreach (Span<byte> _ in buffer.EnumerateWritableChunks()) { } });
            }
        }

        [Test]
        public void PythonBuffer_LargeUnmanagedMemory() {
            if (IntPtr.Size == 4) Assert.Ignore("requires a 64-bit process");

            byte* memory = stackalloc byte[16];
            var buffer = new UnmanagedBuffer(memory, 5 * GB, itemSize: 12);

            Assert.That((long)buffer.MemoryLength, Is.EqualTo(5 * GB));
            Assert.That((long)buffer.ItemCount, Is.EqualTo(5 * GB / 12));
            Assert.Throws<OverflowException>(() => buffer.AsReadOnlySpan());
            Assert.Throws<OverflowException>(() => buffer.AsSpan());
            Assert.Throws<OverflowException>(() => buffer.NumBytesInt32());
            Assert.Throws<OverflowException>(() => buffer.ToArray());
            Assert.That(buffer.AsUnsafeArray(), Is.Null);
            Assert.That(OffsetOf(buffer.AsReadOnlySpan((nint)(5 * GB - 4), 4), memory), Is.EqualTo(5 * GB - 4));
            Assert.That(buffer.AsReadOnlySpan((nint)(2 * GB), int.MaxValue).Length, Is.EqualTo(int.MaxValue));
            Assert.Throws<ArgumentOutOfRangeException>(() => buffer.AsReadOnlySpan((nint)(5 * GB - 4), 5));

            long offset = 0;
            foreach (ReadOnlySpan<byte> chunk in buffer.EnumerateChunks()) {
                Assert.That(OffsetOf(chunk, memory), Is.EqualTo(offset));
                offset += chunk.Length;
                if (offset < 5 * GB) Assert.That(chunk.Length, Is.EqualTo(PythonBufferExtensions.DefaultChunkLength / 12 * 12));
            }
            Assert.That(offset, Is.EqualTo(5 * GB));
        }

        [Test]
        public void PythonBuffer_LargeMemoryView() {
            if (IntPtr.Size == 4) Assert.Ignore("requires a 64-bit process");

            byte* memory = stackalloc byte[16];
            var view = new MemoryView(new Exporter(new UnmanagedBuffer(memory, 5 * GB)));
            IPythonBuffer slice = ((IBufferProtocol)view[new Slice(new BigInteger(3 * GB), new BigInteger(3 * GB + 16))]!).GetBuffer(BufferFlags.FullRO);
            Assert.That((long)slice.MemoryLength, Is.EqualTo(16));
            Assert.That(OffsetOf(slice.AsReadOnlySpan(), memory), Is.EqualTo(3 * GB));
            Assert.That(OffsetOf(slice.AsReadOnlySpan(4, 12), memory), Is.EqualTo(3 * GB + 4));
            using (var handle = slice.Pin()) {
                Assert.That((byte*)handle.Pointer - memory, Is.EqualTo(3 * GB));
            }

            IPythonBuffer strided = ((IBufferProtocol)view[new Slice(new BigInteger(3 * GB), null, new BigInteger(-GB))]!).GetBuffer(BufferFlags.FullRO);
            Assert.That((long)strided.MemoryLength, Is.EqualTo(5 * GB));
            Assert.That((long)strided.Offset, Is.EqualTo(3 * GB));
            var offsets = new List<long>();
            foreach (ReadOnlySpan<byte> chunk in strided.EnumerateChunks()) {
                Assert.That(chunk.Length, Is.EqualTo(1));
                offsets.Add(OffsetOf(chunk, memory));
            }
            Assert.That(offsets, Is.EqualTo(new[] { 3 * GB, 2 * GB, GB, 0 }));
        }

        [Test]
        public void PythonBuffer_ReleasesOnce() {
            byte memory;
            var unmanaged = new UnmanagedBuffer(&memory, 1);
            unmanaged.Dispose();
            unmanaged.Dispose();
            Assert.That(unmanaged.ReleaseCount, Is.EqualTo(1));
            Assert.Throws<ObjectDisposedException>(() => unmanaged.AsReadOnlySpan());
            Assert.Throws<ObjectDisposedException>(() => unmanaged.AsReadOnlySpan(0, 1));
            Assert.Throws<ObjectDisposedException>(() => unmanaged.AsSpan());
            Assert.Throws<ObjectDisposedException>(() => unmanaged.AsSpan(0, 1));
            Assert.Throws<ObjectDisposedException>(() => unmanaged.Pin());

            var managed = new MemoryBuffer<byte>(new byte[1]);
            managed.Dispose();
            managed.Dispose();
            Assert.That(managed.ReleaseCount, Is.EqualTo(1));
        }

        [Test]
        public void PythonBuffer_ChunksOfContiguousData() {
            var buffer = new MemoryBuffer<int>(new int[] { 0x03020100, 0x07060504, 0x0B0A0908 });

            Assert.That(Chunks(buffer), Is.EqualTo(new[] { Data(12) }));
            Assert.That(Chunks(buffer, 12), Is.EqualTo(new[] { Data(12) }));
            Assert.That(Chunks(buffer, 11).Select(c => c.Length), Is.EqualTo(new[] { 8, 4 })); // items are not split
            Assert.That(Chunks(buffer, 5).Select(c => c.Length), Is.EqualTo(new[] { 4, 4, 4 }));
            Assert.That(Chunks(buffer, 3).Select(c => c.Length), Is.EqualTo(new[] { 3, 3, 3, 3 }));
            Assert.That(Chunks(buffer, 5).SelectMany(c => c), Is.EqualTo(Data(12)));
            Assert.That(Chunks(new MemoryBuffer<int>(Array.Empty<int>())), Is.Empty);
            Assert.Throws<ArgumentOutOfRangeException>(() => Chunks(buffer, 0));
        }

        private static IEnumerable<TestCaseData> StridedCases() {
            // item size, offset, shape, strides, number of contiguous runs
            yield return Case(1, 0, [8], [2], 8);
            yield return Case(1, 7, [8], [-1], 8);
            yield return Case(2, 0, [4], [4], 4);
            yield return Case(2, 6, [4], [-2], 4);
            yield return Case(1, 0, [8], [1], 1); // contiguous after all
            yield return Case(1, 0, [3, 4], [8, 1], 3); // rows
            yield return Case(1, 0, [3, 4], [1, 3], 12); // columns
            yield return Case(1, 16, [3, 4], [-8, 1], 3);
            yield return Case(2, 0, [2, 3, 4], [30, 8, 2], 2);
            yield return Case(2, 0, [2, 3, 2], [24, 8, 2], 6);
            yield return Case(2, 2, [2, 3, 2], [16, 4, 8], 12);
            yield return Case(1, 0, [2, 1, 4], [4, 1000, 1], 1); // stride of a dimension with only one item does not matter
            yield return Case(1, 5, [1, 1], [7, 9], 1);
            yield return Case(1, 5, [], [], 1);
            yield return Case(1, 5, [4], [0], 4); // overlapping
            yield return Case(1, 0, [3, 0], [8, 1], 0);
            yield return Case(1, 0, [0, 3], [8, 1], 0);

            static TestCaseData Case(int itemSize, int offset, int[] shape, int[] strides, int runs)
                => new TestCaseData(itemSize, offset, shape, strides, runs)
                    .SetName($"PythonBuffer_ChunksOfStridedData({itemSize}, {offset}, [{string.Join(",", shape)}], [{string.Join(",", strides)}])");
        }

        [TestCaseSource(nameof(StridedCases))]
        public void PythonBuffer_ChunksOfStridedData(int itemSize, int offset, int[] shape, int[] strides, int runs) {
            byte[] data = Data(64);
            var buffer = new StridedBuffer(data, itemSize, offset, shape.Select(x => (nint)x).ToArray(), strides.Select(x => (nint)x).ToArray());

            var expectedOffsets = new List<int> { offset };
            for (int dim = 0; dim < shape.Length; dim++) {
                expectedOffsets = expectedOffsets.SelectMany(o => Enumerable.Range(0, shape[dim]).Select(i => o + i * strides[dim])).ToList();
            }
            byte[][] items = expectedOffsets.Select(o => data.Skip(o).Take(itemSize).ToArray()).ToArray();
            byte[] expected = items.SelectMany(x => x).ToArray();

            List<byte[]> chunks = Chunks(buffer);
            Assert.That(chunks.Count, Is.EqualTo(runs));
            Assert.That(chunks.SelectMany(c => c), Is.EqualTo(expected));

            List<byte[]> itemChunks = Chunks(buffer, itemSize);
            Assert.That(itemChunks, Is.EqualTo(items));

            Assert.That(buffer.ToArray(), Is.EqualTo(expected));

            var enumerated = new List<byte[]>();
            foreach (ReadOnlySpan<byte> item in buffer.EnumerateItemData()) enumerated.Add(item.ToArray());
            Assert.That(enumerated, Is.EqualTo(items));

            var bytes = new List<byte>();
            foreach (byte b in buffer.EnumerateBytes()) bytes.Add(b);
            Assert.That(bytes, Is.EqualTo(expected));

            // an enumerator that reached the end stays there
            BufferChunkEnumerator enumerator = buffer.EnumerateChunks().GetEnumerator();
            while (enumerator.MoveNext()) { }
            Assert.That(enumerator.MoveNext(), Is.False);

            foreach (Span<byte> chunk in buffer.EnumerateWritableChunks()) chunk.Fill(0xFF);
            Assert.That(buffer.ToArray(), Is.All.EqualTo(0xFF));
            Assert.That(data.Count(b => b == 0xFF), Is.EqualTo(expected.Distinct().Count()));
        }

        [Test]
        public void MemoryView_ReleasesInvalidBuffer() {
            var buffer = new StridedBuffer(Data(8), itemSize: 1, offset: 0, shape: [5], strides: [2]);
            Assert.Throws<BufferException>(() => new MemoryView(new Exporter(buffer)));
            Assert.That(buffer.ReleaseCount, Is.EqualTo(1));

            if (IntPtr.Size == 8) {
                // products that overflow must not be mistaken for something small
                nint half = (nint)1 << 32;
                buffer = new StridedBuffer(Data(8), itemSize: 1, offset: 0, shape: [half + 1, 2], strides: [half, 1]);
                Assert.Throws<BufferException>(() => new MemoryView(new Exporter(buffer)));
                Assert.That(buffer.ReleaseCount, Is.EqualTo(1));
            }
        }
    }
}
