# Installing nv-hdr-vk <version>

You need an NVIDIA RTX graphics card and an HDR display, with HDR switched on in KDE Plasma 6.

## Install

```sh
tar xf nv-hdr-vk-<version>-linux-x64.tar.gz
cd nv-hdr-vk-<version>-linux-x64
./nvhdr install
```

This also downloads NVIDIA's TrueHDR libraries, about 440 MB, the first time.
To update, do the same with the new version: your settings are kept.

## Use

Add this to a game's launch options in Steam:

- Linux game: `NV_HDR_VK=1 %command%`
- Windows game, with GE-Proton: `PROTON_ENABLE_WAYLAND=1 NV_HDR_VK=1 %command%`

In the game, `Shift+F6` opens the menu, and `Shift+F7` switches the conversion off and on.

## If something is wrong

```sh
~/.local/share/nv-hdr-vk/nvhdr doctor
```

It says what is missing and how to fix it.

## Uninstall

```sh
~/.local/share/nv-hdr-vk/nvhdr uninstall
```
