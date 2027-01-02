namespace unlockfps_terraria.Models;

public sealed class Config
{
    public string GamePath { get; set; } = string.Empty;

    // Startup & lifecycle (mirrors genshin-fps-unlock)
    public bool CheckForUpdatesOnStartup { get; set; } = true;
    public bool AutoStart { get; set; } = false;
    public bool AutoClose { get; set; } = false;
    public bool StartMinimized { get; set; } = false;

    // Window & display (mirrors genshin-fps-unlock)
    public bool PopupWindow { get; set; } = false;
    public bool UseCustomRes { get; set; } = false;
    public int CustomResX { get; set; } = 1920;
    public int CustomResY { get; set; } = 1080;
    public int MonitorNum { get; set; } = 1;

    // Performance & power (mirrors genshin-fps-unlock)
    public int FPSTarget { get; set; } = 144;
    public bool UncappedFps { get; set; } = false;
    public bool UsePowerSave { get; set; } = true;
    public int UiFps { get; set; } // 0 follows game FPS
    public int PowerSaveFps { get; set; } = 30;
    public int Priority { get; set; } = 3; // 0=Realtime, 1=High, 2=AboveNormal, 3=Normal, 4=BelowNormal, 5=Idle

    // Terraria 60 TPS + interpolation engine options
    public bool EnableInterpolation { get; set; } = true;
    public bool InterpolateEntities { get; set; } = true;
    public bool InterpolateGore { get; set; } = true;
    public bool ForceFrameSkipOff { get; set; } = true;
    public bool EnableProfiler { get; set; } = false;
    public bool EnableTileScratch { get; set; } = false;
    public bool DisableVSync { get; set; }
    public bool EnableNineSliceBatch { get; set; } = false;
    public bool EnableRtStagger { get; set; } = true;
    public int RtSliceCount { get; set; } = 4;
    public bool EnableGpuLighting { get; set; } = false;
    public bool EnableWaterOpt { get; set; } = true;
    public bool EnableParticleCache { get; set; } = true;
    public bool EnableEntityOpt { get; set; } = true;
    public bool EnableTextCache { get; set; } = true;
    public bool EnableDxvk { get; set; } = false;

    public string AdditionalCommandLine { get; set; } = string.Empty;

    public int EffectiveConfiguredFps => UncappedFps ? 0 : Math.Clamp(FPSTarget, 30, 1000);

    public Config Clone() => (Config)MemberwiseClone();

    public void Sanitize()
    {
        FPSTarget = Math.Clamp(FPSTarget, 30, 1000);
        UiFps = Math.Clamp(UiFps, 0, 1000);
        PowerSaveFps = Math.Clamp(PowerSaveFps, 10, 120);
        Priority = Math.Clamp(Priority, 0, 5);
        CustomResX = Math.Clamp(CustomResX, 800, 7680);
        CustomResY = Math.Clamp(CustomResY, 600, 4320);
        MonitorNum = Math.Max(1, MonitorNum);
        RtSliceCount = Math.Clamp(RtSliceCount, 0, 16);
        // DXVK is temporarily disabled while stability issues are being resolved.
        EnableDxvk = false;
        GamePath ??= string.Empty;
        AdditionalCommandLine ??= string.Empty;
    }
}

public sealed record TelemetrySnapshot(
    double RenderFps,
    double UpdateTps,
    bool IsFocused,
    bool IsInGameMenu,
    string HookStatus,
    bool IsConnected)
{
    public static readonly TelemetrySnapshot Disconnected = new(0, 0, false, true, "Idle", false);
}

public enum GameRunState
{
    Idle,
    Launching,
    Running
}
