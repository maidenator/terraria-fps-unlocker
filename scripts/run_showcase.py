#!/usr/bin/env python3
"""
Showcase benchmark runner for Terraria FPS Unlocker.

Supports a clean, fair 3-recording showcase on FPS_Benchmark_1462_Heavy.wld:
  1. Vanilla Terraria (true unmodified Terraria.exe + RTSS overlay/logging)
  2. Terraria with FPS Unlocker Only (--vanilla-baseline 1, uncapped + interpolation)
  3. Terraria with FPS Unlocker + Optimizations (full v1.3.4-experimental.1 stack)

All 3 runs restore a fresh copy of the benchmark world before launch so world state,
tiles, NPCs, and starting position (2100, 243) are identical.
"""

from __future__ import annotations

import argparse
import csv
import datetime as dt
import json
import math
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path
from typing import Dict, List, Optional, Tuple


REPO_ROOT = Path(__file__).resolve().parent.parent
DEFAULT_GAME_PATH = Path(r"F:\SteamLibrary\steamapps\common\Terraria\Terraria.exe")
DEFAULT_WORLD_NAME = "FPS_Benchmark_1462_Heavy"
DEFAULT_PLAYER_NAME = "KayZo"
DEFAULT_STUB_EXE = REPO_ROOT / "TerrariaFpsStub" / "bin" / "Release" / "net48" / "TerrariaFpsStub.exe"
DEFAULT_SOURCE_WORLD = REPO_ROOT / "benchmark-world" / f"{DEFAULT_WORLD_NAME}.wld"


def get_worlds_dir() -> Path:
    return Path.home() / "Documents" / "My Games" / "Terraria" / "Worlds"


def get_local_stub_log() -> Path:
    local_app = os.environ.get("LOCALAPPDATA") or str(Path.home() / "AppData" / "Local")
    return Path(local_app) / "TerrariaFpsUnlocker" / "stub.log"


def restore_clean_world(world_name: str = DEFAULT_WORLD_NAME) -> Path:
    src = REPO_ROOT / "benchmark-world" / f"{world_name}.wld"
    if not src.exists():
        src = REPO_ROOT / "out" / "benchmark-world" / f"{world_name}.wld"
    if not src.exists():
        raise FileNotFoundError(f"Clean benchmark world not found in benchmark-world/ or out/benchmark-world/ for '{world_name}'.")
    dst_dir = get_worlds_dir()
    dst_dir.mkdir(parents=True, exist_ok=True)
    dst = dst_dir / f"{world_name}.wld"
    shutil.copy2(src, dst)
    print(f"[world] Restored clean benchmark world -> {dst}")
    return dst


def ensure_stub_built(stub_exe: Path, no_build: bool) -> None:
    if no_build and stub_exe.exists():
        return
    proj = REPO_ROOT / "TerrariaFpsStub" / "TerrariaFpsStub.csproj"
    print(f"[build] Building {proj.name} (Release)...")
    env = os.environ.copy()
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    res = subprocess.run(
        ["dotnet", "build", str(proj), "-c", "Release", "--no-restore", "-m:1", "-p:UseSharedCompilation=false", "-v", "q"],
        cwd=str(REPO_ROOT),
        env=env,
    )
    if res.returncode != 0:
        raise RuntimeError(f"dotnet build failed with exit code {res.returncode}")
    if not stub_exe.exists():
        raise FileNotFoundError(f"Built stub not found at '{stub_exe}'.")


def wait_for_enter(prompt: str, non_interactive: bool) -> None:
    if non_interactive:
        return
    input(prompt)


def run_step_vanilla(session_dir: Path, game_path: Path, world_name: str, duration: int, borderless: bool, non_interactive: bool) -> None:
    if not game_path.exists():
        raise FileNotFoundError(f"Terraria.exe not found at '{game_path}'. Pass --game.")

    out_dir = session_dir / "1_vanilla"
    out_dir.mkdir(parents=True, exist_ok=True)
    restore_clean_world(world_name)

    print("\n=== Step 1/3: Vanilla Terraria (True Unmodified Terraria.exe) ===")
    print("  1. Make sure RTSS overlay + benchmark logging hotkey (e.g. F9) and OBS are ready.")
    print("  2. In Terraria, load character 'KayZo' -> world 'FPS Benchmark 1462 Heavy'.")
    print("  3. Right-click the Master Chaos Lever immediately to your right at (2104, 243).")
    print("  4. Stand back at spawn (2100, 243), press F11 to hide the HUD, wait ~4s for chaos to settle.")
    print(f"  5. Start OBS Recording + RTSS benchmark hotkey, then hold [D] for {duration}s walking straight right.")
    print("  6. Stop RTSS benchmark + OBS Recording, then close Terraria.")
    print(f"\n  After recording, import your RTSS/PresentMon/CapFrameX log with:")
    print(f"    python scripts/run_showcase.py --session \"{session_dir}\" --step import-vanilla --input \"<path-to-rtss-log>\"")

    wait_for_enter("\nPress ENTER to launch unmodified Terraria.exe...", non_interactive)
    cmd = [str(game_path)]
    if borderless:
        cmd.append("-popupwindow")
    subprocess.Popen(cmd, cwd=str(game_path.parent))


def run_stub_recording(
    label: str,
    out_dir: Path,
    stub_exe: Path,
    game_path: Path,
    world_name: str,
    player_name: str,
    warmup: int,
    duration: int,
    chaos: bool,
    hide_ui: bool,
    optimized: bool,
    borderless: bool,
    non_interactive: bool,
) -> Path:
    out_dir.mkdir(parents=True, exist_ok=True)
    restore_clean_world(world_name)

    args = [
        str(stub_exe),
        "--game", str(game_path),
        "--fps", "0",
        "--powersave", "0",
        "--interp", "1",
        "--interp-ent", "1",
        "--interp-gore", "1",
        "--frameskip-off", "1",
        "--disable-vsync", "1",
        "--profiler", "0",
        "--bench", "walk-straight",
        "--bench-player", player_name,
        "--bench-world", world_name,
        "--bench-warmup", str(warmup),
        "--bench-duration", str(duration),
        "--bench-chaos", "1" if chaos else "0",
        "--bench-hide-ui", "1" if hide_ui else "0",
        "--bench-lighting", "Color",
        "--bench-tag", "optimized" if optimized else "unlocker-only",
        "--bench-out", str(out_dir),
    ]

    if optimized:
        args.extend([
            "--vanilla-baseline", "0",
            "--rt-stagger", "1",
            "--rt-slice", "4",
            "--gpu-light", "1",
            "--water-opt", "1",
            "--particle-cache", "1",
            "--entity-opt", "1",
            "--text-cache", "1",
            "--ui-fps", "60",
        ])
    else:
        args.extend([
            "--vanilla-baseline", "1",
            "--rt-stagger", "0",
            "--rt-slice", "0",
            "--gpu-light", "0",
            "--ui-fps", "0",
        ])

    if borderless:
        args.extend(["--", "-popupwindow"])

    print(f"\n=== {label} ===")
    print(f"  Output   : {out_dir}")
    print(f"  Mode     : walk-straight (warmup={warmup}s standing at spawn, walk={duration}s strictly right)")
    print(f"  Settings : chaos={chaos}, hideUi={hide_ui}, optimized={optimized}")
    wait_for_enter("Start OBS Recording when ready, then press ENTER to launch...", non_interactive)

    res = subprocess.run(args)
    local_log = get_local_stub_log()
    if local_log.exists():
        shutil.copy2(local_log, out_dir / "stub.log")

    summary_path = out_dir / "bench-summary.json"
    if res.returncode != 0 or not summary_path.exists():
        raise RuntimeError(f"{label} failed (exitCode={res.returncode}). Check {out_dir / 'stub.log'}.")

    data = json.loads(summary_path.read_text(encoding="utf-8"))
    print(
        f"  [done] Avg={data['avg_fps']:.1f} FPS | 1% Low={data['one_pct_low_fps']:.1f} FPS | "
        f"0.1% Low={data['point_one_pct_low_fps']:.1f} FPS | "
        f"Frame avg={data['frame_avg_ms']:.2f}ms p99={data['frame_p99_ms']:.2f}ms max={data['frame_max_ms']:.2f}ms | "
        f">16.7ms={data['frame_over_16ms']}"
    )
    return summary_path


def percentile(sorted_vals: List[float], p: float) -> float:
    n = len(sorted_vals)
    if n == 0:
        return 0.0
    if n == 1:
        return sorted_vals[0]
    rank = p * (n - 1)
    lo = int(math.floor(rank))
    hi = min(n - 1, lo + 1)
    frac = rank - lo
    return sorted_vals[lo] + (sorted_vals[hi] - sorted_vals[lo]) * frac


def mean_slowest_tail(sorted_vals: List[float], fraction: float) -> float:
    n = len(sorted_vals)
    if n == 0:
        return 0.0
    tail = max(1, int(math.ceil(n * fraction)))
    start = max(0, n - tail)
    return sum(sorted_vals[start:]) / (n - start)


def build_summary_from_frametimes(
    frame_times_ms: List[float],
    tag: str = "vanilla",
    source_note: str = "rtss-csv",
) -> Tuple[Dict, List[Tuple[int, float, float]]]:
    if not frame_times_ms:
        raise ValueError("No valid frame time samples found in input file.")

    # Guard against accidental seconds instead of milliseconds (e.g. 0.0167 -> 16.7ms)
    median_raw = sorted(frame_times_ms)[len(frame_times_ms) // 2]
    if 0.0 < median_raw < 0.25:
        frame_times_ms = [v * 1000.0 for v in frame_times_ms]

    elapsed = 0.0
    rows: List[Tuple[int, float, float]] = []
    for idx, fms in enumerate(frame_times_ms, start=1):
        elapsed += fms
        rows.append((idx, elapsed, fms))

    s = sorted(frame_times_ms)
    n = len(s)
    total_sec = sum(s) / 1000.0
    avg_ms = sum(s) / n
    avg_fps = (n / total_sec) if total_sec > 0 else 0.0
    slow1 = mean_slowest_tail(s, 0.01)
    slow01 = mean_slowest_tail(s, 0.001)

    summary = {
        "timestamp_utc": dt.datetime.now(dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.000Z"),
        "tag": tag,
        "source": source_note,
        "mode": "walk-straight",
        "lighting": "Color",
        "vanilla_unmodified": True,
        "frames": n,
        "elapsed_sec": round(total_sec, 3),
        "avg_fps": round(avg_fps, 2),
        "one_pct_low_fps": round(1000.0 / slow1, 2) if slow1 > 0 else 0.0,
        "point_one_pct_low_fps": round(1000.0 / slow01, 2) if slow01 > 0 else 0.0,
        "frame_avg_ms": round(avg_ms, 3),
        "frame_min_ms": round(s[0], 3),
        "frame_p50_ms": round(percentile(s, 0.50), 3),
        "frame_p95_ms": round(percentile(s, 0.95), 3),
        "frame_p99_ms": round(percentile(s, 0.99), 3),
        "frame_p999_ms": round(percentile(s, 0.999), 3),
        "frame_max_ms": round(s[-1], 3),
        "frame_over_8ms": sum(1 for v in s if v > 8.0),
        "frame_over_12ms": sum(1 for v in s if v > 12.0),
        "frame_over_16ms": sum(1 for v in s if v > 16.6667),
        "frame_over_20ms": sum(1 for v in s if v > 20.0),
    }
    return summary, rows


def parse_capframex_json(path: Path) -> Tuple[Dict, List[Tuple[int, float, float]]]:
    doc = json.loads(path.read_text(encoding="utf-8-sig"))
    runs = doc.get("Runs") or []
    if not runs:
        raise ValueError("CapFrameX JSON contains no Runs.")
    capture = runs[0].get("CaptureData") or {}
    ms = capture.get("MsBetweenPresents") or capture.get("MsBetweenDisplayChange") or []
    vals = [float(v) for v in ms if float(v) > 0]
    return build_summary_from_frametimes(vals, source_note="capframex-json")


def parse_frametime_csv(path: Path) -> Tuple[Dict, List[Tuple[int, float, float]]]:
    text = path.read_text(encoding="utf-8-sig", errors="replace")
    lines = [ln for ln in text.splitlines() if ln.strip()]
    if not lines:
        raise ValueError("Empty CSV file.")

    # Detect RTSS / PresentMon / Bench CSV headers
    header_idx = 0
    for idx, ln in enumerate(lines[:15]):
        low = ln.lower()
        if any(k in low for k in ("msbetweenpresents", "frametime", "frame_ms", "msbetween", "frametime(ms)")):
            header_idx = idx
            break

    reader = csv.reader(lines[header_idx:])
    header = [c.strip().lower() for c in next(reader)]

    preferred_cols = [
        "msbetweenpresents",
        "frame_ms",
        "frametime",
        "frametime(ms)",
        "frametime_ms",
        "msbetweendisplaychange",
        "ms",
    ]
    col_idx: Optional[int] = None
    for cand in preferred_cols:
        for i, h in enumerate(header):
            if h == cand or cand in h:
                col_idx = i
                break
        if col_idx is not None:
            break

    vals: List[float] = []
    if col_idx is None:
        # Fallback: single-column numeric frametime list
        for ln in lines:
            part = ln.split(",")[0].strip()
            try:
                v = float(part)
                if v > 0:
                    vals.append(v)
            except ValueError:
                continue
    else:
        for row in reader:
            if col_idx >= len(row):
                continue
            try:
                v = float(row[col_idx].strip())
                if v > 0:
                    vals.append(v)
            except ValueError:
                continue

    return build_summary_from_frametimes(vals, source_note="frametime-csv")


def parse_rtss_benchmark_txt(path: Path) -> Tuple[Dict, List[Tuple[int, float, float]]]:
    """
    Parses the last benchmark entry from RTSS / MSI Afterburner Benchmark.txt:
      Average framerate  :   59.9 FPS
      Minimum framerate  :   48.2 FPS
      Maximum framerate  :   60.4 FPS
      1% low framerate   :   52.1 FPS
      0.1% low framerate :   44.5 FPS
    """
    text = path.read_text(encoding="utf-8-sig", errors="replace")
    avg_m = re.findall(r"Average\s+framerate\s*:\s*([0-9]+(?:\.[0-9]+)?)", text, flags=re.I)
    min_m = re.findall(r"Minimum\s+framerate\s*:\s*([0-9]+(?:\.[0-9]+)?)", text, flags=re.I)
    p1_m = re.findall(r"(?<![0-9.])1%\s+low\s+framerate\s*:\s*([0-9]+(?:\.[0-9]+)?)", text, flags=re.I)
    p01_m = re.findall(r"(?<![0-9.])0\.1%\s+low\s+framerate\s*:\s*([0-9]+(?:\.[0-9]+)?)", text, flags=re.I)

    if not avg_m:
        raise ValueError("Could not find 'Average framerate' in RTSS Benchmark.txt.")

    avg_fps = float(avg_m[-1])
    one_pct = float(p1_m[-1]) if p1_m else avg_fps
    point_one_pct = float(p01_m[-1]) if p01_m else one_pct
    min_fps = float(min_m[-1]) if min_m else point_one_pct

    summary = {
        "timestamp_utc": dt.datetime.now(dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.000Z"),
        "tag": "vanilla",
        "source": "rtss-benchmark-txt",
        "mode": "walk-straight",
        "lighting": "Color",
        "vanilla_unmodified": True,
        "frames": 0,
        "elapsed_sec": 20.0,
        "avg_fps": round(avg_fps, 2),
        "one_pct_low_fps": round(one_pct, 2),
        "point_one_pct_low_fps": round(point_one_pct, 2),
        "frame_avg_ms": round(1000.0 / avg_fps, 3) if avg_fps > 0 else 0.0,
        "frame_p50_ms": round(1000.0 / avg_fps, 3) if avg_fps > 0 else 0.0,
        "frame_p95_ms": 0.0,
        "frame_p99_ms": round(1000.0 / one_pct, 3) if one_pct > 0 else 0.0,
        "frame_max_ms": round(1000.0 / min_fps, 3) if min_fps > 0 else 0.0,
        "frame_over_16ms": None,
        "summary_only": True,
    }
    return summary, []


def import_vanilla_metrics(session_dir: Path, input_path: Optional[Path], manual: Optional[str]) -> Path:
    out_dir = session_dir / "1_vanilla"
    out_dir.mkdir(parents=True, exist_ok=True)

    rows: List[Tuple[int, float, float]] = []
    if manual:
        parts = [float(p.strip()) for p in manual.split(",")]
        if len(parts) < 3:
            raise ValueError("--manual-vanilla expects 'avg_fps,one_pct_low,point_one_pct_low[,max_ms]'")
        avg_fps, one_pct, p01_pct = parts[0], parts[1], parts[2]
        max_ms = parts[3] if len(parts) >= 4 else (1000.0 / p01_pct if p01_pct > 0 else 0.0)
        summary = {
            "timestamp_utc": dt.datetime.now(dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.000Z"),
            "tag": "vanilla",
            "source": "manual-rtss",
            "mode": "walk-straight",
            "lighting": "Color",
            "vanilla_unmodified": True,
            "frames": 0,
            "elapsed_sec": 20.0,
            "avg_fps": round(avg_fps, 2),
            "one_pct_low_fps": round(one_pct, 2),
            "point_one_pct_low_fps": round(p01_pct, 2),
            "frame_avg_ms": round(1000.0 / avg_fps, 3) if avg_fps > 0 else 0.0,
            "frame_p50_ms": round(1000.0 / avg_fps, 3) if avg_fps > 0 else 0.0,
            "frame_p99_ms": round(1000.0 / one_pct, 3) if one_pct > 0 else 0.0,
            "frame_max_ms": round(max_ms, 3),
            "frame_over_16ms": None,
            "summary_only": True,
        }
    else:
        if input_path is None or not input_path.exists():
            raise FileNotFoundError(f"Vanilla input file not found: '{input_path}'")
        suffix = input_path.suffix.lower()
        if suffix == ".json":
            raw = json.loads(input_path.read_text(encoding="utf-8-sig"))
            if "avg_fps" in raw and "frame_avg_ms" in raw:
                summary = raw
            else:
                summary, rows = parse_capframex_json(input_path)
        elif suffix == ".txt":
            summary, rows = parse_rtss_benchmark_txt(input_path)
        else:
            summary, rows = parse_frametime_csv(input_path)

    summary_path = out_dir / "bench-summary.json"
    summary_path.write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")

    if rows:
        csv_path = out_dir / "bench-frames.csv"
        with csv_path.open("w", encoding="utf-8", newline="") as f:
            f.write("frame,elapsed_ms,frame_ms,draw_ms,tick_delta\n")
            for frame_no, elapsed_ms, fms in rows:
                f.write(f"{frame_no},{elapsed_ms:.3f},{fms:.4f},0.0000,0\n")

    print(
        f"[import-vanilla] Saved {summary_path} | "
        f"Avg={summary['avg_fps']:.1f} FPS | 1% Low={summary['one_pct_low_fps']:.1f} FPS | "
        f"0.1% Low={summary['point_one_pct_low_fps']:.1f} FPS | perFrameRows={len(rows)}"
    )
    return summary_path


def main() -> int:
    parser = argparse.ArgumentParser(description="Run 3-way Terraria FPS Unlocker showcase recordings.")
    parser.add_argument(
        "--step",
        required=True,
        choices=["vanilla", "unlocker", "optimized", "import-vanilla", "charts"],
        help="Which showcase step to run.",
    )
    parser.add_argument("--session", type=Path, default=None, help="Session folder under out/showcase/ (auto-created if omitted).")
    parser.add_argument("--game", type=Path, default=DEFAULT_GAME_PATH, help="Path to unmodified Terraria.exe.")
    parser.add_argument("--stub", type=Path, default=DEFAULT_STUB_EXE, help="Path to TerrariaFpsStub.exe.")
    parser.add_argument("--world", default=DEFAULT_WORLD_NAME, help="Benchmark world stem name.")
    parser.add_argument("--player", default=DEFAULT_PLAYER_NAME, help="Terraria player name.")
    parser.add_argument("--warmup", type=int, default=4, help="Warmup seconds standing at spawn before walking.")
    parser.add_argument("--duration", type=int, default=20, help="Straight-line walk capture duration in seconds.")
    parser.add_argument("--no-chaos", action="store_true", help="Disable triggering the Master Chaos Lever.")
    parser.add_argument("--show-ui", action="store_true", help="Keep Terraria HUD visible instead of hiding (F11).")
    parser.add_argument("--borderless", action="store_true", help="Pass -popupwindow to Terraria (matched across all 3 runs; great for OBS).")
    parser.add_argument("--no-build", action="store_true", help="Skip building TerrariaFpsStub before launching.")
    parser.add_argument("--non-interactive", action="store_true", help="Skip ENTER prompts before launching.")
    parser.add_argument("--input", type=Path, default=None, help="RTSS Benchmark.txt / frametime CSV / CapFrameX JSON for import-vanilla.")
    parser.add_argument("--manual-vanilla", default=None, help="Manual RTSS summary 'avg,1%%low,0.1%%low[,max_ms]' for import-vanilla.")
    parser.add_argument("--resolution", default="2560x1440", help="Output PNG resolution for --step charts.")
    parser.add_argument("--specs", default=None, help="Optional hardware footer override for --step charts.")
    args = parser.parse_args()

    if args.session is None:
        stamp = dt.datetime.now().strftime("%Y%m%d-%H%M%S")
        session_dir = REPO_ROOT / "out" / "showcase" / stamp
    else:
        session_dir = args.session.resolve()
    session_dir.mkdir(parents=True, exist_ok=True)
    print(f"[session] {session_dir}")

    if args.step == "vanilla":
        run_step_vanilla(session_dir, args.game, args.world, args.duration, args.borderless, args.non_interactive)
    elif args.step == "unlocker":
        ensure_stub_built(args.stub, args.no_build)
        run_stub_recording(
            label="Step 2/3: Terraria + FPS Unlocker Only (Optimizations OFF)",
            out_dir=session_dir / "2_unlocker",
            stub_exe=args.stub,
            game_path=args.game,
            world_name=args.world,
            player_name=args.player,
            warmup=args.warmup,
            duration=args.duration,
            chaos=not args.no_chaos,
            hide_ui=not args.show_ui,
            optimized=False,
            borderless=args.borderless,
            non_interactive=args.non_interactive,
        )
    elif args.step == "optimized":
        ensure_stub_built(args.stub, args.no_build)
        run_stub_recording(
            label="Step 3/3: Terraria + FPS Unlocker + Optimizations",
            out_dir=session_dir / "3_optimized",
            stub_exe=args.stub,
            game_path=args.game,
            world_name=args.world,
            player_name=args.player,
            warmup=args.warmup,
            duration=args.duration,
            chaos=not args.no_chaos,
            hide_ui=not args.show_ui,
            optimized=True,
            borderless=args.borderless,
            non_interactive=args.non_interactive,
        )
    elif args.step == "import-vanilla":
        import_vanilla_metrics(session_dir, args.input, args.manual_vanilla)
    elif args.step == "charts":
        chart_script = REPO_ROOT / "scripts" / "generate_showcase_charts.py"
        cmd = [sys.executable, str(chart_script), "--session", str(session_dir), "--resolution", args.resolution]
        if args.specs:
            cmd.extend(["--specs", args.specs])
        res = subprocess.run(cmd)
        return res.returncode

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
