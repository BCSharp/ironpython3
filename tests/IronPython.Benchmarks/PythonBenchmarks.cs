// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;

using BenchmarkDotNet.Attributes;

using IronPython.Hosting;

using Microsoft.Scripting.Hosting;

namespace IronPython.Benchmarks;

/// <summary>
///   Python code that depends on the buffer protocol. The source is the same for all design variants.
/// </summary>
public abstract class PythonBenchmarksBase {
    protected const int Loops = 1000;

    private const string Prologue = """
        import _struct, binascii, mmap, _md5
        LOOPS = range(1000)
        unpack = _struct.Struct("<i").unpack_from
        pack = _struct.Struct("<i").pack_into
        crc32 = binascii.crc32
        md5 = _md5.md5

        small = bytes(range(64))
        small_array = bytearray(small)
        small_view = memoryview(small)
        small_view_rw = memoryview(small_array)
        small_view_int = small_view.cast("i")
        kilo = memoryview(bytes(range(256)) * 4)
        kilo_copy = memoryview(bytes(kilo))
        kilo_step = kilo[::2]
        kilo_reversed = kilo[::-1]
        """;

    private Action _run = null!;

    protected void Setup(string prologue, string body) {
        SelfCheck.VerifyVariant();
        ScriptEngine engine = Python.CreateEngine(new Dictionary<string, object> { ["CompilationThreshold"] = 0 });
        ScriptScope scope = engine.CreateScope();
        engine.Execute(Prologue, scope);
        engine.Execute(prologue, scope);
        engine.Execute("def run():\n" + body, scope);
        _run = scope.GetVariable<Action>("run") ?? throw new InvalidOperationException();
        _run();
    }

    protected void Run() => _run();
}

/// <summary>
///   Operations on small objects, dominated by the overhead of the protocol.
/// </summary>
public class PythonSmallBenchmarks : PythonBenchmarksBase {
    private static readonly Dictionary<string, string> _scenarios = new() {
        ["unpack_from(bytearray)"] = "unpack(small_array, 8)",
        ["unpack_from(memoryview)"] = "unpack(small_view, 8)",
        ["unpack_from(mmap)"] = "unpack(small_map, 8)",
        ["pack_into(memoryview)"] = "pack(small_view_rw, 8, 1)",
        ["memoryview(bytes)"] = "memoryview(small)",
        ["memoryview get"] = "small_view[8]",
        ["memoryview get int"] = "small_view_int[2]",
        ["memoryview set"] = "small_view_rw[8] = 1",
        ["memoryview slice"] = "small_view[8:16]",
        ["bytes(memoryview)"] = "bytes(small_view)",
        ["crc32(bytes)"] = "crc32(small)",
        ["md5(bytes)"] = "md5(small)",
        ["memoryview == 1K"] = "kilo == kilo_copy",
        ["tobytes [::2] 1K"] = "kilo_step.tobytes()",
        ["tobytes [::-1] 1K"] = "kilo_reversed.tobytes()",
    };

    public static IEnumerable<string> Scenarios => _scenarios.Keys;

    [ParamsSource(nameof(Scenarios))]
    public string Scenario { get; set; } = "";

    [GlobalSetup]
    public void Setup() => Setup("small_map = mmap.mmap(-1, 4096)", $"    for _ in LOOPS: {_scenarios[Scenario]}");

    [Benchmark(OperationsPerInvoke = Loops)]
    public void Python() => Run();
}

/// <summary>
///   Operations on data of moderate size, dominated by data processing.
/// </summary>
public class PythonMediumBenchmarks : PythonBenchmarksBase {
    private static readonly Dictionary<string, string> _scenarios = new() {
        ["crc32 1M"] = "crc32(mega)",
        ["md5 1M"] = "md5(mega)",
        ["memoryview == 64M"] = "big_view == big_view_copy",
        ["tobytes 64M"] = "big_view.tobytes()",
    };

    public static IEnumerable<string> Scenarios => _scenarios.Keys;

    [ParamsSource(nameof(Scenarios))]
    public string Scenario { get; set; } = "";

    [GlobalSetup]
    public void Setup() => Setup("""
        mega = bytes(range(256)) * 4096
        big_view = memoryview(mega * 64)
        big_view_copy = memoryview(bytes(big_view))
        """, $"    {_scenarios[Scenario]}");

    [Benchmark]
    public void Python() => Run();
}

/// <summary>
///   Random access beyond the first 2 GB of a memory map.
/// </summary>
/// <remarks>
///   Reported only by the variants that support it.
/// </remarks>
public class PythonLargeBenchmarks : PythonBenchmarksBase {
    public static IEnumerable<string> Scenarios {
        get {
            if (VariantAdapter.SupportsLarge) yield return "unpack(large_map, 2300000000)";
            if (VariantAdapter.SupportsLargeMemoryView) yield return "large_view[2300000000]";
        }
    }

    [ParamsSource(nameof(Scenarios))]
    public string Scenario { get; set; } = "";

    [GlobalSetup]
    public void Setup() => Setup($"""
        large_map = mmap.mmap(-1, {Exporters.LargeSize})
        large_view = memoryview(large_map) if {(VariantAdapter.SupportsLargeMemoryView ? "True" : "False")} else None
        """, $"    for _ in LOOPS: {Scenario}");

    [Benchmark(OperationsPerInvoke = Loops)]
    public void Python() => Run();
}
