#!/usr/bin/env bash
# Self-contained, single-file publish of the log shipping agent into an installable archive:
#   packaging/publish-agent.sh <rid> [extra dotnet publish args]
#   rid: win-x64 (zip) | linux-x64, linux-arm64 (tar.gz)
# Output: artifacts/telltail-agent-<version>-<rid>.{zip,tar.gz} with app/, install + uninstall scripts, an example
# agent.json and README.md.
# Env: VERSION (default: <Version> from Directory.Build.props), OUT_DIR (default: artifacts).
set -euo pipefail

rid=${1:?usage: publish-agent.sh <rid> [dotnet publish args]}
shift
root=$(cd "$(dirname "$0")/.." && pwd)
out=${OUT_DIR:-$root/artifacts}
version=${VERSION:-$(dotnet msbuild "$root/src/TellTail.Agent" -getProperty:Version)}

case $rid in
  win-*) platform=windows ;;
  linux-*) platform=linux ;;
  *) echo "publish-agent.sh: unsupported rid $rid" >&2; exit 1 ;;
esac

name=telltail-agent-$version-$rid
stage=$out/$name
rm -rf "$stage" "$out/$name.zip" "$out/$name.tar.gz"
mkdir -p "$stage"

dotnet publish "$root/src/TellTail.Agent" -c Release -r "$rid" --self-contained \
  -p:PublishSingleFile=true -p:DebugType=none -p:Version="$version" -o "$stage/app" "$@"

cp "$root/packaging/agent/$platform/"* "$stage/"
cp "$root/packaging/agent/README.md" "$stage/README.md"

if [ "$platform" = windows ]; then
  (cd "$out" && zip -qr "$name.zip" "$name")
  echo "$out/$name.zip"
else
  tar -C "$out" -czf "$out/$name.tar.gz" "$name"
  echo "$out/$name.tar.gz"
fi
