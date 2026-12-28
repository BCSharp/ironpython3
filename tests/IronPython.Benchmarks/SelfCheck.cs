// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

using System;
#if NET
using System.Numerics.Tensors;
#endif
using System.Runtime.InteropServices;

using IronPython.Runtime;

namespace IronPython.Benchmarks;

/// <summary>
///   Verifies that <see cref="VariantAdapter"/> and <see cref="NativeBlock"/> compute correct results,
///   so that all design variants are known to do the same work.
/// </summary>
internal static class SelfCheck {
    private const string ExpectedVariant = "BUFFER_PROTOCOL_VARIANT";
    private static int _failures;

    /// <summary>
    ///   Tells the benchmark processes, which are started from this one, what design variant they have to contain.
    /// </summary>
    public static void AnnounceVariant() => Environment.SetEnvironmentVariable(ExpectedVariant, VariantAdapter.Name);

    /// <summary>
    ///   Verifies that this benchmark process contains the announced design variant.
    /// </summary>
    /// <remarks>
    ///   BenchmarkDotNet builds the project that it finds in the current directory. If started from a wrong worktree,
    ///   it would silently measure another variant.
    /// </remarks>
    public static void VerifyVariant() {
        if (Environment.GetEnvironmentVariable(ExpectedVariant) is string expected && expected != VariantAdapter.Name) {
            throw new InvalidOperationException($"Variant {VariantAdapter.Name} would be measured instead of {expected}. Run the benchmarks from the root of the worktree.");
        }
    }

    public static int Run() {
        Console.WriteLine($"Design variant: {VariantAdapter.Name}, {RuntimeInformation.FrameworkDescription}, {IntPtr.Size * 8}-bit");

        byte[] data = new byte[1024];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)i;

        foreach (string name in new[] { "bytes16", "bytes1K", "bytearray16", "memoryview16" }) {
            ReadOnlySpan<byte> expected = data.AsSpan(0, name.EndsWith("1K", StringComparison.Ordinal) ? 1024 : 16);
            IBufferProtocol obj = Exporters.Create(name);
            Check(name, "AcquireRelease", VariantAdapter.AcquireRelease(obj), expected.Length);
            Check(name, "SumSmall", VariantAdapter.SumSmall(obj), Kernels.Sum(expected));
            Check(name, "Sum", VariantAdapter.Sum(obj), Kernels.Sum(expected));
            Check(name, "ReadInt32", VariantAdapter.ReadInt32(obj, 8), BitConverter.ToInt32(data, 8));
            Check(name, "SumStrided", VariantAdapter.SumStrided(obj), Kernels.SumBytes(expected));
        }

        ulong even = 0, rows = 0;
        for (int i = 0; i < 1024; i += 2) even += data[i];
        for (int i = 0; i < 1024; i++) if (i / 64 % 2 == 0) rows += data[i];
        Check("step2", "SumStrided", VariantAdapter.SumStrided(Exporters.Create("step2")), even);
        Check("reversed", "SumStrided", VariantAdapter.SumStrided(Exporters.Create("reversed")), Kernels.SumBytes(data.AsSpan(0, 512)));
        Check("rows", "SumStrided", VariantAdapter.SumStrided(Exporters.Create("rows")), rows);

        var array = Exporters.NewByteArray(new byte[16]);
        VariantAdapter.Fill(array, 3);
        Check("bytearray16", "Fill", VariantAdapter.SumStrided(array), 48UL);
        array.append(1); // throws BufferError if a buffer has not been released
        CheckThrows("bytes16", "Fill", () => VariantAdapter.Fill(Exporters.Create("bytes16"), 1));

#if NET
        CheckTensors();
#endif
        CheckNative(16);
        if (VariantAdapter.SupportsLarge) CheckNative(Exporters.LargeSize);

        Console.WriteLine(_failures == 0 ? "All checks passed" : $"{_failures} check(s) failed");
        return _failures == 0 ? 0 : 1;
    }

#if NET
    private static void CheckTensors() {
        Check("float16", "tensor sum", VariantTensors.Sum(Exporters.Create("float16")), 120f);
        Check("float64x64", "tensor sum", VariantTensors.Sum(Exporters.Create("float64x64")), 4096f * 4095 / 2);
        Check("float64x64 rows", "tensor sum", VariantTensors.Sum(Exporters.Create("float64x64 rows")), 4127744f);

        Check("float16", "tensor wrap", VariantTensors.Wrap(Exporters.Create("float16")), (16L, 0f));
        Check("float64x64 rows", "tensor wrap", VariantTensors.Wrap(Exporters.Create("float64x64 rows")), (32L * 64, 0f));

        Tensor<float> copy = VariantTensors.Copy(Exporters.Create("float64x64 rows"));
        Check("float64x64 rows", "tensor copy", $"{copy.Rank}: {copy.Lengths[0]}x{copy.Lengths[1]}, {copy[1, 2]}", "2: 32x64, 130");
        Check("float16 reversed", "tensor copy", VariantTensors.Copy(Exporters.Create("float16 reversed"))[0], 15f);
        CheckThrows("float16 reversed", "tensor sum", () => VariantTensors.Sum(Exporters.Create("float16 reversed"))); // not supported by tensors
        CheckThrows("float16", "tensor of int", () => VariantTensors.Inspect<int>(Exporters.Create("float16")));
        CheckThrows("bytes16", "writable tensor", () => VariantTensors.Fill<byte>(Exporters.Create("bytes16"), 1));

        ByteArray array = Exporters.NewByteArray(new byte[64]);
        VariantTensors.Fill(new MemoryView(array).cast("f"), 2f);
        Check("bytearray64", "tensor fill", VariantTensors.Sum(new MemoryView(array).cast("f")), 32f);
    }
#endif

    private static void CheckNative(long size) {
        string name = $"native {size}";
        using var block = new NativeBlock((nint)size); // Dispose throws if a buffer has not been released
        VariantAdapter.Fill(block, 1);
        Check(name, "AcquireRelease", VariantAdapter.AcquireRelease(block), size);
        Check(name, "Sum", VariantAdapter.Sum(block), unchecked((ulong)(size / 8) * 0x0101010101010101));
        Check(name, "ReadInt32", VariantAdapter.ReadInt32(block, size - 4), 0x01010101);
        CheckThrows(name, "ReadInt32 past the end", () => VariantAdapter.ReadInt32(block, size - 3));
        if (size > int.MaxValue) {
            CheckThrows(name, "SumSmall", () => VariantAdapter.SumSmall(block));
        } else {
            Check(name, "SumSmall", VariantAdapter.SumSmall(block), VariantAdapter.Sum(block));
        }
        if (size <= int.MaxValue || VariantAdapter.SupportsLargeMemoryView) {
            using IDisposable view = new MemoryView(block);
            Check(name, "memoryview", VariantAdapter.AcquireRelease((IBufferProtocol)view), size);
#if NET
            Check(name, "tensor", VariantTensors.Inspect<byte>(block), (size, (byte)1));
#endif
        }
    }

    private static void Check<T>(string exporter, string operation, T actual, T expected) where T : IEquatable<T> {
        if (actual.Equals(expected)) return;
        _failures++;
        Console.WriteLine($"FAILED {operation}({exporter}): {actual} instead of {expected}");
    }

    private static void CheckThrows(string exporter, string operation, Action action) {
        try {
            action();
        } catch (Exception) {
            return;
        }
        _failures++;
        Console.WriteLine($"FAILED {operation}({exporter}): did not throw");
    }
}
