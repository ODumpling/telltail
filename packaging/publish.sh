#!/usr/bin/env bash
# Self-contained publish of one runtime into an installable archive:
#   packaging/publish.sh <rid> [extra dotnet publish args]
#   rid: win-x64 (zip) | linux-x64, linux-arm64 (tar.gz)
# Output: artifacts/telltail-<version>-<rid>.{zip,tar.gz} with app/, install + uninstall scripts and README.md.
# Env: VERSION (default: <Version> from Directory.Build.props), OUT_DIR (default: artifacts).
set -euo pipefail

rid=${1:?usage: publish.sh <rid> [dotnet publish args]}
shift
root=$(cd "$(dirname "$0")/.." && pwd)
out=${OUT_DIR:-$root/artifacts}
version=${VERSION:-$(dotnet msbuild "$root/src/TellTail.Server" -getProperty:Version)}

case $rid in
  win-*) platform=windows ;;
  linux-*) platform=linux ;;
  *) echo "publish.sh: unsupported rid $rid" >&2; exit 1 ;;
esac

name=telltail-$version-$rid
stage=$out/$name
rm -rf "$stage" "$out/$name.zip" "$out/$name.tar.gz"
mkdir -p "$stage"

dotnet publish "$root/src/TellTail.Server" -c Release -r "$rid" --self-contained \
  -p:Version="$version" -o "$stage/app" "$@"

cp "$root/packaging/$platform/"* "$stage/"
cp "$root/packaging/README.md" "$stage/README.md"

if [ "$platform" = windows ]; then
  (cd "$out" && zip -qr "$name.zip" "$name")
  echo "$out/$name.zip"
else
  tar -C "$out" -czf "$out/$name.tar.gz" "$name"
  echo "$out/$name.tar.gz"
fi
