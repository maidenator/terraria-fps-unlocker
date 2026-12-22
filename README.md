<p align="center">
  <img src="icon.png" alt="Terraria FPS Unlocker" width="180" />
</p>

<h1 align="center">Terraria FPS Unlocker</h1>

<p align="center">
  A Windows FPS unlocker and high-refresh interpolation launcher for <strong>Vanilla Terraria</strong>
</p>

---

## Features

- **Optional launcher updates**: Published launchers check GitHub Releases for a newer version on startup (stable only by default). Choose **Update Now** to download, verify SHA-256, replace the launcher and restart, or **Not Now** to skip this launch. Use **Options → Settings → Updates** to disable automatic checks or check manually. Close Terraria before installing and keep the launcher in a writable folder outside the game directory. The checksum detects corruption; it is not an independent publisher signature.
- **Non-Destructive Runtime Host**: Never patches or overwrites `Terraria.exe` or any game files. Hosts Terraria inside a child `AppDomain` pointing at your Terraria directory so assets, native libraries, and Steamworks (`SteamAppId=105600`) work natively.
- **Smooth High-FPS Interpolation at 60 TPS**:
  - Leaves Terraria's native `FrameSkipMode.Off` 60 Hz accumulator untouched so physics, AI, and multiplayer should remain 100% vanilla.
  - Interpolates **`Player`** (`position`, `gfxOffY`, weapon swing `itemLocation` / `itemRotation`), **`NPC`** (`position`, `rotation`, `gfxOffY`), **`Projectile`** (`position`, `rotation`, `gfxOffY`), **`WorldItem`** (`position`), **`Gore`** (`position`, `rotation`), and **`Dust`** (`position`, `rotation`).
  - Samples real tick positions via `Main.GameUpdateCount` with angle wrapping, `300px` teleport guards, and `gfxOffY` stair/slope smoothing.
  - Interpolates the camera pan (`Main.CurrentPan`), so scope zoom (holding right-click with the Sniper Rifle, Sniper Scope, Recon Scope or Rifle Scope) moves smoothly above 60 FPS.
  - Snaps the player's position and `gfxOffY` on mount, dismount, and mount-switch ticks (when mount state or player height changes) so Terraria's vertical hitbox correction does not smear into a one-tick interpolation blip.
  - Guarded `PostDraw` restore ensures mid-draw teleports (pylons, Potion of Return, respawn button) are never reverted.
- **15 Hz Lighting Cadence** (*Color* lighting mode): Transpiles the per-frame `Lighting.LightTiles` call in `Main.DoDraw` so lighting updates and cached world-layer redraws run at the vanilla 15 relights/sec rate instead of scaling linearly with FPS.
- **High-FPS Cursor Tracking**: Refreshes hardware mouse coordinates before `DoUpdate` so the cursor remains responsive between logic ticks.
- **Frame Profiler**: Captures focused gameplay timings, the eight worst slow draws per reporting window, and tile redraw context. Excludes menu, background and transition windows. See the [capture workflow and tile redraw investigation](docs/profiling.md).
- **Experimental Color Tile Scratch Reuse**: Optional reuse of per-tile draw data and color arrays to reduce temporary allocations during tile target rebuilds. Off by default; includes separate solid/nonsolid and batch flush timings for [before/after captures](docs/profiling.md#color-tile-stages-and-scratch-reuse-trial).
- **Experimental Nine-Slice Tile Batching**: Prepares and queues nine solid tile slices together while retaining their individual lighting, rectangles and draw order. Off by default; see the [validation and comparison workflow](docs/nine-slice-batching.md).
- **Live FPS Control & Telemetry**:
  - Adjust FPS target (30–1000 FPS or Uncapped) and quick presets (60 / 120 / 144 / 165 / 240) live while playing over a named pipe.
  - Real-time `FPS | TPS` readout in both the main window and system tray tooltip.
  - **Power Save** automatically drops FPS when Terraria loses focus.
  - `Options → Stop Terraria` lets you close the game cleanly from the launcher or tray.
- **Launcher Utilities**:
  - Automatic Steam (`libraryfolders.vdf`), GOG Galaxy, and common-path detection of `Terraria.exe`.
  - Pre-launch check for Microsoft XNA Framework 4.0 Redistributable with a prompt to run the bundled `xnafx40_redist.msi`.
  - Auto Start, Auto Close on game exit, Start Minimized to tray, Process Priority selector, Popup (Borderless) Window, Custom Resolution & Monitor selector, and extra launch arguments.
  - Single-instance lock and persistent config at `%LocalAppData%\TerrariaFpsUnlocker\fps_config.json` (a legacy `fps_config.json` next to the executable is migrated automatically; a corrupted config is backed up to `fps_config.json.corrupt.bak`).
  - `Options → Copy Diagnostics` copies OS/runtime versions, game version, hook status, config and the last stub log lines to the clipboard for bug reports.
  - Runtime capability checks: an untested Terraria version is logged and shown as a degraded status instead of failing silently.

---

## Requirements

- **OS**: Windows 10 / 11 (x64)
- **Game**: Vanilla Terraria (Steam or GOG, tested on Terraria **1.4.6.2**)
- **Runtimes**:
  - [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) (to run `unlockfps_terraria_v<version>.exe`)
  - .NET Framework 4.8 & XNA Framework 4.0 Redistributable (installed automatically by Steam when running Terraria once; the launcher will detect missing XNA 4.0 and offer to run `xnafx40_redist.msi` from your game folder)
- **To build from source**: .NET 8 SDK (or newer)

---

## Quick Start

1. Download the latest **`unlockfps_terraria_v<version>.exe`** from the **Releases** page and place it in its own folder (settings are stored in `%LocalAppData%\TerrariaFpsUnlocker\fps_config.json`).
2. Make sure **Steam** is running in the background if you use the Steam version of Terraria.
3. Run **`unlockfps_terraria_v<version>.exe`**.
   - On first run, the launcher auto-detects `Terraria.exe` (or prompts you to browse to it).
   - If you get a Windows SmartScreen prompt, click **More info → Run anyway** (the binary is unsigned).
4. Pick your target FPS (or **Uncapped**).
5. Click **Start Game**.

The unversioned `unlockfps_terraria.exe` release asset is an identical copy for existing updaters. The SHA-256 checksum applies to both files. In-place updates preserve the installed filename so shortcuts keep working; the window title shows the running version.

> **Tip:** Set Terraria's in-game **Lighting** option to **Color** to benefit from the 15 Hz lighting cadence for maximum FPS above 60, and keep **Frame Skip** set to **Off**. **Uncapped** removes the launcher limit, but native VSync can still limit rendering to the monitor refresh rate.

**Experimental only:** To render above the refresh rate, uncheck **Settings → Experimental → VSync**, save, and restart Terraria. Select **Uncapped** for no software limit, or choose a fixed FPS target. VSync is on by default. Disabling it may cause tearing and higher GPU usage. Driver overrides and background power saving can still limit FPS. To verify in a world, check `Diag:` lines in `stub.log` for `fps` and `tps` (about 60 during normal gameplay).

### Optional DXVK (Direct3D 9 → Vulkan)

DXVK is off by default. It requires a compatible Vulkan driver with 32-bit support. Performance varies by GPU and driver.

1. Download a release archive from [DXVK's official releases](https://github.com/doitsujin/dxvk/releases). The launcher does not download or authenticate DLLs. Use only a trusted source: this file runs native code.
2. Create `%LocalAppData%\TerrariaFpsUnlocker\dxvk\` and copy **only** `x32/d3d9.dll` there, even on 64-bit Windows. Do not put it in the Terraria folder.
3. Enable **DXVK** in Settings, save, and restart Terraria through the launcher. Check the DXVK log in the same `dxvk` folder for the Vulkan device in use.

If the game fails to start or renders incorrectly, uncheck DXVK and relaunch. The normal runtime is separate and does not need the DLL. Missing or incompatible DLLs can block an opted-in launch.

---

## Compatibility & Limitations

- **Tested game version**: Terraria **1.4.6.2** (Steam / GOG). Other versions still launch, but the launcher logs a warning and reports a `degraded` hook status if expected internals are missing.
- **Vanilla only**: tModLoader and modded Terraria are not supported.
- **Multiplayer**: the host keeps logic at 60 TPS and only changes rendering, but use on public servers / servers with client checks is at your own risk.
- **Closing the launcher while playing**: Terraria keeps running with the last pushed settings. You can restart the launcher and it will reconnect to the game over the fixed `terraria_fps_unlocker` pipe to resume live control and telemetry.
- **No game files are modified**: the runtime stub and Harmony are extracted to `%LocalAppData%\TerrariaFpsUnlocker\runtime\<version>\`.

---

## How It Works

1. `unlockfps_terraria_v<version>.exe` extracts the embedded `TerrariaFpsStub.exe` (x86, `.NET 4.8`, stamped with `LARGEADDRESSAWARE` to match `Terraria.exe`'s 4 GB virtual address space) and `0Harmony.dll` to `%LocalAppData%\TerrariaFpsUnlocker\runtime\<version>\`.
2. `TerrariaFpsStub.exe` creates a child `AppDomain` with `ApplicationBase` set to your Terraria folder, registers `AssemblyResolve` for Terraria's embedded libraries (`ReLogic`, `Newtonsoft.Json`, `Steamworks.NET`, etc.), and pre-installs a single Harmony prefix on `Microsoft.Xna.Framework.Game.BeginRun()`.
3. When `Game.BeginRun()` fires (after `Program.SavePath`, `Terraria.Main..cctor()`, `GraphicsDevice` creation, and `Main.Initialize()` have all completed), the stub installs:
   - `Main.Update` prefix to force `FrameSkipMode.Off` (if enabled) and refresh mouse coordinates on skipped ticks.
   - `Main.DoDraw` prefix/finalizer to pace frames, sample tick positions via `Main.GameUpdateCount`, interpolate entities using `Main.UpdateTimeAccumulator / Main.TARGET_FRAME_TIME`, and safely restore unmodified fields.
   - `Main.DoDraw` IL transpiler to gate the per-frame `Lighting.LightTiles` call to 15 full relights/sec in `Color` lighting mode.
4. `TerrariaFpsStub` connects back to the launcher over the named pipe `terraria_fps_unlocker` to receive live config updates and send `FPS | TPS | focus | menu | status` telemetry every 250 ms. The wire format lives in `Shared/IpcProtocol.cs` and is compiled into both sides.

---

## Building

```cmd
Build.cmd
```

This builds `TerrariaFpsStub` (`net48`, `x86`, `Release`, `LARGEADDRESSAWARE`), embeds it and `0Harmony.dll` into `unlockfps_terraria`, and publishes a single-file launcher to `.\out\unlockfps_terraria_v<version>.exe`.

To stamp a release version (used by the release workflow):

```cmd
Build.cmd 1.2.3 1.2.3.0
rem Or build a trial with its own filename:
Build.cmd 1.2.3-experimental.1 1.2.3.0
```

For a normal solution build and unit tests without publishing:

```cmd
dotnet build terraria-fps-unlocker.sln -c Release
dotnet test terraria-fps-unlocker.sln -c Release
```

CI tests stable and experimental builds on pushes to `main` and `dev` and on pull requests (`.github/workflows/ci.yml`); tagged releases (`vX.Y.Z`) run tests, invoke `Build.cmd`, generate a SHA-256 checksum, and publish the GitHub release.

### Release channels

Use **Options → Settings → Updates** to select a channel. Saving a change checks the new feed but does not install anything without confirmation.

- **Stable** checks the latest stable GitHub release. The runtime excludes the scratch-reuse and nine-slice renderer patches. The frame profiler remains available under **Performance**.
- **Experimental + stable** checks stable releases and numbered experimental prereleases. A final release supersedes experiments with the same base version. Only experimental binaries show **Settings → Experimental**, with both rendering options off by default. Reset them there and click **Save** to disable both.
- **Return to Stable**: select Stable and save, or use **Check for Updates** if already on that channel. An experimental build can offer an older stable version only during a manual check. Confirm **Return to Stable** to install it. Startup checks never downgrade.

The installed binary determines the profile, not the selected feed. The first experimental run seeds `fps_config.experimental.json` from `fps_config.json` with trial features reset. After that the profiles are independent. `update-channel.txt` stores the shared feed choice. All three files live under `%LocalAppData%\TerrariaFpsUnlocker`.

### Versioning and releases

Versions follow [Semantic Versioning](https://semver.org/) and default to `<Version>` in `Directory.Build.props` (currently `1.2.0`). Bump that value before tagging a release; the Release workflow validates that the tag's base version matches it.

1. For a trial, tag `vMAJOR.MINOR.PATCH-experimental.N` on `dev` (for example, `v1.3.0-experimental.1`). Use a base version newer than the current stable release. Only positive, unpadded revision numbers up to nine digits are accepted.
2. For stable, merge validated changes to `main` and tag `vMAJOR.MINOR.PATCH`. Push the selected tag. The numbered suffix enables `EXPERIMENTAL` in both projects; a normal build excludes the trial hooks.
3. The Release workflow runs the tests, builds `unlockfps_terraria_v<version>.exe` and the embedded stub with the tag's version, writes `SHA256SUMS.txt`, and publishes the GitHub Release (prerelease tags are marked as prereleases).

---

## Troubleshooting

- **Check the runtime log**: Open **Options → Open Stub Log** (`%LocalAppData%\TerrariaFpsUnlocker\stub.log`) for startup, detected Terraria version, hook binding, capability/degraded warnings, live `FPS | TPS | drw | btw | pace` timings, and any exception stack traces.
- **Report a bug**: Use **Options → Copy Diagnostics** and paste the result into your issue.
- **Missing XNA Framework 4.0**: Launch Terraria once through Steam, or accept the launcher's prompt to install `xnafx40_redist.msi` from your Terraria directory.
- **Steam overlay / achievements**: Keep Steam running before clicking **Start Game** (`SteamAppId=105600` is passed automatically).
- **Game already running**: Close any existing `Terraria.exe` window before launching through `unlockfps_terraria`.
- **FPS lower than expected above 60**: Switch in-game **Lighting** to **Color** so the 15 Hz lighting cadence activates, and verify **Frame Skip** is **Off**.
- **Status shows `Active (degraded: ...)`**: A game update may have changed Terraria internals. Check the stub log and open an issue with **Copy Diagnostics** output.

---

## Credits

- [High FPS Support (tModLoader)](https://steamcommunity.com/sharedfiles/filedetails/?id=3119712528): original tModLoader mod.
- [Lib.Harmony](https://github.com/pardeike/Harmony): runtime patching library (see `THIRD-PARTY-NOTICES.md`).

---

## License

Released under the [MIT License](LICENSE).
