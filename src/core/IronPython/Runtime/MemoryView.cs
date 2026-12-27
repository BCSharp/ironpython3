// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Linq;
using System.Numerics;

using IronPython.Runtime.Operations;
using IronPython.Runtime.Types;

namespace IronPython.Runtime {
    [PythonType("memoryview")]
    public sealed class MemoryView : ICodeFormattable, IWeakReferenceable, IBufferProtocol, IDisposable {
        private const int MaximumDimensions = 64;
        private const string ValidCodes = "cbB?hHiIlLqQnNfdPrR";

        // Memory of the exporter together with its structure, which is all there is to a memoryview; null if released.
        private PythonBuffer? _buffer;

        private int? _storedHash;
        private WeakRefTracker? _tracker;

        /// <seealso href="https://docs.python.org/3/c-api/memoryview.html#c.PyMemoryView_FromObject"/>
        public MemoryView([NotNone] IBufferProtocol @object)
            // MemoryView should support all possible buffer exports (BufferFlags.FullRO)
            // but handling of suboffsets (BufferFlags.Indirect) is not implemented yet.
            // Hence the request is for BufferFlags.RecordsRO
            : this(@object.GetBuffer(BufferFlags.RecordsRO)) { }

        public MemoryView([NotNone] MemoryView @object)
            : this(@object.CheckBuffer().Share()) { }

        internal MemoryView(IBufferProtocol @object, bool readOnly) : this(@object) {
            if (readOnly && !_buffer!.IsReadOnly) {
                PythonBuffer writable = _buffer;
                _buffer = writable.Share(readOnly: true);
                writable.Dispose();
            }
        }

        // Takes ownership of the buffer.
        private MemoryView(PythonBuffer buffer) {
            _buffer = buffer;
        }

        ~MemoryView() {
            try {
                _buffer?.Dispose();
            } catch {}
        }

        private PythonBuffer CheckBuffer()
            => _buffer ?? throw PythonOps.ValueError("operation forbidden on released memoryview object");

        public object __len__() {
            PythonBuffer buffer = CheckBuffer();
            return (buffer.NumOfDims > 0 ? buffer.GetLength(0) : 1).ToPython();
        }

        public object obj {
            get {
                return CheckBuffer().Object;
            }
        }

        public void release(CodeContext /*!*/ context) {
            ((IDisposable)this).Dispose();
        }

        public object __enter__() {
            CheckBuffer();
            return this;
        }

        public void __exit__(CodeContext/*!*/ context, [NotNone] params object?[] excinfo) {
            release(context);
        }

        public bool c_contiguous {
            get {
                return CheckBuffer().IsCContiguous;
            }
        }

        public bool f_contiguous {
            get {
                return CheckBuffer().Layout.IsFContiguous;
            }
        }

        public bool contiguous {
            get {
                return c_contiguous || f_contiguous;
            }
        }

        public string format {
            get {
                return CheckBuffer().Layout.Format;
            }
        }

        public int itemsize {
            get {
                return CheckBuffer().ItemSize;
            }
        }

        public int ndim {
            get {
                return CheckBuffer().NumOfDims;
            }
        }

        public object nbytes {
            get {
                return CheckBuffer().NumBytes.ToPython();
            }
        }

        public bool @readonly {
            get {
                return CheckBuffer().IsReadOnly;
            }
        }

        public PythonTuple shape {
            get {
                return ToTuple(CheckBuffer().Shape);
            }
        }

        public PythonTuple strides {
            get {
                return ToTuple(CheckBuffer().Strides);
            }
        }

        private static PythonTuple ToTuple(ReadOnlySpan<nint> values) {
            var items = new object[values.Length];
            for (int i = 0; i < items.Length; i++) {
                items[i] = values[i].ToPython();
            }
            return PythonTuple.MakeTuple(items);
        }

        public PythonTuple suboffsets {
            get {
                CheckBuffer();
                return PythonTuple.EMPTY; // TODO: implement suboffsets support
            }
        }

        // new in CPython 3.5
        public string hex() {
            PythonBuffer buffer = CheckBuffer();
            return Bytes.ToHex(buffer.IsCContiguous ? buffer.AsReadOnlySpan() : buffer.ToArray());
        }

        public Bytes tobytes() {
            PythonBuffer buffer = CheckBuffer();
            return buffer.NumBytes == 0 ? Bytes.Empty : Bytes.Make(buffer.ToArray());
        }

        public object tolist() {
            PythonBuffer buffer = CheckBuffer();
            TypecodeOps.DecomposeTypecode(buffer.Layout.Format, out char byteorder, out char typecode);

            return subdimensionToList(buffer.Offset, dim: 0);

            object subdimensionToList(nint ofs, int dim) {
                if (dim >= buffer.NumOfDims) {
                    // extract individual element (scalar)
                    return PackBytes(typecode, buffer.AsReadOnlySpan(ofs, buffer.ItemSize));
                }

                object[] elements = new object[buffer.GetLength(dim)];
                nint stride = buffer.GetStride(dim);
                for (int i = 0; i < elements.Length; i++) {
                    elements[i] = subdimensionToList(ofs, dim + 1);
                    ofs += stride;
                }
                return PythonList.FromArrayNoCopy(elements);
            }
        }

        public MemoryView cast([NotNone] string format) {
            return cast(format, null);
        }

        public MemoryView cast([NotNone] string format, [NotNone, AllowNull]object shape) {
            PythonBuffer buffer = CheckBuffer();
            if (!buffer.IsCContiguous) {
                throw PythonOps.TypeError("memoryview: casts are restricted to C-contiguous views");
            }

            if ((shape != null || buffer.NumOfDims != 1) && buffer.NumBytes == 0) {
                throw PythonOps.TypeError("memoryview: cannot cast view with zeros in shape or strides");
            }

            PythonTuple? shapeAsTuple = null;

            if (shape != null) {
                if (!(shape is PythonList) && !(shape is PythonTuple)) {
                    throw PythonOps.TypeError("shape must be a list or a tuple");
                }

                shapeAsTuple = PythonTuple.Make(shape);
                int newNDim = shapeAsTuple.Count;

                if (newNDim > MaximumDimensions) {
                    throw PythonOps.TypeError("memoryview: number of dimensions must not exceed {0}", MaximumDimensions);
                }

                if (buffer.NumOfDims != 1 && newNDim != 1) {
                    throw PythonOps.TypeError("memoryview: cast must be 1D -> ND or ND -> 1D");
                }
            }

            if ( !TypecodeOps.TryDecomposeTypecode(format, out char byteorder, out char typecode)
              || !IsSupportedTypecode(typecode)
              || byteorder != '@'
            ) {
                throw PythonOps.ValueError(
                    "memoryview: destination format must be a native single character format prefixed with an optional '@'");
            }

            if (!TypecodeOps.IsByteCode(typecode)) {
                TypecodeOps.DecomposeTypecode(buffer.Layout.Format, out _, out char thisTypecode);
                if (!TypecodeOps.IsByteCode(thisTypecode)) {
                    throw PythonOps.TypeError("memoryview: cannot cast between two non-byte formats");
                }
            }

            int newItemsize = TypecodeOps.GetTypecodeWidth(typecode);
            if (buffer.NumBytes % newItemsize != 0) {
                throw PythonOps.TypeError("memoryview: length is not a multiple of itemsize");
            }

            if (shapeAsTuple == null) {
                return new MemoryView(buffer.Cast(new BufferLayout(format, newItemsize)));
            }

            var newShape = new nint[shapeAsTuple.Count];
            nint lengthGivenShape = 1;
            for (int i = 0; i < newShape.Length; i++) {
                newShape[i] = checked((nint)Converter.ConvertToInt64(shapeAsTuple[i]));
                if (newShape[i] <= 0) {
                    throw PythonOps.ValueError("memoryview.cast(): elements of shape must be integers > 0");
                }
                lengthGivenShape = checked(lengthGivenShape * newShape[i]);
            }

            if (lengthGivenShape != buffer.NumBytes / newItemsize) {
                throw PythonOps.TypeError("memoryview: product(shape) * itemsize != buffer size");
            }

            return new MemoryView(buffer.Cast(new BufferLayout(format, newItemsize, newShape)));
        }

        private static bool IsSupportedTypecode(char code) {
            return ValidCodes.Contains(code);
        }

        private static void UnpackBytes(char typecode, object o, Span<byte> dest) {
            if (!IsSupportedTypecode(typecode)) {
                throw PythonOps.NotImplementedError("memoryview: format {0} not supported", typecode);
            }

            // TODO: support non-native byteorder
            if (!TypecodeOps.TryGetBytes(typecode, o, dest)) {
                throw PythonOps.NotImplementedError("No conversion for type {0} to byte array", PythonOps.GetPythonTypeName(o));
            }
        }

        private static object PackBytes(char typecode, ReadOnlySpan<byte> bytes) {
            // TODO: support non-native byteorder
            if (IsSupportedTypecode(typecode) && TypecodeOps.TryGetFromBytes(typecode, bytes, out object? result))
                return result;
            else {
                throw PythonOps.NotImplementedError("memoryview: format {0} not supported", typecode);
            }
        }

        private static object GetItem(PythonBuffer buffer, nint offset) {
            TypecodeOps.DecomposeTypecode(buffer.Layout.Format, out char byteorder, out char typecode);
            object result = PackBytes(typecode, buffer.AsReadOnlySpan(offset, buffer.ItemSize));

            return PythonOps.ConvertToPythonPrimitive(result);
        }

        private static void SetItem(PythonBuffer buffer, nint offset, object? value) {
            string format = buffer.Layout.Format;
            if (value == null) {
                throw PythonOps.TypeError("memoryview: invalid type for format '{0}'", format);
            }
            TypecodeOps.DecomposeTypecode(format, out char byteorder, out char typecode);
            switch (typecode) {
                case 'd': // double
                case 'f': // float
                    if (!Converter.TryConvertToDouble(value, out double convertedValueDouble)) {
                        throw PythonOps.TypeError("memoryview: invalid type for format '{0}'", format);
                    }
                    value = convertedValueDouble;
                    break;

                case 'c': // bytechar
                    if (!(value is Bytes b)) {
                        throw PythonOps.TypeError("memoryview: invalid type for format '{0}'", format);
                    }
                    if (b.Count != 1) {
                        throw PythonOps.ValueError("memoryview: invalid value for format '{0}'", format);
                    }
                    break;

                case 'b': // signed byte
                case 'B': // unsigned byte
                case 'h': // signed short
                case 'H': // unsigned short
                case 'i': // signed int
                case 'I': // unsigned int
                case 'l': // signed long
                case 'L': // unsigned long
                case 'n': // signed index
                case 'N': // unsigned index
                case 'q': // signed long long
                case 'Q': // unsigned long long
                    if (!PythonOps.TryToIndex(value, out value)) {
                        throw PythonOps.TypeError("memoryview: invalid type for format '{0}'", format);
                    }

                    if (TypecodeOps.CausesOverflow(value, typecode)) {
                        throw PythonOps.ValueError("memoryview: invalid value for format '{0}'", format);
                    }

                    if (typecode is 'Q' or 'L' or 'N') {
                        value = Converter.ConvertToUInt64(value);
                    } else {
                        value = Converter.ConvertToInt64(value);
                    }
                    break;

                case 'P': // void pointer
                    if (!PythonOps.TryToIndex(value, out BigInteger bi)) {
                        throw PythonOps.TypeError("memoryview: invalid type for format '{0}'", format);
                    }

                    if (TypecodeOps.CausesOverflow(bi, typecode)) {
                        throw PythonOps.ValueError("memoryview: invalid value for format '{0}'", format);
                    }
                    value = bi;
                    break;

                case 'r': // .NET signed pointer
                case 'R': // .NET unsigned pointer
                    if (value is UIntPtr uptr) {
                        if (typecode == 'r') {
                            value = new IntPtr(unchecked((Int64)uptr.ToUInt64()));
                        }
                        break;
                    }

                    if (value is IntPtr iptr) {
                        if (typecode == 'R') {
                            value = new UIntPtr(unchecked((UInt64)iptr.ToInt64()));
                        }
                        break;
                    }
                    throw PythonOps.TypeError("memoryview: invalid type for format '{0}'", format);

                default:
                    break; // This could be a variety of types, let the UnpackBytes decide
            }

            UnpackBytes(typecode, value, buffer.AsSpan(offset, buffer.ItemSize));
        }

        // TODO: support indexable, BigInteger etc.
        public object? this[long index] {
            get {
                PythonBuffer buffer = CheckBuffer();
                return GetItem(buffer, GetItemOffset(buffer, index));
            }
            set {
                PythonBuffer buffer = CheckWritableBuffer();
                SetItem(buffer, GetItemOffset(buffer, index), value);
            }
        }

        private PythonBuffer CheckWritableBuffer() {
            PythonBuffer buffer = CheckBuffer();
            if (buffer.IsReadOnly) {
                throw PythonOps.TypeError("cannot modify read-only memory");
            }
            return buffer;
        }

        public void __delitem__(long index) {
            CheckWritableBuffer();
            throw PythonOps.TypeError("cannot delete memory");
        }

        public void __delitem__([NotNone] Slice slice) {
            CheckWritableBuffer();
            throw PythonOps.TypeError("cannot delete memory");
        }

        public object? this[[NotNone] Slice slice] {
            get {
                PythonBuffer buffer = CheckBuffer();
                if (buffer.NumOfDims == 0) {
                    throw PythonOps.TypeError("invalid indexing of 0-dim memory");
                }

                slice.GetIndicesAndCount(buffer.GetLength(0), out long start, out _, out long step, out long count);
                return new MemoryView(buffer.Slice((nint)start, (nint)step, (nint)count));
            }
            set {
                PythonBuffer buffer = CheckWritableBuffer();
                if (buffer.NumOfDims == 0) {
                    throw PythonOps.TypeError("invalid indexing of 0-dim memory");
                }
                if (buffer.NumOfDims != 1) {
                    throw PythonOps.NotImplementedError("memoryview assignments are restricted to ndim = 1");
                }

                slice.GetIndicesAndCount(buffer.GetLength(0), out long start, out _, out long step, out long count);

                int newLen = PythonOps.Length(value);
                if (count != newLen) {
                    throw PythonOps.ValueError("cannot resize memory view");
                }

                // TODO: treat value as bytes-like object, not enumerable
                nint offset = buffer.Offset + (nint)start * buffer.GetStride(0);
                nint stride = (nint)step * buffer.GetStride(0);
                new Slice(0, newLen).DoSliceAssign((index, item) => SetItem(buffer, offset + index * stride, item), newLen, value);
            }
        }

        public object? this[[NotNone] PythonTuple index] {
            get {
                PythonBuffer buffer = CheckBuffer();
                return GetItem(buffer, GetItemOffset(buffer, index));
            }
            set {
                PythonBuffer buffer = CheckWritableBuffer();
                SetItem(buffer, GetItemOffset(buffer, index), value);
            }
        }

        // The binder uses this overload for mv[i, j]. The overload above is used only if the tuple is explicit: mv[(i, j)].
        public object? this[object? index0, object? index1, [NotNone] params object?[] others] {
            get => this[PythonTuple.MakeTuple([index0, index1, .. others])];
            set => this[PythonTuple.MakeTuple([index0, index1, .. others])] = value;
        }

        /// <summary>
        /// Gets the offset of the item byte data
        /// from the beginning of buffer memory span,
        /// where the given tuple is the multidimensional index.
        /// </summary>
        private static nint GetItemOffset(PythonBuffer buffer, PythonTuple tuple) {
            nint flatIndex = buffer.Offset;
            int numDims = buffer.NumOfDims;
            int tupleLength = tuple.Count;
            int firstOutOfRangeIndex = -1;

            bool allInts = true;
            bool allSlices = true;

            // A few notes about the ordering of operations here:
            // 0) Before anything else, CPython handles indexing of
            //    0-dim memory as a special case, the tuple elements
            //    are not checked
            // 1) CPython checks the types of the objects in the tuple
            //    first, then the dimensions, then finally for the range.
            //    Because we do a range check while we go through the tuple,
            //    we have to remember that we had something out of range
            // 2) CPython checks for a multislice tuple, then for all ints,
            //    and throws an invalid slice key otherwise. We again try to
            //    do this in one pass, so we remember whether we've seen an int
            //    and whether we've seen a slice

            if (numDims == 0) {
                if (tupleLength != 0) {
                    throw PythonOps.TypeError("invalid indexing of 0-dim memory");
                }
                return flatIndex;
            }

            for (int i = 0; i < tupleLength; i++) {
                object? indexObject = tuple[i];
                if (Converter.TryConvertToInt64(indexObject, out long indexValue)) {
                    allSlices = false;
                    // If we have a "bad" tuple, we no longer care
                    // about the resulting flat index, but still need
                    // to check the rest of the tuple in case it has a
                    // non-int value
                    if (i >= numDims || firstOutOfRangeIndex > -1) {
                        continue;
                    }

                    nint dimensionWidth = buffer.GetLength(i);

                    // If we have an out of range exception, that will only
                    // be thrown if the tuple length is correct, so we have to
                    // defer throwing to later
                    if (!PythonOps.TryFixIndex(indexValue, dimensionWidth, out indexValue)) {
                        firstOutOfRangeIndex = i;
                        continue;
                    }

                    flatIndex += (nint)indexValue * buffer.GetStride(i);
                } else if (indexObject is Slice) {
                    allInts = false;
                } else {
                    throw PythonOps.TypeError("memoryview: invalid slice key");
                }
            }

            if (!allInts) {
                if (allSlices) {
                    throw PythonOps.NotImplementedError("multi-dimensional slicing is not implemented");
                } else {
                    throw PythonOps.TypeError("memoryview: invalid slice key");
                }
            }

            if (tupleLength < numDims) {
                throw PythonOps.NotImplementedError("sub-views are not implemented");
            }

            if (tupleLength > numDims) {
                throw PythonOps.TypeError("cannot index {0}-dimension view with {1}-element tuple", numDims, tupleLength);
            }

            if (firstOutOfRangeIndex != -1) {
                throw PythonOps.IndexError("index out of bounds on dimension {0}", firstOutOfRangeIndex + 1);
            }

            return flatIndex;
        }

        private static nint GetItemOffset(PythonBuffer buffer, long index) {
            if (buffer.NumOfDims == 0) {
                throw PythonOps.TypeError("invalid indexing of 0-dim memory");
            }
            if (!PythonOps.TryFixIndex(index, buffer.GetLength(0), out long fixedIndex)) {
                throw PythonOps.IndexError("index out of range: {0}", index);
            }
            if (buffer.NumOfDims > 1) {
                throw PythonOps.NotImplementedError("multi-dimensional sub-views are not implemented");
            }
            return buffer.Offset + (nint)fixedIndex * buffer.GetStride(0);
        }

        public int __hash__(CodeContext context) {
            if (_storedHash != null) {
                return _storedHash.Value;
            }

            PythonBuffer buffer = CheckBuffer();
            if (!buffer.IsReadOnly) {
                throw PythonOps.ValueError("cannot hash writable memoryview object");
            }

            TypecodeOps.DecomposeTypecode(buffer.Layout.Format, out _, out char typecode);
            if (!TypecodeOps.IsByteCode(typecode)) {
                throw PythonOps.ValueError("memoryview: hashing is restricted to formats 'B', 'b' or 'c'");
            }

            _storedHash = tobytes().GetHashCode();
            return _storedHash.Value;
        }

        private static bool EquivalentShape(PythonBuffer x, PythonBuffer y) {
            if (x.NumOfDims != y.NumOfDims) return false;
            for (int i = 0; i < x.NumOfDims; i++) {
                if (x.GetLength(i) != y.GetLength(i)) return false;
                if (x.GetLength(i) == 0) break;
            }
            return true;
        }

        public bool __eq__(CodeContext/*!*/ context, [NotNone] MemoryView value) {
            PythonBuffer? ours = _buffer;
            PythonBuffer? theirs = value._buffer;
            if (ours == null) return ReferenceEquals(this, value);
            if (theirs == null) return false;
            if (!EquivalentShape(ours, theirs)) return false;

            TypecodeOps.DecomposeTypecode(ours.Layout.Format, out char ourByteorder, out char ourTypecode);
            // TODO: Support non-native byteorder

            // fast tracks if item formats match
            if (ours.Layout.Format == theirs.Layout.Format && !TypecodeOps.IsFloatCode(ourTypecode)) {
                if (ReferenceEquals(this, value)) return true;

                if (ours.IsCContiguous && theirs.IsCContiguous) {
                    // compare blobs
                    return ours.AsReadOnlyNativeSpan().SequenceEqual(theirs.AsReadOnlyNativeSpan());
                }

                // compare bytes item by item
                BufferEnumerator ourBytes = ours.EnumerateItems();
                BufferEnumerator theirBytes = theirs.EnumerateItems();
                while (ourBytes.MoveNext() && theirBytes.MoveNext()) {
                    if (!ourBytes.Current.SequenceEqual(theirBytes.Current)) return false;
                }

                return true;
            }

            // compare item by item
            TypecodeOps.DecomposeTypecode(theirs.Layout.Format, out char theirByteorder, out char theirTypecode);

            BufferEnumerator us = ours.EnumerateItems();
            BufferEnumerator them = theirs.EnumerateItems();
            while (us.MoveNext() && them.MoveNext()) {
                _ = TypecodeOps.TryGetFromBytes(ourTypecode, us.Current, out object? x);
                _ = TypecodeOps.TryGetFromBytes(theirTypecode, them.Current, out object? y);

                if (!PythonOps.EqualRetBool(x, y)) return false;
            }

            return true;
        }

        public bool __eq__(CodeContext/*!*/ context, [NotNone] IBufferProtocol value) {
            using var mv = new MemoryView(value);
            return __eq__(context, mv);
        }

        [return: MaybeNotImplemented]
        public NotImplementedType __eq__(CodeContext/*!*/ context, object? value) => NotImplementedType.Value;

        public bool __ne__(CodeContext/*!*/ context, [NotNone] MemoryView value) => !__eq__(context, value);

        public bool __ne__(CodeContext/*!*/ context, [NotNone] IBufferProtocol value) => !__eq__(context, value);

        [return: MaybeNotImplemented]
        public NotImplementedType __ne__(CodeContext/*!*/ context, object? value) => NotImplementedType.Value;

        [return: MaybeNotImplemented]
        public NotImplementedType __lt__(CodeContext/*!*/ context, object? value) => NotImplementedType.Value;

        [return: MaybeNotImplemented]
        public NotImplementedType __le__(CodeContext/*!*/ context, object? value) => NotImplementedType.Value;

        [return: MaybeNotImplemented]
        public NotImplementedType __gt__(CodeContext/*!*/ context, object? value) => NotImplementedType.Value;

        [return: MaybeNotImplemented]
        public NotImplementedType __ge__(CodeContext/*!*/ context, object? value) => NotImplementedType.Value;

        #region ICodeFormattable Members

        public string __repr__(CodeContext context) {
            if (_buffer == null) {
                return String.Format("<released memory at {0}>", PythonOps.Id(this));
            }
            return String.Format("<memory at {0}>", PythonOps.Id(this));
        }

        #endregion

        #region IWeakReferenceable Members

        WeakRefTracker? IWeakReferenceable.GetWeakRef() {
            return _tracker;
        }

        bool IWeakReferenceable.SetWeakRef(WeakRefTracker value) {
            return Interlocked.CompareExchange(ref _tracker, value, null) == null;
        }

        void IWeakReferenceable.SetFinalizer(WeakRefTracker value) {
            _tracker = value;
        }

        #endregion

        #region IBufferProtocol Members

        PythonBuffer? IBufferProtocol.GetBuffer(BufferFlags flags, bool throwOnError) {
            PythonBuffer buffer = CheckBuffer();

            if (!flags.HasFlag(BufferFlags.ND) && flags.HasFlag(BufferFlags.Format)) {
                if (throwOnError) {
                    throw PythonOps.BufferError("memoryview: cannot cast to unsigned bytes if the format flag is present");
                }
                return null;
            }

            return buffer.Share(this, flags, throwOnError);
        }

        #endregion

        #region IDisposable Members

        void IDisposable.Dispose() {
            // The memory itself is released after all buffers sharing it are disposed.
            if (Interlocked.Exchange(ref _buffer, null) is PythonBuffer buffer) {
                buffer.Dispose();
                GC.SuppressFinalize(this);
            }
        }

        #endregion
    }
}
