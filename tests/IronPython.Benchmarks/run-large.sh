#!/usr/bin/env bash
# Runs the tests of buffers larger than 2 GB.
#
# Usage: run-large.sh <framework> [configuration]
# The solution must be already built. Exit code is 0 only if all tests passed.

set -u
framework=${1:?framework expected, e.g. net10.0}
configuration=${2:-Release}
root=$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)
bin="$root/bin/$configuration/$framework"
log="$root/bin/large-$framework.log"

if [[ $framework != net4* ]]; then
    command=(dotnet "$bin/ipy.dll")
elif [[ ${OS:-} == Windows_NT ]]; then
    command=("$bin/ipy.exe")
else
    command=(mono "$bin/ipy.exe")
fi

export IPY_LARGE_BUFFER_TESTS=1 IRONPYTHONPATH="$root/src/core/IronPython.StdLib/lib"
"${command[@]}" "$root/tests/suite/test_buffer_large.py" > "$log" 2>&1
status=$?
rg --no-line-number '\.\.\. |^[A-Za-z.]*(Error|Exception)\b|^Ran|^FAILED|^OK' "$log"
echo "log: $log"
exit $status
