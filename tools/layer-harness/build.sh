#!/bin/sh
# Builds the layer harness (a C stand-in for the Vulkan loader) into artifacts/layer-harness/harness, and beside it
# libVkLayer_above.so, a minimal layer the tests put above this one in a real loader's chain.
# Needs a C compiler and the Vulkan headers (vulkan-headers, libvulkan-dev).
set -eu
here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
out="${1:-$here/../../artifacts/layer-harness}"
mkdir -p "$out"
${CC:-cc} -O2 -g -Wall -Wextra -Werror -o "$out/harness" "$here/harness.c" -ldl -lpthread
${CC:-cc} -O2 -g -Wall -Wextra -Werror -fPIC -shared -fvisibility=hidden -o "$out/libVkLayer_above.so" "$here/above.c" -ldl
echo "$out/harness"
