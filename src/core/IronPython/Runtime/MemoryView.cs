// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Linq;
using System.Numerics;

using IronPython.Runtime.Operations;
using IronPython.Runtime.Types;

namespace IronPython.Runtime {
    [PythonType("memoryview")]
    public sealed class MemoryView : ICodeFormattable, IWeakReferenceable, INativeBufferProtocol, IPythonBuffer, IPythonNativeBuffer {
        private const int MaximumDimensions = 64;
        private const string ValidCodes = "cbB?hHiIlLqQnNfdPrR";

        private readonly IBufferProtocol _exporter;
        private IPythonNativeBuffer? _buffer;   // null if disposed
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
            _buffer = @object.GetNativeBuffer(_flags);
            try {
                // doublecheck that we don't have to deal with suboffsets
                if (_buffer.SubOffsets != null)
                    throw PythonOps.NotImplementedError("memoryview: indirect buffers are not supported");

                nint memlen = _buffer.AsReadOnlyNativeSpan().Length;
                IReadOnlyList<nint>? shape = _buffer.Shape;
                IReadOnlyList<nint>? strides = _buffer.Strides;

                if (   (_buffer.ItemCount != 0 && !VerifyStructure(memlen, _buffer.ItemSize, _buffer.NumOfDims, shape, strides, _buffer.Offset))
                    || (shape == null && (_buffer.Offset != 0 || _buffer.NumBytes() != memlen))
                   ) {
                    throw PythonOps.BufferError("memoryview: invalid buffer exported from object of type {0}", PythonOps.GetPythonTypeName(@object));
                }

                _offset = _buffer.Offset;
                _isReadOnly = _buffer.IsReadOnly;
                _numDims = _buffer.NumOfDims;

                // in flags we requested format be provided, check that the exporter complied
                _format = _buffer.Format
                    ?? throw PythonOps.BufferError("memoryview: object of type {0} did not report its format", PythonOps.GetPythonTypeName(@object));

                _itemSize = _buffer.ItemSize;
                // for convenience _shape and _strides are never null, even if _numDims == 0 or _flags indicate no _shape or _strides
                _shape = shape?.ToArray() ?? (_numDims > 0 ? [_buffer.ItemCount] : []);

                if (_numDims == 0) {
                    _strides = [];
                    _isCContig = true;
                } else if (strides != null) {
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
                Debug.Assert(_numItems == 0 || VerifyStructure(memlen, _itemSize, _numDims, _numDims > 0 ? _shape : null, _numDims > 0 ? _strides : null, _offset));
            } catch {
                // do not leave the release to the finalizer, the exporter would stay locked until then
                Native.Dispose();
                throw;
            }
        }

        public MemoryView([NotNone] MemoryView @object) {
            _exporter    = @object._exporter;
            _flags       = BufferFlags.RecordsRO;
            _buffer      = _exporter.GetNativeBuffer(_flags);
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
        private static bool VerifyStructure(nint memlen, int itemsize, int ndim, IReadOnlyList<nint>? shape, IReadOnlyList<nint>? strides, nint offset) {
            // do some basic checks on shape and stride
            if (shape != null && shape.Count != ndim)
                return false;
            if (strides != null && strides.Count != ndim)
                return false;
            if (shape != null && shape.Any(v => v < 0))
                return false;

            // ----------------
            // verify_structure

            if (itemsize == 0) {
                // itemsize == 0 is not checked in verify_structure, but can cause a failure below
                // such a buffer can be built with ctypes and an empty struct
                if (offset != 0)
                    return false;
                if (memlen != 0)
                    return false;
                if (strides != null && strides.Any(v => v != 0))
                    return false;
            } else {
                if (offset % itemsize != 0)
                    return false;
                if (offset < 0 || offset + itemsize > memlen)
                    return false;
                if (strides != null && strides.Any(v => v % itemsize != 0))
                    return false;
            }

            if (ndim <= 0)
                return ndim == 0 && shape == null && strides == null;

            // ----------------
            // additional tests of shape and strides that were not in the original verify_structure
            // but which are described in other places in Python documentation about buffer protocol
            if (strides != null && shape == null)
                return false;
            if (ndim > 1 && (shape == null || shape.Count != ndim))
                return false;
            if (strides == null && offset != 0)
                return false;
            if (shape == null)
                return true;

            if (strides == null)
                return shape.Aggregate((nint)1, (num, size) => num * size) * itemsize <= memlen;
            // ----------------

            if (shape.Contains(0))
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
                    imin += strides[j] * (shape[j] - 1);
                } else {
                    imax += strides[j] * (shape[j] - 1);
                }
            }

            return 0 <= offset + imin && offset + imax + itemsize <= memlen;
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

        /// <summary>
        /// Finds the part of the underlying buffer that is used by this view.
        /// </summary>
        private void GetExtent(out nint start, out nint length) {
            if (_isCContig) {
                start = _offset;
                length = _numItems * _itemSize;
            } else if (_numItems == 0) {
                start = length = 0;
            } else {
                start = _offset;
                nint end = _offset + _itemSize;
                for (int i = 0; i < _shape.Length; i++) {
                    nint distance = _strides[i] * (_shape[i] - 1);
                    if (distance < 0) {
                        start += distance;
                    } else {
                        end += distance;
                    }
                }
                length = end - start;
            }
        }

        private nint Length => _shape.Length > 0 ? _shape[0] : 1;

        public object __len__() {
            CheckBuffer();
            return Length.ToPython();
        }

        public object obj {
            get {
                CheckBuffer();
                return _exporter;
            }
        }

        public void release(CodeContext /*!*/ context) {
            Native.Dispose();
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
                Debug.Assert(_buffer.SubOffsets == null); // TODO: implement suboffsets support
                return PythonTuple.EMPTY;
            }
        }

        // new in CPython 3.5
        public string hex() {
            CheckBuffer();

            return Bytes.ToHex(_isCContig ? Native.AsReadOnlyNativeSpan().AsReadOnlySpan() : NativeBufferExtensions.ToArray(this));
        }

        public Bytes tobytes() {
            CheckBuffer();

            if (_shape.Contains(0)) {
                return Bytes.Empty;
            }

            return Bytes.Make(NativeBufferExtensions.ToArray(this));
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

            if ((shape != null || _numDims != 1) && (_shape.Contains(0) || _strides.Contains(0))) {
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
                nint lengthGivenShape = 1;
                for (int i = 0; i < shapeAsTuple.Count; i++) {
                    newShape[i] = checked((nint)Converter.ConvertToInt64(shapeAsTuple[i]));
                    lengthGivenShape = checked(lengthGivenShape * newShape[i]);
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

        public object? this[long index] {
            get {
                CheckBuffer();
                if (_numDims == 0) {
                    throw PythonOps.TypeError("invalid indexing of 0-dim memory");
                }

                nint item = FixIndex(index, Length);
                if (_numDims > 1) {
                    throw PythonOps.NotImplementedError("multi-dimensional sub-views are not implemented");
                }

                return GetItem(GetItemOffset(item));
            }
            set {
                CheckBuffer();
                if (_isReadOnly) {
                    throw PythonOps.TypeError("cannot modify read-only memory");
                }
                if (_numDims == 0) {
                    throw PythonOps.TypeError("invalid indexing of 0-dim memory");
                }

                nint item = FixIndex(index, Length);
                if (_numDims > 1) {
                    throw PythonOps.NotImplementedError("multi-dimensional sub-views are not implemented");
                }

                SetItem(GetItemOffset(item), value);
            }
        }

        private static nint FixIndex(long index, nint length)
            => PythonOps.TryFixIndex(index, length, out long item) ? (nint)item : throw PythonOps.IndexError("index out of range: {0}", index);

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

                int newLen = PythonOps.Length(value);
                if (sliceCnt != newLen) {
                    throw PythonOps.ValueError("cannot resize memory view");
                }

                // TODO: treat value as bytes-like object, not enumerable
                // the slice selects no more items than there are values, so positions in the slice are always in the Int32 domain
                new Slice(0, newLen).DoSliceAssign((i, item) => SetItem(GetItemOffset(start + i * step), item), newLen, value);
            }
        }

        /// <summary>
        /// MemoryView slicing is somewhat different and more restricted than
        /// standard slicing.
        /// </summary>
        private static void FixSlice(Slice slice, nint len, out nint start, out nint step, out nint count) {
            if (len <= int.MaxValue) {
                // wrapped iteration is interpreted as empty slice, so its count is 0
                slice.GetIndicesAndCount((int)len, out int start32, out _, out int step32, out int count32);
                start = start32;
                step = step32;
                count = count32;
            } else {
                // Conversions go through long, because a direct cast from BigInteger to nint is limited to the Int32 domain on .NET Framework.
                long length = len;
                PythonOps.FixSlice(slice, length, out BigInteger bigStart, out BigInteger bigStop, out BigInteger bigStep);
                start = (nint)(long)bigStart;
                // no step longer than the view can select more than one item
                step = (nint)(long)BigInteger.Max(-length, BigInteger.Min(length, bigStep));
                count = (nint)PythonOps.GetSliceCount(start, (long)bigStop, step);
            }
        }

        public object? this[[NotNone] PythonTuple index] {
            get {
                CheckBuffer();
                return GetItem(GetItemOffset(index));
            }
            set {
                CheckBuffer();
                SetItem(GetItemOffset(index), value);
            }
        }

        /// <summary>
        /// Handles a multidimensional index given without parentheses, whose items are passed as separate arguments.
        /// </summary>
        public object? this[object? index0, object? index1, [NotNone] params object?[] indices] {
            get => this[PythonTuple.MakeTuple([index0, index1, .. indices])];
            set => this[PythonTuple.MakeTuple([index0, index1, .. indices])] = value;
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
                    return Native.AsReadOnlyNativeSpan().SequenceEqual(value.Native.AsReadOnlyNativeSpan());
                }

                // compare byte by byte
                using var ourBytes = new BufferBytesEnumerator(Native);
                using var theirBytes = new BufferBytesEnumerator(value.Native);
                while (ourBytes.MoveNext() && theirBytes.MoveNext()) {
                    if (ourBytes.Current != theirBytes.Current) return false;
                }

                return true;
            }

            // compare item by item
            TypecodeOps.DecomposeTypecode(value._format, out char theirByteorder, out char theirTypecode);

            using var us = new BufferEnumerator(Native, _itemSize);
            using var them = new BufferEnumerator(value.Native, value._itemSize);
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
            GetExtent(out _, out nint length);
            if (length > int.MaxValue) throw NativeBufferProtocolExtensions.BufferTooLarge(length);
            return Export(flags, throwOnError);
        }

        IPythonNativeBuffer? INativeBufferProtocol.GetNativeBuffer(BufferFlags flags, bool throwOnError)
            => Export(flags, throwOnError);

        private MemoryView? Export(BufferFlags flags, bool throwOnError) {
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

            MemoryView? ReportError(string msg) {
                if (throwOnError) {
                    throw PythonOps.BufferError(msg);
                }
                return null;
            }
        }

        #endregion

        #region IPythonNativeBuffer Members

        private IPythonNativeBuffer Native => this;

        void IDisposable.Dispose() {
            if (_buffer != null) {
                _buffer.Dispose();
                _buffer = null;
                GC.SuppressFinalize(this);
            }
        }

        object IPythonNativeBuffer.Object => _exporter;

        bool IPythonNativeBuffer.IsReadOnly => _isReadOnly;

        ReadOnlyNativeSpan<byte> IPythonNativeBuffer.AsReadOnlyNativeSpan() {
            if (_buffer == null) throw new ObjectDisposedException(nameof(MemoryView));

            GetExtent(out nint start, out nint length);
            return _buffer.AsReadOnlyNativeSpan().Slice(start, length);
        }

        NativeSpan<byte> IPythonNativeBuffer.AsNativeSpan() {
            if (_buffer == null) throw new ObjectDisposedException(nameof(MemoryView));
            if (_isReadOnly) throw new InvalidOperationException("memoryview: object is not writable");

            GetExtent(out nint start, out nint length);
            return _buffer.AsNativeSpan().Slice(start, length);
        }

        unsafe MemoryHandle IPythonNativeBuffer.Pin() {
            if (_buffer == null) throw new ObjectDisposedException(nameof(MemoryView));

            MemoryHandle handle = _buffer.Pin();
            GetExtent(out nint start, out _);
            return start == 0 ? handle : new MemoryHandle((byte*)handle.Pointer + start, pinnable: new PinnedBuffer(handle));
        }

        /// <summary>
        /// Keeps the underlying buffer pinned on behalf of a handle to a part of it.
        /// </summary>
        private sealed class PinnedBuffer(MemoryHandle handle) : IPinnable {
            private MemoryHandle _handle = handle;

            public MemoryHandle Pin(int elementIndex) => throw new NotSupportedException();
            public void Unpin() => _handle.Dispose();
        }

        nint IPythonNativeBuffer.Offset {
            get {
                if (_isCContig || _numItems == 0) return 0;

                GetExtent(out nint start, out _);
                return _offset - start;
            }
        }

        nint IPythonNativeBuffer.ItemCount
            => _numItems;

        string? IPythonNativeBuffer.Format
            => _flags.HasFlag(BufferFlags.Format) ? _format : null;

        int IPythonNativeBuffer.ItemSize
            => _itemSize;

        int IPythonNativeBuffer.NumOfDims
            => _numDims;

        IReadOnlyList<nint>? IPythonNativeBuffer.Shape
            => _numDims > 0 && _flags.HasFlag(BufferFlags.ND) ? _shape : null;

        IReadOnlyList<nint>? IPythonNativeBuffer.Strides
            => !_isCContig ? _strides : null;

        IReadOnlyList<nint>? IPythonNativeBuffer.SubOffsets
            => null; // TODO: suboffsets not supported yet

        #endregion

        #region IPythonBuffer Members

        object IPythonBuffer.Object => _exporter;

        bool IPythonBuffer.IsReadOnly => _isReadOnly;

        ReadOnlySpan<byte> IPythonBuffer.AsReadOnlySpan() => Native.AsReadOnlyNativeSpan().AsReadOnlySpan();

        Span<byte> IPythonBuffer.AsSpan() => Native.AsNativeSpan().AsSpan();

        MemoryHandle IPythonBuffer.Pin() => Native.Pin();

        int IPythonBuffer.Offset => checked((int)Native.Offset);

        int IPythonBuffer.ItemCount => checked((int)_numItems);

        string? IPythonBuffer.Format => Native.Format;

        int IPythonBuffer.ItemSize => _itemSize;

        int IPythonBuffer.NumOfDims => _numDims;

        IReadOnlyList<int>? IPythonBuffer.Shape => NativeBufferProtocolExtensions.Narrow(Native.Shape);

        IReadOnlyList<int>? IPythonBuffer.Strides => NativeBufferProtocolExtensions.Narrow(Native.Strides);

        IReadOnlyList<int>? IPythonBuffer.SubOffsets => null; // TODO: suboffsets not supported yet

        #endregion
    }
}
