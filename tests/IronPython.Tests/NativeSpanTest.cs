// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

using System;
using System.Runtime.InteropServices;

using IronPython.Runtime;

using NUnit.Framework;

namespace IronPythonTest {
    public unsafe class NativeSpanTest {
        [Test]
        public void NativeSpan_WidensAndNarrows() {
            byte[] data = [0, 1, 2, 3, 4, 5, 6, 7];

            NativeSpan<byte> span = data;
            ReadOnlyNativeSpan<byte> readOnly = span;

            Assert.That((long)span.Length, Is.EqualTo(8));
            Assert.That(span.AsSpan() == data.AsSpan(), Is.True);
            Assert.That(readOnly.AsReadOnlySpan() == data.AsSpan(), Is.True);
            Assert.That(((Span<byte>)span).Length, Is.EqualTo(8));
            Assert.That(span.TryGetSpan(out Span<byte> regular) && regular == data.AsSpan(), Is.True);

            span[3] = 42;
            Assert.That(data[3], Is.EqualTo(42));
            Assert.That(readOnly[3], Is.EqualTo(42));
        }

        [Test]
        public void NativeSpan_Empty() {
            Assert.That(NativeSpan<byte>.Empty.IsEmpty, Is.True);
            Assert.That(new NativeSpan<byte>(default(Span<byte>)).AsSpan().IsEmpty, Is.True);
            Assert.That(((NativeSpan<byte>)(byte[])null).IsEmpty, Is.True);
            Assert.That(ReadOnlyNativeSpan<byte>.Empty.EnumerateChunks().MoveNext(), Is.False);
            fixed (byte* p = NativeSpan<byte>.Empty) {
                Assert.That(p == null, Is.True);
            }
        }

        [Test]
        public void NativeSpan_SlicesManagedMemory() {
            byte[] data = [0, 1, 2, 3, 4, 5, 6, 7];
            NativeSpan<byte> span = data;

            Assert.That(span.Slice(3).ToArray(), Is.EqualTo(new byte[] { 3, 4, 5, 6, 7 }));
            Assert.That(span.Slice(3, 2).ToArray(), Is.EqualTo(new byte[] { 3, 4 }));
            Assert.That(span.AsSpan(3, 2).ToArray(), Is.EqualTo(new byte[] { 3, 4 }));
            Assert.That(span.Slice(8).IsEmpty, Is.True);
            Assert.That(((ReadOnlyNativeSpan<byte>)span).Slice(3, 2).ToArray(), Is.EqualTo(new byte[] { 3, 4 }));
        }

        [Test]
        public void NativeSpan_ChecksBounds() {
            byte[] data = new byte[8];

            Assert.Throws<IndexOutOfRangeException>(() => { _ = ((NativeSpan<byte>)data)[8]; });
            Assert.Throws<IndexOutOfRangeException>(() => { _ = ((NativeSpan<byte>)data)[-1]; });
            Assert.Throws<ArgumentOutOfRangeException>(() => ((NativeSpan<byte>)data).Slice(9));
            Assert.Throws<ArgumentOutOfRangeException>(() => ((NativeSpan<byte>)data).Slice(-1));
            Assert.Throws<ArgumentOutOfRangeException>(() => ((NativeSpan<byte>)data).Slice(4, 5));
            Assert.Throws<ArgumentOutOfRangeException>(() => ((NativeSpan<byte>)data).Slice(4, -1));
            Assert.Throws<ArgumentOutOfRangeException>(() => ((NativeSpan<byte>)data).AsSpan(4, 5));
            Assert.Throws<ArgumentOutOfRangeException>(() => new NativeSpan<byte>(null, -1));
            Assert.Throws<ArgumentException>(() => ((NativeSpan<byte>)data).CopyTo(new byte[7]));
        }

        [Test]
        public void NativeSpan_EnumeratesChunks() {
            byte[] data = [0, 1, 2, 3, 4, 5, 6, 7];
            int count = 0;
            byte next = 0;
            foreach (ReadOnlySpan<byte> chunk in new ReadOnlyNativeSpan<byte>(data).EnumerateChunks(maxLength: 3)) {
                Assert.That(chunk.Length, Is.EqualTo(count < 2 ? 3 : 2));
                foreach (byte b in chunk) {
                    Assert.That(b, Is.EqualTo(next++));
                }
                count++;
            }
            Assert.That(count, Is.EqualTo(3));
        }

        [Test]
        public void NativeSpan_CopiesOverlapping() {
            byte[] data = [0, 1, 2, 3, 4, 5, 6, 7];
            NativeSpan<byte> span = data;
            span.Slice(0, 6).CopyTo(span.Slice(2));
            Assert.That(data, Is.EqualTo(new byte[] { 0, 1, 0, 1, 2, 3, 4, 5 }));
        }

        [Test]
        public void NativeSpan_ReinterpretsAsBytes() {
            int[] data = [1, 2, 3];
            NativeSpan<byte> bytes = NativeSpan.AsBytes(data.AsSpan());
            Assert.That((long)bytes.Length, Is.EqualTo(12));
            bytes[4] = 5;
            Assert.That(data[1], Is.EqualTo(BitConverter.IsLittleEndian ? 5 : 2 + (5 << 24)));
        }

        [Test]
        public void NativeSpan_AddressesMoreThan2GB() {
            if (IntPtr.Size < 8) Assert.Ignore("requires a 64-bit process");

            long size = int.MaxValue + (1L << 20);
            IntPtr memory = Marshal.AllocHGlobal(new IntPtr(size));
            try {
                var span = new NativeSpan<byte>((void*)memory, (nint)size);
                ReadOnlyNativeSpan<byte> readOnly = span;
                nint last = (nint)(size - 1);

                Assert.That((long)span.Length, Is.EqualTo(size));
                span[last] = 42;
                Assert.That(((byte*)memory)[last], Is.EqualTo(42));
                Assert.That(readOnly[last], Is.EqualTo(42));

                // slices that start or end above the limit, and those that are small enough again
                Assert.That(readOnly.Slice(1)[last - 1], Is.EqualTo(42));
                Assert.That(readOnly.Slice(last - 3).AsReadOnlySpan()[3], Is.EqualTo(42));
                Assert.That(readOnly.Slice(last - 3, 4).AsReadOnlySpan()[3], Is.EqualTo(42));
                Assert.That(span.AsSpan(last - 3, 4)[3], Is.EqualTo(42));

                Assert.That(span.TryGetSpan(out _), Is.False);
                Assert.That(readOnly.TryGetReadOnlySpan(out _), Is.False);

                long total = 0;
                byte lastOfChunk = 0;
                foreach (ReadOnlySpan<byte> chunk in readOnly.EnumerateChunks()) {
                    total += chunk.Length;
                    lastOfChunk = chunk[chunk.Length - 1];
                }
                Assert.That(total, Is.EqualTo(size));
                Assert.That(lastOfChunk, Is.EqualTo(42));

                Assert.Throws<OverflowException>(() => new NativeSpan<byte>((void*)memory, (nint)size).AsSpan());
                Assert.Throws<OverflowException>(() => new ReadOnlyNativeSpan<byte>((void*)memory, (nint)size).AsReadOnlySpan());
                Assert.Throws<IndexOutOfRangeException>(() => { _ = new NativeSpan<byte>((void*)memory, (nint)size)[(nint)size]; });
            } finally {
                Marshal.FreeHGlobal(memory);
            }
        }

#if NET
        [Test]
        public void NativeSpan_AddressesLargeManagedArray() {
            if (IntPtr.Size < 8) Assert.Ignore("requires a 64-bit process");

            long[] array = GC.AllocateUninitializedArray<long>((1 << 28) + 16);
            array[^1] = 0x2A;
            ReadOnlyNativeSpan<byte> bytes = NativeSpan.AsBytes<long>(array.AsSpan());
            Assert.That((long)bytes.Length, Is.EqualTo(array.LongLength * 8));
            Assert.That(MemoryMarshal.Read<long>(bytes.Slice(bytes.Length - 8).AsReadOnlySpan()), Is.EqualTo(0x2A));
        }
#endif
    }
}
