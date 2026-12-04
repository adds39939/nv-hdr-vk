#!/usr/bin/env bash
# Makes the menu's font again: the part of DejaVu Sans the menu can show (the letters of western European languages
# and a few signs), without hinting, which Dear ImGui's rasteriser does not use.
#
#   scripts/make-menu-font.sh [path to DejaVuSans.ttf]
#
# Needs pyftsubset (Arch: python-fonttools) and DejaVu Sans (Arch: ttf-dejavu). The build never runs this; the font
# is embedded as it is checked in, with its licence beside it.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source="${1:-/usr/share/fonts/TTF/DejaVuSans.ttf}"

pyftsubset "$source" \
    --unicodes='U+0020-007E,U+00A0-00FF,U+2013,U+2014,U+2018,U+2019,U+201C,U+201D,U+2022,U+2026,U+2190-2193,U+2212,U+2713' \
    --layout-features='kern' --no-hinting \
    --output-file="$here/../src/NvHdrVk.Overlay/Fonts/DejaVuSans-menu.ttf"
