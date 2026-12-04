#!/bin/sh
# Builds wayland-keys (a stand-in compositor that has only keyboards, pointers and the colour manager, for the tests
# of NvHdrVk.Input) into artifacts/wayland-keys/wayland-keys.
# Needs a C compiler, pkg-config, libwayland's server library and headers and its wayland-scanner (wayland,
# libwayland-dev). The protocols beyond the core are described by the files in protocol/: copies of wayland-protocols'
# color-management-v1, pointer-constraints-unstable-v1, relative-pointer-unstable-v1, viewporter and xdg-shell, and of
# wlr-protocols' wlr-layer-shell-unstable-v1. The scanner makes the C from them here.
set -eu
here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
out="${1:-$here/../../artifacts/wayland-keys}"
mkdir -p "$out/generated"
scanner=$(pkg-config --variable=wayland_scanner wayland-scanner 2>/dev/null || true)
# xdg-shell is not offered: the layer shell's description names xdg_popup, which needs its code to link.
protocols="color-management-v1 pointer-constraints-unstable-v1 relative-pointer-unstable-v1 viewporter wlr-layer-shell-unstable-v1 xdg-shell"
sources=""
for protocol in $protocols; do
    "${scanner:-wayland-scanner}" server-header "$here/protocol/$protocol.xml" "$out/generated/$protocol-server.h"
    "${scanner:-wayland-scanner}" private-code "$here/protocol/$protocol.xml" "$out/generated/$protocol.c"
    sources="$sources $out/generated/$protocol.c"
done
# shellcheck disable=SC2046,SC2086 # pkg-config's output and the sources are lists
${CC:-cc} -O2 -g -Wall -Wextra -Werror $(pkg-config --cflags wayland-server) -I"$out/generated" -o "$out/wayland-keys" \
    "$here/compositor.c" $sources $(pkg-config --libs wayland-server)
echo "$out/wayland-keys"
