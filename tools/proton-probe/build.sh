#!/bin/sh
# Builds the Direct3D probe (a Windows program) into artifacts/proton-probe/d3dprobe.exe.
# Needs mingw-w64 (x86_64-w64-mingw32-gcc), whose headers have Direct3D 9, 11 and 12.
set -eu
here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
out="${1:-$here/../../artifacts/proton-probe}"
mkdir -p "$out"
x86_64-w64-mingw32-gcc -O2 -g -Wall -Wextra -Werror -o "$out/d3dprobe.exe" "$here/d3dprobe.c" \
    -ld3d9 -ld3d11 -ld3d12 -ldxgi -ldxguid -luuid -luser32 -static-libgcc
echo "$out/d3dprobe.exe"
