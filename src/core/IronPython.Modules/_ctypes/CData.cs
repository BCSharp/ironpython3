// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

#if FEATURE_CTYPES

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

using IronPython.Runtime;
using IronPython.Runtime.Exceptions;
using IronPython.Runtime.Operations;
using IronPython.Runtime.Types;

namespace IronPython.Modules {
    /// <summary>
    /// Provides support for interop with native code from Python code.
    /// </summary>
    public static partial class CTypes {
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Security", "CA2104:DoNotDeclareReadOnlyMutableReferenceTypes")]
        public static readonly PythonType _SimpleCData = SimpleType.MakeSystemType(typeof(SimpleCData));
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Security", "CA2104:DoNotDeclareReadOnlyMutableReferenceTypes")]
        public static readonly PythonType CFuncPtr = CFuncPtrType.MakeSystemType(typeof(_CFuncPtr));
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Security", "CA2104:DoNotDeclareReadOnlyMutableReferenceTypes")]
        public static readonly PythonType Structure = StructType.MakeSystemType(typeof(_Structure));
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Security", "CA2104:DoNotDeclareReadOnlyMutableReferenceTypes")]
        public static readonly PythonType Union = UnionType.MakeSystemType(typeof(_Union));
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Security", "CA2104:DoNotDeclareReadOnlyMutableReferenceTypes")]
        public static readonly PythonType _Pointer = PointerType.MakeSystemType(typeof(Pointer));
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Security", "CA2104:DoNotDeclareReadOnlyMutableReferenceTypes")]
        public static readonly PythonType Array = ArrayType.MakeSystemType(typeof(_Array));

        /// <summary>
        /// Base class for all ctypes interop types.
        /// </summary>
        [PythonType("_CData"), PythonHidden]
        public abstract class CData : IBufferProtocol, IDisposable {
            internal MemoryHolder MemHolder {
                get => _memHolder ?? throw new InvalidOperationException($"{nameof(CData)} object not fully initialized.");
                set {
                    _memHolder?.Dispose();
                    _memHolder = value;
                }
            }
            private MemoryHolder? _memHolder;
            private bool _disposed;

            // members: __setstate__,  __reduce__ _b_needsfree_ __ctypes_from_outparam__ __hash__ _objects _b_base_ __doc__
            protected CData() { }

            // TODO: What if a user directly subclasses CData?
            [PythonHidden]
            public int Size => NativeType.Size;

            // TODO: Accesses via Ops class
            [PythonHidden]
            public IntPtr UnsafeAddress => MemHolder.UnsafeAddress;

            internal INativeType NativeType => (INativeType)DynamicHelpers.GetPythonType(this);

            public virtual object? _objects => MemHolder.Objects;

            internal void SetAddress(IntPtr address) {
                // TODO: Debug.Assert(_memHolder == null); // fails for structures
                MemHolder = new MemoryHolder(address, NativeType.Size);
            }

            internal void InitializeFromBuffer(object? data, int offset, int size) {
                var bp = data as IBufferProtocol
#if PYTHON_34
                    ?? throw PythonOps.TypeErrorForBadInstance("{0} object does not have the buffer interface", data);
#else
                    ?? throw PythonOps.TypeErrorForBytesLikeTypeMismatch(data);
#endif

                PythonBuffer buffer = bp.GetBuffer(BufferFlags.FullRO);
                if (buffer.IsReadOnly) {
                    buffer.Dispose();
                    throw PythonOps.TypeError("underlying buffer is not writable");
                }
                if (!buffer.IsCContiguous) {
                    buffer.Dispose();
                    throw PythonOps.TypeError("underlying buffer is not C contiguous");
                }

                try {
                    ValidateArraySizes(checked((int)buffer.NumBytes), offset, size);
                    MemHolder = new MemoryHolder(buffer, offset, size);
                } catch {
                    buffer.Dispose();
                    throw;
                }
                MemHolder.AddObject("ffffffff", buffer.Object);
            }

            internal void InitializeFromBufferCopy(object? data, int offset, int size) {
                var bp = data as IBufferProtocol
#if PYTHON_34
                    ?? throw PythonOps.TypeErrorForBadInstance("{0} object does not have the buffer interface", data);
#else
                    ?? throw PythonOps.TypeErrorForBytesLikeTypeMismatch(data);
#endif

                using PythonBuffer buffer = bp.GetBuffer();
                var span = buffer.AsReadOnlySpan();
                ValidateArraySizes(span.Length, offset, size);
                MemHolder = new MemoryHolder(size);
                MemHolder.WriteSpan(0, span.Slice(offset, size));
            }

            internal virtual PythonTuple GetBufferInfo()
                => PythonTuple.MakeTuple(NativeType.TypeFormat, 0, PythonTuple.EMPTY);

            [PythonHidden]
            public void Dispose() {
                if (!_disposed) {
                    _disposed = true;
                    // the holder defers freeing the memory if there are extant buffers
                    MemoryHolder? holder = Interlocked.Exchange(ref _memHolder, null);
                    holder?.Dispose();
                }
            }

            #region IBufferProtocol

            private BufferLayout? _bufferLayout;

            unsafe PythonBuffer? IBufferProtocol.GetBuffer(BufferFlags flags, bool throwOnError) {
                if (_disposed) throw new ObjectDisposedException(GetType().Name);

                MemoryHolder holder = MemHolder;
                BufferLayout layout = _bufferLayout ??= MakeBufferLayout();
                if (!flags.HasFlag(BufferFlags.ND) && holder.OwnsData && holder.Size > NativeType.Size) {
                    // memory enlarged by ctypes.resize is a part of the data, although not of the shape
                    layout = BufferLayout.Bytes;
                }

                // The holder is the owner rather than this object, because it can be replaced while there are extant buffers.
                holder.AddChild();
                PythonBuffer? buffer = null;
                try {
                    return buffer = PythonBuffer.FromPointer(this, holder.UnsafeAddress.ToPointer(), holder.Size, flags, throwOnError, layout: layout, owner: holder);
                } finally {
                    if (buffer is null) holder.ReleaseChild();
                }
            }

            private BufferLayout MakeBufferLayout() {
                IReadOnlyList<int>? dimensions = Shape;
                var shape = new nint[dimensions?.Count ?? 0];
                for (int i = 0; i < shape.Length; i++) {
                    shape[i] = dimensions![i]; // not null if shape is not empty
                }
                return new BufferLayout(NativeType.TypeFormat, ItemSize, shape);
            }

            [PythonHidden]
            public virtual int ItemCount {
                get {
                    var shape = Shape;
                    if (shape is null) return 1;
                    var count = 1;
                    foreach (var item in shape) {
                        count *= item;
                    }
                    return count;
                }
            }

            [PythonHidden]
            public virtual int ItemSize => NativeType.Size;

            [PythonHidden]
            public virtual IReadOnlyList<int>? Shape => null;

            #endregion
        }
    }
}

#endif
