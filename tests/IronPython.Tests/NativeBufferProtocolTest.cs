// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

using IronPython.Hosting;
using IronPython.Runtime;
using IronPython.Runtime.Exceptions;
using IronPython.Runtime.Operations;

using Microsoft.Scripting.Hosting;

using NUnit.Framework;

namespace IronPythonTest {
    /// <summary>
    ///   Tests interoperability of the original and the native buffer protocol.
    /// </summary>
    public class NativeBufferProtocolTest {
        private static readonly byte[] Data = Enumerable.Range(1, 48).Select(i => (byte)i).ToArray();

        private readonly ScriptEngine _engine = Python.CreateEngine();

        private dynamic Run(string code, object obj) {
            ScriptScope scope = _engine.CreateScope();
            scope.SetVariable("obj", obj);
            _engine.Execute(code, scope);
            return scope.GetVariable("result");
        }

        private void AssertRaises(string error, string expression, object obj) {
            object result = Run($"try:\n    {expression}\n    result = 'nothing'\nexcept Exception as e:\n    result = type(e).__name__", obj);
            Assert.That(result, Is.EqualTo(error), expression);
        }

        #region Exporters

        /// <summary>
        ///   An exporter from a library written before the native protocol existed.
        /// </summary>
        private class LegacyExporter(byte[] data, int offset = 0, int[] shape = null, int[] strides = null) : IBufferProtocol {
            public int Exports { get; private set; }
            public int ItemSize { get; set; } = 1;
            public string Format { get; set; } = "B";

            public virtual IPythonBuffer GetBuffer(BufferFlags flags, bool throwOnError) {
                Exports++;
                return new View(this, flags);
            }

            private sealed class View(LegacyExporter exporter, BufferFlags flags) : IPythonBuffer {
                private readonly byte[] _data = exporter.Data;
                private bool _disposed;

                public void Dispose() {
                    if (!_disposed) exporter.Exports--;
                    _disposed = true;
                }

                public object Object => exporter;
                public bool IsReadOnly => false;
                public ReadOnlySpan<byte> AsReadOnlySpan() => _data;
                public Span<byte> AsSpan() => _data;
                public MemoryHandle Pin() => _data.AsMemory().Pin();
                public int Offset => exporter.Offset;
                public string Format => flags.HasFlag(BufferFlags.Format) ? exporter.Format : null;
                public int ItemCount => exporter.Shape?.Aggregate(1, (x, y) => x * y) ?? _data.Length / ItemSize;
                public int ItemSize => exporter.ItemSize;
                public int NumOfDims => exporter.Shape?.Length ?? 1;
                public IReadOnlyList<int> Shape => exporter.Shape;
                public IReadOnlyList<int> Strides => exporter.Strides;
                public IReadOnlyList<int> SubOffsets => null;
            }

            private byte[] Data => data;
            private int Offset => offset;
            private int[] Shape => shape;
            private int[] Strides => strides;

            /// <summary>
            ///   The exported data in the logical order, computed in the most straightforward way.
            /// </summary>
            public byte[] GetExpectedBytes() {
                var result = new List<byte>();
                Visit(offset, 0);
                return result.ToArray();

                void Visit(int position, int dim) {
                    if (dim == shape.Length) {
                        result.AddRange(data.Skip(position).Take(ItemSize));
                    } else {
                        for (int i = 0; i < shape[dim]; i++) Visit(position + i * strides[dim], dim + 1);
                    }
                }
            }
        }

        /// <summary>
        ///   An exporter that pretends to have data of any length. Data past the first 16 bytes must not be accessed.
        /// </summary>
        private sealed unsafe class LargeExporter(nint length, bool dual) : INativeBufferProtocol, IDisposable {
            private readonly IntPtr _pointer = Marshal.AllocHGlobal(16);

            public int Exports { get; private set; }

            public void Dispose() => Marshal.FreeHGlobal(_pointer);

            public IPythonNativeBuffer GetNativeBuffer(BufferFlags flags, bool throwOnError) {
                Exports++;
                var view = new View(this, flags);
                return dual ? view : new NativeOnlyView(view);
            }

            public IPythonBuffer GetBuffer(BufferFlags flags, bool throwOnError)
                => GetNativeBuffer(flags, throwOnError).AsPythonBuffer();

            private nint ItemCount => length;

            private sealed class View(LargeExporter exporter, BufferFlags flags) : ContiguousBuffer(flags) {
                public override void Dispose() {
                    if (TryMarkDisposed()) exporter.Exports--;
                }

                public override object Object => exporter;
                public override bool IsReadOnly => false;
                public override nint ItemCount => exporter.ItemCount;
                public override ReadOnlyNativeSpan<byte> AsReadOnlyNativeSpan() => AsNativeSpan();
                public override NativeSpan<byte> AsNativeSpan() {
                    ThrowIfDisposed();
                    return new((void*)exporter._pointer, ItemCount);
                }
                public override MemoryHandle Pin() => new((void*)exporter._pointer);
            }

            private sealed class NativeOnlyView(IPythonNativeBuffer view) : IPythonNativeBuffer {
                public void Dispose() => view.Dispose();
                public object Object => view.Object;
                public bool IsReadOnly => view.IsReadOnly;
                public ReadOnlyNativeSpan<byte> AsReadOnlyNativeSpan() => view.AsReadOnlyNativeSpan();
                public NativeSpan<byte> AsNativeSpan() => view.AsNativeSpan();
                public MemoryHandle Pin() => view.Pin();
                public nint Offset => 0;
                public string Format => view.Format;
                public nint ItemCount => view.ItemCount;
                public int ItemSize => 1;
                public int NumOfDims => 1;
                public IReadOnlyList<nint> Shape => [ItemCount];
                public IReadOnlyList<nint> Strides => null;
                public IReadOnlyList<nint> SubOffsets => null;
            }
        }

        #endregion

        #region Exporters of the original protocol

        [Test]
        public void BufferProtocol_LegacyExporterIsAcceptedByAllConsumers() {
            var data = (byte[])Data.Clone();
            var obj = new LegacyExporter(data);
            var bytes = new Bytes(data);

            using (new MemoryView(obj)) Assert.That(obj.Exports, Is.EqualTo(1));
            foreach (string expression in new[] {
                "bytes(x)",
                "bytes(bytearray(x))",
                "bytes(memoryview(x)[::-3])",
                "memoryview(x)[1:].tolist()",
                "memoryview(x) == bytes(range(1, 49))",
                "__import__('_struct').unpack_from('<IH', x, 9)",
                "list(__import__('_struct').iter_unpack('8s', memoryview(x)[:]))",
                "__import__('binascii').crc32(x)",
                "__import__('_md5').md5(x).hexdigest()",
                "__import__('_sha3').sha3_256(x).hexdigest()",
            }) {
                Assert.That((object)Run($"x = obj; result = repr({expression})", obj),
                    Is.EqualTo((object)Run($"x = obj; result = repr({expression})", bytes)), expression);
            }

            Run("import _struct; _struct.pack_into('BB', obj, 46, 98, 99); result = None", obj);
            Assert.That(data.Skip(46), Is.EqualTo(new byte[] { 98, 99 }));
        }

        [Test]
        public void BufferProtocol_LegacyExporterIsReleased() {
            var obj = new LegacyExporter(Data);

            Run(@"
import _struct, binascii, _md5
bytes(obj); bytearray(obj)
binascii.crc32(obj)
_md5.md5(obj)
_struct.unpack_from('8s', obj, 40)
_struct.pack_into('B', obj, 0, 1)
with memoryview(obj) as m:
    m == obj
    with m[2:] as m2:
        pass
try:
    _struct.iter_unpack('5s', obj)
except _struct.error:
    pass
result = None
", obj);
            Assert.That(obj.Exports, Is.Zero);
        }

        [Test]
        public void BufferProtocol_LegacyExporterIsWrittenToFile() {
            string path = Path.GetTempFileName();
            try {
                string code = $"import _io\nwith _io.FileIO({_engine.Operations.Format(path)}, 'wb') as f: result = f.write(obj) == 48";
                Assert.That(Run(code, new LegacyExporter(Data)), Is.True);
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(Data));
            } finally {
                File.Delete(path);
            }
        }

        private static IEnumerable<TestCaseData> StridedLayouts() {
            // itemSize, offset, shape, strides
            yield return new TestCaseData(1, 0, new[] { 48 }, new[] { 1 });
            yield return new TestCaseData(1, 0, new[] { 16 }, new[] { 3 });
            yield return new TestCaseData(1, 47, new[] { 48 }, new[] { -1 });
            yield return new TestCaseData(2, 0, new[] { 24 }, new[] { 2 });
            yield return new TestCaseData(2, 44, new[] { 12 }, new[] { -4 });
            yield return new TestCaseData(1, 8, new[] { 3, 8 }, new[] { 16, 1 });
            yield return new TestCaseData(1, 40, new[] { 6, 8 }, new[] { -8, 1 });
            yield return new TestCaseData(2, 0, new[] { 4, 6 }, new[] { 2, 8 }); // Fortran order
            yield return new TestCaseData(4, 0, new[] { 2, 3, 2 }, new[] { 24, 8, 4 }); // C order
            yield return new TestCaseData(1, 2, new[] { 2, 3, 2, 2 }, new[] { 24, 8, 4, 1 });
            yield return new TestCaseData(1, 45, new[] { 2, 3, 2, 2 }, new[] { -24, -8, 2, -1 });
            yield return new TestCaseData(2, 0, new[] { 3, 1, 4 }, new[] { 16, 48, 2 });
            yield return new TestCaseData(1, 0, new[] { 1, 1 }, new[] { 48, 7 });
            yield return new TestCaseData(1, 0, new[] { 3, 0, 2 }, new[] { 16, 2, 1 });
        }

        [TestCaseSource(nameof(StridedLayouts))]
        public void BufferProtocol_EnumeratesStridedData(int itemSize, int offset, int[] shape, int[] strides) {
            var obj = new LegacyExporter(Data, offset, shape, strides) { ItemSize = itemSize, Format = itemSize switch { 1 => "B", 2 => "H", _ => "I" } };
            byte[] expected = obj.GetExpectedBytes();

            using (IPythonBuffer buffer = obj.GetBuffer(BufferFlags.RecordsRO)) {
                Assert.That(buffer.ToArray(), Is.EqualTo(expected));

                var copy = new byte[expected.Length];
                buffer.CopyTo(copy);
                Assert.That(copy, Is.EqualTo(expected));

                var bytes = new List<byte>();
                foreach (byte b in buffer.EnumerateBytes()) bytes.Add(b);
                Assert.That(bytes, Is.EqualTo(expected));

                bytes.Clear();
                foreach (ReadOnlySpan<byte> item in buffer.EnumerateItemData()) {
                    Assert.That(item.Length, Is.EqualTo(itemSize));
                    bytes.AddRange(item.ToArray());
                }
                Assert.That(bytes, Is.EqualTo(expected));
            }

            using (IPythonNativeBuffer buffer = obj.GetNativeBuffer(BufferFlags.RecordsRO)) {
                Assert.That((long)buffer.NumBytes(), Is.EqualTo(expected.Length));
                foreach (int maxLength in new[] { NativeSpan.DefaultChunkLength, 5 }) {
                    var bytes = new List<byte>();
                    foreach (ReadOnlySpan<byte> chunk in buffer.EnumerateChunks(maxLength)) {
                        Assert.That(chunk.Length, Is.InRange(1, maxLength));
                        bytes.AddRange(chunk.ToArray());
                    }
                    Assert.That(bytes, Is.EqualTo(expected));
                }
            }

            if (expected.Length > 0) { // memoryview cannot be created over data with zeros in shape and offsets like those
                var view = new MemoryView(obj);
                Assert.That(view.tobytes(), Is.EqualTo(new Bytes(expected)));
                // a buffer exported by memoryview covers only the data of the view
                using IPythonBuffer buffer = ((IBufferProtocol)view).GetBuffer(BufferFlags.RecordsRO);
                Assert.That(buffer.ToArray(), Is.EqualTo(expected));
                Assert.That(buffer.AsReadOnlySpan().Length, Is.LessThanOrEqualTo(Data.Length));
            }
        }

        [Test]
        public void BufferProtocol_MergesContiguousDimensions() {
            // 4 rows of 2 x 3 contiguous items, followed by gaps
            var obj = new LegacyExporter(Data, 0, [4, 2, 3], [12, 3, 1]);
            using IPythonNativeBuffer buffer = obj.GetNativeBuffer(BufferFlags.StridedRO);

            var lengths = new List<int>();
            foreach (ReadOnlySpan<byte> chunk in buffer.EnumerateChunks()) lengths.Add(chunk.Length);
            Assert.That(lengths, Is.EqualTo(new[] { 6, 6, 6, 6 }));
        }

        [Test]
        public void BufferProtocol_InvalidBufferIsReleased() {
            var noFormat = new LegacyExporter(Data) { Format = null };
            Assert.Throws<BufferException>(() => new MemoryView(noFormat));
            Assert.That(noFormat.Exports, Is.Zero);

            var badStructure = new LegacyExporter(Data, 0, [100], [1]);
            Assert.Throws<BufferException>(() => new MemoryView(badStructure));
            Assert.That(badStructure.Exports, Is.Zero);
        }

        #endregion

        #region Exporters of the native protocol

        [TestCase(true)]
        [TestCase(false)]
        public void BufferProtocol_NativeExporterServesLegacyConsumers(bool dual) {
            using var obj = new LargeExporter(16, dual);
            using (IPythonNativeBuffer buffer = obj.GetNativeBuffer(BufferFlags.Writable)) {
                Data.AsSpan(0, 16).CopyTo(buffer.AsNativeSpan().AsSpan());
            }

            using (IPythonBuffer buffer = ((IBufferProtocol)obj).GetBuffer(BufferFlags.FullRO)) {
                Assert.That(obj.Exports, Is.EqualTo(1));
                Assert.That(buffer.NumBytes(), Is.EqualTo(16));
                Assert.That(buffer.ToArray(), Is.EqualTo(Data.Take(16)));
                Assert.That(buffer.Object, Is.SameAs(obj));
                Assert.That(buffer.Format, Is.EqualTo("B"));
                Assert.That(buffer.Shape, dual ? Is.Null : Is.EqualTo(new[] { 16 }));
                Assert.That(buffer.Strides, Is.Null);
            }
            Assert.That(new Bytes(obj), Is.EqualTo(new Bytes(Data.Take(16).ToArray())));
            Assert.That(obj.Exports, Is.Zero);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void BufferProtocol_LargeBufferIsRefusedToLegacyConsumers(bool dual) {
            if (IntPtr.Size == 4) Assert.Ignore("requires a 64-bit process");
            long length = 3_000_000_000;
            using var obj = new LargeExporter((nint)length, dual);

            Assert.Throws<OverflowException>(() => ((IBufferProtocol)obj).GetBuffer());
            Assert.Throws<OverflowException>(() => ((IBufferProtocol)obj).GetBuffer(BufferFlags.Simple, throwOnError: false));
            Assert.That(obj.Exports, Is.Zero);

            // some of these consumers interpret absence of a buffer as TypeError
            foreach (string consumer in new[] { "bytes(obj)", "bytearray(obj)", "int(obj)", "float(obj)", "b'' + obj", "bytearray() + obj",
                "__import__('binascii').a2b_hex(obj)", "memoryview(obj).tobytes()", "bytes(memoryview(obj)[::2])" }) {
                AssertRaises("OverflowError", consumer, obj);
            }

            Assert.That(Run("m = memoryview(obj); result = (len(m), m.nbytes, m.shape, m[::2].strides, m.cast('d').nbytes) == (3*10**9, 3*10**9, (3*10**9,), (2,), 3*10**9) and type(len(m)) is int", obj), Is.True);
        }

        [Test]
        public void BufferProtocol_MemoryViewAsBuffer() {
            // MemoryView implements both kinds of buffers, which must not make existing code ambiguous
            using var view = new MemoryView(new Bytes(Data));
            Assert.That(view.NumBytes(), Is.EqualTo(48));
            Assert.That(view.IsCContiguous(), Is.True);
            Assert.That(view.ToArray(), Is.EqualTo(Data));
            var copy = new byte[48];
            view.CopyTo(copy);
            Assert.That(copy, Is.EqualTo(Data));
            int sum = 0;
            foreach (byte b in view.EnumerateBytes()) sum += b;
            foreach (ReadOnlySpan<byte> item in view.EnumerateItemData()) sum -= item[0];
            Assert.That(sum, Is.Zero);
            using IPythonBuffer buffer = view.GetBuffer();
            using IPythonNativeBuffer native = view.GetNativeBuffer();
            Assert.That((long)native.NumBytes(), Is.EqualTo(buffer.NumBytes()));
        }

        [Test]
        public unsafe void BufferProtocol_PinnedSliceOfMemoryView() {
            var obj = new LegacyExporter(Data);
            using var view = new MemoryView(obj);
            using var slice = (MemoryView)view[new Slice(5, 20)];

            using (MemoryHandle handle = ((IPythonBuffer)slice).Pin()) {
                Assert.That(*(byte*)handle.Pointer, Is.EqualTo(6));
            }

            using var reversed = (MemoryView)view[new Slice(20, 5, -5)];
            using (MemoryHandle handle = ((IPythonNativeBuffer)reversed).Pin()) {
                Assert.That(((byte*)handle.Pointer)[(long)((IPythonNativeBuffer)reversed).Offset], Is.EqualTo(21));
            }
        }

        [Test]
        public void BufferProtocol_MemoryViewIndexing() {
            Assert.That(Run(@"
m = memoryview(obj).cast('B', [6, 8])
b = bytearray(16)
v = memoryview(b)
v[::-4] = b'abcd'
v[1:4] = v[0:3]
result = (m[1, 2], m[(1, 2)], m[-1, -1], bytes(b)) == (11, 11, 48, b'\0\0\0\0\0\0\0c\0\0\0b\0\0\0a')
", new LegacyExporter(Data)), Is.True);
        }

        [Test]
        public void BufferProtocol_LargeItemsOfMemory() {
            // more bytes than items, exported through the native protocol without a copy
            var memory = new Memory<double>([1.0, 2.0, 42.0]);
            var obj = new MemoryBufferProtocolWrapper<double>(memory);
            using IPythonNativeBuffer buffer = obj.GetNativeBuffer(BufferFlags.Records);
            Assert.That((long)buffer.NumBytes(), Is.EqualTo(24));
            Assert.That(buffer.Format, Is.EqualTo("d"));
            Assert.That(MemoryMarshal.Read<double>(buffer.AsReadOnlyNativeSpan().AsReadOnlySpan(16, 8)), Is.EqualTo(42.0));
            buffer.AsNativeSpan().Slice(0, 8).Fill(0);
            Assert.That(memory.Span[0], Is.Zero);
        }

        #endregion
    }
}
