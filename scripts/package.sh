#!/usr/bin/env bash
# Run on Linux from a source checkout, after verification. Never archive a live deployment directory.
set -euo pipefail
cd "$(dirname "$0")/.."
mkdir -p dist
out="$PWD/dist"
stage=$(mktemp -d "$out/.pack.XXXXXXXX")
trap 'rm -rf "$stage"' EXIT
win="$stage/win-x64"
mkdir -p "$win/licenses" "$win/windows/native" "$win/docs"
cp LICENSE README.md "$win/"
cp docs/{protocol,windows-checklist}.md "$win/docs/"
cp windows/native/{LICENSE,UPSTREAM.md} "$win/windows/native/"

dotnet publish windows/server -c Release -o "$out/win-x64"
cp "$out/win-x64/cua-server.exe" config/server.example.json "$win/"
assets=windows/server/obj/project.assets.json
cache=$(jq -r '.packageFolders | keys[0]' "$assets")
runtime=$(jq -r '.project.frameworks[].downloadDependencies[] | select(.name == "Microsoft.NETCore.App.Runtime.win-x64") | .version | split(",")[0][1:]' "$assets")
for name in netcore aspnetcore windowsdesktop; do
  dir="$cache/microsoft.$name.app.runtime.win-x64/$runtime"
  for file in "$dir"/LICENSE* "$dir"/THIRD-PARTY-NOTICES*; do
    if [[ -f "$file" ]]; then cp "$file" "$win/licenses/$name-${file##*/}"; fi
  done
done
for name in WindowsAPICodePack JsonSchema.Net JsonPointer.Net Json.More.Net; do
  dir=$(jq -r --arg name "$name" '.libraries | to_entries[] | select(.key|startswith($name+"/")) | .value.path' "$assets")
  for file in "$cache/$dir/License.md" "$cache/$dir/OSMFEULA.txt"; do
    if [[ -f "$file" ]]; then cp "$file" "$win/licenses/$name-${file##*/}"; fi
  done
done
cp windows/licenses/*.txt "$win/licenses/"
(cd "$win" && zip -qr -1 "$stage/pi-cua-win-x64.zip" .)
mv "$stage/pi-cua-win-x64.zip" "$out/"

# Older Windows 10 builds can fail inside CoreCLR before Main when CET is requested.
# Use separate intermediate files: MSBuild can otherwise reuse the standard single-file host.
dotnet publish windows/server -c Release -p:CetCompat=false --artifacts-path "$stage/compat-build" -o "$out/win10-x64"
cp "$out/win10-x64/cua-server.exe" "$win/"
(cd "$win" && zip -qr -1 "$stage/pi-cua-win10-x64.zip" .)
mv "$stage/pi-cua-win10-x64.zip" "$out/"
(cd "$out" && sha256sum pi-cua-win-x64.zip pi-cua-win10-x64.zip > SHA256SUMS)
