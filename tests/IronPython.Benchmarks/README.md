# Benchmarks of the buffer protocol

The project compares design variants of the buffer protocol with support for buffers larger than 2 GB
([#2085](https://github.com/IronLanguages/ironpython3/issues/2085)). Each variant lives in its own worktree and
branch `buffer-protocol-*`; branch `buffer-protocol` holds the baseline.

The targets are, in the order of importance: .NET 11, .NET 10, and .NET Framework 4.6.2. On .NET Framework it is enough
that the protocol works and is not substantially slower than on .NET 10.

Only three files differ between the variants:

* `VariantAdapter.cs` — typical consumers of the protocol, written the way the variant intends.
* `ThirdPartyExporter.cs` — a block of unmanaged memory exported by a library that uses public APIs only.
* `VariantTensors.cs` — conversion of buffers to tensors of `System.Numerics.Tensors`, using public APIs only.
  The part that is common to all variants is in `TensorBridge.cs`. Not available on .NET Framework.

All commands are run from the root of the worktree.

```bash
dotnet build IronPython.slnx --configuration Release
dotnet build tests/IronPython.Benchmarks --configuration Release

# functional tests
tests/IronPython.Benchmarks/run-suites.sh net11.0   # existing suites that exercise the protocol; also net10.0, net462
tests/IronPython.Benchmarks/run-large.sh net11.0    # buffers larger than 2 GB; also net10.0, net462

# checks that the variant does the same work as the others
dotnet run --project tests/IronPython.Benchmarks --configuration Release --framework net11.0 --no-build -- --check

# measurements of one variant; the machine should be otherwise idle
dotnet run --project tests/IronPython.Benchmarks --configuration Release --framework net11.0 --no-build -- --filter '*'
```

To build and measure all variants, one after another, and to compare the results (PowerShell, any operating system):

```powershell
tests/IronPython.Benchmarks/measure.ps1                              # net11.0, net10.0, and on Windows net462
tests/IronPython.Benchmarks/measure.ps1 net11.0 -Filter '*bytes16*'  # a quick look
tests/IronPython.Benchmarks/compare.ps1 net11.0                      # a Markdown table
```

The variants have to be checked out as worktrees of the same repository, each on its own branch:

```bash
for v in nativespan windowed parallel descriptor subrange tensorspan; do
    git worktree add ../buffer-protocol-$v buffer-protocol-$v
    git -C ../buffer-protocol-$v submodule update --init
done
```

On Windows, the shell scripts require Git Bash and [ripgrep](https://github.com/BurntSushi/ripgrep).
On other systems, `net462` runs on Mono. That is good enough for functional tests, but its performance says nothing
about .NET Framework. The maximum speed of code compiled for .NET Framework is the same for 4.6.2 and 4.7,
because both run on the same installed runtime and none of the packages in use has a separate version for 4.7.

BenchmarkDotNet builds the project that it finds in the current directory, therefore each variant has to be measured from
the root of its own worktree. `measure.ps1` takes care of that, and the benchmarks fail if they contain a wrong variant.

Set `SUITES_TMP` to change the parent directory of temporary files used by the suites (default `/tmp`).
Benchmark results are placed in directory `artifacts`, which is not versioned.
