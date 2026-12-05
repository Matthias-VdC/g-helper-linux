# Icons

The fork ships one icon set, `fluent-system/` (Microsoft Fluent UI System
Icons), the closest match to the line icons of Windows G-Helper. The
`ValidateIcons` and `GenerateIconSets` MSBuild tasks still run over this
folder, so a new icon must be added here as an SVG with its semantic name.

## Semantic icon names

Required laptop-control icons (15): `bolt`, `leaf`, `balance`, `rocket`,
`cyclone`, `gamepad`, `herb`, `desktop`, `bulb`, `keyboard`, `gear`,
`battery`, `package`, `power`, `warning`.

Required audio-chain icons (6, used by the G-Helper Microphone window):
`brain` (denoise), `robot` (vocoder), `equalizer` (EQ), `delay` (echo
line - chose the repeat / loop visual over the original stopwatch
because echo IS repeated sound), `wave` (reverb), `headphones`
(self-monitor).

Optional bold variants (5, used in section headers): `bolt-bold`,
`gamepad-bold`, `desktop-bold`, `keyboard-bold`, `battery-bold`.

The 6 audio icons were sourced via `scripts/download-audio-icons.sh`,
which fetches per-set best-matches from upstream and falls back to
`noto/` when a library lacks a direct equivalent (precedent: `power.svg`
in twemoji/, blobmoji/, fluent-*). Re-run the script after refreshing
an upstream source.

## Attribution

### `fluent-system/`

Microsoft Fluent UI System Icons
(<https://github.com/microsoft/fluentui-system-icons>), MIT licensed. This
is Microsoft's modern UI icon library (distinct from Fluent Emoji). 24x24
viewBox, clean filled glyphs. `fill="#212121"` normalised to `#FFFFFF`.

Mappings: bolt→`Flash/flash`, leaf→`Leaf One/leaf_one`,
balance→`Scales/scales`, rocket→`Rocket/rocket`,
cyclone→`Fluid/fluid` (swirl pattern - closest to cyclone motif),
gamepad→`Games/games`, herb→`Plant Grass/plant_grass` (grass tuft),
desktop→`Desktop/desktop`, bulb→`Lightbulb/lightbulb`,
keyboard→`Keyboard/keyboard`, gear→`Settings/settings`,
battery→`Battery 10/battery_10` (full 10-segment battery),
package→`Box/box`, power→`Power/power`, warning→`Warning/warning`.

