// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace IronPython.Benchmarks;

/// <summary>
///   The part of the conversion of buffers to tensors that does not depend on the design variant.
/// </summary>
internal static class TensorBridge {
    /// <summary>
    ///   Creates a tensor over the memory of a buffer, given the metadata of the buffer.
    /// </summary>
    /// <exception cref="ArgumentException">
    ///   The items are not of type <typeparamref name="T"/>, or tensors do not support the layout:
    ///   negative or overlapping strides, or strides that are not a multiple of the item size.
    /// </exception>
    public static TensorSpan<T> Wrap<T>(ref byte memory, nint memoryLength, nint offset, int itemSize, nint itemCount, string? format,
            scoped ReadOnlySpan<nint> shape, scoped ReadOnlySpan<nint> byteStrides) where T : unmanaged {
        CheckItemType<T>(itemSize, format);
        if (itemCount == 0) return default;

        Span<nint> lengths = stackalloc nint[Math.Max(shape.Length, 1)];
        lengths[0] = itemCount; // a scalar, or a buffer that does not report its shape
        shape.CopyTo(lengths);

        Span<nint> strides = stackalloc nint[byteStrides.Length];
        for (int i = 0; i < strides.Length; i++) {
            if (lengths[i] == 1) continue; // tensors require 0; buffers may have any value
            (strides[i], nint remainder) = Math.DivRem(byteStrides[i], itemSize);
            if (remainder != 0) throw new ArgumentException("strides are not a multiple of the item size");
        }

        ref T first = ref Unsafe.As<byte, T>(ref Unsafe.Add(ref memory, offset));
        return TensorMarshal.CreateTensorSpan(ref first, (memoryLength - offset) / itemSize, lengths, strides, pinned: false);
    }

    /// <summary>
    ///   Creates a tensor from items already copied in the logical order.
    /// </summary>
    public static Tensor<T> Create<T>(T[] items, scoped ReadOnlySpan<nint> shape)
        => shape.IsEmpty ? Tensor.Create(items) : Tensor.Create(items, shape);

    /// <summary>
    ///   Verifies that buffer items can be used as values of type <typeparamref name="T"/>.
    /// </summary>
    /// <param name="itemSize">The size of an item in bytes.</param>
    /// <param name="format">The format of an item, or null if the buffer was requested without it.</param>
    public static void CheckItemType<T>(int itemSize, string? format) where T : unmanaged {
        bool matches = itemSize == Unsafe.SizeOf<T>();
        if (matches && format is not null) {
            string codes = default(T) switch {
                float or double or Half => "efd",
                sbyte or short or int or long or nint => "bhilqn",
                byte or ushort or uint or ulong or nuint => "BHILQNPc",
                bool => "?",
                _ => "",
            };
            matches = format.Length > 0 && codes.Contains(format[^1]) && (format.Length == 1 || (format.Length == 2 && "@=<".Contains(format[0])));
        }
        if (!matches) throw new ArgumentException($"buffer items of format '{format}' and size {itemSize} are not {typeof(T)}");
    }
}

#endif
