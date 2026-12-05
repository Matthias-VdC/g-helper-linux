# G-Helper for Linux (1:1 fork)

A Linux port of [G-Helper](https://github.com/seerge/g-helper) for ASUS laptops, trimmed and laid out to work like Windows G-Helper. It is a fork of [utajum/g-helper-linux](https://github.com/utajum/g-helper-linux), developed and tested on a ROG Strix G713PV running CachyOS.

[![G-Helper for Linux](screenshot.png)](screenshot.png)

## What this fork changes

The rule: a feature stays only if Windows G-Helper has it, or if it is the Linux way of doing something Windows gets from the OS or a driver. Everything else from upstream was removed.

Kept on purpose, beyond Windows:

- Manual fan control.
- The eBPF and PCI dGPU backends, as options. The ASUS firmware backend is the default.

Removed: the in-app updater and installer, the bug reporter, AppImage, NixOS and immutable-OS support, Logitech and Lenovo devices, noise suppression, developer windows, and the other upstream extras.

Added to match Windows: tray click shows or hides the window (with the same focus-loss grace), on-screen toasts for mode and key changes, a short settle delay after plugging or unplugging the charger, instant mode switching while the hardware catches up, per-core Curve Optimizer (`cpu_uv_cores`), and the Windows main-window layout and wording.

Not ported, because Linux has no equivalent or the hardware is absent: Visual Modes (Windows uses ASUS Splendid), the FPS overlay, ASUS headsets and external keyboards, the ambient light sensor, and the Vivobook-only Full Speed mode.

## Features

- Performance modes: Silent, Balanced, Turbo, with custom fan curves and power limits per mode.
- GPU modes: Eco, Standard, Ultimate (MUX), Optimized.
- Screen refresh rate, panel overdrive and MiniLED.
- Keyboard backlight and Aura lighting, FN-Lock, hotkey bindings.
- Battery charge limit with a one-time 100% charge.
- AMD Curve Optimizer undervolt through [ryzen_smu](https://github.com/amkillam/ryzen_smu) (see [docs/amd-undervolting.md](docs/amd-undervolting.md)).
- BIOS and driver update list from ASUS.
- ASUS mice, AniMe Matrix and Slash, XG Mobile, ROG Ally.

## GPU backends

| Backend | Eco does | Back to Standard |
|---|---|---|
| ASUS firmware (default) | `dgpu_disable=1` in the EC | Usually no reboot |
| PCI disable | Unloads the driver and removes the card from the PCI bus | Rescan, usually no reboot |
| eBPF block | A kernel filter hides the dGPU from new processes; the driver stays loaded | Instant |

Pick the backend in Extra > GPU. Switching to or from Ultimate always needs a reboot. eBPF needs a kernel with `CONFIG_BPF_LSM=y`, `bpf` in the LSM list, and `libbpf`.

For 2020-2021 laptops without `dgpu_disable`, see [docs/raw-wmi.md](docs/raw-wmi.md).

## Requirements

- Arch Linux or a derivative (CachyOS, EndeavourOS, Manjaro).
- The `asus-nb-wmi` kernel module (loaded by default on ASUS laptops). Kernel 6.9 or newer for every feature.
- X11 or Wayland.

## Install

```bash
git clone https://github.com/Matthias-VdC/g-helper-linux.git
cd g-helper-linux/packaging/arch
makepkg -si
```

The package replaces upstream `g-helper-linux`. If upstream was installed from its own app or script instead of pacman, remove it first:

```bash
sudo ./remove-upstream-install.sh
```

To build another branch: `GHELPER_BRANCH=fork/1to1 makepkg -si`.

## Build from source

```bash
sudo pacman -S dotnet-sdk clang wayland
dotnet build src/GHelper.Linux.csproj          # development build
dotnet run --project tests/GHelper.Linux.Tests  # tests
./build.sh                                     # Native AOT release -> dist/ghelper
```

## Configuration

`~/.config/ghelper/config.json` uses the same keys as Windows G-Helper, so fan curves and mode settings can be copied over.

## Credits

- [G-Helper](https://github.com/seerge/g-helper) by seerge, the Windows app this follows.
- [G-Helper Linux](https://github.com/utajum/g-helper-linux) by utajum, the Linux port this forks.
- [Avalonia UI](https://avaloniaui.net/), the [asus-wmi kernel driver](https://github.com/torvalds/linux/tree/master/drivers/platform/x86), [ryzen_smu](https://github.com/amkillam/ryzen_smu), [RyzenAdj](https://github.com/FlyGoat/RyzenAdj).

The Donate button in the app offers both upstream projects.

## License

GPL-3.0, the same as the upstream projects. See [LICENSE](LICENSE).
