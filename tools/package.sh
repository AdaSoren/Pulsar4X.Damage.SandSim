#!/usr/bin/env bash
# Assemble the cross-platform plugin folder for Pulsar4X: dist/Pulsar4X.Damage.SandSim/
#
#   tools/package.sh            build the plugin (Release) and assemble dist/Pulsar4X.Damage.SandSim/
#   tools/package.sh --zip      also dist/Pulsar4X.Damage.SandSim-<version>.zip
#   tools/package.sh --no-build use the existing src/Pulsar4X.Damage.SandSim/bin/Release/net10.0
#
# The folder is what Pulsar4X loads from damage-engines/sandsim/ (or through PULSAR4X_DAMAGE_PLUGINS):
#
#   Pulsar4X.Damage.SandSim.dll (.pdb, .deps.json, .runtimeconfig.json)   the plugin
#   SandSim.Core.dll, SandSim.Harness.dll (+ .pdb)                       SandSim
#   Data/*.json                                                           SandSim's material data
#   runtimes/linux-x64/native/libsandsim_c.so, libgomp.so.1               the C core, Linux (run path $ORIGIN: its own libgomp)
#   runtimes/win-x64/native/sandsim_c.dll                                 the C core, Windows
#   LICENSE, COPYING, COPYING.LESSER, THIRD_PARTY.md, licenses/, PLUGIN_COMMIT, NATIVE_BUILD_INFO
#
# There is no Pulsar4X.Damage.Abstractions.dll (the host's copy is always used) and no libsandsim_c.so beside the plugin:
# SandSim looks next to SandSim.Core.dll and then in runtimes/<rid>/native/, and Pulsar's DamagePluginLoadContext does
# the same. The native libraries come from prebuilt/ (tools/build-native.sh) and must have been built from the current
# vendor/sandsim/native, or this script stops.
set -euo pipefail

repo="$(cd "$(dirname "$0")/.." && pwd)"
native="$repo/vendor/sandsim/native"
do_build=1
do_zip=0
for a in "$@"; do
    case "$a" in
        --zip) do_zip=1 ;;
        --no-build) do_build=0 ;;
        -h|--help) sed -n '2,20p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) echo "unknown option $a (see -h)" >&2; exit 2 ;;
    esac
done

src_hash="$( (cd "$native" && find CMakeLists.txt include src -type f | LC_ALL=C sort | xargs sha256sum) | sha256sum | cut -d' ' -f1)"
for f in linux-x64/libsandsim_c.so win-x64/sandsim_c.dll; do
    rid="$(dirname "$f")"
    [ -f "$repo/prebuilt/$f" ] || { echo "prebuilt/$f is missing: run tools/build-native.sh" >&2; exit 1; }
    [ "$(cat "$repo/prebuilt/$rid/SOURCE_SHA256" 2>/dev/null)" = "$src_hash" ] || {
        echo "prebuilt/$f was not built from the current vendor/sandsim/native: run tools/build-native.sh" >&2; exit 1; }
done

if [ "$do_build" = 1 ]; then
    # SandSimNative=false: the dist does not use the machine-tuned libsandsim_c.so that a normal build puts beside the plugin.
    dotnet build "$repo/src/Pulsar4X.Damage.SandSim/Pulsar4X.Damage.SandSim.csproj" -c Release -p:SandSimNative=false -nologo -v:q -clp:ErrorsOnly
fi
out="$repo/src/Pulsar4X.Damage.SandSim/bin/Release/net10.0"
[ -f "$out/Pulsar4X.Damage.SandSim.dll" ] || { echo "no built plugin at $out" >&2; exit 1; }

dist="$repo/dist/Pulsar4X.Damage.SandSim"
rm -rf "$dist"
mkdir -p "$dist/runtimes/linux-x64/native" "$dist/runtimes/win-x64/native"
(cd "$out" && find . -type f ! -name 'libsandsim_c.*' ! -name 'sandsim_c.dll' ! -name 'Pulsar4X.Damage.Abstractions.*' | while read -r f; do
    mkdir -p "$dist/$(dirname "$f")"; cp "$f" "$dist/$f"
done)
cp "$repo/prebuilt/linux-x64/libsandsim_c.so" "$dist/runtimes/linux-x64/native/"
cp "$repo/prebuilt/linux-x64/libgomp.so.1" "$dist/runtimes/linux-x64/native/"
cp "$repo/prebuilt/win-x64/sandsim_c.dll" "$dist/runtimes/win-x64/native/"
cp "$repo/LICENSE" "$repo/COPYING" "$repo/COPYING.LESSER" "$dist/"
cp "$native/../THIRD_PARTY.md" "$dist/THIRD_PARTY.md"
mkdir -p "$dist/licenses"
cp "$native/../licenses/"* "$dist/licenses/"
{
    echo "repo: https://github.com/AdaSoren/Pulsar4X.Damage.SandSim"
    echo "commit: $(git -C "$repo" rev-parse HEAD)"
    git -C "$repo" diff --quiet HEAD -- . ':!.claude-jobs' 2>/dev/null || echo "dirty: yes (uncommitted changes when this was packaged)"
    echo "version: $(grep -oE '<Version>[^<]+' "$repo/src/Pulsar4X.Damage.SandSim/Pulsar4X.Damage.SandSim.csproj" | cut -d'>' -f2)"
    echo "packaged: $(date -u +%Y-%m-%dT%H:%M:%SZ) by tools/package.sh"
} > "$dist/PLUGIN_COMMIT"
{ cat "$repo/prebuilt/linux-x64/BUILD_INFO"; echo; cat "$repo/prebuilt/win-x64/BUILD_INFO"; } > "$dist/NATIVE_BUILD_INFO"

# Checks: the layout is complete and the contract is not shipped.
for f in Pulsar4X.Damage.SandSim.dll SandSim.Core.dll SandSim.Harness.dll Data/materials.json Data/reactions.json Data/sim.json Data/health.json \
         runtimes/linux-x64/native/libsandsim_c.so runtimes/linux-x64/native/libgomp.so.1 runtimes/win-x64/native/sandsim_c.dll LICENSE COPYING.LESSER PLUGIN_COMMIT; do
    [ -f "$dist/$f" ] || { echo "dist is missing $f" >&2; exit 1; }
done
[ ! -e "$dist/Pulsar4X.Damage.Abstractions.dll" ] || { echo "dist must not hold the contract dll" >&2; exit 1; }
[ ! -e "$dist/libsandsim_c.so" ] || { echo "dist must not hold a machine-tuned libsandsim_c.so beside the plugin" >&2; exit 1; }

if [ "$do_zip" = 1 ]; then
    ver="$(grep '^version:' "$dist/PLUGIN_COMMIT" | cut -d' ' -f2)"
    zip_path="$repo/dist/Pulsar4X.Damage.SandSim-$ver.zip"
    rm -f "$zip_path"
    python3 - "$repo/dist" "$zip_path" <<'PY'
import os, sys, zipfile
root, zp = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(zp, "w", zipfile.ZIP_DEFLATED) as z:
    base = os.path.join(root, "Pulsar4X.Damage.SandSim")
    for d, _, files in os.walk(base):
        for f in sorted(files):
            p = os.path.join(d, f)
            z.write(p, os.path.relpath(p, root))
PY
    echo "zip: $zip_path"
fi
echo "dist: $dist"
(cd "$dist" && find . -type f | LC_ALL=C sort | sed 's|^\./|  |')
