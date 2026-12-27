// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Linq;
using System.Numerics;

using IronPython.Runtime.Operations;
using IronPython.Runtime.Types;

namespace IronPython.Runtime {
    [PythonType("memoryview")]
    public sealed class MemoryView : ICodeFormattable, IWeakReferenceable, IBufferProtocol, IPythonBuffer {
        private const int MaximumDimensions = 64;
        private const string ValidCodes = "cbB?hHiIlLqQnNfdPrR";

        private readonly IBufferProtocol _exporter;
        private IPythonBuffer? _buffer;   // null if disposed
        // TODO: rename _offset to _startOffset
        private readonly BufferFlags _flags;
        private readonly nint _offset;   // in bytes
        private readonly bool _isReadOnly;
        private readonly int _numDims;

        private readonly string _format;
        private readonly int _itemSize;
        private readonly nint[] _shape;    // always in items
        private readonly nint[] _strides;  // always in bytes

        private int? _storedHash;
        private WeakRefTracker? _tracker;

        // Fields below are computed based on readonly fields above
        private readonly nint _numItems;  // product(shape); 1 for scalars
        private readonly bool _isCContig;
        private readonly bool _isFContig;

        /// <seealso href="https://docs.python.org/3/c-api/memoryview.html#c.PyMemoryView_FromObject"/>
        public MemoryView([NotNone] IBufferProtocol @object) {
            _exporter = @object;

            // MemoryView should support all possible buffer exports (BufferFlags.FullRO)
            // but handling of suboffsets (BufferFlags.Indirect) is not implemented yet.
            // Hence the request is for BufferFlags.RecordsRO
            _flags = BufferFlags.RecordsRO;
            _buffer = @object.GetBuffer(_flags);
            try {
                // doublecheck that we don't have to deal with suboffsets
                if (!_buffer.SubOffsets.IsEmpty)
                    throw PythonOps.NotImplementedError("memoryview: indirect buffers are not supported");

                nint memlen = _buffer.AsReadOnlyNativeSpan().Length;
                ReadOnlySpan<nint> shape = _buffer.Shape;
                ReadOnlySpan<nint> strides = _buffer.Strides;

                if (   (_buffer.ItemCount != 0 && !VerifyStructure(memlen, _buffer.ItemSize, _buffer.NumOfDims, shape, strides, _buffer.Offset))
                    || (shape.IsEmpty && (_buffer.Offset != 0 || _buffer.NumBytes() != memlen))
                   ) {
                    throw PythonOps.BufferError("memoryview: invalid buffer exported from object of type {0}", PythonOps.GetPythonTypeName(@object));
                }

                _offset = _buffer.Offset;
                _isReadOnly = _buffer.IsReadOnly;
                _numDims = _buffer.NumOfDims;

                // in flags we requested format be provided, check that the exporter complied
                if (_buffer.Format == null)
                    throw PythonOps.BufferError("memoryview: object of type {0} did not report its format", PythonOps.GetPythonTypeName(@object));
                _format = _buffer.Format;

                _itemSize = _buffer.ItemSize;
                // for convenience _shape and _strides are never null, even if _numDims == 0 or _flags indicate no _shape or _strides
                _shape = !shape.IsEmpty ? shape.ToArray() : _numDims > 0 ? [_buffer.ItemCount] : [];

                if (_numDims == 0) {
                    _strides = [];
                    _isCContig = true;
                } else if (!strides.IsEmpty) {
                    _strides = strides.ToArray();
                    _isCContig = true;
                    nint curStride = _itemSize;
                    for (int i = _strides.Length - 1; i >= 0 && _isCContig; i--) {
                        _isCContig &= _strides[i] == curStride;
                        curStride *= _shape[i];
                    }
                } else {
                    _strides = GetContiguousStrides(_shape, _itemSize);
                    _isCContig = true;
                }

                // invariants
                _numItems = _buffer.ItemCount;
                _isFContig = _isCContig && _numDims <= 1;  // TODO: support for ND Fortran arrays not implemented

                // sanity check
                Debug.Assert(_numItems == 0 || VerifyStructure(memlen, _itemSize, _numDims, _shape, _strides, _offset));
            } catch {
                // do not leave the exporter locked
                _buffer.Dispose();
                _buffer = null;
                throw;
            }
        }

        public MemoryView([NotNone] MemoryView @object) {
            _exporter    = @object._exporter;
            _flags       = BufferFlags.RecordsRO;
            _buffer      = _exporter.GetBuffer(_flags);
            _offset      = @object._offset;
            _isReadOnly  = @object._isReadOnly;
            _numDims     = @object._numDims;
            _format      = @object._format;
            _itemSize    = @object._itemSize;
            _shape       = @object._shape;
            _strides     = @object._strides;
            _isCContig   = @object._isCContig;
            _isFContig   = @object._isFContig;
            _numItems    = @object._numItems;
        }

        internal MemoryView(IBufferProtocol @object, bool readOnly) : this(@object) {
            _isReadOnly = _isReadOnly || readOnly;
        }

        internal MemoryView(MemoryView mv, bool readOnly) : this(mv) {
            _isReadOnly = _isReadOnly || readOnly;
        }

        private MemoryView(MemoryView mv, nint newStart, nint newStep, nint newLen) : this(mv) {
            Debug.Assert(_numDims > 0);
            Debug.Assert(newLen <= _shape[0]);

            var oldLen = _shape[0];
            var newShape = (nint[])_shape.Clone();
            newShape[0] = newLen;
            _shape = newShape;

            _offset += newStart * _strides[0];

            if (newLen > 1) {
                var newStrides = (nint[])_strides.Clone();
                newStrides[0] *= newStep;
                _strides = newStrides;
            }

            if (oldLen != 0) _numItems /= oldLen;
            _numItems *= newLen;
            _isCContig = _isCContig && newStep == 1;
            _isFContig = _isCContig && _numDims <= 1;  // TODO: support for ND Fortran arrays not implemented
        }

        private MemoryView(MemoryView mv, string newFormat, int newItemSize, nint[] newShape) : this(mv) {
            // arguments already checked for consistency

            // reformat
            _format = newFormat;

            _numItems *= _itemSize;
            _numItems /= newItemSize;

            _itemSize = newItemSize;

            // reshape
            _shape = newShape;
            _numDims = _shape.Length;
            _strides = GetContiguousStrides(_shape, _itemSize);
        }

        private MemoryView(MemoryView @object, BufferFlags flags) : this(@object) {
            // flags already checked for consistency with the underlying buffer
            _flags = flags;

            if (!_flags.HasFlag(BufferFlags.ND)) {
                // flatten
                _numDims = 1;
                _shape = [_numItems];
                _isCContig = _isFContig = true;
            }
        }

        ~MemoryView() {
            try {
                if (_buffer != null) {
                    _buffer.Dispose();
                }
            } catch {}
        }

        [MemberNotNull(nameof(_buffer))]
        private void CheckBuffer() {
            if (_buffer == null) throw PythonOps.ValueError("operation forbidden on released memoryview object");
        }

        /// <summary>
        /// Verify that the parameters represent a valid buffer within
        /// the bounds of the allocated memory and conforms to the buffer protocol rules.
        /// </summary>
        /// <seealso href="https://docs.python.org/3/c-api/buffer.html#numpy-style-shape-and-strides"/>
        private static bool VerifyStructure(nint memlen, int itemsize, int ndim, ReadOnlySpan<nint> shape, ReadOnlySpan<nint> strides, nint offset) {
            // do some basic checks on shape and stride
            if (!shape.IsEmpty && shape.Length != ndim)
                return false;
            if (!strides.IsEmpty && strides.Length != ndim)
                return false;
            foreach (nint v in shape) {
                if (v < 0) return false;
            }

            // ----------------
            // verify_structure

            if (itemsize == 0) {
                // itemsize == 0 is not checked in verify_structure, but can cause a failure below
                // such a buffer can be built with ctypes and an empty struct
                if (offset != 0)
                    return false;
                if (memlen != 0)
                    return false;
                foreach (nint v in strides) {
                    if (v != 0) return false;
                }
            } else {
                if (offset % itemsize != 0)
                    return false;
                if (offset < 0 || offset > memlen - itemsize)
                    return false;
                foreach (nint v in strides) {
                    if (v % itemsize != 0) return false;
                }
            }

            if (ndim <= 0)
                return ndim == 0 && shape.IsEmpty && strides.IsEmpty;

            // ----------------
            // additional tests of shape and strides that were not in the original verify_structure
            // but which are described in other places in Python documentation about buffer protocol
            if (!strides.IsEmpty && shape.IsEmpty)
                return false;
            if (ndim > 1 && shape.IsEmpty)
                return false;
            if (strides.IsEmpty && offset != 0)
                return false;
            if (shape.IsEmpty)
                return true;

            if (strides.IsEmpty) {
                nint size = itemsize;
                foreach (nint v in shape) {
                    size = checked(size * v);
                }
                return size <= memlen;
            }
            // ----------------

            if (HasZero(shape))
                return true;

            /*
            imin = sum(strides[j] * (shape[j] - 1) for j in range(ndim)
                       if strides[j] <= 0)
            imax = sum(strides[j] * (shape[j] - 1) for j in range(ndim)
                        if strides[j] > 0)
            */
            nint imin = 0, imax = 0;
            for (int j = 0; j < ndim; j++) {
                if (strides[j] <= 0) {
                    imin = checked(imin + strides[j] * (shape[j] - 1));
                } else {
                    imax = checked(imax + strides[j] * (shape[j] - 1));
                }
            }

            return 0 <= offset + imin && imax <= memlen - itemsize - offset;
        }

        private static bool HasZero(ReadOnlySpan<nint> values) {
            foreach (nint v in values) {
                if (v == 0) return true;
            }
            return false;
        }

        private static nint[] GetContiguousStrides(nint[] shape, int itemSize) {
            var strides = new nint[shape.Length];
            if (strides.Length > 0) {
                strides[strides.Length - 1] = itemSize;
                for (int i = strides.Length - 1; i > 0; i--) {
                    strides[i - 1] = shape[i] * strides[i];
                }
            }
            return strides;
        }

        public object __len__() {
            CheckBuffer();
            return Length.ToPython();
        }

        // of the first dimension
        private nint Length => _shape.Length > 0 ? _shape[0] : 1;

        public object obj {
            get {
                CheckBuffer();
                return _exporter;
            }
        }

        public void release(CodeContext /*!*/ context) {
            ((IPythonBuffer)this).Dispose();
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
                CheckBuffer();
                return _isCContig;
            }
        }

        public bool f_contiguous {
            get {
                CheckBuffer();
                return _isFContig;
            }
        }

        public bool contiguous {
            get {
                CheckBuffer();
                return _isCContig || _isFContig;
            }
        }

        public string format {
            get {
                CheckBuffer();
                return _format;
            }
        }

        public int itemsize {
            get {
                CheckBuffer();
                return _itemSize;
            }
        }

        public int ndim {
            get {
                CheckBuffer();
                return _numDims;
            }
        }

        public object nbytes {
            get {
                CheckBuffer();
                return (_itemSize * _numItems).ToPython();
            }
        }

        public bool @readonly {
            get {
                CheckBuffer();
                return _isReadOnly;
            }
        }

        public PythonTuple shape {
            get {
                CheckBuffer();
                return ToPythonTuple(_shape);
            }
        }

        public PythonTuple strides {
            get {
                CheckBuffer();
                return ToPythonTuple(_strides);
            }
        }

        private static PythonTuple ToPythonTuple(nint[] values) {
            var items = new object[values.Length];
            for (int i = 0; i < items.Length; i++) {
                items[i] = values[i].ToPython();
            }
            return PythonTuple.MakeTuple(items);
        }

        public PythonTuple suboffsets {
            get {
                CheckBuffer();
                Debug.Assert(_buffer.SubOffsets.IsEmpty); // TODO: implement suboffsets support
                return PythonTuple.EMPTY;
            }
        }

        // new in CPython 3.5
        public string hex() {
            CheckBuffer();

            if (_isCContig) {
                return Bytes.ToHex(this.AsReadOnlySpan());
            }
            else {
                var builder = new System.Text.StringBuilder(checked(this.NumBytesAsInt32() * 2));
                foreach (ReadOnlySpan<byte> chunk in this.EnumerateChunks()) {
                    foreach (byte b in chunk) {
                        builder.Append(ToAscii(b >> 4));
                        builder.Append(ToAscii(b & 0xf));
                    }
                }
                return builder.ToString();
            }

            static char ToAscii(int b) {
                return (char)(b < 10 ? '0' + b : 'a' + (b - 10));
            }
        }

        public Bytes tobytes() {
            CheckBuffer();

            return _numItems == 0 ? Bytes.Empty : Bytes.Make(this.ToArray());
        }

        public object tolist() {
            CheckBuffer();
            TypecodeOps.DecomposeTypecode(_format, out char byteorder, out char typecode);

            return subdimensionToList(_buffer.AsReadOnlyNativeSpan(), _offset, dim: 0);

            object subdimensionToList(ReadOnlyNativeSpan<byte> source, nint ofs, int dim) {
                if (dim >= _shape.Length) {
                    // extract individual element (scalar)
                    return PackBytes(typecode, source.AsReadOnlySpan(ofs, _itemSize));
                }

                object[] elements = new object[checked((int)_shape[dim])];
                for (int i = 0; i < elements.Length; i++) {
                    elements[i] = subdimensionToList(source, ofs, dim + 1);
                    ofs += _strides[dim];
                }
                return PythonList.FromArrayNoCopy(elements);
            }
        }

        public MemoryView cast([NotNone] string format) {
            return cast(format, null);
        }

        public MemoryView cast([NotNone] string format, [NotNone, AllowNull]object shape) {
            if (!_isCContig) {
                throw PythonOps.TypeError("memoryview: casts are restricted to C-contiguous views");
            }

            if ((shape != null || _numDims != 1) && (HasZero(_shape) || HasZero(_strides))) {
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

                if (_numDims != 1 && newNDim != 1) {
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
                TypecodeOps.DecomposeTypecode(_format, out _, out char thisTypecode);
                if (!TypecodeOps.IsByteCode(thisTypecode)) {
                    throw PythonOps.TypeError("memoryview: cannot cast between two non-byte formats");
                }
            }

            int newItemsize = TypecodeOps.GetTypecodeWidth(typecode);
            if ((_numItems * _itemSize) % newItemsize != 0) {
                throw PythonOps.TypeError("memoryview: length is not a multiple of itemsize");
            }

            nint newLength = _numItems * _itemSize / newItemsize;
            nint[] newShape;
            if (shapeAsTuple != null) {
                newShape = new nint[shapeAsTuple.Count];
                BigInteger lengthGivenShape = BigInteger.One;  // may exceed any native size
                for (int i = 0; i < shapeAsTuple.Count; i++) {
                    newShape[i] = checked((nint)Converter.ConvertToInt64(shapeAsTuple[i]));
                    lengthGivenShape *= newShape[i];
                }

                if (lengthGivenShape != newLength) {
                    throw PythonOps.TypeError("memoryview: product(shape) * itemsize != buffer size");
                }
            } else {
                newShape = [newLength];
            }

            return new MemoryView(this, format, newItemsize, newShape);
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

        private object GetItem(nint offset) {
            TypecodeOps.DecomposeTypecode(_format, out char byteorder, out char typecode);
            object result = PackBytes(typecode, _buffer!.AsReadOnlyNativeSpan().AsReadOnlySpan(offset, _itemSize));

            return PythonOps.ConvertToPythonPrimitive(result);
        }

        private void SetItem(nint offset, object? value) {
            if (value == null) {
                throw PythonOps.TypeError("memoryview: invalid type for format '{0}'", _format);
            }
            TypecodeOps.DecomposeTypecode(_format, out char byteorder, out char typecode);
            switch (typecode) {
                case 'd': // double
                case 'f': // float
                    if (!Converter.TryConvertToDouble(value, out double convertedValueDouble)) {
                        throw PythonOps.TypeError("memoryview: invalid type for format '{0}'", _format);
                    }
                    value = convertedValueDouble;
                    break;

                case 'c': // bytechar
                    if (!(value is Bytes b)) {
                        throw PythonOps.TypeError("memoryview: invalid type for format '{0}'", _format);
                    }
                    if (b.Count != 1) {
                        throw PythonOps.ValueError("memoryview: invalid value for format '{0}'", _format);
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
                        throw PythonOps.TypeError("memoryview: invalid type for format '{0}'", _format);
                    }

                    if (TypecodeOps.CausesOverflow(value, typecode)) {
                        throw PythonOps.ValueError("memoryview: invalid value for format '{0}'", _format);
                    }

                    if (typecode is 'Q' or 'L' or 'N') {
                        value = Converter.ConvertToUInt64(value);
                    } else {
                        value = Converter.ConvertToInt64(value);
                    }
                    break;

                case 'P': // void pointer
                    if (!PythonOps.TryToIndex(value, out BigInteger bi)) {
                        throw PythonOps.TypeError("memoryview: invalid type for format '{0}'", _format);
                    }

                    if (TypecodeOps.CausesOverflow(bi, typecode)) {
                        throw PythonOps.ValueError("memoryview: invalid value for format '{0}'", _format);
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
                    throw PythonOps.TypeError("memoryview: invalid type for format '{0}'", _format);

                default:
                    break; // This could be a variety of types, let the UnpackBytes decide
            }

            UnpackBytes(typecode, value, _buffer!.AsNativeSpan().AsSpan(offset, _itemSize));
        }

        // TODO: support indexable, BigInteger etc.
        public object? this[long index] {
            get {
                CheckBuffer();
                if (_numDims == 0) {
                    throw PythonOps.TypeError("invalid indexing of 0-dim memory");
                }

                index = PythonOps.FixIndex(index, Length);
                if (_numDims > 1) {
                    throw PythonOps.NotImplementedError("multi-dimensional sub-views are not implemented");
                }

                return GetItem(GetItemOffset((nint)index));
            }
            set {
                CheckBuffer();
                if (_isReadOnly) {
                    throw PythonOps.TypeError("cannot modify read-only memory");
                }
                if (_numDims == 0) {
                    throw PythonOps.TypeError("invalid indexing of 0-dim memory");
                }

                index = PythonOps.FixIndex(index, Length);
                if (_numDims > 1) {
                    throw PythonOps.NotImplementedError("multi-dimensional sub-views are not implemented");
                }

                SetItem(GetItemOffset((nint)index), value);
            }
        }

        public void __delitem__(long index) {
            CheckBuffer();
            if (_isReadOnly) {
                throw PythonOps.TypeError("cannot modify read-only memory");
            }
            throw PythonOps.TypeError("cannot delete memory");
        }

        public void __delitem__([NotNone] Slice slice) {
            CheckBuffer();
            if (_isReadOnly) {
                throw PythonOps.TypeError("cannot modify read-only memory");
            }
            throw PythonOps.TypeError("cannot delete memory");
        }

        public object? this[[NotNone] Slice slice] {
            get {
                CheckBuffer();
                if (_numDims == 0) {
                    throw PythonOps.TypeError("invalid indexing of 0-dim memory");
                }

                FixSlice(slice, Length, out nint start, out nint step, out nint count);

                return new MemoryView(this, start, step, count);
            }
            set {
                CheckBuffer();
                if (_isReadOnly) {
                    throw PythonOps.TypeError("cannot modify read-only memory");
                }
                if (_numDims == 0) {
                    throw PythonOps.TypeError("invalid indexing of 0-dim memory");
                }
                if (_numDims != 1) {
                    throw PythonOps.NotImplementedError("memoryview assignments are restricted to ndim = 1");
                }

                FixSlice(slice, Length, out nint start, out nint step, out nint sliceCnt);

                BigInteger newLen = PythonOps.Length(value, out int len, out BigInteger bigLen) ? len : bigLen;
                if (sliceCnt != newLen) {
                    throw PythonOps.ValueError("cannot resize memory view");
                }

                if (step == 1 && value is IBufferProtocol exporter && TryCopyFrom(exporter, start, sliceCnt)) return;

                AssignItems(start, step, checked((int)sliceCnt), value);
            }
        }

        private void AssignItems(nint start, nint step, int count, object? value) {
            // TODO: treat value as bytes-like object, not enumerable
            new Slice(0, null).DoSliceAssign((index, item) => SetItem(GetItemOffset(start + index * step), item), count, value);
        }

        /// <summary>
        /// Assigns contiguous data of the same type and size as a slice of a one-dimensional view.
        /// </summary>
        private bool TryCopyFrom(IBufferProtocol exporter, nint start, nint count) {
            if (!_isCContig) return false;

            using IPythonBuffer? source = exporter.GetBufferNoThrow(BufferFlags.ND | BufferFlags.Format);
            if (source is null || source.Format != _format || source.ItemSize != _itemSize || source.NumOfDims != 1) return false;

            ReadOnlyNativeSpan<byte> data = source.AsReadOnlyNativeSpan();
            if (data.Length != count * _itemSize) return false;

            data.CopyTo(_buffer!.AsNativeSpan().Slice(GetItemOffset(start), data.Length));
            return true;
        }

        /// <summary>
        /// Converts slice indices to values within the bounds of the view.
        /// </summary>
        private static void FixSlice(Slice slice, nint len, out nint start, out nint step, out nint count) {
            PythonOps.FixSlice(len, ToSliceIndex(slice.start), ToSliceIndex(slice.stop), ToSliceIndex(slice.step),
                out long lstart, out _, out long lstep, out long lcount);

            start = (nint)lstart;
            step = (nint)lstep;
            count = (nint)lcount;
        }

        private static long? ToSliceIndex(object? value) {
            switch (value) {
                case null: return null;
                case int i: return i;
            }

            if (!PythonOps.TryToIndex(value, out BigInteger index))
                throw PythonOps.TypeError("expected integer value, got {0}", PythonOps.GetPythonTypeName(value));

            // values that are too large are as good as infinite
            return index > long.MaxValue ? long.MaxValue : index < long.MinValue ? long.MinValue : (long)index;
        }

        public object? this[[NotNone] PythonTuple index] {
            get {
                CheckBuffer();
                return GetItem(GetItemOffset(index));
            }
            set {
                CheckBuffer();
                if (_isReadOnly) {
                    throw PythonOps.TypeError("cannot modify read-only memory");
                }
                SetItem(GetItemOffset(index), value);
            }
        }

        // Expression view[i, j] is bound to an indexer of two parameters rather than to the one that accepts a tuple.
        public object? this[object? index0, object? index1, [NotNone] params object?[] more] {
            get => this[PythonTuple.MakeTuple([index0, index1, .. more])];
            set => this[PythonTuple.MakeTuple([index0, index1, .. more])] = value;
        }

        /// <summary>
        /// Gets the offset of the item byte data
        /// from the beginning of buffer memory span,
        /// where the given tuple is the multidimensional index.
        /// </summary>
        private nint GetItemOffset(PythonTuple tuple) {
            nint flatIndex = _offset;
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

            if (_numDims == 0) {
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
                    if (i >= _numDims || firstOutOfRangeIndex > -1) {
                        continue;
                    }

                    nint dimensionWidth = _shape[i];

                    // If we have an out of range exception, that will only
                    // be thrown if the tuple length is correct, so we have to
                    // defer throwing to later
                    if (!PythonOps.TryFixIndex(indexValue, dimensionWidth, out indexValue)) {
                        firstOutOfRangeIndex = i;
                        continue;
                    }

                    flatIndex += (nint)indexValue * _strides[i];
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

            if (tupleLength < _numDims) {
                throw PythonOps.NotImplementedError("sub-views are not implemented");
            }

            if (tupleLength > _numDims) {
                throw PythonOps.TypeError("cannot index {0}-dimension view with {1}-element tuple", _numDims, tupleLength);
            }

            if (firstOutOfRangeIndex != -1) {
                throw PythonOps.IndexError("index out of bounds on dimension {0}", firstOutOfRangeIndex + 1);
            }

            return flatIndex;
        }

        private nint GetItemOffset(nint index) {
            Debug.Assert(_numDims == 1);
            return _offset + index * _strides[0];
        }

        public int __hash__(CodeContext context) {
            if (_storedHash != null) {
                return _storedHash.Value;
            }

            CheckBuffer();
            if (!_isReadOnly) {
                throw PythonOps.ValueError("cannot hash writable memoryview object");
            }

            TypecodeOps.DecomposeTypecode(_format, out _, out char typecode);
            if (!TypecodeOps.IsByteCode(typecode)) {
                throw PythonOps.ValueError("memoryview: hashing is restricted to formats 'B', 'b' or 'c'");
            }

            _storedHash = tobytes().GetHashCode();
            return _storedHash.Value;
        }

        private bool EquivalentShape(MemoryView mv) {
            if (_numDims != mv._numDims) return false;
            for (int i = 0; i < _numDims; i++) {
                if (_shape[i] != mv._shape[i]) return false;
                if (_shape[i] == 0) break;
            }
            return true;
        }

        public bool __eq__(CodeContext/*!*/ context, [NotNone] MemoryView value) {
            if (_buffer == null) return ReferenceEquals(this, value);
            if (value._buffer == null) return false;
            if (!EquivalentShape(value)) return false;

            TypecodeOps.DecomposeTypecode(_format, out char ourByteorder, out char ourTypecode);
            // TODO: Support non-native byteorder

            // fast tracks if item formats match
            if (_format == value._format && !TypecodeOps.IsFloatCode(ourTypecode)) {
                if (ReferenceEquals(this, value)) return true;

                if (_isCContig && value._isCContig) {
                    // compare blobs
                    return ((IPythonBuffer)this).AsReadOnlyNativeSpan().SequenceEqual(((IPythonBuffer)value).AsReadOnlyNativeSpan());
                }

                // compare piece by piece; the total length is the same, but the pieces can be of different lengths
                BufferChunkEnumerator ourChunks = this.EnumerateChunks();
                BufferChunkEnumerator theirChunks = value.EnumerateChunks();
                ReadOnlySpan<byte> ours = default, theirs = default;
                while (true) {
                    if (ours.IsEmpty) {
                        if (!ourChunks.MoveNext()) return true;
                        ours = ourChunks.Current;
                    }
                    if (theirs.IsEmpty) {
                        if (!theirChunks.MoveNext()) return true;
                        theirs = theirChunks.Current;
                    }
                    int length = Math.Min(ours.Length, theirs.Length);
                    if (!ours.Slice(0, length).SequenceEqual(theirs.Slice(0, length))) return false;
                    ours = ours.Slice(length);
                    theirs = theirs.Slice(length);
                }
            }

            // compare item by item
            TypecodeOps.DecomposeTypecode(value._format, out char theirByteorder, out char theirTypecode);

            BufferEnumerator us = this.EnumerateItemData();
            BufferEnumerator them = value.EnumerateItemData();
            while (us.MoveNext() && them.MoveNext()) {
                _ = TypecodeOps.TryGetFromBytes(ourTypecode, us.Current, out object? x);
                _ = TypecodeOps.TryGetFromBytes(theirTypecode, them.Current, out object? y);

                if (!PythonOps.EqualRetBool(x, y)) return false;
            }

            return true;
        }

        public bool __eq__(CodeContext/*!*/ context, [NotNone] IBufferProtocol value) {
            using var view = new MemoryView(value);
            return __eq__(context, view);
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

        IPythonBuffer? IBufferProtocol.GetBuffer(BufferFlags flags, bool throwOnError) {
            CheckBuffer();

            if (flags.HasFlag(BufferFlags.Writable) && _isReadOnly)
                return ReportError("memoryview: underlying buffer is not writable");

            if (flags.HasFlag(BufferFlags.CContiguous) && !_isCContig)
                return ReportError("memoryview: underlying buffer is not C-contiguous");

            if (flags.HasFlag(BufferFlags.FContiguous) && !_isFContig)
                return ReportError("memoryview: underlying buffer is not Fortran contiguous");

            if (flags.HasFlag(BufferFlags.AnyContiguous) && !_isCContig && !_isFContig)
                return ReportError("memoryview: underlying buffer is not contiguous");

            // TODO: Support for suboffsets
            //if (!flags.HasFlag(!BufferFlags.Indirect) && _suboffsets != null)
            //    return ReportError("memoryview: underlying buffer requires suboffsets");

            if (!flags.HasFlag(BufferFlags.Strides) && !_isCContig)
                return ReportError("memoryview: underlying buffer is not C-contiguous");

            if (!flags.HasFlag(BufferFlags.ND) && flags.HasFlag(BufferFlags.Format))
                return ReportError("memoryview: cannot cast to unsigned bytes if the format flag is present");

            return new MemoryView(this, flags);

            IPythonBuffer? ReportError(string msg) {
                if (throwOnError) {
                    throw PythonOps.BufferError(msg);
                }
                return null;
            }
        }

        #endregion

        #region IPythonBuffer Members

        void IDisposable.Dispose() {
            if (_buffer != null) {
                _buffer.Dispose();
                _buffer = null;
                GC.SuppressFinalize(this);
            }
        }

        object IPythonBuffer.Object => _exporter;

        bool IPythonBuffer.IsReadOnly => _isReadOnly;

        ReadOnlyNativeSpan<byte> IPythonBuffer.AsReadOnlyNativeSpan() {
            if (_buffer == null) throw new ObjectDisposedException(nameof(MemoryView));

            if (_isCContig) {
                return _buffer.AsReadOnlyNativeSpan().Slice(_offset, _numItems * _itemSize);
            } else {
                return _buffer.AsReadOnlyNativeSpan();
            }
        }

        NativeSpan<byte> IPythonBuffer.AsNativeSpan() {
            if (_buffer == null) throw new ObjectDisposedException(nameof(MemoryView));
            if (_isReadOnly) throw new InvalidOperationException("memoryview: object is not writable");

            if (_isCContig) {
                return _buffer.AsNativeSpan().Slice(_offset, _numItems * _itemSize);
            } else {
                return _buffer.AsNativeSpan();
            }
        }

        MemoryHandle IPythonBuffer.Pin()
            => _buffer?.Pin() ?? throw new ObjectDisposedException(nameof(MemoryView));

        nint IPythonBuffer.Offset
            => _isCContig ? 0 : _offset;

        nint IPythonBuffer.ItemCount
            => _numItems;

        string? IPythonBuffer.Format
            => _flags.HasFlag(BufferFlags.Format) ? _format : null;

        int IPythonBuffer.ItemSize
            => _itemSize;

        int IPythonBuffer.NumOfDims
            => _numDims;

        ReadOnlySpan<nint> IPythonBuffer.Shape
            => _flags.HasFlag(BufferFlags.ND) ? _shape : default;

        ReadOnlySpan<nint> IPythonBuffer.Strides
            => !_isCContig ? _strides : default;

        ReadOnlySpan<nint> IPythonBuffer.SubOffsets
            => default; // TODO: suboffsets not supported yet

        #endregion
    }
}
