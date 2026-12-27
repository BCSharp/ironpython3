#!/usr/bin/env bash
# Runs the test suites that exercise the buffer protocol, the same selection for every design variant.
#
# Usage: run-suites.sh <framework> [configuration]
# The solution must be already built. Prints the names of failed tests and the combined totals.
# Exit code is 0 only if all shards ran tests and none failed.

set -u
framework=${1:?framework expected, e.g. net10.0}
configuration=${2:-Release}
root=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
bin="$root/bin/$configuration/$framework"
logs="$root/bin/suites-$framework"
mkdir -p "$logs"
rm -f "$logs"/*.log

# Shards run in parallel. They do not overlap, so the totals add up.
shards=(
    "test_io"
    "test_re"
    "array ctypes struct base64 bytes buffer binascii test_uu memoryio fileio"
    "memoryview mmap hashlib test_hash zlib bz2 codecs marshal audioop test_file test_int test_long NativeSpan"
)

if [[ $framework == net4* && ${OS:-} != Windows_NT ]]; then
    command=(mono "$bin/IronPython.Tests.exe")
    runconfig="<DisableAppDomain>true</DisableAppDomain>" # Mono can segfault in AppDomain.Unload
else
    command=("$bin/IronPython.Tests")
    runconfig=""
fi
export TESTINGPLATFORM_TELEMETRY_OPTOUT=1

cat > "$logs/runsettings.xml" <<XML
<?xml version="1.0" encoding="UTF-8"?>
<RunSettings>
  <RunConfiguration>$runconfig</RunConfiguration>
  <TestRunParameters>
    <Parameter name="FRAMEWORK" value="$framework" />
    <Parameter name="CONFIGURATION" value="$configuration" />
  </TestRunParameters>
  <NUnit><Verbosity>-1</Verbosity></NUnit>
</RunSettings>
XML

for i in "${!shards[@]}"; do
    filter=""
    for name in ${shards[$i]}; do
        # Not FullyQualifiedName: it includes the path of the test file, hence the name of the worktree.
        filter+="${filter:+|}Name~$name"
    done
    (
        # Suites use fixed names of temporary files, so parallel runs must not share the directory.
        # The path has to be short, because Unix domain sockets created there are limited to about 100 characters.
        export TMPDIR="${SUITES_TMP:-/tmp}/$(basename "$root")-$framework-$i/"
        export TMP="$TMPDIR" TEMP="$TMPDIR" # used on Windows
        mkdir -p "$TMPDIR"
        cd "$root" && "${command[@]}" --filter "$filter" --settings "$logs/runsettings.xml" \
            --output Detailed --no-progress --results-directory "$logs" > "$logs/$i.log" 2>&1
        echo $? > "$logs/$i.status"
    ) &
done
wait

rg --no-filename --no-line-number --only-matching '^\s*failed \S+' "$logs"/*.log | sed 's/^ *//' | sort --unique
for key in total failed succeeded skipped; do
    rg --no-filename --no-line-number --only-matching --replace '$1' "^  $key: ([0-9]+)" "$logs"/*.log \
        | awk -v key=$key '{ n += $1 } END { printf "%s: %d  ", key, n }'
done
echo; echo "exit codes: $(cat "$logs"/*.status | tr '\n' ' ') logs: $logs"
[[ $(cat "$logs"/*.status | sort --unique) == 0 ]]
