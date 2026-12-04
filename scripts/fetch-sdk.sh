#!/usr/bin/env bash
# Downloads the NVIDIA Video Effects SDK core and the TrueHDR feature from NGC and unpacks them where
# nv-hdr-vk looks for them. The SDK is proprietary: it is never committed (lib/ is git-ignored) and
# never redistributed with this project. Downloading it means accepting NVIDIA's licence terms, which
# are unpacked beside it (lib/VideoFX/share/*.pdf, lib/nvvfxtruehdr/license/).
#
#   scripts/fetch-sdk.sh                 into <repo>/lib
#   scripts/fetch-sdk.sh <directory>     into <directory> (for an install outside the checkout)
#
# Needs the NGC CLI (https://org.ngc.nvidia.com/setup/installers/cli) with an API key configured:
# `ngc config set`, or NGC_CLI_API_KEY in the environment. Parts already present are left alone, so
# it is safe to run again.
set -euo pipefail

VERSION="${NV_HDR_VK_SDK_VERSION:-1.3.0.0}"
ORG_TEAM="nvidia/maxine"
CORE="vfx_sdk_core"
FEATURE="nvvfxtruehdr"

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
dest="$(mkdir -p "${1:-$here/../lib}" && cd "${1:-$here/../lib}" && pwd)"

command -v ngc > /dev/null || {
    echo "ngc not found: install the NGC CLI and run 'ngc config set'" >&2
    exit 2
}

work="$(mktemp -d "$dest/.download.XXXXXX")"
trap 'rm -rf "$work"' EXIT

# Refuses an archive that would write outside the directory it is unpacked into.
unpack() {
    local archive="$1" into="$2"
    if tar -tzf "$archive" | grep -qE '^/|(^|/)\.\.(/|$)'; then
        echo "refusing $archive: it has absolute or parent-relative paths" >&2
        exit 3
    fi
    tar -xzf "$archive" -C "$into" --no-same-owner --no-same-permissions
}

if [[ -e "$dest/VideoFX/lib/libVideoFX.so" ]]; then
    echo "SDK core: already in $dest/VideoFX"
else
    echo "SDK core $VERSION: downloading (about 2.6 GB, 4.3 GB unpacked)"
    ngc registry resource download-version "$ORG_TEAM/$CORE:${VERSION}_linux" --dest "$work" > "$work/core.log" 2>&1 || {
        tail -n 20 "$work/core.log" >&2
        exit 4
    }
    unpack "$work/${CORE}_v${VERSION}_linux/VFXSDK_linux_${VERSION}.tgz" "$dest"
fi

if [[ -e "$dest/$FEATURE/lib/libnvVFXTrueHDR.so" ]]; then
    echo "TrueHDR feature: already in $dest/$FEATURE"
else
    echo "TrueHDR feature $VERSION: downloading (about 2 MB)"
    ngc registry model download-version "$ORG_TEAM/$FEATURE:${VERSION}_lib_linux" --dest "$work" > "$work/feature.log" 2>&1 || {
        tail -n 20 "$work/feature.log" >&2
        exit 4
    }
    # The archive holds a single top-level directory named after the feature.
    unpack "$work/${FEATURE}_v${VERSION}_lib_linux/${VERSION}_lib_linux.tar.gz" "$dest"
fi

# NVIDIA's installer layout: features live under the core's features/ directory.
ln -sfn "../../$FEATURE" "$dest/VideoFX/features/$FEATURE"

for f in VideoFX/lib/libVideoFX.so VideoFX/lib/libNVCVImage.so VideoFX/lib/libnvngxruntime.so \
    VideoFX/external/cuda/lib/libcudart.so.12 "$FEATURE/lib/libnvVFXTrueHDR.so" "$FEATURE/include/nvVFXTrueHDR.h"; do
    [[ -e "$dest/$f" ]] || {
        echo "missing after unpacking: $dest/$f" >&2
        exit 5
    }
done

echo "SDK ready in $dest"
echo "  core     $dest/VideoFX"
echo "  TrueHDR  $dest/$FEATURE  (also at VideoFX/features/$FEATURE)"
