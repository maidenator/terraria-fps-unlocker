<p align="center">
  <img src="icon.png" alt="Terraria FPS Unlocker" width="180" />
</p>

<h1 align="center">Terraria FPS Unlocker</h1>

<p align="center">
  Non-destructive FPS unlocker, high-refresh interpolation, and performance tweaks for <strong>Vanilla Terraria</strong>
</p>

---

## Features

### High-Refresh Gameplay at 60 TPS
- **Unlocked FPS (30–1000 or Uncapped):** Adjust your target FPS or quick presets (`60 / 120 / 144 / 165 / 240`) live while playing.
- **VSync Toggle:** Available right next to **Uncapped** on the main window. Keep VSync on for tear-free play, or turn it off (restart Terraria) to render above your monitor's refresh rate.
- **Sub-Frame Interpolation:** Keeps game logic, physics, and AI at Terraria's native 60 ticks/sec while smoothing players, weapon swings, NPCs, bosses, projectiles, dropped items, particles, gore, mounts, and Sniper Scope camera panning between ticks.
- **High-FPS Mouse Tracking:** Keeps cursor input responsive between 60 Hz logic ticks.
- **Non-Destructive:** Never patches or modifies `Terraria.exe` or any game files. Steam Overlay and achievements work normally.

### Performance Tweaks *(New in v1.3.0)*
Check **Performance tweaks** on the main window (restart Terraria to apply) to enable the recommended optimization preset:
- **Hardware-Accelerated Lighting** *(Color lighting mode)*: Moves dynamic lighting (torches, glowing weapons, projectiles, Shine Potion) from the CPU to the GPU so moving lights no longer force heavy world redraws.
- **World Redraw Spreading:** Spreads heavy block and wall redraws across frames (default: 4 frames) to smooth out 1% lows while running, flying, or riding Minecarts.

Always-on optimizations (active automatically):
- **Background Lighting & Disk I/O** *(New in v1.3.4)*: Moves lighting preparation and log/profiler writes onto background threads and adapts Terraria's parallel lighting threads to your CPU core count for higher average FPS and smoother 1% lows.
- **15 Hz Lighting Cadence** *(Color lighting mode)*: Keeps lighting updates at Terraria's standard 15 Hz rate instead of scaling up with FPS.
- **Underworld Ash Wood Fix:** Batches Ash Wood trees and glowing Ash Vines to eliminate severe draw-call drops in Hell.
- **Unused Screen Pass Skipping:** Skips surface sunlight passes when underground, in Caverns, or in Hell, and removes redundant full-screen copies when no screen filters are active.
- **Particle, Water & GC Improvements:** Tightens off-screen dust culling, skips empty water passes, and reduces garbage-collection hitches during gameplay.

### Optional DXVK (Direct3D 9 → Vulkan)
For **AMD and Intel** GPUs where Windows' Direct3D 9 driver overhead limits FPS, you can opt into DXVK. *(Hidden automatically on NVIDIA GPUs, where native D3D9 is faster.)*

1. Check **DXVK (Vulkan)** on the main window (or in **Settings → Terraria Engine**).
2. If DXVK isn't installed yet, the launcher prompts to download the latest official release from [doitsujin/dxvk](https://github.com/doitsujin/dxvk/releases), extracts `x32/d3d9.dll`, and validates it automatically. *(Offline/manual option: copy `x32/d3d9.dll` to `%LocalAppData%\TerrariaFpsUnlocker\dxvk\d3d9.dll`.)*
3. Set Terraria's video mode to **Borderless Window** and restart Terraria.

### Launcher Utilities
- Live **FPS | TPS** readout in the main window and system tray.
- **Power Save:** Automatically caps FPS when Terraria is unfocused.
- Auto-detection for Steam and GOG installs, XNA Framework 4.0 check, Borderless/Custom Resolution/Monitor options, Process Priority, Auto Start/Close, Start Minimized, and optional GitHub Release updates.
- **Diagnostics & Profiler:** `Options → Copy Diagnostics` for bug reports, plus an optional Frame Profiler (`profiler.csv` / `stub.log`).

---

## Requirements

- **OS:** Windows 10 / 11 (x64)
- **Game:** Vanilla Terraria (Steam or GOG, tested on **1.4.6.2**). *tModLoader is not supported.*
- **Runtimes:**
  - [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)
  - .NET Framework 4.8 & XNA Framework 4.0 (installed automatically by Steam; the launcher can run `xnafx40_redist.msi` from your game folder if missing)

---

## Quick Start

1. Download **`unlockfps_terraria_v<version>.exe`** from the **Releases** page and place it in its own folder.
2. Make sure **Steam** is running if you use the Steam version.
3. Launch **`unlockfps_terraria_v<version>.exe`** (if Windows SmartScreen prompts, click **More info → Run anyway** — the binary is unsigned).
4. Set your target FPS (or **Uncapped**), check **Performance tweaks**, and optionally uncheck **VSync** to go above your refresh rate.
5. Click **Start Game**.

> **Recommended in-game settings:** Set **Lighting** to **Color** (required for Hardware-Accelerated Lighting and 15 Hz lighting cadence) and keep **Frame Skip** set to **Off**.

---

## Benchmark World

Want to test your own FPS before and after enabling the unlocker? A heavy stress-test world for Terraria **1.4.6.2** is included in [`benchmark-world/`](benchmark-world/):

1. Download or copy [`benchmark-world/FPS_Benchmark_1462_Heavy.wld`](benchmark-world/FPS_Benchmark_1462_Heavy.wld) into `%USERPROFILE%\Documents\My Games\Terraria\Worlds\`.
2. Load **FPS Benchmark 1462 Heavy** with **Lighting** set to **Color** and **Frame Skip** set to **Off**.
3. Flip the **Master Chaos Lever** right next to spawn `(2104, 243)` to activate traps, fireworks, statues, and particle machines, then walk straight right along the flat corridor or hop on the minecart track above spawn.

See [`benchmark-world/README.md`](benchmark-world/README.md) for the full world layout and benchmark tips.

---

## Compatibility & Notes

- **Multiplayer:** Logic stays at 60 TPS and only rendering is changed, though using third-party launchers on public servers with anti-cheat is at your own risk.
- **Closing the launcher:** Terraria keeps running with the last applied settings. Re-opening the launcher reconnects automatically.
- **Config & logs:** Stored under `%LocalAppData%\TerrariaFpsUnlocker\` (`fps_config.json`, `stub.log`, `profiler.csv`, and extracted runtime files under `runtime\`).

---

## Troubleshooting

- **Capped at monitor refresh rate with Uncapped enabled:** Uncheck **VSync** on the main window and restart Terraria.
- **Lower FPS than expected:** Verify in-game **Lighting** is set to **Color**, **Performance tweaks** is enabled (restart Terraria after toggling), and **Frame Skip** is **Off**.
- **Terraria already running:** Close any existing `Terraria.exe` window before launching through the unlocker.
- **Steam Overlay / achievements missing:** Ensure Steam is running before clicking **Start Game**.
- **Bug reports:** Use **Options → Copy Diagnostics** and include the output in your issue (full runtime log is under **Options → Open Stub Log**).

---

## Building from Source

Requires the **.NET 8 SDK** (or newer) on Windows.

```cmd
# Build stub and publish single-file launcher to .\out\unlockfps_terraria_v<version>.exe
Build.cmd

# Build and run unit tests
dotnet build terraria-fps-unlocker.sln -c Release
dotnet test terraria-fps-unlocker.sln -c Release
```

- **Release channels:** Switch between **Stable** and **Experimental + stable** in **Options → Settings → Updates**. Experimental builds use a separate `fps_config.experimental.json` profile.
- **Internal docs:** [docs/profiling.md](docs/profiling.md) · [docs/nine-slice-batching.md](docs/nine-slice-batching.md)

---

## Code signing policy

Free code signing provided by [SignPath.io](https://signpath.io/), certificate by [SignPath Foundation](https://signpath.org/). *(Enrollment in progress — once active, official Windows release binaries will be Authenticode-signed automatically via GitHub Actions.)*

- **What is signed:** Only official release executables (`unlockfps_terraria_v<version>.exe` and `unlockfps_terraria.exe`) built automatically by GitHub Actions from tagged commits in this repository. Local/development builds and third-party files are never submitted or signed.
- **Team roles:** Committers, Reviewers, and Approvers: `@maidenator` (protected by GitHub and SignPath MFA).
- **Privacy & security:** This application does not collect telemetry, send user data, or modify Terraria's files on disk (see [PRIVACY.md](PRIVACY.md)). Downloads can always be verified against the `SHA256SUMS.txt` published alongside each release.

---

## Credits

- [High FPS Support (tModLoader)](https://steamcommunity.com/sharedfiles/filedetails/?id=3119712528) — original tModLoader mod inspiration.
- [Lib.Harmony](https://github.com/pardeike/Harmony) — runtime patching library (see `THIRD-PARTY-NOTICES.md`).

## License

Released under the [MIT License](LICENSE).
