#!/usr/bin/env bash
# Takes an HDR screenshot of a game running with nv-hdr-vk, for the README:
#
#   scripts/screenshot.sh <name> [<pid>]        -> assets/screenshots/<name>.avif
#
# The game writes its next converted frame (nvhdr ctl dump-frame), which becomes an HDR10 AVIF (BT.2020, PQ) 1920
# pixels wide: browsers show it in HDR on an HDR display. The menu is in the picture when it is open. The pid is
# needed when more than one game is running (nvhdr ctl list). Needs ffmpeg and avifenc.
set -euo pipefail

name="${1:-}"
[[ "$name" =~ ^[a-z0-9][a-z0-9-]*$ ]] || {
    echo "usage: scripts/screenshot.sh <name, like space-marine-2> [<pid>]" >&2
    exit 2
}
pid="${2:-}"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
nvhdr="${NVHDR:-$HOME/.local/share/nv-hdr-vk/nvhdr}"
out="$root/assets/screenshots/$name.avif"

# Under /tmp, which a game in the Steam Runtime's container shares.
work="$(mktemp -d /tmp/nv-hdr-vk-screenshot.XXXXXX)"
trap 'rm -rf "$work"' EXIT

frame="$("$nvhdr" ctl dump-frame "$work/frame-" ${pid:+--pid "$pid"})"
[[ "$frame" =~ -([0-9]+)x([0-9]+)\.r10$ ]] || {
    echo "nvhdr did not say where the frame is: '$frame'" >&2
    exit 1
}

# The frame is the HDR10 picture as the swapchain took it: 10-bit words, red lowest (FFmpeg's x2bgr10le).
ffmpeg -hide_banner -loglevel error -y -f rawvideo -pix_fmt x2bgr10le -s "${BASH_REMATCH[1]}x${BASH_REMATCH[2]}" \
    -i "$frame" -vf "scale=1920:-2:flags=lanczos" -pix_fmt rgb48be -frames:v 1 "$work/frame.png"
mkdir -p "$(dirname "$out")"
avifenc --cicp 9/16/9 --depth 10 --yuv 444 --range full -q 80 --speed 4 "$work/frame.png" "$out" > /dev/null
echo "$out"
