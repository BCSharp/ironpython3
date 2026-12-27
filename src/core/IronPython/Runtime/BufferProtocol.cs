// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

using IronPython.Runtime.Exceptions;

namespace IronPython.Runtime {
    /// <summary>
    /// Equivalent functionality of CPython's <a href="https://docs.python.org/3/c-api/buffer.html">Buffer Protocol</a>.
    /// </summary>
    public interface IBufferProtocol {
        /// <summary>
        /// Exports the object's data as a buffer.
        /// </summary>
        /// <param name="flags">
        /// Flags specifying the type of buffer the consumer is prepared to deal with.
        /// </param>
        /// <param name="throwOnError">
        /// This parameter is advisory: if true, the method may throw <c>BufferError</c> instead of returning null if the buffer type is not supported,
        /// with the exception's message providing more information.
        /// </param>
        /// <returns>
        /// An instance of <see cref="PythonBuffer"/> if the requested buffer type is supported, or null if not.
        /// </returns>
        PythonBuffer? GetBuffer(BufferFlags flags, bool throwOnError);
    }

    /// <summary>
    ///   Implemented by objects that need to know when exported memory is no longer in use.
    /// </summary>
    /// <remarks>
    ///   This is the counterpart of <c>bf_releasebuffer</c> in CPython. Usually it is implemented by the exporter itself,
    ///   to maintain a count of extant buffers.
    /// </remarks>
    /// <seealso href="https://docs.python.org/3/c-api/typeobj.html#c.PyBufferProcs.bf_releasebuffer"/>
    public interface IBufferOwner {
        /// <summary>
        ///   Called exactly once for each buffer obtained from the factory methods of <see cref="PythonBuffer"/>.
        /// </summary>
        /// <remarks>
        /// <para>
        ///   The call happens after the buffer and all buffers derived from it (e.g. held by slices of a memoryview) are disposed.
        ///   It can happen on any thread, including the finalizer thread.
        /// </para>
        /// <para>
        ///   The buffer is passed for identification only; its memory is not accessible anymore.
        /// </para>
        /// </remarks>
        void ReleaseBuffer(PythonBuffer buffer);
    }

    /// <summary>
    /// Used to specify what kind of buffer the consumer is prepared to deal with
    /// and therefore what kind of buffer the exporter is allowed to return.
    /// </summary>
    /// <seealso href="https://docs.python.org/3/c-api/buffer.html#buffer-request-types"/>
    [Flags]
    public enum BufferFlags {
        /// <summary>
        /// The buffer must be writable. The consumer cannot handle read-only buffers.
        /// </summary>
        Writable      = 0x0001,

        /// <summary>
        /// The consumer expects the item format to be reported and is prepared to deal with items that are more complex than a byte.
        /// </summary>
        /// <remarks>
        /// If format is requested, the consumer must also indicate preparedness to handle shape (<see cref="ND"/> flag set).
        /// </remarks>
        Format        = 0x0004,

        /// <summary>
        /// An N-dimensional array, 0 &lt;= N &lt;= 64. The dimensions are reported as shape.
        /// </summary>
        ND            = 0x0008,

        /// <summary>
        /// An N-dimensional array with strides, so data may not be memory contiguous.
        /// However, it will fit in a contiguous memory range. 
        /// </summary>
        Strides       = 0x0010 | ND,

        /// <summary>
        /// An N-dimensional array with strides, so it may not be memory contiguous.
        /// The last dimension is contiguous.
        /// </summary>
        CContiguous   = 0x0020 | Strides,

        /// <summary>
        /// An N-dimensional array with strides, so it may not be memory contiguous.
        /// The first dimension is contiguous.
        /// </summary>
        FContiguous   = 0x0040 | Strides,

        /// <summary>
        /// The client is prepared to deal with either <see cref="CContiguous"/> or <see cref="FContiguous"/>.
        /// </summary>
        AnyContiguous = 0x0080 | Strides,

        /// <summary>
        /// An N-dimensional array that has a complex structure, where higher dimensions
        /// may contains pointers to memory blocks holding lower dimensions.
        /// </summary>
        Indirect      = 0x0100 | Strides,

        #region Flag combinations for common requests

        /// <summary>
        /// Unformatted (i.e. byte-oriented) read-only blob with no structure.
        /// </summary>
        Simple    = 0,

        /// <summary>
        /// Contiguous writable buffer of any dimension.
        /// </summary>
        Contig    = ND | Writable,

        /// <summary>
        /// Contiguous buffer of any dimension.
        /// </summary>
        ContigRO  = ND,

        /// <summary>
        /// Writable byte buffer of any dimension, possibly non-contiguous, but with no embedded pointers.
        /// </summary>
        Strided   = Strides | Writable,

        /// <summary>
        /// Byte buffer of any dimension, possibly non-contiguous, but with no embedded pointers.
        /// </summary>
        StridedRO = Strides,

        /// <summary>
        /// Writable buffer of any dimension, possibly non-contiguous, but with no embedded pointers.
        /// Elements can be any struct type.
        /// </summary>
        Records   = Strides | Writable | Format,

        /// <summary>
        /// Buffer of any dimension, possibly non-contiguous, but with no embedded pointers.
        /// Elements can be any struct type.
        /// </summary>
        RecordsRO = Strides | Format,

        Full      = Indirect | Writable | Format,
        FullRO    = Indirect | Format,

        #endregion
    }


    public static class BufferProtocolExtensions {
        public static PythonBuffer GetBuffer(this IBufferProtocol bufferProtocol, BufferFlags flags = BufferFlags.Simple)
            => bufferProtocol.GetBuffer(flags, throwOnError: true) ?? throw new BufferException("Buffer type not supported");

        internal static PythonBuffer? GetBufferNoThrow(this IBufferProtocol bufferProtocol, BufferFlags flags = BufferFlags.Simple) {
            try {
                return bufferProtocol.GetBuffer(flags, throwOnError: false);
            } catch (BufferException) {
                return null;
            }
        }

        internal static bool TryGetBuffer(this IBufferProtocol bufferProtocol, BufferFlags flags, [NotNullWhen(true)] out PythonBuffer? buffer) {
            try {
                buffer = bufferProtocol.GetBuffer(flags, throwOnError: false);
                return buffer is not null;
            } catch (BufferException) {
                buffer = null;
                return false;
            }
        }
    }


    /// <summary>
    ///   Enumerates data of a buffer as contiguous pieces, regardless of how the data is laid out in memory.
    /// </summary>
    /// <remarks>
    ///   See <see cref="PythonBuffer.EnumerateSegments"/> and <see cref="PythonBuffer.EnumerateItems"/>.
    ///   The buffer must not be disposed during the enumeration.
    /// </remarks>
    public ref struct BufferEnumerator {
        private readonly ReadOnlyNativeSpan<byte> _memory;
        private ReadOnlySpan<byte> _current;

        // The data consists of runs, which are blocks of adjacent items. All runs have the same length.
        private readonly nint _runLength;
        private nint _runStart;         // offset of the current run
        private nint _runsLeft;         // number of runs after the current one
        private nint _bytesLeft;        // number of bytes of the current run that have not been returned yet
        private readonly int _maxLength; // a run is divided into pieces if it is longer

        // Runs are enumerated along a number of the leading dimensions. The innermost of those is handled separately,
        // so that an array of indices is not needed for buffers with a simple structure.
        private readonly nint _innerStride;
        private nint _innerLeft;        // number of runs after the current one in the innermost dimension
        private readonly BufferLayout _layout;
        private readonly nint[]? _outerIndices;

        internal BufferEnumerator(PythonBuffer buffer, bool mergeItems) {
            _memory = buffer.AsReadOnlyNativeSpan();
            _layout = buffer.Layout;

            int itemSize = _layout.ItemSize;
            nint itemCount = buffer.ItemCount;
            if (itemSize == 0 || itemCount == 0) return;

            _runLength = itemSize;
            int numDims = 0; // dimensions along which to enumerate the runs
            if (!_layout.HasShape) {
                if (mergeItems) {
                    _runLength *= itemCount;
                } else {
                    _innerStride = itemSize;
                    _innerLeft = itemCount - 1;
                }
            } else {
                nint[] shape = _layout.Shape, strides = _layout.Strides;
                numDims = shape.Length;
                if (mergeItems) {
                    while (numDims > 0 && (shape[numDims - 1] == 1 || strides[numDims - 1] == _runLength)) {
                        _runLength *= shape[--numDims];
                    }
                }
                if (numDims > 0) {
                    _innerStride = strides[numDims - 1];
                    _innerLeft = shape[numDims - 1] - 1;
                    if (numDims > 1) _outerIndices = new nint[numDims - 1];
                }
            }

            _runsLeft = itemCount / (_runLength / itemSize) - 1;
            _runStart = _layout.Offset;
            _bytesLeft = _runLength;
            _maxLength = itemSize == 1 ? NativeSpan.DefaultChunkLength : Math.Max(itemSize, NativeSpan.DefaultChunkLength / itemSize * itemSize);
        }

        public readonly BufferEnumerator GetEnumerator() => this;

        public readonly ReadOnlySpan<byte> Current => _current;

        public bool MoveNext() {
            if (_bytesLeft == 0) {
                if (_runsLeft == 0) return false;
                _runsLeft--;
                if (_innerLeft > 0) {
                    _innerLeft--;
                    _runStart += _innerStride;
                } else {
                    AdvanceOuterDimensions();
                }
                _bytesLeft = _runLength;
            }

            int length = _bytesLeft <= _maxLength ? (int)_bytesLeft : _maxLength;
            _current = _memory.AsReadOnlySpan(_runStart + _runLength - _bytesLeft, length);
            _bytesLeft -= length;
            return true;
        }

        private void AdvanceOuterDimensions() {
            Debug.Assert(_outerIndices is not null);
            nint[] shape = _layout.Shape, strides = _layout.Strides;

            int dim = _outerIndices!.Length; // more runs are left than in the innermost dimension, so there are outer ones
            _innerLeft = shape[dim] - 1;
            _runStart -= _innerStride * _innerLeft;
            while (++_outerIndices[--dim] == shape[dim]) {
                _outerIndices[dim] = 0;
                _runStart -= strides[dim] * (shape[dim] - 1);
            }
            _runStart += strides[dim];
        }
    }
}
