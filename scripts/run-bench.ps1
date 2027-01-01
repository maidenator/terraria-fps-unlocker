[CmdletBinding()]
param(
    [ValidateSet("idle", "walk", "minecart")]
    [string]$Mode = "minecart",

    [ValidateSet("", "Color", "Retro", "Trippy", "White")]
    [string]$Lighting = "Color",

    [int]$Fps = 177,
    [switch]$VSync,
    [switch]$Profiler,
    [switch]$TileScratch,
    [switch]$NineSliceBatch,
    [switch]$Chaos,
    [switch]$NoRtStagger,
    [int]$RtSlice = 0,
    [switch]$GpuLight,
    [switch]$VanillaBaseline,

    [int]$Warmup = 6,
    [int]$Duration = 25,

    [string]$Player = "KayZo",
    [string]$World = "FPS_Benchmark_1462_Heavy",
    [string]$GamePath = "F:\SteamLibrary\steamapps\common\Terraria\Terraria.exe",
    [string]$Tag = "",
    [switch]$NoRestoreWorld,
    [switch]$NoBuild,
    [string]$StubVersion = "1.3.0-experimental.1"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$stubProj = Join-Path $repoRoot "TerrariaFpsStub\TerrariaFpsStub.csproj"
$stubExe  = Join-Path $repoRoot "TerrariaFpsStub\bin\Release\net48\TerrariaFpsStub.exe"

if (-not (Test-Path $GamePath)) {
    throw "Terraria.exe not found at '$GamePath'. Pass -GamePath."
}

# Ensure no stray Terraria/stub process is already running
$running = Get-Process -Name "Terraria", "TerrariaFpsStub" -ErrorAction SilentlyContinue
if ($running) {
    throw "Terraria or TerrariaFpsStub is already running (PID: $($running.Id -join ', ')). Close it before running a benchmark."
}

if (-not $NoBuild) {
    Write-Host "Building TerrariaFpsStub ($StubVersion)..." -ForegroundColor Cyan
    & dotnet build $stubProj -c Release --no-restore -p:Version=$StubVersion -p:AssemblyVersion=1.3.0.0 -p:FileVersion=1.3.0.0 -v q
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }
}

if (-not (Test-Path $stubExe)) {
    throw "Stub binary not found at '$stubExe'."
}

if (-not $NoRestoreWorld) {
    $srcWorld = Join-Path $repoRoot "benchmark-world\$World.wld"
    if (-not (Test-Path $srcWorld)) {
        $srcWorld = Join-Path $repoRoot "out\benchmark-world\$World.wld"
    }
    $dstWorldsDir = Join-Path $env:USERPROFILE "Documents\My Games\Terraria\Worlds"
    $dstWorld = Join-Path $dstWorldsDir "$World.wld"
    if (Test-Path $srcWorld) {
        New-Item -ItemType Directory -Force -Path $dstWorldsDir | Out-Null
        Copy-Item -Force $srcWorld $dstWorld
        Write-Host "Restored clean benchmark world -> $dstWorld" -ForegroundColor DarkGray
    }
}

$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$lightPart = if ($Lighting) { $Lighting.ToLowerInvariant() } else { "cfg" }
$vsyncPart = if ($VSync) { "vsync" } else { "novsync" }
$profPart  = if ($Profiler) { "-prof" } else { "" }
$tagPart   = if ($Tag) { "-$Tag" } else { "" }
$runName   = "$stamp-$Mode-$lightPart-$vsyncPart$profPart$tagPart"
$outDir    = Join-Path $repoRoot "out\bench-results\$runName"
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$localApp = Join-Path $env:LOCALAPPDATA "TerrariaFpsUnlocker"
$profCsvPath = Join-Path $localApp "profiler.csv"
$slowCsvPath = Join-Path $localApp "profiler-slow.csv"
$stubLogPath = Join-Path $localApp "stub.log"

$launchUtc = [DateTime]::UtcNow

$argList = @(
    "--game", $GamePath,
    "--fps", "$Fps",
    "--powersave", "0",
    "--interp", "1",
    "--interp-ent", "1",
    "--interp-gore", "1",
    "--frameskip-off", "1",
    "--disable-vsync", $(if ($VSync) { "0" } else { "1" }),
    "--profiler", $(if ($Profiler) { "1" } else { "0" }),
    "--tile-scratch", $(if ($TileScratch) { "1" } else { "0" }),
    "--nine-slice-batch", $(if ($NineSliceBatch) { "1" } else { "0" }),
    "--rt-stagger", $(if ($NoRtStagger -or $VanillaBaseline) { "0" } else { "1" }),
    "--rt-slice", $(if ($VanillaBaseline) { "0" } else { "$RtSlice" }),
    "--gpu-light", $(if ($GpuLight -and -not $VanillaBaseline) { "1" } else { "0" }),
    "--vanilla-baseline", $(if ($VanillaBaseline) { "1" } else { "0" }),
    "--bench", $Mode,
    "--bench-player", $Player,
    "--bench-world", $World,
    "--bench-warmup", "$Warmup",
    "--bench-duration", "$Duration",
    "--bench-chaos", $(if ($Chaos) { "1" } else { "0" }),
    "--bench-out", $outDir
)
if ($Lighting) { $argList += @("--bench-lighting", $Lighting) }
if ($Tag) { $argList += @("--bench-tag", $Tag) }

Write-Host "Launching benchmark: $runName (warmup=${Warmup}s, duration=${Duration}s, fps=$Fps)" -ForegroundColor Yellow
$proc = Start-Process -FilePath $stubExe -ArgumentList $argList -PassThru
$timeoutMs = ($Warmup + $Duration + 140) * 1000
if (-not $proc.WaitForExit($timeoutMs)) {
    try { $proc.Kill() } catch {}
    throw "Benchmark process timed out after $([int]($timeoutMs/1000))s."
}

$exitCode = $proc.ExitCode
if (Test-Path $stubLogPath) {
    Copy-Item -Force $stubLogPath (Join-Path $outDir "stub.log")
}

if ($Profiler) {
    if ((Test-Path $profCsvPath) -and ((Get-Item $profCsvPath).LastWriteTimeUtc -ge $launchUtc.AddSeconds(-2))) {
        Copy-Item -Force $profCsvPath (Join-Path $outDir "profiler.csv")
    }
    if ((Test-Path $slowCsvPath) -and ((Get-Item $slowCsvPath).LastWriteTimeUtc -ge $launchUtc.AddSeconds(-2))) {
        Copy-Item -Force $slowCsvPath (Join-Path $outDir "profiler-slow.csv")
    }
}

$summaryPath = Join-Path $outDir "bench-summary.json"
if ($exitCode -ne 0 -or -not (Test-Path $summaryPath)) {
    Write-Host "Benchmark failed (exitCode=$exitCode). Tail of stub.log:" -ForegroundColor Red
    if (Test-Path (Join-Path $outDir "stub.log")) {
        Get-Content (Join-Path $outDir "stub.log") -Tail 30 | ForEach-Object { Write-Host "  $_" }
    }
    exit $(if ($exitCode -ne 0) { $exitCode } else { 1 })
}

$s = Get-Content $summaryPath -Raw | ConvertFrom-Json
Write-Host ""
Write-Host "=== Benchmark Summary ($runName) ===" -ForegroundColor Green
Write-Host ("  Mode/Light  : {0} / {1} | Target={2} FPS | DisableVSync={3} | RtStagger={4} | RtSlice={5} | GpuLight={6} | Profiler={7}" -f $s.mode, $s.lighting, $s.target_fps, $s.disable_vsync, $s.rt_stagger, $s.rt_slice, $s.gpu_light, $s.profiler)
Write-Host ("  Frames/Time : {0} frames in {1:F2}s | Avg FPS={2:F1} | 1% Low={3:F1} | 0.1% Low={4:F1} | TPS={5:F1} | Unfocused={6}" -f $s.frames, $s.elapsed_sec, $s.avg_fps, $s.one_pct_low_fps, $s.point_one_pct_low_fps, $s.avg_tps, $s.unfocused_frames)
Write-Host ("  Frame Time  : avg={0:F2}ms  p50={1:F2}ms  p95={2:F2}ms  p99={3:F2}ms  p99.9={4:F2}ms  max={5:F2}ms" -f $s.frame_avg_ms, $s.frame_p50_ms, $s.frame_p95_ms, $s.frame_p99_ms, $s.frame_p999_ms, $s.frame_max_ms)
Write-Host ("  DoDraw Time : avg={0:F2}ms  p50={1:F2}ms  p95={2:F2}ms  p99={3:F2}ms  p99.9={4:F2}ms  max={5:F2}ms" -f $s.draw_avg_ms, $s.draw_p50_ms, $s.draw_p95_ms, $s.draw_p99_ms, $s.draw_p999_ms, $s.draw_max_ms)
Write-Host ("  Spikes (frm): >8ms={0}  >12ms={1}  >16.7ms={2}  >20ms={3} | GC(0/1/2)={4}/{5}/{6}" -f $s.frame_over_8ms, $s.frame_over_12ms, $s.frame_over_16ms, $s.frame_over_20ms, $s.gc0_delta, $s.gc1_delta, $s.gc2_delta)

$runProfCsv = Join-Path $outDir "profiler.csv"
if ($Profiler -and (Test-Path $runProfCsv)) {
    $rows = @(Import-Csv $runProfCsv | Where-Object { ($_.menu -eq "0" -or $_.menu -eq "False") -and [int]$_.frames -gt 0 })
    if ($rows.Count -gt 0) {
        $avgRtSolid = ($rows | Measure-Object -Property rtSolid_avg_ms -Average).Average
        $avgRtWalls = ($rows | Measure-Object -Property rt_walls_ms -Average).Average
        $avgRtNonSolid = ($rows | Measure-Object -Property rtNonSolid_avg_ms -Average).Average
        $avgLighting = ($rows | Measure-Object -Property light_ms -Average).Average
        Write-Host ("  Profiler RT : windows={0} | rtSolid={1:F2}ms | rtWalls={2:F2}ms | rtNonSolid={3:F2}ms | lighting={4:F2}ms" -f $rows.Count, $avgRtSolid, $avgRtWalls, $avgRtNonSolid, $avgLighting)
    }
}
Write-Host ("  Artifacts   : {0}" -f $outDir) -ForegroundColor DarkGray
