# Third-party notices

nv-hdr-vk is GPL-3.0-or-later with an additional permission (`LICENSE`, `LICENSE-EXCEPTION`). Its
binaries contain or are distributed with the following works of others, under their own licences.

A release also has, under `sdk/`, the libraries of NVIDIA's VFX SDK that TrueHDR loads, with the
CUDA runtime, NPP and cuDNN libraries they need, as NVIDIA publishes them in its nvidia-vfx package.
They are NVIDIA's software, under NVIDIA's licence terms, which are beside them in
`sdk/VideoFX/features/nvvfxtruehdr/license`. They are not part of nv-hdr-vk, and neither its
licence nor its exception applies to them. `nvhdr install` installs them only for a user who
accepts NVIDIA's terms. Licensed by NVIDIA Corporation under the NVIDIA Open Model License.

| Work | Where it is | Copyright | Licence |
| --- | --- | --- | --- |
| .NET runtime and libraries (NativeAOT) | compiled into `nvhdr` and `libVkLayer_nvhdrvk.so` | © .NET Foundation and Contributors | MIT |
| Vortice.Vulkan 3.3.0 | compiled into both | © Amer Koleci and Contributors | MIT |
| Hexa.NET.ImGui 2.2.9 | compiled into the layer; its native library is `cimgui.so` | © 2023 Juna Meinhold | MIT |
| Dear ImGui | in `cimgui.so` | © 2014-2025 Omar Cornut | MIT |
| cimgui | in `cimgui.so` | © 2015 Stephan Dilly | MIT |
| DejaVu Sans (a subset, the menu's font) | compiled into the layer | © 2003 Bitstream, Inc.; DejaVu changes are in the public domain | Bitstream Vera Fonts licence (below) |

One file in the source tree is another project's and is in no release: `tools/wayland-keys/protocol/color-management-v1.xml`,
the Wayland colour-management protocol's description from wayland-protocols (MIT; its copyright
holders and the licence are at its head). The tests' stand-in compositor is built from it.

## MIT License

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and
associated documentation files (the "Software"), to deal in the Software without restriction,
including without limitation the rights to use, copy, modify, merge, publish, distribute,
sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or
substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT
NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND
NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM,
DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT
OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

## DejaVu Sans

The font's licence is `src/NvHdrVk.Overlay/Fonts/DejaVu-LICENSE.txt` in the source tree, and
`DejaVu-LICENSE.txt` in a release archive.
