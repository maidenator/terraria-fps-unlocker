<p align="center">
  <img src="icon.png" alt="Terraria FPS Unlocker" width="180" />
</p>

<h1 align="center">Terraria FPS Unlocker</h1>

<p align="center">
  <strong>unlockfps_terraria</strong><br />
  A non-destructive Windows FPS unlocker and high-refresh interpolation launcher for <strong>Vanilla Terraria</strong> (Steam / GOG, <code>.NET Framework</code> x86), keeping Steam achievements enabled and never modifying <code>Terraria.exe</code> on disk.
</p>

---

## Features

- **Non-Destructive Runtime Host**: Never patches or overwrites `Terraria.exe` or any game files. Hosts Terraria inside a child `AppDomain` pointing at your Terraria directory so assets, native libraries, and Steamworks (`SteamAppId=105600`) work natively.
- **Smooth High-FPS Interpolation at 60 TPS**:
  - Leaves Terraria's native `FrameSkipMode.Off` 60 Hz accumulator and VSync untouched so physics, AI, and multiplayer should remain 100% vanilla.
  - Interpolates **`Player`** (`position`, `gfxOffY`, weapon swing `itemLocation` / `itemRotation`), **`NPC`** (`position`, `rotation`, `gfxOffY`), **`Projectile`** (`position`, `rotation`, `gfxOffY`), **`WorldItem`** (`position`), **`Gore`** (`position`, `rotation`), and **`Dust`** (`position`, `rotation`).
  - Samples real tick positions via `Main.GameUpdateCount` with angle wrapping, `300px` teleport guards, and `gfxOffY` stair/slope smoothing.
  - Guarded `PostDraw` restore ensures mid-draw teleports (pylons, Potion of Return, respawn button) are never reverted.
- **15 Hz Lighting Cadence** (*Color* lighting mode): Transpiles the per-frame `Lighting.LightTiles` call in `Main.DoDraw` so lighting updates and cached world-layer redraws run at the vanilla 15 relights/sec rate instead of scaling linearly with FPS.
- **High-FPS Cursor Tracking**: Refreshes hardware mouse coordinates before `DoUpdate` so the cursor remains responsive between logic ticks.
- **Live FPS Control & Telemetry**:
  - Adjust FPS target (30–1000 FPS or Uncapped) and quick presets (60 / 120 / 144 / 165 / 240) live while playing over a named pipe.
  - Real-time `FPS | TPS` readout in both the main window and system tray tooltip.
  - **Power Save** automatically drops FPS when Terraria loses focus.
- **Launcher Utilities**:
  - Automatic Steam (`libraryfolders.vdf`), GOG Galaxy, and common-path detection of `Terraria.exe`.
  - Pre-launch check for Microsoft XNA Framework 4.0 Redistributable with a prompt to run the bundled `xnafx40_redist.msi`.
  - Auto Start, Auto Close on game exit, Start Minimized to tray, Process Priority selector, Popup (Borderless) Window, Custom Resolution & Monitor selector, and extra launch arguments.
  - Single-instance lock and persistent `fps_config.json`.

---

## Requirements

- **OS**: Windows 10 / 11 (x64)
- **Game**: Vanilla Terraria (Steam or GOG, tested on Terraria **1.4.6.2**)
- **Runtimes**:
  - [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) (to run `unlockfps_terraria.exe`)
  - .NET Framework 4.8 & XNA Framework 4.0 Redistributable (installed automatically by Steam when running Terraria once; the launcher will detect missing XNA 4.0 and offer to run `xnafx40_redist.msi` from your game folder)
- **To build from source**: .NET 8 SDK (or newer)

---

## Quick Start

1. Download the latest **`unlockfps_terraria.exe`** from the **Releases** page and place it in its own folder (settings are saved alongside it in `fps_config.json`).
2. Make sure **Steam** is running in the background if you use the Steam version of Terraria.
3. Run **`unlockfps_terraria.exe`**.
   - On first run, the launcher auto-detects `Terraria.exe` (or prompts you to browse to it).
   - If you get a Windows SmartScreen prompt, click **More info → Run anyway** (the binary is unsigned).
4. Pick your target FPS (or **Uncapped**).
5. Click **Start Game**.

> **Tip:** Set Terraria's in-game **Lighting** option to **Color** to benefit from the 15 Hz lighting cadence for maximum FPS above 60, and keep **Frame Skip** set to **Off**. Since Terraria's native VSync is preserved, frame rate naturally tops out at your monitor's refresh rate (e.g., 144 / 165 / 180 Hz).

---


## How It Works

1. `unlockfps_terraria.exe` extracts the embedded `TerrariaFpsStub.exe` (x86, `.NET 4.8`, stamped with `LARGEADDRESSAWARE` to match `Terraria.exe`'s 4 GB virtual address space) and `0Harmony.dll` to `%TEMP%\TerrariaFpsUnlocker\runtime\`.
2. `TerrariaFpsStub.exe` creates a child `AppDomain` with `ApplicationBase` set to your Terraria folder, registers `AssemblyResolve` for Terraria's embedded libraries (`ReLogic`, `Newtonsoft.Json`, `Steamworks.NET`, etc.), and pre-installs a single Harmony prefix on `Microsoft.Xna.Framework.Game.BeginRun()`.
3. When `Game.BeginRun()` fires (after `Program.SavePath`, `Terraria.Main..cctor()`, `GraphicsDevice` creation, and `Main.Initialize()` have all completed), the stub installs:
   - `Main.Update` prefix to force `FrameSkipMode.Off` (if enabled) and refresh mouse coordinates on skipped ticks.
   - `Main.DoDraw` prefix/finalizer to pace frames, sample tick positions via `Main.GameUpdateCount`, interpolate entities using `Main.UpdateTimeAccumulator / Main.TARGET_FRAME_TIME`, and safely restore unmodified fields.
   - `Main.DoDraw` IL transpiler to gate the per-frame `Lighting.LightTiles` call to 15 full relights/sec in `Color` lighting mode.
4. `TerrariaFpsStub` connects back to the launcher over a named pipe (`terraria_fps_unlocker_<pid>`) to receive live config updates and send `FPS | TPS | focus | menu` telemetry every 250 ms.

---

## Building

```cmd
Build.cmd
```

This builds `TerrariaFpsStub` (`net48`, `x86`, `Release`, `LARGEADDRESSAWARE`), embeds it and `0Harmony.dll` into `unlockfps_terraria`, and publishes a single-file launcher to `.\out\unlockfps_terraria.exe`.

For a normal solution build without publishing:

```cmd
dotnet build terraria-fps-unlocker.sln -c Release
```

---

## Troubleshooting

- **Check the runtime log**: Open **Options → Open Stub Log** (`%TEMP%\TerrariaFpsUnlocker\stub.log`) for startup, hook binding, live `FPS | TPS | drw | btw | pace` timings, and any exception stack traces.
- **Missing XNA Framework 4.0**: Launch Terraria once through Steam, or accept the launcher's prompt to install `xnafx40_redist.msi` from your Terraria directory.
- **Steam overlay / achievements**: Keep Steam running before clicking **Start Game** (`SteamAppId=105600` is passed automatically).
- **Game already running**: Close any existing `Terraria.exe` window before launching through `unlockfps_terraria`.
- **FPS lower than expected above 60**: Switch in-game **Lighting** to **Color** so the 15 Hz lighting cadence activates, and verify **Frame Skip** is **Off**.

---

## Credits

- [High FPS Support (tModLoader)](https://steamcommunity.com/sharedfiles/filedetails/?id=3119712528): original tModLoader mod.

---

## License

Released under the [MIT License](LICENSE).
