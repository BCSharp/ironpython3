// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using IronPython.Runtime;

namespace IronPython.Benchmarks;

/// <summary>
///   Conversion of buffers to tensors, written against the public API of the design variant.
/// </summary>
/// <remarks>
///   This file is specific to the design variant, like VariantAdapter.cs.
/// </remarks>
internal static class VariantTensors {
    /// <summary>
    ///   Read-only access to the items of the buffer as a tensor of the same shape. The buffer must outlive the tensor.
    /// </summary>
    public static ReadOnlyTensorSpan<T> AsReadOnlyTensorSpan<T>(this IPythonBuffer buffer) where T : unmanaged
        => Wrap<T>(buffer, buffer.AsReadOnlySpan(0, FirstWindowLength(buffer)));

    /// <summary>
    ///   Writable access to the items of the buffer as a tensor of the same shape. The buffer must outlive the tensor.
    /// </summary>
    public static TensorSpan<T> AsTensorSpan<T>(this IPythonBuffer buffer) where T : unmanaged
        => Wrap<T>(buffer, buffer.AsSpan(0, FirstWindowLength(buffer)));

    // The memory is one block, but a window gives access only to a part of it.
    private static int FirstWindowLength(IPythonBuffer buffer) => (int)Math.Min(buffer.MemoryLength, int.MaxValue);

    private static TensorSpan<T> Wrap<T>(IPythonBuffer buffer, ReadOnlySpan<byte> firstWindow) where T : unmanaged
        => TensorBridge.Wrap<T>(ref MemoryMarshal.GetReference(firstWindow), buffer.MemoryLength, buffer.Offset, buffer.ItemSize, buffer.ItemCount,
            buffer.Format, [.. buffer.Shape ?? []], [.. buffer.Strides ?? []]);

    /// <summary>
    ///   Copies the items of the buffer, which may have any layout, to a new tensor of the same shape.
    /// </summary>
    public static Tensor<T> ToTensor<T>(this IPythonBuffer buffer) where T : unmanaged {
        TensorBridge.CheckItemType<T>(buffer.ItemSize, buffer.Format);
        T[] items = new T[buffer.ItemCount];
        Span<T> rest = items;
        foreach (ReadOnlySpan<byte> chunk in buffer.EnumerateChunks()) {
            ReadOnlySpan<T> part = MemoryMarshal.Cast<byte, T>(chunk);
            part.CopyTo(rest);
            rest = rest.Slice(part.Length);
        }
        return TensorBridge.Create(items, [.. buffer.Shape ?? []]);
    }

    public static (long Length, float First) Wrap(IBufferProtocol obj) {
        using IPythonBuffer buffer = obj.GetBuffer(BufferFlags.FullRO);
        ReadOnlyTensorSpan<float> tensor = buffer.AsReadOnlyTensorSpan<float>();
        return (tensor.FlattenedLength, tensor.GetPinnableReference());
    }

    public static float Sum(IBufferProtocol obj) {
        using IPythonBuffer buffer = obj.GetBuffer(BufferFlags.FullRO);
        return Tensor.Sum(buffer.AsReadOnlyTensorSpan<float>());
    }

    public static Tensor<float> Copy(IBufferProtocol obj) {
        using IPythonBuffer buffer = obj.GetBuffer(BufferFlags.FullRO);
        return buffer.ToTensor<float>();
    }

    public static void Fill<T>(IBufferProtocol obj, T value) where T : unmanaged {
        using IPythonBuffer buffer = obj.GetBuffer(BufferFlags.Full);
        buffer.AsTensorSpan<T>().Fill(value);
    }

    public static (long Length, T Last) Inspect<T>(IBufferProtocol obj) where T : unmanaged {
        using IPythonBuffer buffer = obj.GetBuffer(BufferFlags.FullRO);
        ReadOnlyTensorSpan<T> tensor = buffer.AsReadOnlyTensorSpan<T>();
        return (tensor.FlattenedLength, tensor[^1]);
    }
}

#endif
