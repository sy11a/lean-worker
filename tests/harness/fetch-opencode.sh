#!/bin/sh
# Fetches the opencode platform binary of one version for the harness (spec H1, 0.5):
#   sh tests/harness/fetch-opencode.sh <version>
# Downloads the npm tarball of @opencode/cli-linux-x64@<version> with curl, checks its sha512 integrity against
# tests/harness/opencode-binaries.json and unpacks it into ~/.cache/lean-worker/harness/opencode/<version>/pkg/.
# No npm, no install scripts; the binary is never started here.
set -eu

fail() {
    echo "fetch-opencode: $*" >&2
    exit 1
}

[ $# -eq 1 ] || fail "usage: fetch-opencode.sh <version>"
version=$1
case $version in
    '' | *[!0-9A-Za-z.-]*) fail "not a version: $version" ;;
esac

for tool in curl jq openssl tar; do
    command -v "$tool" >/dev/null 2>&1 || fail "$tool is needed"
done

here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
pins="$here/opencode-binaries.json"
[ "$(jq -r '.schema' "$pins")" = 1 ] || fail "$pins: schema is not 1"
integrity=$(jq -r --arg v "$version" '.binaries[$v] // empty' "$pins")
[ -n "$integrity" ] || fail "version $version is not pinned in $pins"
case $integrity in
    sha512-*) expected=${integrity#sha512-} ;;
    *) fail "$pins: the integrity of $version is not sha512" ;;
esac

[ -n "${HOME:-}" ] || fail "HOME is not set"
cache="$HOME/.cache/lean-worker/harness/opencode/$version"
mkdir -p "$cache"
work=$(mktemp -d "$cache/.fetch.XXXXXX")
trap 'rm -rf "$work"' EXIT INT TERM

url="https://registry.npmjs.org/@opencode/cli-linux-x64/-/cli-linux-x64-$version.tgz"
curl --fail --silent --show-error --location --proto '=https' --tlsv1.2 --output "$work/package.tgz" "$url" \
    || fail "download of $url failed"

actual=$(openssl dgst -sha512 -binary "$work/package.tgz" | openssl base64 -A)
[ "$actual" = "$expected" ] || fail "integrity mismatch for $version: expected sha512-$expected, got sha512-$actual"

mkdir "$work/pkg"
tar -xzf "$work/package.tgz" -C "$work/pkg" --no-same-owner --no-same-permissions
binary="$work/pkg/package/bin/opencode"
[ -f "$binary" ] || fail "the tarball has no package/bin/opencode"
chmod u+x "$binary"

rm -rf "$cache/pkg"
mv "$work/pkg" "$cache/pkg"
echo "fetch-opencode: $version unpacked to $cache/pkg/package/bin/opencode"
