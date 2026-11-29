#!/bin/sh
# Runs the opencode harness (tests/LeanWorker.Harness, spec section 11) with the v1 opencode files of the real home
# mounted read-only, a second belt beside the harness's own guard (spec 0.3, H2).
# usage: sh tests/harness/run.sh [dotnet test arguments, e.g. --filter "FullyQualifiedName~HX_S3_info"]
set -eu
root=$(CDPATH='' cd -- "$(dirname -- "$0")/../.." && pwd)
command -v bwrap >/dev/null 2>&1 || { echo "run.sh: bwrap is needed" >&2; exit 2; }
case $HOME in
    /*) ;;
    *) echo "run.sh: HOME is not absolute" >&2; exit 2 ;;
esac
case $HOME in
    *[!A-Za-z0-9/._-]*) echo "run.sh: HOME has characters this script does not quote" >&2; exit 2 ;;
esac
ro=
for d in "$HOME/.local/share/opencode" "$HOME/.config/opencode" "$HOME/.opencode"; do
    if [ -e "$d" ]; then ro="$ro --ro-bind $d $d"; fi
done
# shellcheck disable=SC2086
exec bwrap --dev-bind / / $ro -- dotnet test --project "$root/tests/LeanWorker.Harness" -c Release "$@"
