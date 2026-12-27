// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace IronPython.Runtime {
    /// <summary>
    ///   Describes how memory exported through the buffer protocol is divided into items.
    /// </summary>
    /// <remarks>
    /// <para>
    ///   A layout knows nothing about the memory itself. It is immutable, so an exporter can create it once
    ///   and use it for all buffers.
    /// </para>
    /// <para>
    ///   A layout without a shape describes a one-dimensional contiguous array that occupies the whole memory,
    ///   whatever the length of the memory is. This is what most exporters need.
    /// </para>
    /// </remarks>
    /// <seealso href="https://docs.python.org/3/c-api/buffer.html#numpy-style-shape-and-strides"/>
    [DebuggerDisplay("Format = {Format}, ItemSize = {ItemSize}, NumOfDims = {NumOfDims}")]
    public sealed class BufferLayout {
        private readonly nint[]? _shape;   // null if the layout applies to memory of any length
        private readonly nint[]? _strides; // null only if _shape is null

        /// <summary>
        ///   Unsigned bytes, in any number.
        /// </summary>
        public static readonly BufferLayout Bytes = new("B", 1);

        /// <summary>
        ///   Creates a layout of a one-dimensional contiguous array that occupies the whole memory.
        /// </summary>
        /// <param name="format">
        ///   Description of an item, using element codes as defined in the 'struct' module.
        /// </param>
        /// <param name="itemSize">
        ///   Size of an item in bytes. It must be positive.
        /// </param>
        public BufferLayout(string format, int itemSize) {
            if (itemSize <= 0) throw new ArgumentOutOfRangeException(nameof(itemSize));

            Format = format ?? throw new ArgumentNullException(nameof(format));
            ItemSize = itemSize;
            IsCContiguous = true;
        }

        /// <summary>
        ///   Creates a layout of an array with any number of dimensions.
        /// </summary>
        /// <param name="format">
        ///   Description of an item, using element codes as defined in the 'struct' module.
        /// </param>
        /// <param name="itemSize">
        ///   Size of an item in bytes. It can be 0, which happens for structures without fields.
        /// </param>
        /// <param name="shape">
        ///   Number of items in each dimension. An empty shape describes a scalar.
        /// </param>
        /// <param name="strides">
        ///   For each dimension, how many bytes to skip to get to the next item. Omit it for a contiguous array.
        /// </param>
        /// <param name="offset">
        ///   Offset in bytes of the first item from the start of the memory. It is not 0 if a stride is negative.
        /// </param>
        /// <exception cref="ArgumentException">
        ///   The arguments do not describe a valid array.
        /// </exception>
        /// <exception cref="OverflowException">
        ///   The array is larger than the address space.
        /// </exception>
        public BufferLayout(string format, int itemSize, ReadOnlySpan<nint> shape, ReadOnlySpan<nint> strides = default, nint offset = 0)
            : this(format, itemSize, shape.ToArray(), strides.IsEmpty ? null : strides.ToArray(), offset) { }

        // Takes ownership of the arrays.
        private BufferLayout(string format, int itemSize, nint[] shape, nint[]? strides, nint offset) {
            if (itemSize < 0) throw new ArgumentOutOfRangeException(nameof(itemSize));
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            if (strides is not null && strides.Length != shape.Length) throw new ArgumentException("Shape and strides must have the same length.", nameof(strides));

            Format = format ?? throw new ArgumentNullException(nameof(format));
            ItemSize = itemSize;

            bool isContiguous = true;
            bool isEmpty = false;
            nint count = 1;
            nint contiguousStride = itemSize;
            nint before = 0, after = 0; // how far the items extend in both directions from the first one
            if (strides is null) {
                strides = new nint[shape.Length];
                for (int i = strides.Length - 1; i >= 0; i--) {
                    strides[i] = contiguousStride;
                    contiguousStride = checked(contiguousStride * shape[i]);
                }
                contiguousStride = itemSize;
            }
            for (int i = shape.Length - 1; i >= 0; i--) {
                nint length = shape[i];
                if (length < 0) throw new ArgumentException("Dimensions must not be negative.", nameof(shape));
                if (length == 0) {
                    isEmpty = true;
                } else if (length > 1) { // otherwise the stride is not used
                    checked {
                        nint extent = strides[i] * (length - 1);
                        if (extent < 0) before -= extent; else after += extent;
                        isContiguous &= strides[i] == contiguousStride;
                        contiguousStride *= length;
                    }
                }
                count = checked(count * length);
            }

            _shape = shape;
            _strides = strides;
            ItemCount = count;
            IsCContiguous = isContiguous || isEmpty;
            if (!isEmpty) {
                if (before > offset) throw new ArgumentException("Items extend before the start of the memory.", nameof(offset));
                BlockStart = offset - before;
                BlockLength = checked(before + after + itemSize);
                Offset = before;
            }
        }

        /// <summary>
        ///   Gets the layout of a contiguous array of a primitive type, or null if the type has no format code.
        /// </summary>
        public static BufferLayout? Of<T>() where T : struct => Cache<T>.Layout;

        private static class Cache<T> where T : struct {
            public static readonly BufferLayout? Layout = GetFormat() is string format ? new BufferLayout(format, Unsafe.SizeOf<T>()) : null;

            private static string? GetFormat() {
                return Type.GetTypeCode(typeof(T)) switch {
                    TypeCode.Boolean => "?",
                    TypeCode.SByte   => "b",
                    TypeCode.Byte    => "B",
                    TypeCode.Char    => "u",
                    TypeCode.Int16   => "h",
                    TypeCode.UInt16  => "H",
                    TypeCode.Int32   => "i",
                    TypeCode.UInt32  => "I",
                    TypeCode.Int64   => "q",
                    TypeCode.UInt64  => "Q",
                    TypeCode.Single  => "f",
                    TypeCode.Double  => "d",
                    _ =>
#if NET6_0_OR_GREATER
                        typeof(T) == typeof(Half) ? "e" :
#endif
                        null,
                };
            }
        }

        /// <summary>
        ///   Description of an item, using element codes as defined in the 'struct' module.
        /// </summary>
        public string Format { get; }

        /// <summary>
        ///   Size of an item in bytes.
        /// </summary>
        public int ItemSize { get; }

        /// <summary>
        ///   Number of dimensions; 0 for scalars.
        /// </summary>
        public int NumOfDims => _shape is null ? 1 : _shape.Length;

        /// <summary>
        ///   Indicates whether the items are adjacent and in the order of a C array.
        /// </summary>
        public bool IsCContiguous { get; }

        /// <summary>
        ///   Indicates whether the items are adjacent and in the order of a Fortran array.
        /// </summary>
        public bool IsFContiguous => IsCContiguous && NumOfDims <= 1; // TODO: support for ND Fortran arrays not implemented

        /// <summary>
        ///   Indicates whether the number of items is a part of the layout, rather than given by the length of the memory.
        /// </summary>
        public bool HasShape => _shape is not null;

        internal nint[] Shape => _shape ?? throw new InvalidOperationException();

        internal nint[] Strides => _strides ?? throw new InvalidOperationException();

        // The members below are meaningful only if HasShape is true.

        internal nint ItemCount { get; }

        // The smallest block of memory with all items, relative to the memory for which the layout has been created.
        internal nint BlockStart { get; }
        internal nint BlockLength { get; }

        // Offset of the first item in the block.
        internal nint Offset { get; }

        /// <summary>
        ///   Gets the layout of a contiguous array of items like those of this one.
        /// </summary>
        internal BufferLayout Flatten(nint itemCount)
            => !HasShape ? this
                : ItemSize > 0 ? new BufferLayout(Format, ItemSize)
                : new BufferLayout(Format, ItemSize, new nint[] { itemCount }, null, 0);

        /// <summary>
        ///   Gets the same layout with an explicit shape.
        /// </summary>
        internal BufferLayout WithShape(nint itemCount)
            => HasShape ? this : new BufferLayout(Format, ItemSize, new nint[] { itemCount }, null, 0);

        /// <summary>
        ///   Selects items along the first dimension.
        /// </summary>
        /// <remarks>
        ///   The new layout is relative to the block of memory described by this one.
        /// </remarks>
        internal BufferLayout Slice(nint start, nint step, nint count) {
            nint[] shape = _shape is null ? new nint[1] : (nint[])_shape.Clone();
            nint[] strides = _strides is null ? [ItemSize] : (nint[])_strides.Clone();
            nint offset = count == 0 ? 0 : Offset + start * strides[0];

            shape[0] = count;
            if (count > 1) strides[0] *= step;

            return new BufferLayout(Format, ItemSize, shape, strides, offset);
        }
    }
}
