#!/usr/bin/env python3
"""Puts NVIDIA's TrueHDR libraries into a release, from NVIDIA's own package:

    scripts/bundle-truehdr.py <directory> [--wheel <file>]

NVIDIA's nvidia-vfx wheel comes from NVIDIA's package index (or is the file given) and is checked against the size and
SHA-256 pinned here. The libraries TrueHDR loads and NVIDIA's licence terms are written under <directory>, laid out as
nvhdr install keeps them: VideoFX/lib, VideoFX/external/cuda/lib and VideoFX/features/nvvfxtruehdr/{lib,license}.
They are written unchanged, except that the CUDA runtime gets the name it is loaded by.

NVIDIA's terms let an application distribute them to users who accept terms as protective as NVIDIA's: nvhdr install
asks for that before it installs them. A download is kept in artifacts/cache/truehdr for the next run.
"""

import hashlib
import os
import shutil
import sys
import tempfile
import urllib.request
import zipfile

WHEEL_URL = (
    "https://pypi.nvidia.com/nvidia-vfx/"
    "nvidia_vfx-0.2.0.0-cp312-abi3-manylinux_2_27_x86_64.manylinux_2_28_x86_64.whl"
)
WHEEL_SHA256 = "0252866a7b798a6f92c8543443d88f716e8c5bbc6a7ddd77a2754728dada9fa8"
WHEEL_SIZE = 443_100_523

# As NvHdrVk.Core.Sdk.SdkSubset names them: nvhdr install refuses an SDK that lacks one.
CORE_LIBRARIES = ["libNVCVImage.so", "libnvngxruntime.so", "libVideoFXLocal.so", "libVideoFX.so"]
CUDA_LIBRARIES = ["libnppc.so.12", "libnppial.so.12", "libnppicc.so.12", "libnppidei.so.12", "libnppig.so.12", "libcudnn.so.9"]
CUDA_RUNTIME = "libcudart.so.12"
FEATURE_LIBRARY = "libnvVFXTrueHDR.so"
FEATURE_NGX_LIBRARY = "libnvidia-ngx-truehdr.so"

CORE = "VideoFX"
FEATURE = os.path.join(CORE, "features", "nvvfxtruehdr")

# The NVIDIA Open Model License (in the licence terms) asks for this in a "Notice" text file.
NOTICE = "Licensed by NVIDIA Corporation under the NVIDIA Open Model License\n"


def place_of(entry):
    """Where an entry of the wheel goes, relative to the directory; None for one that is not taken."""
    parts = [p for p in entry.split("/") if p not in ("", ".")]
    if not parts or entry.startswith("/") or ".." in parts:
        return None
    name = parts[-1]
    if parts[:2] == ["nvvfx", "libs"] and len(parts) == 3:
        if name in CORE_LIBRARIES:
            return os.path.join(CORE, "lib", name)
        if name in CUDA_LIBRARIES:
            return os.path.join(CORE, "external", "cuda", "lib", name)
        if name == FEATURE_LIBRARY or name == FEATURE_NGX_LIBRARY or name.startswith(FEATURE_NGX_LIBRARY + "."):
            return os.path.join(FEATURE, "lib", name)
    # The wheel's builder (auditwheel) renamed the CUDA runtime (libcudart-256e6409.so.12.9.79) and relinked the
    # libraries that need it against that name. It goes where the SDK's own CUDA runtime goes, under the name the
    # layer loads it by: the others then find it by the name it carries inside, the one they were relinked against.
    if parts[0] == "nvidia_vfx.libs" and len(parts) == 2 and name.startswith("libcudart-") and ".so.12" in name:
        return os.path.join(CORE, "external", "cuda", "lib", CUDA_RUNTIME)
    if parts[0].endswith(".dist-info") and len(parts) >= 3 and parts[1] == "licenses":
        return os.path.join(FEATURE, "license", name)
    return None


def sha256_of(path):
    digest = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def checked(path):
    """The wheel at path when it is the pinned one; exits saying why when it is not."""
    size = os.path.getsize(path)
    if size != WHEEL_SIZE or sha256_of(path) != WHEEL_SHA256:
        sys.exit(f"{path} is not NVIDIA's wheel this release is pinned to ({size} bytes; {WHEEL_SIZE} were expected, with SHA-256 {WHEEL_SHA256})")
    return path


def download(cache):
    """The pinned wheel from NVIDIA's index, kept in cache: downloaded once, checked every time."""
    path = os.path.join(cache, WHEEL_URL.rsplit("/", 1)[1])
    if os.path.exists(path):
        return checked(path)
    os.makedirs(cache, exist_ok=True)
    print(f"downloading {WHEEL_URL} ({WHEEL_SIZE // (1024 * 1024)} MiB)", file=sys.stderr)
    request = urllib.request.Request(WHEEL_URL, headers={"User-Agent": "nvhdr"})
    with tempfile.NamedTemporaryFile(dir=cache, delete=False) as part, urllib.request.urlopen(request, timeout=60) as response:
        try:
            shutil.copyfileobj(response, part, 1 << 20)
            part.close()
            checked(part.name)
            os.replace(part.name, path)
        except BaseException:
            os.unlink(part.name)
            raise
    return path


def bundle(wheel, into):
    if os.path.exists(into):
        sys.exit(f"{into} is there already: give a directory that is not")
    written = []
    with zipfile.ZipFile(wheel) as archive:
        for entry in archive.infolist():
            place = None if entry.is_dir() else place_of(entry.filename)
            if place is None:
                continue
            target = os.path.join(into, place)
            os.makedirs(os.path.dirname(target), exist_ok=True)
            with archive.open(entry) as source, open(target, "wb") as out:
                shutil.copyfileobj(source, out, 1 << 20)
            os.chmod(target, 0o644 if os.sep + "license" + os.sep in target else 0o755)
            written.append(place)

    notice = os.path.join(into, FEATURE, "license", "Notice.txt")
    with open(notice, "w", encoding="utf-8") as f:
        f.write(NOTICE)
    os.chmod(notice, 0o644)

    wanted = (
        [os.path.join(CORE, "lib", name) for name in CORE_LIBRARIES]
        + [os.path.join(CORE, "external", "cuda", "lib", name) for name in CUDA_LIBRARIES + [CUDA_RUNTIME]]
        + [os.path.join(FEATURE, "lib", FEATURE_LIBRARY)]
    )
    missing = [p for p in wanted if p not in written]
    if missing or not any(os.path.basename(p).startswith(FEATURE_NGX_LIBRARY) for p in written):
        sys.exit(f"NVIDIA's wheel lacks what TrueHDR loads: {', '.join(missing) or FEATURE_NGX_LIBRARY}")
    if not any(p.startswith(os.path.join(FEATURE, "license") + os.sep) for p in written):
        sys.exit("NVIDIA's wheel has no licence terms in it: nothing of it may be distributed without them")
    print(f"{len(written)} files of NVIDIA's wheel, and Notice.txt, in {into}", file=sys.stderr)


def main(arguments):
    if len(arguments) not in (1, 3) or (len(arguments) == 3 and arguments[1] != "--wheel"):
        sys.exit("usage: scripts/bundle-truehdr.py <directory> [--wheel <file>]")
    root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    wheel = checked(arguments[2]) if len(arguments) == 3 else download(os.path.join(root, "artifacts", "cache", "truehdr"))
    bundle(wheel, os.path.abspath(arguments[0]))


if __name__ == "__main__":
    main(sys.argv[1:])
