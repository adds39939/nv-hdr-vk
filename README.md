<p align="center">
  <img src="assets/icon.svg" alt="" width="128" height="128">
</p>

<h1 align="center">nv-hdr-vk</h1>

<p align="center">RTX HDR for Linux</p>

nv-hdr-vk is a Vulkan layer that turns the SDR picture of Linux and Proton games into HDR10. It
uses NVIDIA's TrueHDR, the effect behind RTX HDR on Windows, and has an in-game menu to adjust it.

<p align="center">
  <img src="assets/screenshots/space-marine-2.avif" alt="Warhammer 40,000: Space Marine 2 with the nv-hdr-vk menu open, SDR on the left half and HDR on the right" width="100%">
  <br>
  <sub>Warhammer 40,000: Space Marine 2 in the menu's split view: SDR on the left, HDR on the right. The HDR half
  shows as HDR in a browser on an HDR display.</sub>
</p>

## Requirements

- An NVIDIA RTX graphics card, with driver 570.190, 580.82 or 590.44 or newer in its series
- An HDR display with HDR switched on, in KDE Plasma 6 on Wayland, or in gamescope with
  `--hdr-enabled`
- 64-bit games that use Vulkan, or Direct3D through GE-Proton or proton-cachyos

## Install

Download the latest [release](https://github.com/adds39939/nv-hdr-vk/releases), then:

```sh
tar xf nv-hdr-vk-<version>-linux-x64.tar.gz
cd nv-hdr-vk-<version>-linux-x64
./nvhdr install
```

This installs for your user only. The release includes NVIDIA's TrueHDR libraries, under NVIDIA's
licence terms: the install asks you to accept them first (`--accept-nvidia-license` accepts them in
a script). To update, do the same with the new release: your settings are kept.

`nvhdr` is then at `~/.local/share/nv-hdr-vk/nvhdr`. To run it by name, link it into your `PATH`:

```sh
mkdir -p ~/.local/bin && ln -sf ~/.local/share/nv-hdr-vk/nvhdr ~/.local/bin/nvhdr
```

## Use

Add this to a game's launch options in Steam:

| Game | Launch options |
| --- | --- |
| Linux | `NV_HDR_VK=1 %command%` |
| Windows, with GE-Proton | `PROTON_ENABLE_WAYLAND=1 NV_HDR_VK=1 %command%` |
| Any, inside gamescope | `gamescope --hdr-enabled -- env NV_HDR_VK=1 %command%` |

In the game:

- `Shift+F6` opens the menu: brightness, contrast, saturation, status and a calibration pattern.
- `Shift+F7` switches the conversion off and on, to compare.

Both keys can be changed on the menu's Menu page.

## Settings

Settings saved from the menu go to `~/.config/nv-hdr-vk/settings.json`, for every game or for
one. They can also be changed from a terminal:

```sh
nvhdr settings keys                    # every setting, and the values it takes
nvhdr settings set hdr.peakNits 800    # saved, for every game
nvhdr ctl set hdr.peakNits 800         # in the game that is running now
```

The picture's settings can also be set for one launch, in launch options: `NV_HDR_VK_PEAK_NITS=800`,
`NV_HDR_VK_SATURATION=-20` and so on.

## With nv-vfg-vk

[nv-vfg-vk](https://github.com/adds39939/nv-vfg-vk) generates frames between a game's own, two to
four times its frame rate. With both, frames are generated first and each of them is then
converted to HDR. These launch options keep that order:

```sh
NV_VFG_VK=1 VK_INSTANCE_LAYERS=VK_LAYER_NVHDRVK_sdr_to_hdr:$VK_INSTANCE_LAYERS %command%
```

A Windows game also needs `PROTON_ENABLE_WAYLAND=1`, as above. With `NV_VFG_VK=1 NV_HDR_VK=1`
instead, which of the two comes first is chance. With nv-hdr-vk first, nv-vfg-vk 1.2.0 and later
generate frames from the HDR picture, with the menu in them, and earlier versions generate none.
`$VK_INSTANCE_LAYERS` keeps any layers you name there for every game.

<p align="center">
  <a href="https://github.com/adds39939/nv-vfg-vk"><img src="assets/check-out-nv-vfg-vk.svg" alt="Check out nv-vfg-vk: Frame generation for Linux" width="347" height="104"></a>
</p>

## Troubleshooting

`nvhdr doctor` checks the GPU, the driver, TrueHDR, the layer and the display, and says what to
fix. The layer's log is `~/.local/state/nv-hdr-vk/layer.log`.

## Limitations

- Only Wayland and gamescope windows can be HDR. Proton games need `PROTON_ENABLE_WAYLAND=1` and
  a Proton with Wine's Wayland driver, such as GE-Proton.
- Games that already output HDR are left alone, though the menu still opens over their HDR10 or scRGB.
  32-bit and OpenGL games are not converted.
- TrueHDR itself goes up to 1,000 nits. A higher peak is its picture for 1,000, made brighter to match,
  so middle grey then moves in coarser steps.
- The menu keeps its keys and clicks from the game only on desktops with the layer-shell protocol
  (KDE Plasma, Sway, Hyprland). A game that stops drawing when it loses the keyboard keeps its
  keys: the menu takes only the mouse from it.
- AMD and Intel graphics cards have no TrueHDR. Steam installed as a Flatpak has not been tried.

## Building

This needs the .NET 11 SDK, plus clang and zlib to publish. What nv-hdr-vk and nv-vfg-vk share, the
menu among it, is in [nv-vk-common](https://github.com/adds39939/nv-vk-common), a submodule:

```sh
git clone --recurse-submodules https://github.com/adds39939/nv-hdr-vk.git
cd nv-hdr-vk
dotnet build NvHdrVk.slnx
dotnet test NvHdrVk.slnx
dotnet publish src/NvHdrVk.Layer -c Release -r linux-x64
dotnet publish src/NvHdrVk.Cli -c Release -r linux-x64
```

The TrueHDR tests need an NVIDIA graphics card and the SDK in `lib/` (`scripts/fetch-sdk.sh`, with
an NGC account). Without them, those tests are skipped.

## More

- [docs/control-protocol.md](docs/control-protocol.md): how `nvhdr ctl` talks to a running game
- [docs/using-the-libraries.md](docs/using-the-libraries.md): the conversion in your own application

## Licence

GPL-3.0-or-later ([LICENSE](LICENSE)), with an exception that allows combining it with NVIDIA's SDK
and driver ([LICENSE-EXCEPTION](LICENSE-EXCEPTION)). The NVIDIA libraries in a release's `sdk/` are
NVIDIA's software, under NVIDIA's licence terms that come with them. They are not part of this
project and its licence does not cover them.

nv-hdr-vk is not affiliated with or endorsed by NVIDIA. NVIDIA, RTX and TrueHDR are trademarks of
NVIDIA Corporation.
