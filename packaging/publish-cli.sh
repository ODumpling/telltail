#!/usr/bin/env bash
# Self-contained, single-file publish of the telltail command-line client into an archive:
#   packaging/publish-cli.sh <rid> [extra dotnet publish args]
#   rid: win-x64 (zip) | linux-x64, linux-arm64, osx-arm64 (tar.gz)
# Output: artifacts/telltail-cli-<version>-<rid>.{zip,tar.gz} holding the telltail binary, README.md and LICENSE.
# The .NET tool package is built separately: dotnet pack src/TellTail.Cli -c Release -o artifacts.
# Env: VERSION (default: <Version> from Directory.Build.props), OUT_DIR (default: artifacts).
set -euo pipefail

rid=${1:?usage: publish-cli.sh <rid> [dotnet publish args]}
shift
root=$(cd "$(dirname "$0")/.." && pwd)
out=${OUT_DIR:-$root/artifacts}
version=${VERSION:-$(dotnet msbuild "$root/src/TellTail.Cli" -getProperty:Version)}

case $rid in
  win-*) archive=zip ;;
  linux-* | osx-*) archive=tar.gz ;;
  *) echo "publish-cli.sh: unsupported rid $rid" >&2; exit 1 ;;
esac

name=telltail-cli-$version-$rid
stage=$out/$name
rm -rf "$stage" "$out/$name.zip" "$out/$name.tar.gz"
mkdir -p "$stage"

dotnet publish "$root/src/TellTail.Cli" -c Release -r "$rid" --self-contained \
  -p:PublishSingleFile=true -p:DebugType=none -p:Version="$version" -o "$stage" "$@"

cp "$root/src/TellTail.Cli/README.md" "$stage/README.md"
cp "$root/LICENSE" "$stage/LICENSE"

if [ "$archive" = zip ]; then
  (cd "$out" && zip -qr "$name.zip" "$name")
  echo "$out/$name.zip"
else
  tar -C "$out" -czf "$out/$name.tar.gz" "$name"
  echo "$out/$name.tar.gz"
fi
