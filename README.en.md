# Orca Pet

A lightweight desktop pet for [Orca](https://orca.dev) that shows **which agent is working and what it is doing** — without switching back into Orca.

[简体中文](./README.md) | English

![Orca Pet on the desktop](./preview-avalonia-desktop.png)

## Features

- **Live agent status** — the card shows running agents, the current tool call (name + short argument), and the last few actions.
- **Auto skin switching** — the skin follows whoever is working (bot or workspace), with a dwell time so it does not flicker.
- **Mood state machine** — priority-driven postures for error / waiting confirmation / completed / 3-tier working / idle & waking / sleeping; working tiers smooth downward transitions over 4 seconds to avoid flicker, and sleeping gently dims so the pet stays unobtrusive.
- **Waiting confirmation and "needs you"** — an unread badge `•N` (spaced clear of working sparks); when an agent waits for approval or input, the pet raises its hand with a `?` badge and a persistent toast (dismissible with `×` per permission signature without re-popping until a new request arrives). Single-clicking while waiting jumps straight to the target workspace; needs-you items from all local bots are merged and deduplicated by uid.
- **Tactile feedback** — lifted posture while dragging with a soft drop bounce, playful poke squash on click, and double-click routing to the most relevant task (permission > failed > most recent active).
- **Progress bubbles** — start / progress / done / error toasts, throttled and merged so they do not spam you.
- **Sidebar panel** — process status, path alignment, skin picker, running-count style (capsule / stardust / badges), behavior toggles, theme follows Orca.
- **Lightweight** — event-driven, no polling loops, no GPU pipeline. Idle CPU ≈ 0, working set ≈ 80 MB at 200% scaling.
- **Stays out of the way** — click-through transparent window, drag to move, mini mode, tray menu, auto-start with Orca.
- **Remote machines** — shows work running on paired Orca servers as well as local ones.
- **Self-healing** — crashes are written to `logs/crash-*.log`, and the plugin restarts the pet if it dies.

## Requirements

- [Orca](https://orca.dev) with plugins enabled
- .NET 8 SDK (to build the pet) — or a prebuilt `OrcaPet.exe`
- Windows 11 tested; macOS/Linux are supported by the code but not verified

## Install

### 1. Install the plugin

Download `orca-pet-plugin-x.y.z.zip` from the [latest release](https://github.com/dashing9527/orca-pet/releases/latest), unzip it, then:

```bash
orca plugin install <path-to-unzipped-plugin-folder>
# re-run with --approve <fingerprint> as prompted
```

Or install straight from this repo's `plugin/` folder:

```bash
git clone https://github.com/dashing9527/orca-pet
orca plugin install orca-pet/plugin
```

### 2. Build and run the pet

```powershell
.\build.ps1            # builds to bin\OrcaPet.exe and starts it
.\build.ps1 -NoLaunch  # build only
```

The pet starts with Orca automatically once enabled in the sidebar panel.

### 3. Open the panel

In Orca's right sidebar, open **Desktop Pet** — or run:

```bash
orca plugin open local.pet-state-bridge --panel pet-settings
```

## Usage

- **Click the pet** — session card: workspace, agent, duration, last actions, unread, failures.
- **Drag** — moves the pet; it snaps to screen edges and remembers its position.
- **Hover** — status text.
- **Tray icon** — right-click for focus / mini mode / quit.
- **Sidebar panel** — everything else: skins, mapping rules, bubble toggles, quiet mode, paths.

## Skins

Skins live in `bin/skins/<id>/` with a `skin.json` and PNG frames. Drop a new folder in and it appears in the panel — no rebuild needed.

Keep the repository's `skins/*/skin.json` clean. Your personal bot/workspace bindings go into `bin/skins/local.overrides.json` (gitignored), which overrides the defaults:

```json
{
  "mikan": ["bot:my-bot"],
  "orca":  ["workspace:my-project"]
}
```

Priority: local overrides > repository defaults > manual selection in the panel.

## Remote environments

Add paired Orca servers in the panel (`remoteEnvironments`). Remote work is merged into the same card with a host label; offline remotes are shown as such and their stale tasks are dropped after 3 minutes.

## Resource footprint

Measured on Windows 11 x64, software rendering, 200% display scaling:

| Metric | Value |
| --- | --- |
| Private memory | ~16–18 MB |
| Working set | ~72–80 MB |
| GC heap | ~1.5 MB |
| Idle CPU | ≈ 0% (1 FPS idle breathing) |

## Development

```powershell
.\build.ps1 -NoLaunch                  # compile
.\build.ps1 -NoLaunch -BumpPluginVersion  # bump the plugin patch version when plugin/ changed
dotnet test src\OrcaPet.Core.Tests\OrcaPet.Core.Tests.csproj
```

### Layout

```text
src/OrcaPet.Core/       # zero-UI core: state model, diffing, skins, settings, logging
src/OrcaPet.Avalonia/   # desktop client: windows, drawing, tray
src/OrcaPet.Core.Tests/ # xUnit tests
plugin/                 # Orca sidebar plugin (state bridge + settings panel)
skins/                  # default skins, copied to bin/skins on build
```

## Privacy

No telemetry. Logs stay local, with user and project paths redacted.

## License

MIT — see [LICENSE](./LICENSE).

