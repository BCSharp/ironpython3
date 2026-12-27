// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using IronPython.Hosting;
using IronPython.Runtime;
using IronPython.Runtime.Exceptions;

using NUnit.Framework;

namespace IronPythonTest {
    public unsafe class PythonBufferTest {
        private static readonly nint MaxLength = IntPtr.Size == 8 ? unchecked((nint)long.MaxValue) : int.MaxValue;

        /// <summary>
        ///   An exporter that delegates to a factory method and counts notifications.
        /// </summary>
        private sealed class Exporter(Func<Exporter, BufferFlags, bool, PythonBuffer> factory) : IBufferProtocol, IBufferOwner {
            public int Acquired;
            public int Released;

            public PythonBuffer GetBuffer(BufferFlags flags, bool throwOnError) {
                PythonBuffer buffer = factory(this, flags, throwOnError);
                if (buffer is not null) Interlocked.Increment(ref Acquired);
                return buffer;
            }

            void IBufferOwner.ReleaseBuffer(PythonBuffer buffer) => Interlocked.Increment(ref Released);
        }

        /// <summary>
        ///   Unmanaged memory that knows how many times it is pinned.
        /// </summary>
        private sealed class NativeMemoryManager(int length) : MemoryManager<short> {
            private readonly IntPtr _pointer = Marshal.AllocHGlobal(length * sizeof(short));
            public int Pins;

            public override Span<short> GetSpan() => new((void*)_pointer, length);

            public override MemoryHandle Pin(int elementIndex = 0) {
                Pins++;
                return new MemoryHandle((short*)_pointer + elementIndex, default, this);
            }

            public override void Unpin() => Pins--;

            protected override void Dispose(bool disposing) => Marshal.FreeHGlobal(_pointer);
        }

        [OneTimeSetUp]
        public void SetUp() => Python.CreateEngine(); // slicing of a memoryview requires a Python runtime

        private static byte[] Range(int count) => Enumerable.Range(0, count).Select(i => (byte)i).ToArray();

        [Test]
        public void PythonBuffer_HonoursFlags() {
            var exporter = new Exporter((self, flags, throwOnError) => PythonBuffer.FromArray(self, new int[] { 1, 2, 3 }, flags, throwOnError, readOnly: true));

            using (PythonBuffer buffer = exporter.GetBuffer()) {
                Assert.That(buffer.Object, Is.SameAs(exporter));
                Assert.That(buffer.Format, Is.Null);
                Assert.That(buffer.ItemSize, Is.EqualTo(4));
                Assert.That((long)buffer.ItemCount, Is.EqualTo(3));
                Assert.That((long)buffer.NumBytes, Is.EqualTo(12));
                Assert.That(buffer.NumOfDims, Is.EqualTo(1));
                Assert.That(buffer.Shape.ToArray(), Is.EqualTo(new nint[] { 3 }));
                Assert.That(buffer.Strides.ToArray(), Is.EqualTo(new nint[] { 4 }));
                Assert.That((long)buffer.Offset, Is.Zero);
                Assert.That(buffer.IsCContiguous);
                Assert.That(buffer.IsReadOnly);
                Assert.Throws<InvalidOperationException>(() => buffer.AsSpan());
                Assert.Throws<InvalidOperationException>(() => buffer.AsSpan(0, 1));
                Assert.Throws<InvalidOperationException>(() => buffer.AsNativeSpan());
            }
            using (PythonBuffer buffer = exporter.GetBuffer(BufferFlags.RecordsRO)) {
                Assert.That(buffer.Format, Is.EqualTo("i"));
            }

            Assert.That(exporter.GetBuffer(BufferFlags.Writable, throwOnError: false), Is.Null);
            Assert.Throws<BufferException>(() => exporter.GetBuffer(BufferFlags.Writable));
            Assert.That(exporter.Released, Is.EqualTo(exporter.Acquired));
        }

        [Test]
        public void PythonBuffer_AccessesWideItemsAsBytes() {
            int[] array = [-1, 0x03020100, 0x07060504, 0x0B0A0908, -1];
            using PythonBuffer buffer = PythonBuffer.FromArray(this, array, 1, 3, BufferFlags.Writable, throwOnError: true);

            Assert.That(buffer.AsReadOnlySpan().ToArray(), Is.EqualTo(Range(12)));
            Assert.That(buffer.AsReadOnlyNativeSpan().ToArray(), Is.EqualTo(Range(12)));
            for (int start = 0; start <= 12; start++) {
                for (int length = 0; length <= 12 - start; length++) {
                    Assert.That(buffer.AsReadOnlySpan(start, length).ToArray(), Is.EqualTo(Range(12).Skip(start).Take(length)));
                }
            }
            Assert.Throws<ArgumentOutOfRangeException>(() => buffer.AsReadOnlySpan(-1, 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => buffer.AsReadOnlySpan(1, -1));
            Assert.Throws<ArgumentOutOfRangeException>(() => buffer.AsReadOnlySpan(12, 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => buffer.AsReadOnlySpan(MaxLength, 1));

            buffer.AsSpan(4, 4).Clear();
            Assert.That(array[2], Is.Zero);

            using MemoryHandle handle = buffer.Pin();
            Assert.That(*(int*)handle.Pointer, Is.EqualTo(0x03020100));
        }

        [Test]
        public void PythonBuffer_AccessesAnyMemory() {
            var manager = new NativeMemoryManager(4);
            new short[] { 1, 2, 3, 4 }.CopyTo(manager.GetSpan());
            Memory<short> memory = manager.Memory.Slice(1, 2);

            var exporter = new Exporter((self, flags, throwOnError) => PythonBuffer.FromMemory(self, memory, flags, throwOnError));
            PythonBuffer buffer = exporter.GetBuffer(BufferFlags.Writable);
            Assert.That(manager.Pins, Is.EqualTo(1));
            Assert.That(MemoryMarshal.Cast<byte, short>(buffer.AsReadOnlySpan()).ToArray(), Is.EqualTo(new short[] { 2, 3 }));
            buffer.Dispose();
            Assert.That(manager.Pins, Is.Zero);
            Assert.That(exporter.Released, Is.EqualTo(1));

            var readOnly = new Exporter((self, flags, throwOnError) => PythonBuffer.FromMemory(self, (ReadOnlyMemory<short>)memory, flags, throwOnError));
            Assert.That(readOnly.GetBuffer(BufferFlags.Writable, throwOnError: false), Is.Null);
            Assert.Throws<BufferException>(() => readOnly.GetBuffer(BufferFlags.Writable));
            Assert.That(manager.Pins, Is.Zero);
            Assert.That(readOnly.Released, Is.Zero);

            using PythonBuffer text = PythonBuffer.FromMemory(this, "xabcx".AsMemory(1, 3), BufferFlags.RecordsRO, throwOnError: true);
            Assert.That(text.Format, Is.EqualTo("u"));
            Assert.That(MemoryMarshal.Cast<byte, char>(text.AsReadOnlySpan()).ToString(), Is.EqualTo("abc"));

            using PythonBuffer array = PythonBuffer.FromMemory(this, Range(10).AsMemory(3, 4), BufferFlags.Writable, throwOnError: true);
            Assert.That(array.AsSpan().ToArray(), Is.EqualTo(new byte[] { 3, 4, 5, 6 }));
        }

        [Test]
        public void PythonBuffer_AddressesMoreThan2GB() {
            if (IntPtr.Size == 4) Assert.Ignore("64-bit process required");

            // the memory is not accessed, so it does not have to exist
            var pointer = (void*)0x10000;
            long size = 5_000_000_000;
            nint length = checked((nint)size);
            var exporter = new Exporter((self, flags, throwOnError) => PythonBuffer.FromPointer(self, pointer, length, flags, throwOnError));

            using (PythonBuffer buffer = exporter.GetBuffer()) {
                Assert.That((long)buffer.NumBytes, Is.EqualTo(size));
                Assert.That((long)buffer.AsReadOnlyNativeSpan().Length, Is.EqualTo(size));
                Assert.Throws<OverflowException>(() => buffer.AsReadOnlySpan());
                Assert.Throws<OverflowException>(() => buffer.AsSpan());
                Assert.Throws<OverflowException>(() => buffer.ToArray());
                Assert.Throws<ArgumentOutOfRangeException>(() => buffer.AsReadOnlySpan(length - 1, 2));
                fixed (byte* p = &MemoryMarshal.GetReference(buffer.AsReadOnlySpan(length - 1, 1))) {
                    Assert.That(p == (byte*)pointer + length - 1);
                }

                var lengths = new List<long>();
                foreach (ReadOnlySpan<byte> segment in buffer.EnumerateSegments()) lengths.Add(segment.Length);
                Assert.That(lengths.Sum(), Is.EqualTo(size));
                Assert.That(lengths, Has.Count.EqualTo(3));
            }

            // a buffer that consists of a small part of the memory is not a large one
            using (IDisposable view = new MemoryView(exporter)) {
                using IDisposable slice = (MemoryView)((MemoryView)view)[new Slice((BigInteger)3_000_000_000, (BigInteger)3_000_000_100, 10)];
                using PythonBuffer buffer = ((IBufferProtocol)slice).GetBuffer(BufferFlags.StridedRO);
                Assert.That(buffer.AsReadOnlySpan().Length, Is.EqualTo(91));
                Assert.That((long)buffer.NumBytes, Is.EqualTo(10));
            }
            Assert.That(exporter.Released, Is.EqualTo(exporter.Acquired));
        }

        [Test]
        public void PythonBuffer_CannotBeUsedAfterDispose() {
            PythonBuffer buffer = PythonBuffer.FromArray(this, Range(16), BufferFlags.Writable, throwOnError: true);
            buffer.Dispose();
            buffer.Dispose();

            Assert.Throws<ObjectDisposedException>(() => buffer.AsReadOnlySpan());
            Assert.Throws<ObjectDisposedException>(() => buffer.AsSpan());
            Assert.Throws<ObjectDisposedException>(() => buffer.AsReadOnlySpan(0, 0));
            Assert.Throws<ObjectDisposedException>(() => buffer.AsSpan(1, 2));
            Assert.Throws<ObjectDisposedException>(() => buffer.AsReadOnlyNativeSpan());
            Assert.Throws<ObjectDisposedException>(() => buffer.AsNativeSpan());
            Assert.Throws<ObjectDisposedException>(() => buffer.EnumerateSegments());
            Assert.Throws<ObjectDisposedException>(() => buffer.ToArray());
            Assert.Throws<ObjectDisposedException>(() => buffer.Pin());
            Assert.Throws<ObjectDisposedException>(() => _ = buffer.NumBytes);
        }

        [Test]
        public void PythonBuffer_IsReleasedOnce() {
            var exporter = new Exporter((self, flags, throwOnError) => PythonBuffer.FromArray(self, Range(16), flags, throwOnError));

            PythonBuffer buffer = exporter.GetBuffer();
            buffer.Dispose();
            buffer.Dispose();
            Assert.That(exporter.Released, Is.EqualTo(1));

            for (int i = 0; i < 100; i++) {
                buffer = exporter.GetBuffer();
                Parallel.For(0, 8, _ => buffer.Dispose());
            }
            Assert.That(exporter.Released, Is.EqualTo(101));
        }

        [Test]
        public void PythonBuffer_IsReleasedAfterDerivedBuffers() {
            foreach (bool sourceFirst in new[] { false, true }) {
                var exporter = new Exporter((self, flags, throwOnError) => PythonBuffer.FromArray(self, Range(16), flags, throwOnError));

                var view = new MemoryView(exporter);
                var slice = (MemoryView)view[new Slice(4, 12, 2)];
                var sliceOfSlice = (MemoryView)slice[new Slice(1, null)];
                PythonBuffer export = ((IBufferProtocol)sliceOfSlice).GetBuffer(BufferFlags.StridedRO);

                IDisposable[] all = [view, slice, sliceOfSlice, export];
                if (!sourceFirst) Array.Reverse(all);
                for (int i = 0; i < all.Length; i++) {
                    Assert.That(exporter.Released, Is.Zero);
                    if (all[all.Length - 1] == export) Assert.That(export.ToArray(), Is.EqualTo(new byte[] { 6, 8, 10 }));
                    all[i].Dispose();
                    all[i].Dispose();
                }
                Assert.That(exporter.Acquired, Is.EqualTo(1));
                Assert.That(exporter.Released, Is.EqualTo(1));
            }
        }

        [Test]
        public void PythonBuffer_ChecksLayout() {
            byte[] data = Range(24);
            PythonBuffer Create(BufferLayout layout, BufferFlags flags = BufferFlags.FullRO)
                => PythonBuffer.FromArray(this, data, flags, throwOnError: true, layout: layout);

            Assert.Throws<ArgumentException>(() => Create(new BufferLayout("h", 2, [3, 5]))); // 30 bytes
            Assert.Throws<ArgumentException>(() => Create(new BufferLayout("B", 1, [3], [12]))); // 25 bytes
            Assert.Throws<ArgumentException>(() => Create(new BufferLayout("B", 1, [3], [-12], 23))); // item before the start
            Assert.Throws<ArgumentException>(() => Create(new BufferLayout("5s", 5))); // not a multiple
            Assert.Throws<ArgumentException>(() => new BufferLayout("B", 1, [-1]));
            Assert.Throws<ArgumentException>(() => new BufferLayout("B", 1, [2, 2], [2]));
            Assert.Throws<OverflowException>(() => new BufferLayout("B", 1, [MaxLength, 2]));
            Assert.Throws<ArgumentException>(() => PythonBuffer.FromArray(this, new Guid[1], BufferFlags.Simple, throwOnError: true)); // unknown format

            using (PythonBuffer scalar = Create(new BufferLayout("q", 8, []))) {
                Assert.That(scalar.NumOfDims, Is.Zero);
                Assert.That((long)scalar.ItemCount, Is.EqualTo(1));
                Assert.That((long)scalar.NumBytes, Is.EqualTo(8));
                Assert.That(scalar.ToArray(), Is.EqualTo(Range(8)));
            }
            using (PythonBuffer empty = Create(new BufferLayout("", 0, [3]))) { // structure without fields
                Assert.That((long)empty.ItemCount, Is.EqualTo(3));
                Assert.That((long)empty.NumBytes, Is.Zero);
                Assert.That(empty.EnumerateItems().MoveNext(), Is.False);
            }

            // consumers that cannot deal with strides do not get them
            var strided = new BufferLayout("B", 1, [4], [6]);
            Assert.Throws<BufferException>(() => Create(strided, BufferFlags.Simple));
            Assert.Throws<BufferException>(() => Create(strided, BufferFlags.ContigRO));
            Assert.Throws<BufferException>(() => Create(strided, BufferFlags.CContiguous));
            Assert.Throws<BufferException>(() => Create(strided, BufferFlags.AnyContiguous));
            using (PythonBuffer buffer = Create(strided, BufferFlags.StridedRO)) {
                Assert.That(buffer.IsCContiguous, Is.False);
                Assert.That(buffer.ToArray(), Is.EqualTo(new byte[] { 0, 6, 12, 18 }));
            }
        }

        [Test]
        public void PythonBuffer_EnumeratesAnyLayout() {
            var random = new Random(1);
            for (int i = 0; i < 2000; i++) {
                // start with a contiguous array and slice it randomly along every dimension
                int numDims = random.Next(0, 5);
                int itemSize = random.Next(1, 4);
                nint[] shape = new nint[numDims], strides = new nint[numDims];
                nint total = itemSize, offset = 0;
                for (int dim = numDims - 1; dim >= 0; dim--) {
                    int length = random.Next(1, 6);
                    int step = random.Next(3) == 0 ? 2 : 1;
                    shape[dim] = random.Next(20) == 0 ? 0 : (length + step - 1) / step;
                    strides[dim] = total * step;
                    if (random.Next(3) == 0 && shape[dim] > 0) {
                        offset += strides[dim] * (shape[dim] - 1);
                        strides[dim] = -strides[dim];
                    }
                    total *= length;
                }
                byte[] data = Range((int)total);
                using PythonBuffer buffer = PythonBuffer.FromArray(this, data, BufferFlags.StridedRO, throwOnError: true, layout: new BufferLayout("x", itemSize, shape, strides, offset));

                var expected = new List<byte[]>();
                CollectItems(0, offset);
                void CollectItems(int dim, nint position) {
                    if (dim == numDims) {
                        expected.Add(data.AsSpan((int)position, itemSize).ToArray());
                        return;
                    }
                    for (nint j = 0; j < shape[dim]; j++) CollectItems(dim + 1, position + j * strides[dim]);
                }
                byte[] expectedBytes = expected.SelectMany(x => x).ToArray();

                var items = new List<byte[]>();
                foreach (ReadOnlySpan<byte> item in buffer.EnumerateItems()) items.Add(item.ToArray());
                Assert.That(items, Is.EqualTo(expected));

                var segments = new List<byte[]>();
                foreach (ReadOnlySpan<byte> segment in buffer.EnumerateSegments()) segments.Add(segment.ToArray());
                Assert.That(segments.SelectMany(x => x), Is.EqualTo(expectedBytes));
                if (buffer.IsCContiguous) Assert.That(segments, Has.Count.LessThanOrEqualTo(1));

                Assert.That(buffer.ToArray(), Is.EqualTo(expectedBytes));
                Assert.That((long)buffer.NumBytes, Is.EqualTo(expectedBytes.Length));
            }
        }
    }
}
