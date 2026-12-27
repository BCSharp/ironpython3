// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

using System;
using System.Runtime.InteropServices;

namespace IronPython.Benchmarks;

/// <summary>
///   Data processing that is the same for all design variants.
/// </summary>
internal static class Kernels {
    /// <summary>
    ///   Adds up the data as 64-bit words, and the remaining tail as bytes.
    /// </summary>
    /// <remarks>
    ///   The result is independent of how the data is divided into chunks, as long as the length
    ///   of every chunk but the last is a multiple of 8.
    /// </remarks>
    public static ulong Sum(ReadOnlySpan<byte> data) {
        ulong sum = 0;
        ReadOnlySpan<ulong> words = MemoryMarshal.Cast<byte, ulong>(data);
        foreach (ulong word in words) sum += word;
        foreach (byte b in data.Slice(words.Length * sizeof(ulong))) sum += b;
        return sum;
    }

    /// <summary>
    ///   Adds up the data as bytes, for data divided into arbitrarily small pieces.
    /// </summary>
    public static ulong SumBytes(ReadOnlySpan<byte> data) {
        ulong sum = 0;
        foreach (byte b in data) sum += b;
        return sum;
    }
}
