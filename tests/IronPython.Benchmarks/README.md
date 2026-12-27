# Benchmarks of the buffer protocol

The project compares design variants of the buffer protocol with support for buffers larger than 2 GB
([#2085](https://github.com/IronLanguages/ironpython3/issues/2085)). Each variant lives in its own worktree and
branch `buffer-protocol-*`; branch `buffer-protocol` holds the baseline.

Only two files differ between the variants:

* `VariantAdapter.cs` — typical consumers of the protocol, written the way the variant intends.
* `ThirdPartyExporter.cs` — a block of unmanaged memory exported by a library that uses public APIs only.

All commands are run from the root of the worktree.

```bash
dotnet build IronPython.slnx --configuration Release
dotnet build tests/IronPython.Benchmarks --configuration Release

# functional tests
tests/IronPython.Benchmarks/run-suites.sh net10.0   # existing suites that exercise the protocol; also net462, using Mono
tests/IronPython.Benchmarks/run-large.sh net10.0    # buffers larger than 2 GB; also net462

# checks that the variant does the same work as the others
dotnet run --project tests/IronPython.Benchmarks --configuration Release --framework net10.0 --no-build -- --check

# measurements; the machine should be otherwise idle
dotnet run --project tests/IronPython.Benchmarks --configuration Release --framework net10.0 --no-build -- --filter '*'
```

Set `SUITES_TMP` to change the parent directory of temporary files used by the suites (default `/tmp`).
Benchmark results are placed in directory `artifacts/results`, which is not versioned.
