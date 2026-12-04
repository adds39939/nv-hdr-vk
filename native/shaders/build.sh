#!/usr/bin/env bash
# Regenerates the checked-in SPIR-V for the shader converter (hdr.*) and the menu (menu.*).
#
#   native/shaders/build.sh            write native/shaders/spirv/*.spv and spirv/COMPILER
#   native/shaders/build.sh <outdir>   write into <outdir> instead (the up-to-date test uses this)
#
# Needs glslangValidator (Arch: glslang) and, to check the result, spirv-val (Arch: spirv-tools). The build never runs
# this; the .spv files are embedded as they are.
#
# The target is Vulkan 1.0 (SPIR-V 1.0): the shaders run on the game's device, which may be exactly that.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
out="${1:-$here/spirv}"
mkdir -p "$out"

compiler="$(command -v glslangValidator || true)"
if [[ -z "$compiler" ]]; then
    echo "glslangValidator not found (install glslang)" >&2
    exit 2
fi

validator="$(command -v spirv-val || true)"

# <output name> <source> [definition]: hdr.frag is built twice, the second time with the table in place of the maths.
build() {
    "$compiler" --quiet -V --target-env vulkan1.0 ${3:+-D$3} -o "$out/$1.spv" "$here/$2"
    if [[ -n "$validator" ]]; then
        "$validator" --target-env vulkan1.0 "$out/$1.spv"
    fi
}

build hdr.vert hdr.vert
build hdr.frag hdr.frag
build hdr.table.frag hdr.frag TABLE
build menu.vert menu.vert
build menu.frag menu.frag

# The up-to-date test only compares bytes when the installed compiler is the one recorded here.
"$compiler" --version | head -n 1 > "$out/COMPILER"
