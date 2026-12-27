// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

using System;
using System.Runtime.InteropServices;

using IronPython.Runtime;

namespace IronPython.Benchmarks;

/// <summary>
///   Typical consumers of the buffer protocol, each written the way the design variant intends.
/// </summary>
/// <remarks>
/// <para>
///   This file and ThirdPartyExporter.cs are the only files in the project to be changed by a design variant.
///   The members, their signatures, and their results must stay the same.
/// </para>
/// <para>
///   The code should be what one would write in production: no caching between the calls, no unsafe shortcuts
///   that the design does not call for, and every buffer released.
/// </para>
/// </remarks>
internal static class VariantAdapter {
    public const string Name = "tensorspan";

    /// <summary>
    ///   Whether buffers over 2 GB are supported by <see cref="ReadInt32"/> and <see cref="Sum"/>.
    /// </summary>
    public const bool SupportsLarge = true;

    /// <summary>
    ///   Whether a memoryview over the whole of an object larger than 2 GB is supported.
    /// </summary>
    public const bool SupportsLargeMemoryView = true;

    private const int MaxChunkLength = 1 << 30;

    /// <summary>
    ///   Obtains a simple buffer, reads its length in bytes, and releases it.
    /// </summary>
    public static long AcquireRelease(IBufferProtocol obj) {
        using IPythonBuffer buffer = obj.GetBuffer();
        return buffer.NumBytes();
    }

    /// <summary>
    ///   Processes contiguous data in one piece: a consumer that does not care about large buffers.
    ///   It must throw if the data is larger than 2 GB.
    /// </summary>
    public static ulong SumSmall(IBufferProtocol obj) {
        using IPythonBuffer buffer = obj.GetBuffer();
        return Kernels.Sum(buffer.AsReadOnlySpan());
    }

    /// <summary>
    ///   Reads a value at the given offset: a consumer that needs random access to data of any size.
    /// </summary>
    public static int ReadInt32(IBufferProtocol obj, long offset) {
        using IPythonBuffer buffer = obj.GetBuffer();
        return MemoryMarshal.Read<int>(buffer.AsReadOnlySpan(checked((nint)offset), sizeof(int)));
    }

    /// <summary>
    ///   Processes contiguous data of any size, in as many pieces as necessary: a streaming consumer.
    /// </summary>
    public static ulong Sum(IBufferProtocol obj) {
        using IPythonBuffer buffer = obj.GetBuffer();
        nint length = buffer.MemoryLength;
        ulong sum = 0;
        for (nint offset = 0; offset < length; offset += MaxChunkLength) {
            sum += Kernels.Sum(buffer.AsReadOnlySpan(offset, (int)Math.Min(MaxChunkLength, length - offset)));
        }
        return sum;
    }

    /// <summary>
    ///   Processes data that may be not contiguous, using <see cref="Kernels.SumBytes"/> for each piece.
    /// </summary>
    public static ulong SumStrided(IBufferProtocol obj) {
        using IPythonBuffer buffer = obj.GetBuffer(BufferFlags.StridedRO);
        ulong sum = 0;
        foreach (ReadOnlySpan<byte> chunk in buffer.EnumerateChunks()) {
            sum += Kernels.SumBytes(chunk);
        }
        return sum;
    }

    /// <summary>
    ///   Overwrites contiguous writable data of any size.
    /// </summary>
    public static void Fill(IBufferProtocol obj, byte value) {
        using IPythonBuffer buffer = obj.GetBuffer(BufferFlags.Writable);
        nint length = buffer.MemoryLength;
        // Not buffer.AsTensorSpan().Fill(value), which sets the elements one by one.
        for (nint offset = 0; offset < length; offset += MaxChunkLength) {
            buffer.AsSpan(offset, (int)Math.Min(MaxChunkLength, length - offset)).Fill(value);
        }
    }
}
