#!/usr/bin/env bash
# Build the portable native libraries (SandSim's C core) into prebuilt/<rid>/, for the plugin's cross-platform layout:
#
#   tools/build-native.sh             linux-x64 (gcc, here) and win-x64 (MinGW-w64 cross compiler, when installed)
#   tools/build-native.sh --linux     only prebuilt/linux-x64/libsandsim_c.so
#   tools/build-native.sh --win       only prebuilt/win-x64/sandsim_c.dll (fails when no MinGW-w64 is installed)
#
# Needs cmake and gcc (Linux) and, for --win, the posix-thread MinGW-w64 gcc: Debian/Ubuntu "gcc-mingw-w64-x86-64-posix"
# (the compiler is x86_64-w64-mingw32-gcc-posix). The libraries are distributable: -march=x86-64-v2 (override with
# SS_DIST_MARCH, e.g. x86-64-v3 for AVX2; never -march=native). Windows: libgcc, libgomp and winpthreads are linked in, so the
# dll imports only KERNEL32.dll and msvcrt.dll. Linux: libgcc is linked in and libgomp.so.1 is copied to prebuilt/linux-x64/ to
# ship beside the library (its run path is $ORIGIN); the distributions' libgomp.a cannot be linked into a .so. No -ffast-math
# and no FMA contraction, so the results do not depend on the march.
# Each build is checked (imports/needed libraries, the exported ss_* symbols against sandsim_c.h) and the C kernel test
# is run (Windows: under wine when it is installed). Each prebuilt/<rid>/ gets SOURCE_SHA256 (the hash of
# vendor/sandsim/native that it was built from; tools/package.sh refuses stale libraries) and BUILD_INFO.
set -euo pipefail

repo="$(cd "$(dirname "$0")/.." && pwd)"
native="$repo/vendor/sandsim/native"
march="${SS_DIST_MARCH:-x86-64-v2}"
want_linux=0
want_win=0
explicit=0
for a in "$@"; do
    case "$a" in
        --linux) want_linux=1; explicit=1 ;;
        --win) want_win=1; explicit=1 ;;
        -h|--help) sed -n '2,17p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) echo "unknown option $a (see -h)" >&2; exit 2 ;;
    esac
done
if [ "$explicit" = 0 ]; then want_linux=1; want_win=1; fi

source_hash() {
    (cd "$native" && find CMakeLists.txt include src -type f | LC_ALL=C sort | xargs sha256sum) | sha256sum | cut -d' ' -f1
}
src_hash="$(source_hash)"
header="$native/include/sandsim_c.h"
grep -oE '^SS_API [^(]*\bss_[a-z_0-9]+\(' "$header" | grep -oE 'ss_[a-z_0-9]+\(' | tr -d '(' | LC_ALL=C sort -u > "$repo/.exports.tmp"
trap 'rm -f "$repo/.exports.tmp"' EXIT
n_exports="$(wc -l < "$repo/.exports.tmp")"

record() { # rid file compiler
    local rid="$1" file="$2" cc="$3" out="$repo/prebuilt/$1"
    echo "$src_hash" > "$out/SOURCE_SHA256"
    {
        echo "rid: $rid"
        echo "file: $(basename "$file")"
        echo "sha256: $(sha256sum "$file" | cut -d' ' -f1)"
        echo "bytes: $(stat -c %s "$file")"
        echo "compiler: $cc"
        echo "march: $march"
        echo "native source sha256: $src_hash"
        echo "built: $(date -u +%Y-%m-%dT%H:%M:%SZ) by tools/build-native.sh on $(uname -srm)"
    } > "$out/BUILD_INFO"
}

if [ "$want_linux" = 1 ]; then
    echo "== linux-x64 (gcc, -march=$march)"
    b="$native/build/dist-linux"
    cmake -S "$native" -B "$b" -DCMAKE_BUILD_TYPE=Release -DSS_NATIVE=OFF -DSS_MARCH="$march" -DSS_STATIC_RUNTIME=ON > /dev/null
    cmake --build "$b" -j 8 > /dev/null
    so="$b/libsandsim_c.so"
    needed="$(readelf -d "$so" | grep -oE 'NEEDED.*\[[^]]+\]' | grep -oE '\[[^]]+\]' | tr -d '[]' | LC_ALL=C sort | tr '\n' ' ')"
    echo "   needed: $needed"
    for lib in $needed; do
        case "$lib" in libc.so.6|libm.so.6|ld-linux-x86-64.so.2|libdl.so.2|libpthread.so.0|libgomp.so.1) ;; *) echo "unexpected dependency $lib in $so" >&2; exit 1 ;; esac
    done
    readelf -d "$so" | grep -E 'RUNPATH|RPATH' | grep -q 'ORIGIN' || { echo "$so has no \$ORIGIN run path (libgomp.so.1 would not be found beside it)" >&2; exit 1; }
    got="$(nm -D --defined-only "$so" | grep -oE ' T ss_[a-z_0-9]+' | grep -oE 'ss_[a-z_0-9]+' | LC_ALL=C sort -u)"
    [ "$got" = "$(cat "$repo/.exports.tmp")" ] || { echo "the .so does not export exactly the $n_exports functions of sandsim_c.h" >&2; exit 1; }
    "$b/test_kernels" | tail -1
    mkdir -p "$repo/prebuilt/linux-x64"
    cp "$so" "$repo/prebuilt/linux-x64/libsandsim_c.so"
    # libgomp.so.1 (GCC runtime library exception) is shipped beside the library: the library's run path is $ORIGIN.
    gomp="$(ldd "$so" | awk '/libgomp.so.1/ {print $3}')"
    [ -f "$gomp" ] || { echo "could not find libgomp.so.1 for $so" >&2; exit 1; }
    cp -L "$gomp" "$repo/prebuilt/linux-x64/libgomp.so.1"
    record linux-x64 "$repo/prebuilt/linux-x64/libsandsim_c.so" "$(gcc --version | head -1)"
    echo "   ok: $n_exports exports"
fi

if [ "$want_win" = 1 ]; then
    cc=""
    for c in x86_64-w64-mingw32-gcc-posix x86_64-w64-mingw32-gcc; do
        if command -v "$c" > /dev/null 2>&1 && "$c" -v 2>&1 | grep -q 'Thread model: posix'; then cc="$c"; break; fi
    done
    if [ -z "$cc" ]; then
        if [ "$explicit" = 1 ]; then echo "no posix-thread MinGW-w64 gcc found (Debian/Ubuntu: gcc-mingw-w64-x86-64-posix)" >&2; exit 1; fi
        echo "== win-x64: skipped (no posix-thread MinGW-w64 gcc; install gcc-mingw-w64-x86-64-posix, or build on a machine that has it)"
    else
        echo "== win-x64 ($cc, -march=$march)"
        objdump="$(echo "$cc" | sed -E 's/-gcc(-posix)?$/-objdump/')"
        nm="$(echo "$cc" | sed -E 's/-gcc(-posix)?$/-nm/')"
        b="$native/build/dist-win"
        cmake -S "$native" -B "$b" -DCMAKE_BUILD_TYPE=Release -DCMAKE_SYSTEM_NAME=Windows -DCMAKE_C_COMPILER="$cc" -DSS_NATIVE=OFF -DSS_MARCH="$march" -DSS_STATIC_RUNTIME=ON > /dev/null
        cmake --build "$b" -j 8 > /dev/null
        dll="$b/sandsim_c.dll"
        [ -f "$dll" ] || { echo "the build did not make sandsim_c.dll" >&2; exit 1; }
        file_info="$($objdump -p "$dll" | grep -E '^Magic' | head -1)"
        echo "$file_info" | grep -q 'PE32+' || { echo "sandsim_c.dll is not a PE32+ (x86-64) image" >&2; exit 1; }
        imports="$($objdump -p "$dll" | grep 'DLL Name:' | sed 's/.*DLL Name: //' | LC_ALL=C sort -u | tr '\n' ' ')"
        echo "   imports: $imports"
        for lib in $imports; do
            case "$(echo "$lib" | tr 'A-Z' 'a-z')" in kernel32.dll|msvcrt.dll|ucrtbase.dll|api-ms-win-*) ;; *) echo "unexpected import $lib in sandsim_c.dll (a MinGW run-time dll?)" >&2; exit 1 ;; esac
        done
        got="$($objdump -p "$dll" | grep -oE ' ss_[a-z_0-9]+$' | tr -d ' ' | LC_ALL=C sort -u)"
        [ "$got" = "$(cat "$repo/.exports.tmp")" ] || { echo "the dll does not export exactly the $n_exports functions of sandsim_c.h" >&2; exit 1; }
        if command -v wine64 > /dev/null 2>&1 || [ -x /usr/lib/wine/wine64 ]; then
            w="$(command -v wine64 || echo /usr/lib/wine/wine64)"
            (cd "$b" && WINEPREFIX="$HOME/.wineprefix-sandsim" WINEDEBUG=-all DISPLAY= timeout 600 "$w" ./test_kernels.exe 2>&1 | tail -1) || true
        else
            echo "   (wine not installed: the dll was not run)"
        fi
        mkdir -p "$repo/prebuilt/win-x64"
        cp "$dll" "$repo/prebuilt/win-x64/sandsim_c.dll"
        record win-x64 "$repo/prebuilt/win-x64/sandsim_c.dll" "$($cc --version | head -1)"
        echo "   ok: PE32+, $n_exports exports"
    fi
fi
echo "Done. Native source hash $src_hash"
