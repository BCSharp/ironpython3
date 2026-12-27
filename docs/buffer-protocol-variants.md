# Buffers over 2 GB: comparison of six designs

This compares six working prototypes for [#2085](https://github.com/IronLanguages/ironpython3/issues/2085). Each one lives on its own branch, was written to the same scope, and was checked with the same tests and benchmarks.

**Recommendation: design A.** `IPythonBuffer` becomes `nint`-based in place and exposes a new `NativeSpan<byte>`; `AsSpan()` and `AsReadOnlySpan()` stay as checked helpers. Three designs support everything over 2 GB with a single protocol: A, B and D. D makes small buffers twice as expensive. A and B read them equally fast, so the choice between those two is about ease of use: in A, memory of any size is one value that can be sliced, passed on, and read or written in chunks. Five changes are proposed [below](#what-to-change-in-a-before-merging).

B is a close second. It is the better choice if a new public span type is not wanted.

If external exporters must keep working without a rebuild, choose C instead.

## The designs

| | Branch | Protocol | Access to memory |
|---|---|---|---|
| **A** | `buffer-protocol-nativespan` | `IPythonBuffer` changes to `nint` in place | `NativeSpan<byte>` |
| **B** | `buffer-protocol-windowed` | `IPythonBuffer` changes to `nint` in place | `AsSpan(nint start, int length)` |
| **C** | `buffer-protocol-parallel` | Unchanged, plus a second `nint`-based protocol and adapters | `NativeSpan<byte>` |
| **D** | `buffer-protocol-descriptor` | `IPythonBuffer` replaced by sealed class `PythonBuffer`, similar to `Py_buffer` | Both of the above |
| **E** | `buffer-protocol-subrange` | Unchanged, plus an optional interface to export a part of an object | `Span<byte>` per part |
| **F** | `buffer-protocol-tensorspan` | `IPythonBuffer` changes to `nint` in place | `TensorSpan<byte>` over 2 GB |

## Summary

| | A | B | C | D | E | F |
|---|---|---|---|---|---|---|
| `struct`, `crc32`, `hashlib`, file write over 2 GB | yes | yes | yes | yes | yes | .NET 8+ only |
| `memoryview` over 2 GB | yes | yes | yes | yes | **no** | .NET 8+ only |
| Existing external exporters | need changes | need changes | work | need a rewrite | work | need changes |
| Existing external consumers | rebuild, small edits | rebuild, small edits | work | rebuild, rename types | work | rebuild, small edits |
| Consumer files here changed only because of the API | 7 | 6 | 0 | 15 | 0 | 5 |
| Product code changed, lines | +820 −454 | +1186 −482 | +1061 −411 | +1610 −1275 | +872 −294 | +938 −380 |
| ... plus the shared `NativeSpan.cs` | +635 | | +635 | +635 | | |
| Sample exporter, lines of code (today 55, limited to 2 GB) | 38 | 29 | 44 | 25 | 48 | 36 |
| Read 16-byte `bytes` as one span (today 3.7 ns) | 3.8 ns | 3.8 ns | 3.8 ns | **7.5 ns** | 3.8 ns | 3.8 ns |
| Read 16-byte `bytes` in chunks, contiguous data only | 4.5 ns | 4.8 ns | 5.0 ns | **7.9 ns** | 6.3 ns | 5.0 ns |
| Read 16-byte `bytes` in chunks, any layout | 5.9 ns | 5.4 ns | 5.9 ns | **12.6 ns** | 7.0 ns | 6.2 ns |
| Read 4 bytes beyond 2 GB | 3.9 ns | 4.8 ns | 4.0 ns | 9.1 ns | 4.9 ns | **19.5 ns** |

All variants pass the existing suites that exercise the protocol, on .NET 10 and on net462 under Mono. In the tests over 2 GB, only the limits shown above fail. Managed arrays over 2 GB, such as `array.array('d')` with 2²⁸ items, were tested on .NET 8 or later only.

## What the measurements say

Times are for .NET 10 unless noted, and the [full tables](#all-results) are at the end. Differences of about 5% or less are within the noise.

- **Python code barely notices the protocol.** `crc32` or `md5` of 64 bytes changes by at most 5% in any design on .NET 10, and `struct.unpack_from` on an `mmap` is as fast as today or slightly faster.
- **C# consumers of tiny buffers pay 1–3 ns for supporting any size, except in D.** Reading a 16-byte `bytes` as one span takes 3.8 ns. In A, B, C and F, code that also works over 2 GB adds about 1 ns if the data is contiguous, and about 2 ns with the enumerator that handles any layout. E adds 2.5–3 ns, and its any-layout enumerator is limited to 2 GB. D doubles the time needed to get any buffer from `bytes`; its descriptor takes 72 bytes instead of 32.
- **On .NET 8, the any-layout enumerators of B and F are still slow:** 2.2–2.6 times today's time for 16 bytes. The other designs were not measured with theirs.
- **Chunk enumerators are easy to make slow by accident.** They are fast only if the JIT keeps them in registers. In B, choosing between two spans with `?:` instead of `if` prevented that. In F, it was two calls that received the address of the enumerator or of its field. Fixing this on .NET 10 brought B from 9.0 to 5.4 ns and F from 11.2 to 6.2 ns. D's enumerator was not examined and may have the same problem.
- **C is slower on .NET 8.** Requesting a native buffer from `bytes` costs about 4 ns more there, probably due to a failed interface cast that .NET 10 optimizes better.
- **Non-contiguous data is 6 to 26 times faster from Python, depending on the design.** `mv[::2].tobytes()` on 1 KB drops from 11.9 µs to 0.5–1.9 µs, and from 54 KB of garbage to about 0.6 KB. This comes from replacing the recursive `IEnumerable<int>`, which any design can use.
- **Bulk throughput is identical** for hashing, comparing, copying, and reading 2.25 GB.
- **D is faster on `memoryview` operations**: `unpack_from` on a `memoryview` takes 35% less time. Its views share one buffer instead of requesting a new one each time. The other designs can do the same.
- **Slicing a `memoryview` may be slightly slower in A and C.** This benchmark is noisy: today's code alone varies from 179 to 285 ns. Comparing the fastest runs, A and C were 15–27 ns slower in both rounds. The cause is not known; sharing the buffer as in D would avoid most of this work.

## Strengths and weaknesses

### A: native spans in place

Existing calls to `AsSpan()` and `AsReadOnlySpan()` all compiled unchanged.

```csharp
// random access                                          // streaming
var span = buffer.AsReadOnlyNativeSpan();                 foreach (var chunk in buffer.AsReadOnlyNativeSpan().EnumerateChunks())
var item = span.AsReadOnlySpan(offset, size);                 Process(chunk);
```

- `NativeSpan` is a new public type to maintain, with two implementations: a `ref` field on .NET 8+, and `Span` plus pointer arithmetic elsewhere.
- An object that is too large is reported when the span is requested, not in `GetBuffer()`. A consumer that forgets `using` leaves the object locked.
- Streaming through the span is only correct for contiguous data. `buffer.EnumerateChunks()` handles any layout.

### B: windowed spans in place

- No new span type, and the safest base class for exporters: they supply a pointer and a length, and IronPython checks all bounds.
- Its enumerator for writing is slow on small buffers: filling 16 bytes of native memory takes 16 ns, compared to 5 ns in A. Only part of the cause is known. A loop over `AsSpan(start, length)` takes 4.8 ns.
- Comparing two buffers requires offset arithmetic or two enumerators in step.

### C: a parallel protocol

- The only complete solution that is fully compatible. A program with its own exporter and consumers, compiled against today's assemblies, ran with the new ones without recompiling.
- Everything exists twice: interfaces, buffers, adapters. `GetBuffer()`, the more obvious name, is the one limited to 2 GB.

### D: a sealed descriptor

- The easiest to implement: `bytes`, `bytearray` and `BytesIO` each need one line.
- The largest change, and getting any buffer from `bytes` takes twice as long as today.
- Cannot be extended by subclassing, so memory in several blocks cannot be exported.
- Has a known regression: after `ctypes.resize(x, 8)` on a `c_int`, `bytes(x)` returns 4 bytes instead of 8.

### E: exporting parts of an object

- The smallest change, and as compatible as C. It covers the original use case, `struct.unpack_from` on a large `mmap`, and streaming.
- It can never support a `memoryview` over 2 GB.
- Another thread can close an `mmap` between two parts, so hashing or writing it can fail halfway.

### F: `TensorSpan<byte>`

- `TensorSpan` is 120 bytes and expensive to create: reading a 16-byte `bytes` through one takes 16.8 ns instead of 3.8 ns. The prototype therefore uses regular spans up to 2 GB, and pays the price only beyond that.
- It rejects negative strides, so `memoryview` keeps its own layout.
- The type is not available on net462 and netstandard2.0, and it makes `System.Numerics.Tensors` a public dependency.
- **`Tensor.SequenceEqual` returns wrong results above 4 GB.** In version 10.0.16 it reports two different blocks of 4 GiB + 64 bytes as equal.

## What to change in A before merging

1. **Keep `int NumBytes()` as a checked method and add `nint NativeNumBytes()`.** With `NumBytes()` returning `nint`, two calls in `_codecs.cs` still compiled but would have passed `System.IntPtr` to Python. A, B and F all ran into this. The change also removes most of the forced edits in consumers.
2. **Take the base class for unmanaged memory from B**, so that external exporters write no pointer arithmetic.
3. **Share one buffer among memoryviews, as in D.**
4. **Find out why E copies strided data more than twice as fast** (0.5 µs instead of 1.2 µs for `mv[::2].tobytes()`), and take that over. Copying single-byte runs without a call is part of it, but D does that too and gains little.
5. **Fix `MemoryView.Pin()`**, see the first bug below.

## Decisions for the maintainers

- **`nint` or `long` in the public interface?** `long` cannot leak into Python as `IntPtr` and is the same on all frameworks. It needs more casts and is slower in 32-bit processes. The prototypes use `nint`.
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

- Apple M3 Max, macOS, .NET 10.0.7 and .NET 8, BenchmarkDotNet, three processes per benchmark (12 for creating and slicing a `memoryview`). Mono was tested but not timed.
- One worktree at a time on an idle machine. Today's code ran first and last: on .NET 10 the two runs differ by 5.6% at most, and by over 2.5% in only four benchmarks.
- B and F were measured again after their enumerators were fixed, and their columns contain only the new results. Repeating seven benchmarks of today's code at the same time gave the same results as before within 3%.
- The two rows about reading in chunks in the summary come from a separate benchmark, which is not on any of the branches. It reads the same object in the same two ways in every design. The first way is the `NativeSpan` enumerator in A, C and D, a loop over slices in B and F, and buffers of parts of the object in E.
- **Not measured: Windows and x64.** Windows on x64 returns 16-byte structs such as `Span` and `NativeSpan` through memory instead of registers, so A should be measured there before merging.
- The benchmarks are in [tests/IronPython.Benchmarks](../tests/IronPython.Benchmarks/README.md). Only `VariantAdapter.cs` and `ThirdPartyExporter.cs` differ between the branches.

## All results

The column "Today" is absolute time per operation. The others are relative to the mean of both runs of today's code, so lower is better. Benchmarks that today's code cannot run are absolute. "C#" rows call the consumers in `VariantAdapter.cs`: `SumSmall` reads one span, `Sum` reads in chunks, `ReadInt32` reads 4 bytes at an offset.

**Do not compare `Sum` between designs.** A, C and D use an enumerator for contiguous data there, and B and F one for any layout, which does more work. The summary compares them fairly. The same applies to `Fill` in B, which uses the slow enumerator for writing.

### .NET 10

| | Today | Today, last run | A | B | C | D | E | F |
|---|---|---|---|---|---|---|---|---|
| Python: bytes(memoryview) | 276.4 ns | 0.99 | 0.99 | 1.01 | 1.00 | 0.85 | 1.00 | 1.00 |
| Python: crc32 1M | 23.0 ms | 1.00 | 0.93 | 0.92 | 1.00 | 0.93 | 0.93 | 0.95 |
| Python: crc32(bytes) | 446.2 ns | 1.02 | 1.03 | 1.03 | 1.01 | 1.04 | 1.00 | 0.99 |
| Python: md5 1M | 2.1 ms | 1.00 | 1.00 | 1.00 | 1.00 | 1.00 | 1.00 | 1.01 |
| Python: md5(bytes) | 176.7 ns | 1.00 | 1.01 | 1.05 | 1.01 | 1.04 | 1.02 | 1.05 |
| Python: memoryview == 1K | 60.9 ns | 0.99 | 1.05 | 1.04 | 1.05 | 1.04 | 1.00 | 1.03 |
| Python: memoryview == 64M | 1.3 ms | 1.00 | 1.00 | 1.00 | 1.00 | 1.00 | 1.01 | 1.01 |
| Python: memoryview get | 30.4 ns | 1.00 | 1.03 | 1.03 | 1.03 | 1.02 | 1.01 | 1.14 |
| Python: memoryview get int | 31.5 ns | 0.98 | 1.00 | 1.03 | 0.97 | 1.02 | 1.04 | 1.06 |
| Python: memoryview index beyond 2 GB | - | - | 32.1 ns | 32.3 ns | 32.2 ns | 32.4 ns | - | 50.5 ns |
| Python: memoryview set | 34.0 ns | 1.00 | 1.01 | 1.00 | 1.03 | 1.01 | 1.01 | 1.02 |
| Python: pack_into(memoryview) | 114.8 ns | 1.00 | 1.00 | 1.01 | 1.02 | 0.62 | 1.01 | 1.04 |
| Python: tobytes 64M | 5.0 ms | 1.00 | 1.00 | 1.02 | 1.00 | 1.01 | 0.99 | 0.99 |
| Python: tobytes [::-1] 1K | 23.7 µs | 1.00 | 0.10 | 0.08 | 0.14 | 0.09 | 0.04 | 0.15 |
| Python: tobytes [::2] 1K | 11.9 µs | 1.00 | 0.10 | 0.12 | 0.15 | 0.09 | 0.04 | 0.16 |
| Python: unpack_from(bytearray) | 66.7 ns | 1.00 | 1.00 | 1.00 | 1.00 | 1.00 | 1.00 | 1.00 |
| Python: unpack_from(memoryview) | 93.3 ns | 1.00 | 1.04 | 1.05 | 1.04 | 0.65 | 1.04 | 1.08 |
| Python: unpack_from(mmap) | 68.6 ns | 1.00 | 0.92 | 0.95 | 0.94 | 0.96 | 0.95 | 1.00 |
| Python: unpack_from(mmap) beyond 2 GB | - | - | 63.9 ns | 64.4 ns | 64.6 ns | 67.5 ns | 67.3 ns | 89.3 ns |
| C#: AcquireRelease, bytearray16 | 14.5 ns | 1.00 | 1.01 | 1.03 | 1.02 | 1.27 | 1.14 | 1.00 |
| C#: AcquireRelease, bytes16 | 3.5 ns | 1.00 | 0.94 | 1.03 | 1.10 | 1.92 | 1.69 | 0.94 |
| C#: AcquireRelease, bytes1K | 3.5 ns | 1.00 | 0.98 | 1.05 | 1.11 | 1.86 | 1.76 | 0.93 |
| C#: AcquireRelease, memoryview16 | 44.4 ns | 1.00 | 1.05 | 1.05 | 1.08 | 0.15 | 1.07 | 1.01 |
| C#: AcquireRelease, native16 | 4.2 ns | 0.99 | 1.02 | 1.20 | 0.99 | 2.30 | 1.65 | 1.01 |
| C#: Fill, bytearray16 | 15.0 ns | 1.00 | 1.01 | 1.31 | 1.14 | 1.43 | 1.15 | 1.06 |
| C#: Fill, native16 | 4.7 ns | 1.02 | 1.06 | 3.46 | 1.06 | 2.28 | 1.59 | 1.06 |
| C#: ReadInt32, bytearray16 | 14.5 ns | 1.00 | 1.01 | 1.02 | 1.05 | 1.31 | 1.08 | 1.02 |
| C#: ReadInt32, bytes16 | 3.5 ns | 1.00 | 1.04 | 1.09 | 1.17 | 1.98 | 1.25 | 1.01 |
| C#: ReadInt32, bytes1K | 3.5 ns | 1.00 | 1.02 | 1.09 | 1.13 | 1.98 | 1.23 | 1.00 |
| C#: ReadInt32, memoryview16 | 45.1 ns | 1.00 | 1.05 | 1.05 | 1.08 | 0.15 | 1.03 | 1.11 |
| C#: ReadInt32, native16 | 4.2 ns | 0.99 | 1.02 | 1.22 | 1.06 | 2.25 | 1.29 | 1.08 |
| C#: ReadInt32, native2.25G | - | - | 3.9 ns | 4.8 ns | 4.0 ns | 9.1 ns | 4.9 ns | 19.5 ns |
| C#: Sum, bytearray16 | 14.8 ns | 1.00 | 1.09 | 1.17 | 1.18 | 1.40 | 1.27 | 1.21 |
| C#: Sum, bytes16 | 3.8 ns | 1.00 | 1.31 | 1.56 | 1.38 | 2.28 | 1.92 | 1.78 |
| C#: Sum, bytes1K | 42.0 ns | 1.00 | 1.04 | 1.12 | 1.10 | 1.17 | 1.17 | 1.08 |
| C#: Sum, memoryview16 | 45.2 ns | 1.01 | 1.09 | 1.07 | 1.11 | 0.19 | 1.10 | 1.10 |
| C#: Sum, native16 | 4.5 ns | 1.03 | 1.20 | 1.54 | 1.18 | 2.46 | 1.92 | 1.68 |
| C#: Sum, native2.25G | - | - | 84.1 ms | 84.3 ms | 84.0 ms | 84.1 ms | 84.0 ms | 84.3 ms |
| C#: SumSmall, bytearray16 | 14.8 ns | 1.00 | 1.02 | 1.03 | 1.04 | 1.29 | 1.02 | 1.00 |
| C#: SumSmall, bytes16 | 3.7 ns | 1.00 | 1.02 | 1.03 | 1.02 | 2.04 | 1.03 | 1.01 |
| C#: SumSmall, bytes1K | 42.0 ns | 1.00 | 1.03 | 1.02 | 1.00 | 1.16 | 1.05 | 0.99 |
| C#: SumSmall, memoryview16 | 45.6 ns | 1.00 | 1.04 | 1.05 | 1.01 | 0.17 | 1.02 | 1.02 |
| C#: SumSmall, native16 | 4.7 ns | 0.99 | 1.06 | 1.11 | 1.17 | 2.18 | 1.12 | 0.98 |
| C#: SumStrided, reversed | 12.1 µs | 1.00 | 0.05 | 0.07 | 0.05 | 0.08 | 0.04 | 0.07 |
| C#: SumStrided, rows | 13.1 µs | 1.00 | 0.02 | 0.02 | 0.02 | 0.01 | 0.02 | 0.02 |
| C#: SumStrided, step2 | 12.4 µs | 1.01 | 0.04 | 0.07 | 0.05 | 0.08 | 0.04 | 0.06 |

Creating and slicing a `memoryview`, 12 processes per benchmark, in ns. Both have two modes, so the median mostly shows how many processes ended up in each.

| | Today | Today, last run | A | B | C | D | E | F |
|---|---|---|---|---|---|---|---|---|
| `memoryview(bytes)`, fastest | 176 | 176 | 168 | 184 | 188 | 128 | 177 | 181 |
| `memoryview(bytes)`, median | 247 | 183 | 223 | 189 | 211 | 144 | 243 | 260 |
| slice, fastest | 179 | 179 | 205 | 176 | 206 | 140 | 185 | 177 |
| slice, median | 207 | 249 | 216 | 180 | 268 | 149 | 272 | 217 |

### .NET 8

A shorter run. Creating and slicing a `memoryview` is left out, because three processes are not enough for it.

| | Today | Today, last run | A | B | C | D | E | F |
|---|---|---|---|---|---|---|---|---|
| Python: bytes(memoryview) | 331.1 ns | 1.00 | 0.94 | 1.01 | 1.02 | 0.85 | 0.94 | 1.00 |
| Python: crc32(bytes) | 566.3 ns | 1.01 | 1.02 | 0.98 | 1.01 | 1.00 | 1.01 | 1.01 |
| Python: md5(bytes) | 188.9 ns | 1.00 | 1.03 | 1.09 | 1.08 | 1.04 | 1.02 | 1.07 |
| Python: memoryview == 1K | 60.2 ns | 1.00 | 1.00 | 1.04 | 1.16 | 1.02 | 1.00 | 1.05 |
| Python: memoryview get | 37.0 ns | 1.00 | 0.96 | 1.01 | 1.01 | 0.98 | 1.00 | 1.07 |
| Python: memoryview get int | 37.6 ns | 1.00 | 0.95 | 0.99 | 0.98 | 0.97 | 0.98 | 1.07 |
| Python: memoryview set | 40.8 ns | 1.00 | 0.95 | 1.00 | 1.00 | 0.97 | 0.98 | 1.06 |
| Python: pack_into(memoryview) | 118.1 ns | 1.00 | 1.02 | 1.02 | 1.08 | 0.63 | 1.02 | 1.05 |
| Python: tobytes [::-1] 1K | 28.2 µs | 1.01 | 0.08 | 0.10 | 0.12 | 0.09 | 0.04 | 0.09 |
| Python: tobytes [::2] 1K | 14.2 µs | 1.00 | 0.08 | 0.11 | 0.08 | 0.09 | 0.04 | 0.09 |
| Python: unpack_from(bytearray) | 66.1 ns | 1.00 | 1.00 | 1.02 | 1.04 | 1.01 | 1.02 | 1.04 |
| Python: unpack_from(memoryview) | 99.3 ns | 1.00 | 1.02 | 1.04 | 1.11 | 0.66 | 1.04 | 1.10 |
| Python: unpack_from(mmap) | 72.0 ns | 1.00 | 0.94 | 0.93 | 1.02 | 1.02 | 0.98 | 0.99 |
| C#: AcquireRelease, bytes16 | 3.7 ns | 1.00 | 1.00 | 1.02 | 2.15 | 2.50 | 2.22 | 1.01 |
| C#: AcquireRelease, native16 | 4.3 ns | 1.00 | 1.01 | 1.14 | 1.23 | 2.43 | 1.95 | 1.06 |
| C#: ReadInt32, bytes16 | 4.0 ns | 1.00 | 0.99 | 1.07 | 1.99 | 2.44 | 1.72 | 1.01 |
| C#: ReadInt32, native16 | 4.6 ns | 0.99 | 1.02 | 1.10 | 1.17 | 2.37 | 1.50 | 1.14 |
| C#: Sum, bytes16 | 4.2 ns | 1.00 | 1.57 | 2.24 | 2.45 | 2.60 | 2.12 | 2.54 |
| C#: Sum, native16 | 4.9 ns | 0.99 | 1.25 | 2.54 | 1.43 | 2.35 | 1.74 | 2.63 |
| C#: SumSmall, bytes16 | 4.2 ns | 1.00 | 1.04 | 1.00 | 1.02 | 2.38 | 1.02 | 1.04 |
| C#: SumSmall, native16 | 4.8 ns | 1.02 | 0.99 | 1.13 | 1.52 | 2.23 | 1.11 | 1.06 |
