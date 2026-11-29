#!/bin/sh
# Fetches the opencode platform binary of one version for the harness (spec H1, 0.5):
#   sh tests/harness/fetch-opencode.sh <version>
# Reads the version's npm package, binary path and sha512 integrity from tests/harness/opencode-binaries.json
# (2.4.2: @opencode/cli-linux-x64; 1.19.6: opencode-linux-x64), downloads the package's tarball with curl, checks its
# integrity and unpacks it into ~/.cache/lean-worker/harness/opencode/<version>/pkg/.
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
[ "$(jq -r '.schema' "$pins")" = 2 ] || fail "$pins: schema is not 2"
package=$(jq -r --arg v "$version" '.binaries[$v].package // empty' "$pins")
relative=$(jq -r --arg v "$version" '.binaries[$v].binary // empty' "$pins")
integrity=$(jq -r --arg v "$version" '.binaries[$v].integrity // empty' "$pins")
[ -n "$package" ] && [ -n "$relative" ] && [ -n "$integrity" ] \
    || fail "version $version is not pinned (package, binary, integrity) in $pins"
case $package in
    @*/*) scope=${package%%/*}; name=${package#*/} ;;
    */*) fail "$pins: not a package name: $package" ;;
    *) scope=; name=$package ;;
esac
case "$scope$name" in
    *[!@0-9A-Za-z._-]*) fail "$pins: not a package name: $package" ;;
esac
case $relative in
    /* | *..* | *[!0-9A-Za-z/._-]*) fail "$pins: not a relative binary path: $relative" ;;
esac
case $integrity in
    sha512-*) expected=${integrity#sha512-} ;;
    *) fail "$pins: the integrity of $version is not sha512" ;;
esac

[ -n "${HOME:-}" ] || fail "HOME is not set"
cache="$HOME/.cache/lean-worker/harness/opencode/$version"
mkdir -p "$cache"
work=$(mktemp -d "$cache/.fetch.XXXXXX")
trap 'rm -rf "$work"' EXIT INT TERM

url="https://registry.npmjs.org/$package/-/$name-$version.tgz"
curl --fail --silent --show-error --location --proto '=https' --tlsv1.2 --output "$work/package.tgz" "$url" \
    || fail "download of $url failed"

actual=$(openssl dgst -sha512 -binary "$work/package.tgz" | openssl base64 -A)
[ "$actual" = "$expected" ] || fail "integrity mismatch for $version: expected sha512-$expected, got sha512-$actual"

mkdir "$work/pkg"
tar -xzf "$work/package.tgz" -C "$work/pkg" --no-same-owner --no-same-permissions
binary="$work/pkg/$relative"
if [ ! -f "$binary" ]; then
    echo "fetch-opencode: the tarball's files:" >&2
    tar -tzf "$work/package.tgz" >&2
    fail "the tarball of $package@$version has no $relative"
fi
chmod u+x "$binary"

rm -rf "$cache/pkg"
mv "$work/pkg" "$cache/pkg"
echo "fetch-opencode: $version unpacked to $cache/pkg/$relative"
