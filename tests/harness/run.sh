#!/bin/sh
# Runs the opencode harness (tests/LeanWorker.Harness, spec section 11) with the v1 opencode files of the real home
# mounted read-only, a second belt beside the harness's own guard (spec 0.3, H2, issue #203).
# A missing v1 folder is first created empty (mode 700, and so is each missing parent) and mounted read-only too, so
# nothing can create it during the run; a list entry that is a symlink or not a folder is refused (exit 2).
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
# The v1 folders, relative to HOME. V1ReadOnlyBelt.Folders (tests/LeanWorker.Harness/V1ReadOnlyBelt.cs) must match
# this list, in the same order. Never a parent folder: dotnet and NuGet write under ~/.local/share and ~/.cache.
for f in .local/share/opencode .local/state/opencode .config/opencode .cache/opencode .opencode; do
    d="$HOME/$f"
    # The entry itself must not be a symlink: --ro-bind would follow it to wherever it points. A symlinked parent
    # (e.g. ~/.config -> /data/cfg) is allowed: --ro-bind lands on its real target, and the harness's guard
    # (RealPath in tests/LeanWorker.Harness) resolves the same path the same way, so both layers agree.
    if [ -L "$d" ]; then
        echo "run.sh: $d is a symlink; --ro-bind would follow it, refusing" >&2
        exit 2
    fi
    if [ ! -e "$d" ]; then
        # Create every missing component, parents included (e.g. ~/.local/state), with mode 700.
        p=$HOME
        rest=$f
        while [ -n "$rest" ]; do
            c=${rest%%/*}
            case $rest in
                */*) rest=${rest#*/} ;;
                *) rest= ;;
            esac
            p="$p/$c"
            if [ ! -e "$p" ]; then
                mkdir -m 700 -- "$p" || { echo "run.sh: cannot create $p" >&2; exit 2; }
            fi
        done
    fi
    if [ ! -d "$d" ]; then
        echo "run.sh: $d exists but is not a folder, refusing" >&2
        exit 2
    fi
    ro="$ro --ro-bind $d $d"
done
# shellcheck disable=SC2086
exec bwrap --dev-bind / / $ro -- dotnet test --project "$root/tests/LeanWorker.Harness" -c Release "$@"
