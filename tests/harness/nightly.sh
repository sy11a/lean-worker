#!/bin/sh
# Runs the whole opencode harness battery for the sy11a nightly (spec H5, #182):
#   bash tests/harness/nightly.sh <out-dir>
# Fetches every version pinned in tests/harness/opencode-binaries.json that is not in the cache yet, runs
# tests/harness/run.sh with a TRX into <out-dir> and the console output in <out-dir>/harness.log.
# Exit code: 0 green, 1 findings (failed tests), 2 could not run. The last line of stdout is a one-line summary.
set -eu

finished=
finish() {
    finished=1
    echo "harness: $2"
    exit "$1"
}
cannot() {
    finish 2 "could not run: $*"
}
trap '[ -n "$finished" ] || { echo "harness: could not run: unexpected error"; exit 2; }' EXIT

[ $# -eq 1 ] || cannot "usage: nightly.sh <out-dir>"
out=$1
[ -d "$out" ] || cannot "$out is not a directory"
out=$(CDPATH='' cd -- "$out" && pwd) || cannot "$out is not accessible"

for tool in bwrap curl jq dotnet; do
    command -v "$tool" >/dev/null 2>&1 || cannot "$tool is needed"
done
[ -n "${HOME:-}" ] || cannot "HOME is not set"

here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
versions=$(jq -r '.binaries | keys | join(" ")' "$here/opencode-binaries.json") || cannot "cannot read opencode-binaries.json"
[ -n "$versions" ] || cannot "no version is pinned"

# The cache layout of fetch-opencode.sh and OpencodeBinary.PathOf.
for v in $versions; do
    if [ ! -f "$HOME/.cache/lean-worker/harness/opencode/$v/pkg/package/bin/opencode" ]; then
        sh "$here/fetch-opencode.sh" "$v" || cannot "fetch of opencode $v failed"
    fi
done

rc_file="$out/.run-status"
{
    rc=0
    # Microsoft.Testing.Platform (global.json) rejects VSTest's --logger; xunit.v3 writes the TRX itself.
    sh "$here/run.sh" --report-xunit-trx --report-xunit-trx-filename harness.trx --results-directory "$out" || rc=$?
    echo "$rc" >"$rc_file"
} 2>&1 | tee "$out/harness.log"
rc=$(cat "$rc_file" 2>/dev/null) || cannot "run.sh left no exit status"
rm -f "$rc_file"

trx="$out/harness.trx"
[ -f "$trx" ] || trx=$(find "$out" -name '*.trx' -type f 2>/dev/null | head -n 1)

counter() {
    if command -v xmllint >/dev/null 2>&1; then
        value=$(xmllint --xpath "string(//*[local-name()='Counters']/@$1)" "$trx" 2>/dev/null) || value=
        if [ -n "$value" ]; then
            echo "$value"
            return
        fi
    fi
    tr '\n' ' ' <"$trx" | grep -o '<Counters [^>]*>' | head -n 1 | sed -n "s/.* $1=\"\([0-9]*\)\".*/\1/p"
}

if [ -n "$trx" ] && [ -f "$trx" ]; then
    passed=$(counter passed)
    failed=$(counter failed)
    skipped=$(counter notExecuted)
    counts="${passed:-?} passed, ${failed:-?} failed, ${skipped:-?} skipped (opencode $versions)"
else
    trx=
fi

if [ "$rc" = 0 ]; then
    finish 0 "${counts:-passed, no TRX found (opencode $versions)}"
fi
if [ -n "$trx" ] && [ -n "${failed:-}" ] && [ "$failed" -gt 0 ] 2>/dev/null; then
    finish 1 "$counts"
fi
if [ -n "$trx" ]; then
    cannot "run.sh exited $rc with no failed test in the TRX; see harness.log"
fi
cannot "run.sh exited $rc and wrote no TRX; see harness.log"
