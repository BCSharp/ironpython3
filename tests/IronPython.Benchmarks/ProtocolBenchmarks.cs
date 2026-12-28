// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

using BenchmarkDotNet.Attributes;

using IronPython.Hosting;
using IronPython.Runtime;
using IronPython.Runtime.Operations;

namespace IronPython.Benchmarks;

/// <summary>
///   Consumers from <see cref="VariantAdapter"/> applied to small contiguous objects.
/// </summary>
public class SmallBenchmarks {
    private IBufferProtocol _obj = null!;

    [Params("bytes16", "bytes1K", "bytearray16", "native16", "memoryview16")]
    public string Exporter { get; set; } = "bytes16";

    [GlobalSetup]
    public void Setup() => _obj = Exporters.Create(Exporter);

    [Benchmark]
    public long AcquireRelease() => VariantAdapter.AcquireRelease(_obj);

    [Benchmark]
    public ulong SumSmall() => VariantAdapter.SumSmall(_obj);

    [Benchmark]
    public ulong Sum() => VariantAdapter.Sum(_obj);

    // The objects are contiguous, but the consumer does not rely on it.
    [Benchmark]
    public ulong SumAnyLayout() => VariantAdapter.SumStrided(_obj);

    [Benchmark]
    public int ReadInt32() => VariantAdapter.ReadInt32(_obj, 8);
}

/// <summary>
///   The writing consumer from <see cref="VariantAdapter"/> applied to small writable objects.
/// </summary>
public class SmallWriteBenchmarks {
    private IBufferProtocol _obj = null!;

    [Params("bytearray16", "native16")]
    public string Exporter { get; set; } = "bytearray16";

    [GlobalSetup]
    public void Setup() => _obj = Exporters.Create(Exporter);

    [Benchmark]
    public void Fill() => VariantAdapter.Fill(_obj, 1);
}

/// <summary>
///   The consumer of non-contiguous data from <see cref="VariantAdapter"/>.
/// </summary>
public class StridedBenchmarks {
    private IBufferProtocol _obj = null!;

    [Params("step2", "reversed", "rows")]
    public string Layout { get; set; } = "step2";

    [GlobalSetup]
    public void Setup() => _obj = Exporters.Create(Layout);

    [Benchmark]
    public ulong SumStrided() => VariantAdapter.SumStrided(_obj);
}

/// <summary>
///   Consumers from <see cref="VariantAdapter"/> applied to an unmanaged object larger than 2 GB.
/// </summary>
/// <remarks>
///   Reported only by the variants that support such objects.
/// </remarks>
public class LargeBenchmarks {
    private NativeBlock? _obj;

    public static IEnumerable<string> Exporters => VariantAdapter.SupportsLarge ? ["native2.25G"] : [];

    [ParamsSource(nameof(Exporters))]
    public string Exporter { get; set; } = "";

    [GlobalSetup]
    public void Setup() {
        _obj = new NativeBlock(checked((nint)Benchmarks.Exporters.LargeSize));
        VariantAdapter.Fill(_obj, 1); // touch the pages

        // The operations are too few and too long for the warmup done by BenchmarkDotNet: the JIT would
        // replace the code in the middle of the measurement, so do it now. Its delay is 100 ms.
        using var small = new NativeBlock(4096);
        VariantAdapter.Fill(small, 1);
        for (int round = 0; round < 10; round++) {
            for (int i = 0; i < 1000; i++) VariantAdapter.Sum(small);
            Thread.Sleep(200);
        }
    }

    [GlobalCleanup]
    public void Cleanup() => _obj?.Dispose();

    [Benchmark]
    public int ReadInt32() => VariantAdapter.ReadInt32(_obj!, Benchmarks.Exporters.LargeSize - 64);

    [Benchmark]
    public ulong Sum() => VariantAdapter.Sum(_obj!);
}

#if NET
/// <summary>
///   Buffers used by <c>System.Numerics.Tensors</c>, with and without copying the data.
/// </summary>
public class TensorBenchmarks {
    private IBufferProtocol _obj = null!;

    [Params("float16", "float64x64", "float64x64 rows")]
    public string Layout { get; set; } = "float16";

    [GlobalSetup]
    public void Setup() => _obj = Exporters.Create(Layout);

    // Not a calculation on the tensor: its time depends on the library, and varies between processes.
    [Benchmark]
    public (long Length, float Last) Wrap() => VariantTensors.Inspect<float>(_obj);

    [Benchmark]
    public object Copy() => VariantTensors.Copy(_obj);
}
#endif

internal static class Exporters {
    public static readonly long LargeSize = 9L << 28; // 2.25 GiB

    // Some conversions done by memoryview require that a Python runtime exists.
    // This is not a field initializer, because it would not run unless the field was accessed.
    static Exporters() {
        SelfCheck.VerifyVariant();
        Python.CreateEngine();
    }

    public static IBufferProtocol Create(string name) {
        switch (name) {
            case "bytes16": return new Bytes(Data(16));
            case "bytes1K": return new Bytes(Data(1024));
            case "bytearray16": return NewByteArray(Data(16));
            case "memoryview16": return new MemoryView(new Bytes(Data(16)));
            case "native16":
                var block = new NativeBlock(16);
                VariantAdapter.Fill(block, 1);
                return block;

            // non-contiguous, 512 bytes selected from 1 KB
            case "step2": return Slice(new MemoryView(new Bytes(Data(1024))), step: 2);
            // non-contiguous, 512 bytes in the reverse order
            case "reversed": return Slice(new MemoryView(new Bytes(Data(512))), step: -1);
            // two-dimensional, every other row of 64 bytes, that is 512 bytes in 8 contiguous runs
            case "rows": return Slice(new MemoryView(new Bytes(Data(1024))).cast("B", PythonOps.MakeTuple(16, 64)), step: 2);

            // numbers 0, 1, 2... as float
            case "float16": return new MemoryView(new Bytes(Floats(16))).cast("f");
            case "float16 reversed": return Slice(new MemoryView(new Bytes(Floats(16))).cast("f"), step: -1);
            case "float64x64": return new MemoryView(new Bytes(Floats(64 * 64))).cast("f", PythonOps.MakeTuple(64, 64));
            case "float64x64 rows": return Slice(new MemoryView(new Bytes(Floats(64 * 64))).cast("f", PythonOps.MakeTuple(64, 64)), step: 2);

            default: throw new ArgumentException(name);
        }
    }

    public static ByteArray NewByteArray(byte[] data) {
        var result = new ByteArray();
        result.extend(new Bytes(data));
        return result;
    }

    private static MemoryView Slice(MemoryView view, int step)
        => (MemoryView)view[new Slice(null, null, step)]!;

    public static byte[] Floats(int count) {
        var data = new byte[count * sizeof(float)];
        Span<float> items = MemoryMarshal.Cast<byte, float>(data.AsSpan());
        for (int i = 0; i < count; i++) items[i] = i;
        return data;
    }

    private static byte[] Data(int length) {
        var data = new byte[length];
        for (int i = 0; i < length; i++) data[i] = (byte)i;
        return data;
    }
}
