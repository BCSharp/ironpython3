# Buffers over 2 GB: comparison of six designs

This compares six working prototypes for [#2085](https://github.com/IronLanguages/ironpython3/issues/2085). Each one lives on its own branch, was written to the same scope, and was checked with the same tests and benchmarks.

**Recommendation: design A.** `IPythonBuffer` becomes `nint`-based in place and exposes a new `NativeSpan<byte>`; `AsSpan()` and `AsReadOnlySpan()` stay as checked helpers. On .NET 11, A and B cost the least on small buffers among the designs that support everything, and both stay fast beyond 2 GB. The choice between those two is about ease of use: in A, memory of any size is one value that can be sliced, passed on, wrapped as a tensor, and read or written in chunks. Seven changes are proposed [below](#what-to-change-in-a-before-merging).

- **B is a close second**, see the [detailed comparison](#a-and-b-in-detail). It is easier to maintain, and the better choice if a new public span type is not wanted. It is also the safer start in case of doubt: `NativeSpan` can be added to B later without breaking anything, but cannot be removed from A once published.
- **Choose C if external exporters must keep working without a rebuild.** It is nearly as fast as A, but has two of everything.
- **F works on .NET Framework after all**, with a small stand-in for `TensorSpan`. It still comes behind A and B: reading a value beyond 2 GB takes about twice as long, and its built-in support for tensors is slower than a small helper on top of A.

These results are from macOS on ARM64. They should be [repeated on Windows and x64](#repeating-the-measurements-on-windows) before the decision.

## Goals

| Target | Goal |
|---|---|
| .NET 11 | Best performance. Decides when the targets disagree. |
| .NET 10 | Good performance |
| .NET Framework 4.6.2 | It works. Slower is fine, unless it is substantially slower than on .NET 10. Extra code for it must be small and cheap to maintain. |

In addition, it should be easy to use a buffer as a tensor of `System.Numerics.Tensors`, where that library is available.

**Targeting 4.7 instead of 4.6.2 would change nothing.** None of the packages in use has a separate version for 4.7, and code built for either one runs on the same installed runtime.

## The designs

| | Branch | Protocol | Access to memory |
|---|---|---|---|
| **A** | `buffer-protocol-nativespan` | `IPythonBuffer` changes to `nint` in place | `NativeSpan<byte>` |
| **B** | `buffer-protocol-windowed` | `IPythonBuffer` changes to `nint` in place | `AsSpan(nint start, int length)` |
| **C** | `buffer-protocol-parallel` | Unchanged, plus a second `nint`-based protocol and adapters | `NativeSpan<byte>` |
| **D** | `buffer-protocol-descriptor` | `IPythonBuffer` replaced by sealed class `PythonBuffer`, similar to `Py_buffer` | Both of the above |
| **E** | `buffer-protocol-subrange` | Unchanged, plus an optional interface to export a part of an object | `Span<byte>` per part |
| **F** | `buffer-protocol-tensorspan` | `IPythonBuffer` changes to `nint` in place | `TensorSpan<byte>`, or a span over a part |

## Summary

Times are for .NET 11.

| | A | B | C | D | E | F |
|---|---|---|---|---|---|---|
| `struct`, `crc32`, `hashlib`, file write over 2 GB | yes | yes | yes | yes | yes | yes |
| `memoryview` over 2 GB | yes | yes | yes | yes | **no** | yes |
| Existing external exporters | need changes | need changes | work | need a rewrite | work | need changes |
| Existing external consumers | rebuild, small edits | rebuild, small edits; work if they only use spans | work | rebuild, rename types | work | rebuild, small edits |
| Consumer files here changed only because of the API | 7 | 6 | 0 | 15 | 0 | 5 |
| Product code changed, lines | +820 −454 | +1186 −482 | +1061 −411 | +1610 −1275 | +872 −294 | +1073 −383 |
| ... plus the shared `NativeSpan.cs` | +644 | | +644 | +644 | | |
| Code only for .NET Framework, lines | 50 | 33 | 51 | 73 | 0 | 88 |
| Sample exporter, lines (today 55, limited to 2 GB) | 38 | 29 | 44 | 25 | 48 | 36 |
| Read 16-byte `bytes` as one span (today 5.2 ns) | 5.3 ns | 5.3 ns | 5.4 ns | **9.3 ns** | 5.2 ns | 5.2 ns |
| Same, code that works for any size (today not possible) | 6.4 ns | 6.5 ns | 7.0 ns | **10.6 ns** | 8.3 ns | 7.5 ns |
| Same, any size and layout, one byte at a time (today 56 ns) | 11.9 ns | 11.4 ns | 11.7 ns | **17.3 ns** | 12.0 ns | 12.0 ns |
| Read 4 bytes beyond 2 GB | 5.4 ns | 6.4 ns | 5.7 ns | **10.8 ns** | 6.6 ns | **10.9 ns** |
| Wrap a 64×64 `memoryview` as a tensor (today 73 ns) | 66 ns | 78 ns | 75 ns | 37 ns | 73 ns | 99 ns |

"Lines" for .NET Framework, exporters, and tensors do not include comments and blank lines.

All designs pass the existing suites that exercise the protocol, on .NET 11 as well as on .NET Framework code running on Mono. In the tests over 2 GB, only E fails, in the tests that need a `memoryview` of the whole object. Managed arrays over 2 GB, such as `array.array('d')` with 2²⁸ items, work on .NET 10 and 11, except in E as a `memoryview`. For .NET Framework, see [below](#net-framework).

## What the measurements say

Times are for .NET 11 unless noted. The [full tables](#all-results) are at the end. Differences of about 5% or less are within the noise.

- **Python code barely notices the protocol.** The largest slowdown in any benchmark is 3% in B and E, 5% in D and F, 6% in A, and 11% in C. `struct.unpack_from` on an `mmap` is as fast as today or slightly faster.
- **C# consumers of tiny buffers pay 1–3 ns for supporting any size, except in D.** Getting a buffer from `bytes` and reading 16 bytes takes 5.2 ns today. Code that also works over 2 GB takes 1.2 ns more in A, 1.3 in B, 1.8 in C, 2.2 in F, and 3 in E. In D, getting any buffer from `bytes` or native memory takes 67–87% longer, and allocates 72 bytes instead of 32.
- **Code that accepts any layout is almost 5 times faster than today** even for 16 contiguous bytes, and equally fast in all designs but D.
- **Beyond 2 GB, D and F are the slow ones.** Reading 4 bytes there takes 11 ns, compared to 5.4 ns in A and 6.4 ns in B. From Python, F is the slowest: indexing a `memoryview` takes 40 ns instead of 36 ns, and `struct.unpack_from` on an `mmap` 77 ns instead of 66 ns.
- **.NET 10 gives the same ranking.** A and B are within 0.5 ns of the times above.
- **Non-contiguous data is 6 to 25 times faster from Python, depending on the design.** `mv[::2].tobytes()` on 1 KB drops from 11.3 µs to 0.5–1.8 µs, and from 54 KB of garbage to about 0.6 KB. This comes from replacing the recursive `IEnumerable<int>`, which any design can use.
- **Bulk throughput is the same** for hashing, comparing, copying, and reading 2.25 GB.
- **D is faster on `memoryview` operations**: `unpack_from` on a `memoryview` takes 37% less time. Its views share one buffer instead of requesting a new one each time. The other designs can do the same.
- **Creating a `memoryview` is about 15% faster in A and 30% faster in D.** Apart from that, creating and slicing costs the same as today, as far as this can be measured: the time varies by 40% between processes that run the same code.

**Small details of the code decide more than the design does.** All of these were found and fixed in the prototypes during this study, and will need attention in the final version:

- A chunk enumerator is fast only if the JIT keeps it in registers. In F, two calls that received the address of the enumerator or of its field prevented that, and in B choosing between two spans with `?:` instead of `if`. This made reading 16 bytes 4–5 ns slower.
- In `NativeSpan`, comparing memory inside of the loop over chunks made `memoryview == memoryview` up to 75% slower on .NET 11. Handling everything up to 2 GB before the loop solved it.
- In F, `TensorSpan.GetSpan` took half of the time needed to read a value beyond 2 GB, because it supports tensors of any shape. Checking the range and adding the offset directly reduced that time from 22 to 11 ns.

## Using buffers as tensors

**It is easy in every design except E over 2 GB.** Each branch has a prototype in `VariantTensors.cs`, which uses only public APIs:

```csharp
using IPythonBuffer buffer = obj.GetBuffer(BufferFlags.FullRO);
ReadOnlyTensorSpan<float> view = buffer.AsReadOnlyTensorSpan<float>();  // no copy, same shape and strides
Tensor<float> copy = buffer.ToTensor<float>();                          // any layout, independent of the buffer
```

There is also a writable `AsTensorSpan<T>()`. All of it takes about 50 lines, two thirds of which are the same in all designs. The conversion verifies the item type against the `format` of the buffer. Some layouts allowed in Python cannot be wrapped and have to be copied: reversed data (negative strides), and strides that are not a multiple of the item size.

| | A | B | C | D | E | F |
|---|---|---|---|---|---|---|
| Wrap without copying, up to 2 GB | yes | yes | yes | yes | yes | built in |
| Wrap without copying, over 2 GB | yes | yes, see below | yes | yes | **no** | built in |
| Code specific to the design, lines | 18 | 19 | 18 | 18 | 18 | 11 |
| Wrap a 64×64 `memoryview` of `float` (today 73 ns) | 66 ns | 78 ns | 75 ns | 37 ns | 73 ns | 99 ns |
| Copy every other row of it (today 93 µs) | 0.59 µs | 0.60 µs | 0.59 µs | 0.59 µs | 0.60 µs | 0.61 µs |

- **A, C and D** fit best: a `NativeSpan` provides both things a tensor needs, a reference to the memory and its full length.
- **B** has no public way to get the whole memory. Its conversion takes the first part and extends it to the full length. That is correct but relies on the memory being one block. IronPython could offer it internally.
- **F** has the conversion built in, but it is the slowest, does not verify the item type, and still needs the same code for copying.
- **D** is the fastest here only because its `memoryview` shares one buffer. A can do the same, see [below](#what-to-change-in-a-before-merging).

**For contiguous data, `TensorPrimitives` on a plain span is the better tool.** It works in every design, needs no conversion, and is the only part of the library that is available on .NET Framework:

```csharp
float sum = TensorPrimitives.Sum(MemoryMarshal.Cast<byte, float>(buffer.AsReadOnlySpan()));
```

It is also much faster than the operations on tensors, which is a property of the library and not of the buffers. For 4096 contiguous `float` numbers:

| | .NET 11 | .NET 10 |
|---|---|---|
| `TensorPrimitives.Sum` on a span | 0.6 µs | 0.6 µs |
| `Tensor.Sum` | 8.5 µs | 14.2 µs |
| `TensorPrimitives.Add` on spans | 0.2 µs | 0.2 µs |
| `Tensor.Add` | 0.6 µs | 35.0 µs |

`Tensor.SequenceEqual` in version 10.0.16 of the library also gives wrong results above 4 GB: it reports two different blocks of 4 GiB + 64 bytes as equal. Version 11.0.1 is correct.

## .NET Framework

**All six designs work, including with an `mmap` over 2 GB**, apart from the `memoryview` in E. The speed was not measured, because on this machine the code runs on Mono.

**Managed arrays over 2 GB work in B and D only**, which access them in parts that fit in a regular span. The other designs raise `OverflowError`. A, C and F would have to pin the array, because their spans over the whole memory need an address that does not change. This hardly matters in practice: .NET Framework creates such arrays only if the configuration of the program contains `gcAllowVeryLargeObjects`, and that of `ipy.exe` does not.

- **E** needs no code of its own, and **B** needs the least of the others.
- **A, C and D** share 26 lines in `NativeSpan`. The rest is in places where .NET 10 has a method that takes a span, and .NET Framework does not.
- **F** needs a stand-in for `TensorSpan`, because `System.Numerics.Tensors` contains only `TensorPrimitives` for this framework. No plans to change that were found. The full type cannot be ported, since it relies on features of the runtime that .NET Framework does not have. The part that a buffer needs can be written in 65 lines (`TensorSpanPolyfill.cs` on the branch of F).

The stand-in has the same name and namespace as the real type. A library built for .NET Standard 2.0 therefore gets the real type when it runs on .NET 10 or 11, which was tested. The price is a public type in the `System` namespace that belongs to someone else: if Microsoft ever ships it for .NET Framework, the two will collide. `NativeSpan` has no such risk.

## Strengths and weaknesses

### A: native spans in place

Existing calls to `AsSpan()` and `AsReadOnlySpan()` all compiled unchanged.

```csharp
// random access                                          // streaming
var span = buffer.AsReadOnlyNativeSpan();                 foreach (var chunk in buffer.EnumerateData())
var item = span.AsReadOnlySpan(offset, size);                 Process(chunk);
```

- `NativeSpan` is a new public type to maintain, with two implementations: a `ref` field on .NET 10 and 11, and `Span` plus pointer arithmetic elsewhere.
- An object that is too large is reported when the span is requested, not in `GetBuffer()`. A consumer that forgets `using` leaves the object locked.
- Data can be enumerated in two ways, and only one of them is correct for any layout. `buffer.EnumerateData()` returns the data. `NativeSpan.EnumerateChunks()` returns all of the memory, because a span knows nothing about the layout, and for a strided buffer that includes the gaps.
  - Mixing them up is harmless for consumers that do not request `BufferFlags.Strides`, since they never get a strided buffer. The others would silently process wrong data.
  - Both methods were originally named `EnumerateChunks`. The one of the buffer was renamed to make the mistake less likely, and `hashlib`, `crc32` and `FileIO.write` now use it, except for `hashlib` and `FileIO.write` on .NET Framework, which copy the data through arrays. It costs 2.4 ns more per buffer than enumerating the span, regardless of the size.

### B: windowed spans in place

- No new span type, and the safest base class for exporters: they supply a pointer and a length, and IronPython checks all bounds.
- Streaming needs a loop with offset arithmetic, as does comparing two buffers. There is an enumerator, but the one for writing is slow on small buffers for reasons only partly known.

### C: a parallel protocol

- The only complete solution that is fully compatible. A program with its own exporter and consumers, compiled against today's assemblies, ran with the new ones without recompiling.
- Everything exists twice: interfaces, buffers, adapters. `GetBuffer()`, the more obvious name, is the one limited to 2 GB.

### D: a sealed descriptor

- The easiest to implement: `bytes`, `bytearray` and `BytesIO` each need one line.
- The largest change, and getting any buffer from `bytes` takes two thirds longer than today.
- Cannot be extended by subclassing, so memory in several blocks cannot be exported.
- Has a known regression: after `ctypes.resize(x, 8)` on a `c_int`, `bytes(x)` returns 4 bytes instead of 8.

### E: exporting parts of an object

- The smallest change, as compatible as C, and without any code specific to .NET Framework. It covers the original use case, `struct.unpack_from` on a large `mmap`, and streaming.
- It can never support a `memoryview` or a tensor over 2 GB.
- Another thread can close an `mmap` between two parts, so hashing or writing it can fail halfway.

### F: `TensorSpan<byte>`

- A type from .NET instead of a new one, and tensors without a conversion.
- A `TensorSpan` is expensive to create, mainly because its shape, strides and flags have to be filled in every time. Its size of 120 bytes matters little by itself. The prototype therefore uses regular spans up to 2 GB, and pays the price only beyond that.
- It rejects negative strides, so `memoryview` keeps its own layout.
- It makes `System.Numerics.Tensors` a dependency of IronPython and a part of its public interface.
- It needs the stand-in on .NET Framework. External exporters built for that framework have to implement both methods that return tensors.

## A and B in detail

The two designs differ in what an exporter promises. In A, it hands over its whole memory as one value. In B, it answers requests for parts of up to 2 GB. For consumers, each API can be added on top of the other as a one-line extension method, and was in a test: reading in a loop then costs the same as in the other design, and getting a `NativeSpan` this way in B adds about 1 ns.

| | A | B | Better |
|---|---|---|---|
| Where the complexity is | One general-purpose type, `NativeSpan`, with separate code for .NET and .NET Framework (644 lines) | Two base classes for exporters (361 lines), and window methods in every exporter that does not use them | B, slightly |
| Lines added that use `Unsafe` or `MemoryMarshal` | 27 | 16 | B |
| `#if` directives added | 20 | 3 | B |
| Public and protected members of the protocol (today 31) | 100, of which 49 belong to `NativeSpan` | 84 | B |
| Members of `IPythonBuffer` (today 13) | 13 | 16 | A |
| Bounds checks | In the type, so an exporter cannot forget them | Up to each exporter, unless it uses a base class | A |
| 1024 small reads from one unmanaged buffer | 0.4 µs | 1.7 µs | A |
| Use after `Dispose()` | Detected only when the span is requested | Detected for every window of unmanaged memory | B |
| Consumers compiled against today's assemblies | `AsSpan()` and `AsReadOnlySpan()` throw `MissingMethodException` | Both work | B |

- **Small reads** cost more in B because each one is an interface call that repeats the checks. A consumer can avoid that by slicing a larger window. Python code does not notice the difference.
- **Compiled consumers** that use `NumBytes()` or `ItemCount` fail in both designs, and so do all compiled exporters.

**Extensibility**

- **Tensors** fit A better: a `NativeSpan` provides the reference and the full length that a tensor needs. B has to extend its first window.
- **Indirect buffers** (`SubOffsets`) are supported by neither. The work is about the same: the chunk enumerator and `memoryview`. A can describe a row over 2 GB as one value.
- **Memory-mapped files** work in both, including files larger than the physical memory. The operating system reserves addresses for the whole file, and loads its pages when they are accessed.
- **Files mapped piece by piece** cannot be exported in A, which needs one continuous range of addresses. The methods of B would allow it, but it would gain little: spans are not released, so the exporter would have to keep all pieces mapped until `Dispose()`. A separate buffer for each piece, as in E, suits this better.
- **New kinds of exporters** can use the base class of A. Those of B support only pointers and `Memory<T>`; any other exporter has to implement all 16 members and its own bounds checks. Opening the base class would solve this.
- **New members of `IPythonBuffer`** would break exporters in both designs, because .NET Framework does not support default implementations in interfaces. Exporters should therefore derive from the base class.

**`Shape` and `Strides` are spans in A and lists in B.** This is not a part of the designs, and either one could use the other form. Spans are proposed for the final version:

- Reading a list takes an interface call per value. A span can also be passed to a tensor directly, while B copies the lists first.
- A consumer cannot modify the data of the exporter. A list that is in fact an array can be cast back to it.
- The price is that an exporter has to store the values in memory, so `ctypes` converts its shape once per buffer. "Not reported" and "no dimensions" both become an empty span, and `NumOfDims` tells them apart.

## What to change in A before merging

1. **Let `NumBytes()` return `int` again, and call the `nint` version `NativeNumBytes()`.** They replace the pair in the prototype, `nint NumBytes()` and `int NumBytesAsInt32()`, so the number of methods stays the same.
   - The names then follow the same rule as `AsSpan()` and `AsNativeSpan()`: the short name is limited to 2 GB and throws `OverflowException` above that, and `Native` stands for any size.
   - Existing code keeps its meaning. With `NumBytes()` returning `nint`, two calls in `_codecs.cs` still compiled but would have passed `System.IntPtr` to Python. A, B and F all ran into this.
   - It removes most of the forced edits in consumers.
2. **Keep `AsSpan()` and `AsReadOnlySpan()` as members of `IPythonBuffer`**, implemented by the base class. Together with the first change, simple consumers compiled against today's assemblies should keep working.
3. **Add `AsReadOnlySpan(nint start, int length)` and `AsSpan(nint start, int length)` as extension methods**, for consumers that need only one part.
4. **Take the base class for unmanaged memory from B**, so that external exporters write no pointer arithmetic. Keep the general base class open to them.
5. **Share one buffer among memoryviews, as in D.**
6. **Find out why E copies strided data more than twice as fast** (0.5 µs instead of 1.2 µs for `mv[::2].tobytes()`), and take that over. Copying single-byte runs without a call is part of it, but D does that too and gains little.
7. **Fix `MemoryView.Pin()`**, see the first bug below.

## Decisions for the maintainers

- **Where should the conversion to tensors live?** In a separate package, IronPython itself does not depend on `System.Numerics.Tensors`, and nothing changes for .NET Framework. Inside IronPython it is easier to find. The prototypes in A to E work either way. A separate package is suggested.
- **`nint` or `long` in the public interface?** `long` cannot leak into Python as `IntPtr` and is the same on all frameworks. It needs more casts and is slower in 32-bit processes. The prototypes use `nint`, which is also what tensors use.
- **`sys.maxsize` is `int.MaxValue`.** With large buffers, `len()` can exceed it. `array.array` multiplication already refuses results larger than `sys.maxsize` bytes.
- **How far to go?** `BufferedWriter`, `readinto`, sockets and zlib are still limited to 2 GB in every prototype, so `open(path, "wb").write(large_map)` fails unless `buffering=0` is used.

## Bugs in the current code

These exist in the code that all branches start from (ad6afc91) and were reproduced there, with CPython as a control. They are independent of the design and could be fixed first, in separate PRs.

| Bug | Effect | Fixed in |
|---|---|---|
| `ctypes` `from_buffer(memoryview(b)[4:])` ignores the slice offset | **Reads and writes the wrong memory** | B, C, D |
| `m[:]` on an `mmap` over 4 GB | **Silently truncated**: 4096 bytes for 4 GiB + 4096 | none |
| A failed export of an `mmap` over 2 GB | `resize` fails from then on | all |
| A failed `struct.iter_unpack` | Object stays locked | all |
| `memoryview == bytearray` | `bytearray` stays locked until garbage collection | all |
| `char_array.raw = bytearray` | `bytearray` stays locked | A |
| `mv[1, 2]` on a 2-D `memoryview` | `TypeError` | A, B, C, D, F |
| `mv[::-1] = data` | `ValueError` | A, B, C, D, F |
| An object with `__index__` used as an index, then a large `int` at the same place in the code | `OverflowError` | none |
| `mmap[-1]` | `IndexError` | none |

## How it was measured

- Apple M3 Max, macOS, .NET 11.0.1 and 10.0.7, BenchmarkDotNet 0.16 preview, three processes per benchmark (12 for creating and slicing a `memoryview`). The released version of BenchmarkDotNet cannot run on .NET 11.
- One worktree at a time on an idle machine. Today's code ran first and last: on .NET 11 the two runs differ by 8% at most, and by over 2% in only three benchmarks. On .NET 10 only one differs by over 2%.
- Benchmarks of large buffers, tensors, and `memoryview ==` were measured in a second run for all designs, after the comparison in `NativeSpan` and the benchmarks themselves were fixed.
- The results of F beyond 2 GB were measured in a third run, together with A as a control, after F stopped using `GetSpan`. A was within 3% of its earlier results there. Buffers up to 2 GB do not use the changed code, so the results of F for them are from the earlier runs. Repeating some of them gave the same results on .NET 10, and up to 10% slower ones on .NET 11.
- The benchmarks of 1–64 MB of data were not run on .NET 10. An earlier round there showed no differences between the designs.
- `Tensor.Sum` and the other operations on tensors were compared with a separate small program.
- The benchmarks of A were run before `buffer.EnumerateData()` got its name, and before `hashlib`, `crc32` and `FileIO.write` started using it. Benchmarks of these three functions would now take about 2.4 ns longer per call. The others are not affected.
- The numbers in the [comparison of A and B](#a-and-b-in-detail), and the cost of `EnumerateData()`, come from small separate programs on .NET 11, each run in three processes. Compatibility was tested by running a program compiled against today's assemblies with those of A and B.
- **Not measured: Windows, x64, and .NET Framework.** Windows on x64 returns 16-byte structs through memory instead of registers. This applies to `NativeSpan` as well as to `Span`, so all designs are likely to be affected.

## Repeating the measurements on Windows

The benchmarks are in [tests/IronPython.Benchmarks](../tests/IronPython.Benchmarks/README.md), which describes the prerequisites. Only `VariantAdapter.cs`, `ThirdPartyExporter.cs` and `VariantTensors.cs` differ between the branches. With all seven branches checked out as worktrees:

```powershell
tests/IronPython.Benchmarks/measure.ps1              # builds, checks, and measures everything: net11.0, net10.0, net462
tests/IronPython.Benchmarks/compare.ps1 net11.0      # prints the results as a table like those below
tests/IronPython.Benchmarks/compare.ps1 net462
```

A full run takes about an hour and a half per framework. `-Variants baseline,nativespan,windowed` limits it to the designs that matter most, and `-Filter '*bytes16*'` to a quick look. The scripts were tested only on macOS.

What to look at first:

- `SumSmall` and `Sum` for `bytes16` and `native16` in A compared to B, which shows the price of returning `NativeSpan` on x64.
- The same rows for net462 compared to net10.0, which shows whether .NET Framework lags substantially. Compare that ratio with the one of today's code, because most of the difference is not caused by the buffer protocol.
- Ignore `memoryview(bytes)` and `memoryview slice`: they vary too much for the three processes that the scripts use.

## All results

The column "Today" is absolute time per operation. The others are relative to the mean of both runs of today's code, so lower is better. Benchmarks that today's code cannot run are absolute. "C#" rows call the consumers in `VariantAdapter.cs` and `VariantTensors.cs`:

- `SumSmall` reads contiguous data as one span, `Sum` does it in a way that works for any size, and `SumAnyLayout` and `SumStrided` for any size and layout. The last two add single bytes instead of 8-byte words.
- `ReadInt32` reads 4 bytes at an offset.
- `Wrap` creates a tensor over the buffer and reads its first item. `Copy` creates a new tensor.

### .NET 11

| | Today | Today, last run | A | B | C | D | E | F |
|---|---|---|---|---|---|---|---|---|
| Python: bytes(memoryview) | 302.2 ns | 1.00 | 0.99 | 1.00 | 1.03 | 0.89 | 1.00 | 1.00 |
| Python: crc32 1M | 21.1 ms | 1.01 | 1.04 | 1.01 | 1.01 | 1.02 | 1.00 | 1.04 |
| Python: crc32(bytes) | 433.1 ns | 1.03 | 1.06 | 1.03 | 1.07 | 1.05 | 1.03 | 1.04 |
| Python: md5 1M | 2.0 ms | 1.02 | 1.02 | 1.02 | 1.04 | 1.02 | 1.02 | 1.02 |
| Python: md5(bytes) | 183.9 ns | 1.00 | 1.00 | 1.03 | 1.02 | 1.03 | 1.02 | 1.04 |
| Python: memoryview == 1K | 60.0 ns | 1.00 | 1.01 | 1.00 | 1.11 | 0.98 | 1.01 | 1.01 |
| Python: memoryview == 64M | 1.4 ms | 0.99 | 0.97 | 0.97 | 1.00 | 0.97 | 0.97 | 0.98 |
| Python: memoryview get | 32.6 ns | 1.04 | 1.01 | 0.98 | 0.99 | 1.01 | 0.98 | 1.01 |
| Python: memoryview get int | 34.0 ns | 1.00 | 1.00 | 1.00 | 0.98 | 0.98 | 1.00 | 1.02 |
| Python: memoryview index beyond 2 GB | - | - | 36.1 ns | 36.2 ns | 36.1 ns | 34.2 ns | - | 40.0 ns |
| Python: memoryview set | 36.9 ns | 1.00 | 1.00 | 1.03 | 1.03 | 1.00 | 1.02 | 1.05 |
| Python: pack_into(memoryview) | 118.1 ns | 1.00 | 1.01 | 1.02 | 1.08 | 0.62 | 1.02 | 1.03 |
| Python: tobytes 64M | 1.7 ms | 0.99 | 1.01 | 1.00 | 1.05 | 1.01 | 1.01 | 1.01 |
| Python: tobytes [::-1] 1K | 23.0 µs | 1.00 | 0.10 | 0.08 | 0.17 | 0.10 | 0.04 | 0.12 |
| Python: tobytes [::2] 1K | 11.3 µs | 1.00 | 0.11 | 0.08 | 0.16 | 0.09 | 0.05 | 0.13 |
| Python: unpack_from(bytearray) | 69.9 ns | 1.00 | 0.99 | 1.00 | 1.03 | 0.99 | 0.99 | 0.99 |
| Python: unpack_from(memoryview) | 99.5 ns | 0.99 | 1.04 | 1.02 | 1.08 | 0.63 | 1.03 | 1.05 |
| Python: unpack_from(mmap) | 69.0 ns | 1.00 | 0.94 | 0.95 | 0.99 | 0.99 | 0.98 | 0.96 |
| Python: unpack_from(mmap) beyond 2 GB | - | - | 66.0 ns | 66.4 ns | 68.5 ns | 70.6 ns | 69.1 ns | 77.2 ns |
| C#: AcquireRelease, bytearray16 | 16.2 ns | 1.00 | 0.98 | 0.99 | 1.03 | 1.20 | 1.09 | 1.00 |
| C#: AcquireRelease, bytes16 | 4.8 ns | 1.00 | 0.98 | 1.00 | 1.14 | 1.67 | 1.57 | 0.99 |
| C#: AcquireRelease, bytes1K | 4.8 ns | 1.00 | 0.99 | 1.01 | 1.11 | 1.71 | 1.57 | 0.99 |
| C#: AcquireRelease, memoryview16 | 47.4 ns | 1.00 | 1.00 | 1.01 | 1.07 | 0.17 | 1.03 | 0.99 |
| C#: AcquireRelease, native16 | 5.8 ns | 0.99 | 1.04 | 1.11 | 1.02 | 1.87 | 1.58 | 0.99 |
| C#: Fill, bytearray16 | 16.4 ns | 0.99 | 1.01 | 1.03 | 1.02 | 1.26 | 1.15 | 1.07 |
| C#: Fill, native16 | 6.0 ns | 1.00 | 1.08 | 1.22 | 1.06 | 1.95 | 1.62 | 1.21 |
| C#: ReadInt32, bytearray16 | 16.3 ns | 1.00 | 0.98 | 0.99 | 1.02 | 1.22 | 1.03 | 1.00 |
| C#: ReadInt32, bytes16 | 4.8 ns | 1.00 | 1.02 | 1.03 | 1.13 | 1.84 | 1.23 | 1.05 |
| C#: ReadInt32, bytes1K | 4.8 ns | 1.00 | 1.01 | 1.03 | 1.14 | 1.83 | 1.23 | 1.06 |
| C#: ReadInt32, memoryview16 | 48.0 ns | 1.00 | 1.05 | 1.00 | 1.06 | 0.18 | 1.01 | 1.07 |
| C#: ReadInt32, native16 | 5.8 ns | 1.00 | 1.03 | 1.14 | 1.05 | 1.92 | 1.23 | 1.08 |
| C#: ReadInt32, native2.25G | - | - | 5.4 ns | 6.4 ns | 5.7 ns | 10.8 ns | 6.6 ns | 10.9 ns |
| C#: Sum, bytearray16 | 16.5 ns | 1.00 | 1.09 | 1.06 | 1.11 | 1.32 | 1.15 | 1.12 |
| C#: Sum, bytes16 | 5.2 ns | 1.00 | 1.22 | 1.25 | 1.34 | 2.02 | 1.58 | 1.43 |
| C#: Sum, bytes1K | 44.0 ns | 1.00 | 1.03 | 1.03 | 1.04 | 1.13 | 1.08 | 1.05 |
| C#: Sum, memoryview16 | 48.3 ns | 1.00 | 1.04 | 1.02 | 1.06 | 0.21 | 1.04 | 1.08 |
| C#: Sum, native16 | 6.4 ns | 0.99 | 1.13 | 1.28 | 1.10 | 1.99 | 1.59 | 1.28 |
| C#: Sum, native2.25G | - | - | 83.3 ms | 83.4 ms | 83.5 ms | 83.2 ms | 83.3 ms | 83.6 ms |
| C#: SumAnyLayout, bytearray16 | 60.3 ns | 1.00 | 0.36 | 0.36 | 0.37 | 0.47 | 0.38 | 0.38 |
| C#: SumAnyLayout, bytes16 | 55.9 ns | 0.99 | 0.21 | 0.21 | 0.21 | 0.31 | 0.22 | 0.22 |
| C#: SumAnyLayout, bytes1K | 2.1 µs | 0.99 | 0.14 | 0.14 | 0.14 | 0.14 | 0.14 | 0.14 |
| C#: SumAnyLayout, memoryview16 | 93.1 ns | 1.01 | 0.54 | 0.54 | 0.58 | 0.18 | 0.55 | 0.56 |
| C#: SumAnyLayout, native16 | 51.6 ns | 0.99 | 0.26 | 0.24 | 0.23 | 0.38 | 0.25 | 0.24 |
| C#: SumSmall, bytearray16 | 16.4 ns | 1.00 | 0.99 | 1.00 | 1.02 | 1.25 | 1.00 | 1.00 |
| C#: SumSmall, bytes16 | 5.2 ns | 1.00 | 1.02 | 1.00 | 1.02 | 1.77 | 1.00 | 1.00 |
| C#: SumSmall, bytes1K | 44.1 ns | 1.00 | 1.01 | 1.00 | 0.99 | 1.11 | 1.00 | 1.00 |
| C#: SumSmall, memoryview16 | 48.3 ns | 0.99 | 1.01 | 1.01 | 0.99 | 0.19 | 1.00 | 1.02 |
| C#: SumSmall, native16 | 6.3 ns | 1.00 | 1.04 | 1.12 | 1.19 | 1.80 | 1.09 | 1.00 |
| C#: SumStrided, reversed | 11.4 µs | 0.99 | 0.05 | 0.07 | 0.06 | 0.09 | 0.04 | 0.07 |
| C#: SumStrided, rows | 12.8 µs | 1.00 | 0.02 | 0.02 | 0.02 | 0.01 | 0.02 | 0.02 |
| C#: SumStrided, step2 | 11.2 µs | 1.00 | 0.05 | 0.07 | 0.06 | 0.09 | 0.04 | 0.07 |
| C#: Copy, float16 | 73.2 ns | 1.00 | 1.03 | 1.08 | 1.13 | 0.77 | 1.05 | 1.09 |
| C#: Copy, float64x64 | 854.0 ns | 1.00 | 1.05 | 1.00 | 1.00 | 0.95 | 1.00 | 1.00 |
| C#: Copy, float64x64 rows | 92.7 µs | 1.00 | 0.01 | 0.01 | 0.01 | 0.01 | 0.01 | 0.01 |
| C#: Wrap, float16 | 69.5 ns | 1.00 | 0.87 | 1.06 | 1.02 | 0.68 | 1.00 | 1.17 |
| C#: Wrap, float64x64 | 73.3 ns | 1.00 | 0.90 | 1.06 | 1.01 | 0.50 | 0.99 | 1.34 |
| C#: Wrap, float64x64 rows | 82.3 ns | 1.00 | 0.87 | 1.11 | 1.14 | 0.45 | 1.00 | 1.35 |

Creating and slicing a `memoryview`, 12 processes per benchmark, in ns. Three processes are not enough for this, so it is missing from both large tables:

| | Today | A | B | C | D | E | F |
|---|---|---|---|---|---|---|---|
| `memoryview(bytes)`, fastest | 246 | 212 | 242 | 241 | 159 | 242 | 244 |
| `memoryview(bytes)`, median | 281 | 230 | 277 | 301 | 203 | 266 | 281 |
| slice, fastest | 243 | 255 | 233 | 258 | 191 | 250 | 239 |
| slice, median | 288 | 298 | 266 | 296 | 227 | 269 | 264 |

### .NET 10

| | Today | Today, last run | A | B | C | D | E | F |
|---|---|---|---|---|---|---|---|---|
| Python: bytes(memoryview) | 291.3 ns | 1.00 | 1.00 | 1.00 | 1.01 | 0.88 | 1.00 | 1.00 |
| Python: crc32(bytes) | 453.4 ns | 1.00 | 0.99 | 0.98 | 1.00 | 0.95 | 1.00 | 1.00 |
| Python: md5(bytes) | 186.1 ns | 0.99 | 0.99 | 1.03 | 1.00 | 1.02 | 1.00 | 1.03 |
| Python: memoryview == 1K | 74.2 ns | 1.00 | 1.02 | 1.03 | 1.04 | 1.02 | 1.01 | 1.05 |
| Python: memoryview == 64M | 2.3 ms | 1.00 | 1.00 | 1.00 | 1.00 | 1.00 | 1.00 | 1.00 |
| Python: memoryview get | 33.8 ns | 0.99 | 0.99 | 1.00 | 0.98 | 0.99 | 1.00 | 1.03 |
| Python: memoryview get int | 33.0 ns | 1.00 | 1.08 | 1.01 | 0.99 | 1.02 | 1.00 | 1.04 |
| Python: memoryview index beyond 2 GB | - | - | 35.0 ns | 34.2 ns | 35.3 ns | 34.2 ns | - | 38.4 ns |
| Python: memoryview set | 34.8 ns | 1.00 | 1.01 | 1.04 | 1.00 | 1.02 | 1.00 | 1.01 |
| Python: pack_into(memoryview) | 118.5 ns | 1.00 | 1.01 | 1.03 | 1.03 | 0.62 | 1.03 | 1.04 |
| Python: tobytes [::-1] 1K | 23.7 µs | 1.01 | 0.10 | 0.12 | 0.16 | 0.09 | 0.04 | 0.15 |
| Python: tobytes [::2] 1K | 12.0 µs | 1.00 | 0.10 | 0.12 | 0.16 | 0.09 | 0.04 | 0.16 |
| Python: unpack_from(bytearray) | 67.2 ns | 0.99 | 1.00 | 1.00 | 1.00 | 1.00 | 1.00 | 1.00 |
| Python: unpack_from(memoryview) | 100.3 ns | 0.99 | 1.01 | 1.03 | 1.07 | 0.62 | 1.00 | 1.06 |
| Python: unpack_from(mmap) | 68.9 ns | 1.00 | 0.95 | 0.93 | 0.95 | 1.00 | 0.97 | 0.97 |
| Python: unpack_from(mmap) beyond 2 GB | - | - | 66.9 ns | 64.9 ns | 67.0 ns | 69.9 ns | 67.2 ns | 71.8 ns |
| C#: AcquireRelease, bytes16 | 4.7 ns | 1.00 | 0.95 | 1.01 | 1.06 | 1.71 | 1.58 | 0.95 |
| C#: AcquireRelease, native16 | 5.5 ns | 1.00 | 1.00 | 1.11 | 0.99 | 1.97 | 1.45 | 1.01 |
| C#: Fill, bytearray16 | 16.6 ns | 1.00 | 0.99 | 1.05 | 1.06 | 1.34 | 1.14 | 1.06 |
| C#: Fill, native16 | 5.6 ns | 1.00 | 1.05 | 1.24 | 1.09 | 2.35 | 1.65 | 1.25 |
| C#: ReadInt32, bytes16 | 4.7 ns | 1.00 | 1.00 | 1.00 | 1.12 | 1.90 | 1.19 | 1.01 |
| C#: ReadInt32, native16 | 5.5 ns | 1.00 | 1.00 | 1.12 | 1.04 | 2.01 | 1.22 | 1.06 |
| C#: ReadInt32, native2.25G | - | - | 5.3 ns | 6.2 ns | 5.3 ns | 11.0 ns | 6.2 ns | 10.8 ns |
| C#: Sum, bytes16 | 5.0 ns | 1.00 | 1.26 | 1.37 | 1.31 | 2.02 | 1.75 | 1.45 |
| C#: Sum, native16 | 5.9 ns | 1.00 | 1.18 | 1.35 | 1.21 | 2.14 | 1.73 | 1.32 |
| C#: Sum, native2.25G | - | - | 83.2 ms | 83.2 ms | 83.4 ms | 83.3 ms | 83.2 ms | 83.0 ms |
| C#: SumAnyLayout, bytes16 | 85.8 ns | 1.00 | 0.14 | 0.14 | 0.13 | 0.20 | 0.14 | 0.14 |
| C#: SumAnyLayout, native16 | 51.6 ns | 1.00 | 0.23 | 0.24 | 0.23 | 0.38 | 0.25 | 0.24 |
| C#: SumSmall, bytes16 | 5.0 ns | 1.00 | 1.00 | 1.00 | 1.00 | 1.85 | 1.00 | 1.00 |
| C#: SumSmall, native16 | 5.9 ns | 1.00 | 0.99 | 1.12 | 1.20 | 1.95 | 1.13 | 0.99 |
| C#: SumStrided, reversed | 12.1 µs | 1.00 | 0.04 | 0.07 | 0.05 | 0.08 | 0.04 | 0.07 |
| C#: SumStrided, rows | 13.4 µs | 1.01 | 0.02 | 0.02 | 0.02 | 0.01 | 0.01 | 0.02 |
| C#: SumStrided, step2 | 12.1 µs | 1.00 | 0.04 | 0.07 | 0.05 | 0.08 | 0.04 | 0.07 |
| C#: Copy, float16 | 69.8 ns | 1.00 | 1.00 | 1.06 | 1.10 | 0.78 | 1.04 | 1.09 |
| C#: Copy, float64x64 | 809.5 ns | 1.00 | 1.00 | 1.00 | 1.01 | 0.96 | 1.00 | 1.01 |
| C#: Copy, float64x64 rows | 96.5 µs | 1.02 | 0.01 | 0.01 | 0.01 | 0.01 | 0.01 | 0.01 |
| C#: Wrap, float16 | 67.5 ns | 1.00 | 0.87 | 1.07 | 0.99 | 0.69 | 1.00 | 1.31 |
| C#: Wrap, float64x64 | 69.7 ns | 1.00 | 0.86 | 1.02 | 1.03 | 0.49 | 1.01 | 1.32 |
| C#: Wrap, float64x64 rows | 78.9 ns | 1.00 | 0.87 | 1.04 | 1.14 | 0.43 | 0.99 | 1.20 |
