#!/usr/bin/env python3
"""
Generate broadcast-quality dark-mode end-of-video benchmark slides (PNG) from a
3-run Terraria FPS Unlocker showcase session:
  1_vanilla/bench-summary.json   (+ optional bench-frames.csv)
  2_unlocker/bench-summary.json  (+ bench-frames.csv)
  3_optimized/bench-summary.json (+ bench-frames.csv)

Outputs 3 slides in <session>/slides/:
  01_fps_comparison.png     - Headline grouped bar chart (Avg / 1% Low / 0.1% Low FPS)
  02_frametime_timeline.png - Frame-time stability over the 20s walk (ms, lower is smoother)
  03_summary_scorecard.png  - Clean 3-column metrics scorecard & hardware/test footer card
"""

from __future__ import annotations

import argparse
import csv
import json
import math
import re
from pathlib import Path
from typing import Dict, List, Optional, Tuple

import matplotlib
matplotlib.use("Agg")
import matplotlib.patches as patches
import matplotlib.pyplot as plt
import numpy as np


# Visual theme (consistent dark slate palette with high contrast for YouTube/Discord)
BG_COLOR = "#0B1120"
CARD_COLOR = "#131C31"
CARD_BORDER = "#24324D"
GRID_COLOR = "#1E293B"
TEXT_PRIMARY = "#F8FAFC"
TEXT_SECONDARY = "#94A3B8"
TEXT_MUTED = "#64748B"

SERIES_META = [
    ("1_vanilla", "Vanilla Terraria\n(No Unlocker)", "Vanilla Terraria", "#94A3B8"),
    ("2_unlocker", "FPS Unlocker\nOnly", "FPS Unlocker Only", "#F59E0B"),
    ("3_optimized", "FPS Unlocker +\nOptimizations", "FPS Unlocker + Opts", "#10B981"),
]


def parse_resolution(res_str: str) -> Tuple[int, int]:
    parts = res_str.lower().split("x")
    if len(parts) != 2:
        raise ValueError(f"Invalid resolution '{res_str}', expected WxH (e.g. 2560x1440).")
    return int(parts[0]), int(parts[1])


def load_summary(run_dir: Path) -> Dict:
    path = run_dir / "bench-summary.json"
    if not path.exists():
        raise FileNotFoundError(f"Missing summary file: {path}")
    return json.loads(path.read_text(encoding="utf-8"))


def load_frametimes(run_dir: Path) -> Tuple[np.ndarray, np.ndarray]:
    csv_path = run_dir / "bench-frames.csv"
    if not csv_path.exists():
        return np.array([], dtype=float), np.array([], dtype=float)
    elapsed_sec: List[float] = []
    frame_ms: List[float] = []
    with csv_path.open("r", encoding="utf-8", newline="") as f:
        reader = csv.DictReader(f)
        for row in reader:
            try:
                t = float(row["elapsed_ms"]) / 1000.0
                ms = float(row["frame_ms"])
                if ms > 0:
                    elapsed_sec.append(t)
                    frame_ms.append(ms)
            except (KeyError, ValueError):
                continue
    return np.array(elapsed_sec, dtype=float), np.array(frame_ms, dtype=float)


def detect_specs_from_logs(session_dir: Path) -> str:
    cpu = "Desktop CPU"
    gpu = "Dedicated GPU"
    res = "2560x1440"
    version = "Terraria 1.4.6.2"
    unlocker_ver = "v1.3.4-experimental.1"

    for folder in ("3_optimized", "2_unlocker", "1_vanilla"):
        log_path = session_dir / folder / "stub.log"
        if not log_path.exists():
            continue
        text = log_path.read_text(encoding="utf-8", errors="replace")
        m_cpu = re.search(r"CPU=([^\r\n]+?)\s+logicalProcessors=(\d+)", text)
        if m_cpu:
            cpu_clean = re.sub(r"\s+", " ", m_cpu.group(1)).strip()
            cpu_clean = re.sub(r"\s+with Radeon Graphics$", "", cpu_clean, flags=re.I)
            cpu = f"{cpu_clean} ({m_cpu.group(2)}T)"
        m_gpu = re.search(r"adapter=([^\r\n]+?)\s+profile=", text)
        if m_gpu:
            gpu = m_gpu.group(1).strip()
        m_res = re.search(r"backbuffer=(\d+x\d+)", text)
        if m_res:
            res = m_res.group(1)
        m_ver = re.search(r"Terraria version:\s*([0-9.]+)", text)
        if m_ver:
            version = f"Terraria {m_ver.group(1)}"
        m_stub = re.search(r"TerrariaFpsStub\s+(v[^\s]+)", text)
        if m_stub:
            unlocker_ver = m_stub.group(1)
        break

    return f"{version}  ·  {res} Color Lighting  ·  Straight-Line Walk + Chaos  ·  {cpu}  ·  {gpu}  ·  Terraria FPS Unlocker {unlocker_ver}"


def configure_matplotlib() -> None:
    plt.rcParams.update({
        "font.family": "sans-serif",
        "font.sans-serif": ["Segoe UI", "DejaVu Sans", "Arial"],
        "axes.edgecolor": CARD_BORDER,
        "axes.linewidth": 1.0,
        "figure.facecolor": BG_COLOR,
        "axes.facecolor": CARD_COLOR,
        "text.color": TEXT_PRIMARY,
        "xtick.color": TEXT_SECONDARY,
        "ytick.color": TEXT_SECONDARY,
    })


def add_header_and_footer(fig: plt.Figure, title: str, subtitle: str, footer: str) -> None:
    fig.text(0.05, 0.935, title, fontsize=28, fontweight="bold", color=TEXT_PRIMARY, va="top")
    fig.text(0.05, 0.885, subtitle, fontsize=14, color=TEXT_SECONDARY, va="top")
    fig.text(0.05, 0.025, footer, fontsize=10.5, color=TEXT_MUTED, va="bottom")


def render_fps_comparison(
    summaries: List[Dict],
    out_path: Path,
    width_px: int,
    height_px: int,
    footer: str,
) -> None:
    dpi = 160
    fig = plt.figure(figsize=(width_px / dpi, height_px / dpi), dpi=dpi, facecolor=BG_COLOR)
    add_header_and_footer(
        fig,
        "Frame Rate Comparison",
        "Higher is better  ·  1% Low shows the worst stutters during the 20-second straight-line walk",
        footer,
    )

    # Top-right speedup callout pills
    v_avg = max(0.1, float(summaries[0]["avg_fps"]))
    u_avg = max(0.1, float(summaries[1]["avg_fps"]))
    o_avg = float(summaries[2]["avg_fps"])
    v_p1 = max(0.1, float(summaries[0]["one_pct_low_fps"]))
    o_p1 = float(summaries[2]["one_pct_low_fps"])

    mult_vs_vanilla = o_avg / v_avg
    gain_vs_unlocker = ((o_avg - u_avg) / u_avg) * 100.0
    low_mult = o_p1 / v_p1

    pills = [
        (0.585, f"{mult_vs_vanilla:.2f}x", "Avg FPS vs Vanilla", "#10B981"),
        (0.715, f"{gain_vs_unlocker:+.1f}%", "vs Unlocker Only", "#38BDF8"),
        (0.845, f"{low_mult:.2f}x", "1% Low vs Vanilla", "#A78BFA"),
    ]
    for x0, big_val, label, accent in pills:
        rect = patches.FancyBboxPatch(
            (x0, 0.855), 0.108, 0.085,
            boxstyle="round,pad=0.008,rounding_size=0.012",
            transform=fig.transFigure,
            facecolor=CARD_COLOR,
            edgecolor=accent,
            linewidth=1.8,
        )
        fig.patches.append(rect)
        fig.text(x0 + 0.054, 0.912, big_val, fontsize=21, fontweight="bold", color=accent, ha="center", va="center")
        fig.text(x0 + 0.054, 0.874, label, fontsize=9.5, color=TEXT_SECONDARY, ha="center", va="center")

    ax = fig.add_axes([0.075, 0.14, 0.875, 0.67])
    ax.set_facecolor(CARD_COLOR)

    metrics = [
        ("Average FPS", "avg_fps"),
        ("1% Low FPS", "one_pct_low_fps"),
        ("0.1% Low FPS", "point_one_pct_low_fps"),
    ]
    x = np.arange(len(metrics))
    bar_width = 0.24

    max_val = max(float(s.get(key, 0.0)) for s in summaries for _, key in metrics)
    y_top = math.ceil((max_val * 1.18) / 20.0) * 20.0
    if y_top < 80:
        y_top = 80

    ax.yaxis.grid(True, color=GRID_COLOR, linestyle="-", linewidth=1.0, zorder=0)
    ax.set_axisbelow(True)

    for idx, (_, _, short_label, color) in enumerate(SERIES_META):
        vals = [float(summaries[idx].get(key, 0.0)) for _, key in metrics]
        offsets = x + (idx - 1) * (bar_width + 0.025)
        bars = ax.bar(
            offsets,
            vals,
            width=bar_width,
            color=color,
            edgecolor="none",
            zorder=3,
            label=short_label,
        )
        for bar, val in zip(bars, vals):
            ax.text(
                bar.get_x() + bar.get_width() / 2.0,
                val + y_top * 0.018,
                f"{val:.1f}",
                ha="center",
                va="bottom",
                fontsize=14,
                fontweight="bold",
                color=TEXT_PRIMARY,
                zorder=4,
            )

    # 60 FPS reference line
    ax.axhline(60.0, color="#64748B", linestyle="--", linewidth=1.2, alpha=0.8, zorder=2)
    ax.set_xlim(-0.52, 2.66)
    ax.text(
        2.62,
        60.0,
        "60 FPS Cap",
        fontsize=10.5,
        fontweight="bold",
        color="#CBD5E1",
        ha="right",
        va="center",
        bbox=dict(boxstyle="round,pad=0.25", facecolor=BG_COLOR, edgecolor="#475569", linewidth=0.9),
        zorder=5,
    )

    ax.set_xticks(x)
    ax.set_xticklabels([m[0] for m in metrics], fontsize=15, fontweight="bold", color=TEXT_PRIMARY)
    ax.tick_params(axis="x", length=0, pad=12)
    ax.tick_params(axis="y", labelsize=12)
    ax.set_ylabel("Frames Per Second (FPS)", fontsize=13, color=TEXT_SECONDARY, labelpad=10)
    ax.set_ylim(0, y_top)
    ax.spines["top"].set_visible(False)
    ax.spines["right"].set_visible(False)

    leg = ax.legend(
        loc="upper right",
        frameon=True,
        facecolor=BG_COLOR,
        edgecolor=CARD_BORDER,
        fontsize=12.5,
        borderpad=0.8,
        labelcolor=TEXT_PRIMARY,
    )
    for text in leg.get_texts():
        text.set_fontweight("bold")

    fig.savefig(out_path, dpi=dpi, facecolor=BG_COLOR)
    plt.close(fig)


def smooth_series(t: np.ndarray, y: np.ndarray, bin_sec: float = 0.25) -> Tuple[np.ndarray, np.ndarray]:
    if len(t) == 0:
        return t, y
    t_max = float(t[-1])
    if t_max <= bin_sec:
        return t, y
    edges = np.arange(0.0, t_max + bin_sec, bin_sec)
    bx: List[float] = []
    by: List[float] = []
    for i in range(len(edges) - 1):
        mask = (t >= edges[i]) & (t < edges[i + 1])
        if np.any(mask):
            bx.append(float((edges[i] + edges[i + 1]) * 0.5))
            by.append(float(np.mean(y[mask])))
    return np.array(bx), np.array(by)


def render_frametime_timeline(
    summaries: List[Dict],
    series_data: List[Tuple[np.ndarray, np.ndarray]],
    out_path: Path,
    width_px: int,
    height_px: int,
    footer: str,
) -> None:
    dpi = 160
    fig = plt.figure(figsize=(width_px / dpi, height_px / dpi), dpi=dpi, facecolor=BG_COLOR)
    add_header_and_footer(
        fig,
        "Frame-Time Stability Over the 20-Second Walk",
        "Lower and flatter is smoother  ·  Spikes above 16.7 ms drop below 60 FPS and feel like stutters",
        footer,
    )

    ax = fig.add_axes([0.075, 0.14, 0.875, 0.70])
    ax.set_facecolor(CARD_COLOR)
    ax.grid(True, color=GRID_COLOR, linestyle="-", linewidth=0.9, zorder=0)
    ax.set_axisbelow(True)

    max_t = 20.0
    p99_peaks = [22.0]
    for idx, (t, ms) in enumerate(series_data):
        if len(t) > 0:
            max_t = max(max_t, float(t[-1]))
            p99_peaks.append(float(np.percentile(ms, 99.5)))
        else:
            p99_peaks.append(float(summaries[idx].get("frame_p99_ms") or summaries[idx].get("frame_avg_ms") or 20.0))

    y_top = min(45.0, max(24.0, math.ceil((max(p99_peaks) * 1.25) / 5.0) * 5.0))

    for idx, (_, _, short_label, color) in enumerate(SERIES_META):
        t, ms = series_data[idx]
        if len(t) > 0:
            # Subtle raw spike envelope + bold 0.25s moving average line
            ax.plot(t, np.minimum(ms, y_top * 0.99), color=color, alpha=0.18, linewidth=0.8, zorder=2)
            st, sm = smooth_series(t, ms, bin_sec=0.25)
            ax.plot(
                st,
                sm,
                color=color,
                linewidth=2.6,
                zorder=4,
                label=f"{short_label}  (avg {summaries[idx]['frame_avg_ms']:.2f} ms)",
            )
        else:
            avg_ms = float(summaries[idx].get("frame_avg_ms", 16.67))
            ax.axhline(
                avg_ms,
                color=color,
                linestyle="-.",
                linewidth=2.4,
                zorder=3,
                label=f"{short_label}  (avg {avg_ms:.2f} ms · RTSS summary)",
            )

    # Reference lines: 60 FPS (16.67 ms) and 144 FPS (6.94 ms)
    ax.axhline(16.667, color="#EF4444", linestyle="--", linewidth=1.3, alpha=0.8, zorder=3)
    ax.text(max_t * 0.995, 16.667 + y_top * 0.015, "16.7 ms  (60 FPS)", color="#FCA5A5", fontsize=11, ha="right", va="bottom", fontweight="bold")

    ax.axhline(6.944, color="#38BDF8", linestyle="--", linewidth=1.2, alpha=0.75, zorder=3)
    ax.text(max_t * 0.995, 6.944 + y_top * 0.015, "6.9 ms  (144 FPS)", color="#7DD3FC", fontsize=11, ha="right", va="bottom", fontweight="bold")

    ax.set_xlim(0, max_t)
    ax.set_ylim(0, y_top)
    ax.set_xlabel("Elapsed Walk Time (seconds)", fontsize=13, color=TEXT_SECONDARY, labelpad=10)
    ax.set_ylabel("Frame Time (ms) — Lower is Better", fontsize=13, color=TEXT_SECONDARY, labelpad=10)
    ax.tick_params(labelsize=12)
    ax.spines["top"].set_visible(False)
    ax.spines["right"].set_visible(False)

    leg = ax.legend(
        loc="upper right",
        frameon=True,
        facecolor=BG_COLOR,
        edgecolor=CARD_BORDER,
        fontsize=12,
        borderpad=0.8,
        labelcolor=TEXT_PRIMARY,
    )
    for text in leg.get_texts():
        text.set_fontweight("bold")

    fig.savefig(out_path, dpi=dpi, facecolor=BG_COLOR)
    plt.close(fig)


def render_summary_scorecard(
    summaries: List[Dict],
    out_path: Path,
    width_px: int,
    height_px: int,
    footer: str,
) -> None:
    dpi = 160
    fig = plt.figure(figsize=(width_px / dpi, height_px / dpi), dpi=dpi, facecolor=BG_COLOR)
    add_header_and_footer(
        fig,
        "Full Benchmark Summary",
        "Identical straight-line walk across the Heavy Benchmark World  ·  HUD hidden (F11)  ·  Chaos ON",
        footer,
    )

    # Table card background
    card = patches.FancyBboxPatch(
        (0.05, 0.16), 0.90, 0.67,
        boxstyle="round,pad=0.008,rounding_size=0.015",
        transform=fig.transFigure,
        facecolor=CARD_COLOR,
        edgecolor=CARD_BORDER,
        linewidth=1.5,
    )
    fig.patches.append(card)

    col_x = [0.08, 0.44, 0.64, 0.84]
    header_y = 0.775

    fig.text(col_x[0], header_y, "METRIC", fontsize=13, fontweight="bold", color=TEXT_MUTED, ha="left", va="center")
    for i, (_, _, short_label, color) in enumerate(SERIES_META):
        fig.text(col_x[i + 1], header_y, short_label.upper(), fontsize=14, fontweight="bold", color=color, ha="center", va="center")

    # Divider under header
    line = patches.Rectangle((0.07, 0.735), 0.86, 0.0025, transform=fig.transFigure, facecolor=CARD_BORDER, edgecolor="none")
    fig.patches.append(line)

    def fmt_over16(s: Dict) -> Tuple[str, Optional[float]]:
        val = s.get("frame_over_16ms")
        if val is None:
            return "—", None
        return str(int(val)), float(val)

    rows_spec = [
        ("Average FPS", "higher", [(f"{s['avg_fps']:.1f} FPS", float(s["avg_fps"])) for s in summaries]),
        ("1% Low FPS (stutter floor)", "higher", [(f"{s['one_pct_low_fps']:.1f} FPS", float(s["one_pct_low_fps"])) for s in summaries]),
        ("0.1% Low FPS (deepest dips)", "higher", [(f"{s['point_one_pct_low_fps']:.1f} FPS", float(s["point_one_pct_low_fps"])) for s in summaries]),
        ("Average Frame Time", "lower", [(f"{s['frame_avg_ms']:.2f} ms", float(s["frame_avg_ms"])) for s in summaries]),
        ("Worst Frame Spike (Max)", "lower", [(f"{s['frame_max_ms']:.2f} ms", float(s["frame_max_ms"])) for s in summaries]),
        ("Frames Over 16.7 ms (<60 FPS)", "lower", [fmt_over16(s) for s in summaries]),
    ]

    row_y_start = 0.675
    row_step = 0.088
    for r_idx, (metric_name, better, cells) in enumerate(rows_spec):
        y = row_y_start - r_idx * row_step
        if r_idx % 2 == 1:
            band = patches.Rectangle(
                (0.065, y - 0.040), 0.87, 0.080,
                transform=fig.transFigure,
                facecolor="#0F172A",
                alpha=0.55,
                edgecolor="none",
            )
            fig.patches.append(band)

        numeric_vals = [v for _, v in cells if v is not None]
        best_val = (max(numeric_vals) if better == "higher" else min(numeric_vals)) if numeric_vals else None

        fig.text(col_x[0], y, metric_name, fontsize=14.5, fontweight="bold", color=TEXT_PRIMARY, ha="left", va="center")
        for c_idx, (label_txt, num_val) in enumerate(cells):
            is_best = best_val is not None and num_val is not None and abs(num_val - best_val) < 1e-6 and c_idx == 2
            txt_color = "#10B981" if is_best else (TEXT_PRIMARY if c_idx > 0 else TEXT_SECONDARY)
            weight = "bold" if (is_best or r_idx < 2) else "normal"
            fig.text(col_x[c_idx + 1], y, label_txt, fontsize=16, fontweight=weight, color=txt_color, ha="center", va="center")

    # Bottom CTA strip
    fig.text(
        0.50,
        0.095,
        "github.com/maidenator/terraria-fps-unlocker  ·  Open-source, non-destructive high-FPS runtime for Terraria 1.4.6.2",
        fontsize=13,
        fontweight="bold",
        color="#38BDF8",
        ha="center",
        va="center",
    )

    fig.savefig(out_path, dpi=dpi, facecolor=BG_COLOR)
    plt.close(fig)


def main() -> int:
    parser = argparse.ArgumentParser(description="Generate 3 dark-mode benchmark result slides (PNG) for video outro.")
    parser.add_argument("--session", type=Path, required=True, help="Showcase folder containing 1_vanilla, 2_unlocker, 3_optimized.")
    parser.add_argument("--out", type=Path, default=None, help="Output folder for PNG slides (defaults to <session>/slides).")
    parser.add_argument("--resolution", default="2560x1440", help="Output slide resolution WxH (default 2560x1440).")
    parser.add_argument("--specs", default=None, help="Override hardware & test conditions footer string.")
    args = parser.parse_args()

    width_px, height_px = parse_resolution(args.resolution)
    out_dir = args.out or (args.session / "slides")
    out_dir.mkdir(parents=True, exist_ok=True)

    summaries: List[Dict] = []
    series_data: List[Tuple[np.ndarray, np.ndarray]] = []
    for folder, _, _, _ in SERIES_META:
        run_dir = args.session / folder
        summaries.append(load_summary(run_dir))
        series_data.append(load_frametimes(run_dir))

    footer = args.specs or detect_specs_from_logs(args.session)
    configure_matplotlib()

    s1 = out_dir / "01_fps_comparison.png"
    s2 = out_dir / "02_frametime_timeline.png"
    s3 = out_dir / "03_summary_scorecard.png"

    render_fps_comparison(summaries, s1, width_px, height_px, footer)
    render_frametime_timeline(summaries, series_data, s2, width_px, height_px, footer)
    render_summary_scorecard(summaries, s3, width_px, height_px, footer)

    print(f"[charts] Generated 3 slides ({width_px}x{height_px}) in {out_dir}:")
    print(f"  - {s1.name}")
    print(f"  - {s2.name}")
    print(f"  - {s3.name}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
