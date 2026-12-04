#!/usr/bin/env bash
# Builds and runs the TrueHDR probe against the SDK in lib/ (or $NV_HDR_VK_SDK, the directory that holds
# VideoFX/ and nvvfxtruehdr/). Needs gcc and an NVIDIA GPU. The binary goes to a temporary directory.
#
#   tools/sdk-probe/run.sh [iterations per case, default 300]
#   tools/sdk-probe/run.sh --dump <width> <height> <debanding off: 0|1> <file>
#       one conversion of the probe's frame, written raw (32-bit words, no padding) for the C# tests to compare
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
sdk="$(cd "${NV_HDR_VK_SDK:-$here/../../lib}" && pwd)"
[[ -e "$sdk/VideoFX/lib/libVideoFX.so" ]] || {
    echo "no SDK in $sdk: run scripts/fetch-sdk.sh" >&2
    exit 2
}

out="$(mktemp -d)"
trap 'rm -rf "$out"' EXIT

# The linker warns that libVideoFX.so's own CUDA dependencies are not on its path; they are found at run time.
gcc -O2 -Wall -o "$out/truehdr_probe" "$here/truehdr_probe.c" \
    -I"$sdk/VideoFX/include" -I"$sdk/nvvfxtruehdr/include" \
    -L"$sdk/VideoFX/lib" -lVideoFX -lNVCVImage -lm 2> >(grep -v -E 'warning: lib.*not found|rpath' >&2 || true)

# libVideoFX.so opens libVideoFXLocal.so, and that opens the feature, by bare name: the loader path is how a
# plain C program finds them. (The layer loads each by absolute path instead and sets no environment.)
LD_LIBRARY_PATH="$sdk/VideoFX/lib:$sdk/VideoFX/external/cuda/lib:$sdk/VideoFX/external/tensorrt/lib:$sdk/nvvfxtruehdr/lib" \
    "$out/truehdr_probe" "${@:-300}"
