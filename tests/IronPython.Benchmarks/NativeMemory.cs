// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#if !NET

using System;
using System.Runtime.InteropServices;

namespace IronPython.Benchmarks;

/// <summary>
///   The members of <c>System.Runtime.InteropServices.NativeMemory</c> used here, for .NET Framework.
/// </summary>
internal static unsafe class NativeMemory {
    public static void* AllocZeroed(nuint byteCount) {
        byte* memory = (byte*)Marshal.AllocHGlobal((nint)byteCount);
        const int maxLength = 1 << 30;
        for (nuint start = 0; start < byteCount; start += maxLength) {
            new Span<byte>(memory + start, (int)Math.Min(maxLength, (ulong)(byteCount - start))).Clear();
        }
        return memory;
    }

    public static void Free(void* memory) => Marshal.FreeHGlobal((nint)memory);
}

#endif
