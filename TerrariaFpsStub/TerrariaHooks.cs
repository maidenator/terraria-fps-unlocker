using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace TerrariaFpsStub
{
    /// <summary>
    /// Runtime Harmony hooks modeled after Yukurotei/TerrariaHighFPS:
    /// - Leaves Terraria's built-in FrameSkipMode.Off 60 Hz accumulator untouched.
    /// - Hooks Main.DoDraw (PreDraw/PostDraw) using Main.GameUpdateCount + Main.UpdateTimeAccumulator.
    /// - Hooks Main.Update (Prefix) only to refresh hardware mouse coords on skipped frames.
    /// - Transpiles Main.DoDraw's per-frame Lighting.LightTiles call for 15 Hz lighting cadence
    ///   (Color lighting mode), avoiding redundant relights and world target rebuilds above 60 FPS.
    /// - Applies the launcher's software FPS cap / Power Save FPS in Game.EndDraw (after Present), with PreDraw fallback.
    /// </summary>
    internal static class TerrariaHooks
    {
        private const double DefaultTargetFrameTime = 1.0 / 60.0;
        private const double LightingStagesPerSecond = 15.0 * 4.0; // 15 full 4-stage relights/sec (vanilla rate)
        private const double LightingMaxCredit = 4.0;
        private const string SupportedTerrariaVersion = "1.4.6.2";

        private static Harmony _harmony;
        private static Assembly _terrariaAssembly;
        private static RuntimeSettings _settings;
        private static InterpolationEngine _interpolation;
        private static FramePacer _pacer;
        private static readonly GcLatencyController _gcLatency = new GcLatencyController();
        private static FrameProfiler _profiler;
        private static ProfilerCsvWriter _profilerCsv;
        private static ProfilerCsvWriter _profilerSlowCsv;
        private static bool _profilerContextFailed;
        private static bool _lastProfilerEnabled;
        private static bool _profilerAllowedAtLaunch;
        private static bool _mainHooksInstalled;
        private static bool _interpolationCoreBound;
        private static bool _lightingCadencePatched;
        private static bool _endDrawPacingPatched;
        private static string _detectedGameVersion = "unknown";
        private static bool _versionSupported;

        // Cached reflection members
        private static double _targetFrameTime = DefaultTargetFrameTime;
        private static FieldInfo _frameSkipModeField;
        private static object _frameSkipOffValue;
        private static int _frameSkipOffInt;
        private static bool _wasFocused = true;
        private static bool _wasRecovering;
        private static FieldInfo _updateTimeAccumulatorField;
        private static FieldInfo _showSplashField;
        private static FieldInfo _renderCountField;
        private static PropertyInfo _gameUpdateCountProp;
        private static FieldInfo _gameUpdateCountField;
        private static PropertyInfo _usingNewLightingProp;
        private static PropertyInfo _lightingModeProp;
        private static PropertyInfo _isActiveProp;
        private static MethodInfo _lightTilesMethod;

        // Compiled hot-path getters/setters (avoid per-frame FieldInfo/PropertyInfo reflection and boxing)
        private static Func<int> _getFrameSkipMode;
        private static Action<int> _setFrameSkipMode;
        private static Func<double> _getUpdateTimeAccumulator;
        private static Action<double> _setUpdateTimeAccumulator;
        private static Action<int> _setRenderCount;
        private static Func<object, bool> _getIsActive;
        private static Func<uint> _getGameUpdateCount;
        private static Func<bool> _getShowSplash;
        private static Func<bool> _getUsingNewLighting;
        private static Func<int> _getLightingMode;
        private static Action _refreshMouseAction;

        // High-FPS mouse refresh reflection (Terraria.GameInput.PlayerInput + Microsoft.Xna.Framework.Input.Mouse)
        private static MethodInfo _mouseGetStateMethod;
        private static PropertyInfo _mouseXProp;
        private static PropertyInfo _mouseYProp;
        private static PropertyInfo _mouseScrollProp;
        private static PropertyInfo _mouseLeftProp;
        private static PropertyInfo _mouseMidProp;
        private static PropertyInfo _mouseRightProp;
        private static PropertyInfo _mouseXb1Prop;
        private static PropertyInfo _mouseXb2Prop;
        private static ConstructorInfo _mouseStateCtor;
        private static FieldInfo _piMouseXField;
        private static FieldInfo _piMouseYField;
        private static FieldInfo _piMouseInfoField;
        private static FieldInfo _piRawMouseScaleField;
        private static FieldInfo _vecXField;
        private static FieldInfo _vecYField;
        private static MethodInfo _piUpdateMainMouseMethod;
        private static MethodInfo _piCacheMouseForZoomMethod;
        private static bool _mouseRefreshReady;

        // Tick / lighting cadence state (game thread only)
        private static uint _lastUpdateCount;
        private static bool _haveUpdateCount;
        private static bool _tickRanThisFrame;
        private static uint _lastFrameTickDelta;
        private static int _prevSkipMode = -1;
        private static bool _skipNextFrame;
        private static double _lightCredit = LightingMaxCredit;
        private static long _lightLastStamp;
        private static bool _lightStarted;

        // Telemetry & diagnostics
        private static long _telemetryWindowStart;
        private static long _drawStartTimestamp;
        private static long _lastDrawExitTimestamp;
        private static long _lastPostPresentPaceTicks;
        private static long _accDrawTicks;
        private static long _accBetweenTicks;
        private static long _accPaceTicks;
        private static int _accDrawSamples;
        private static int _accBetweenSamples;
        private static int _accPaceSamples;
        private static int _renderFrameCount;
        private static readonly TickRateCounter _telemetryTicks = new TickRateCounter();
        private static long _lastPeriodicDiagTimestamp;
        private static bool _lastSplashState = true;
        private static bool _lastMenuState = true;
        private static int _loggedExceptionCount;

        public static void Install(Assembly terrariaAssembly, RuntimeSettings settings, string gamePath)
        {
            _terrariaAssembly = terrariaAssembly;
            _settings = settings;
            _profilerAllowedAtLaunch = settings.EnableProfiler;
            _interpolation = new InterpolationEngine();
            _pacer = new FramePacer();
            _profiler = new FrameProfiler();
            _profilerCsv = new ProfilerCsvWriter(FrameProfiler.DefaultCsvPath);
            _profilerSlowCsv = new ProfilerCsvWriter(FrameProfiler.SlowCsvPath, FrameProfiler.SlowCsvHeader);
            _harmony = new Harmony("com.terrariafpsunlocker.hooks");

            _detectedGameVersion = ReadGameVersion(gamePath);
            _versionSupported = IsSupportedVersion(_detectedGameVersion);
            if (_versionSupported)
            {
                StubLogger.Info($"Terraria version '{_detectedGameVersion}' matches tested version {SupportedTerrariaVersion}.");
            }
            else
            {
                StubLogger.Warn(
                    $"Terraria version '{_detectedGameVersion}' has not been tested with this unlocker (tested: {SupportedTerrariaVersion}). " +
                    "Continuing with capability detection; some features may be unavailable.");
            }

            try
            {
                // Defer patching Terraria.Main until Microsoft.Xna.Framework.Game.BeginRun(),
                // after Program.SavePath, Terraria.Main..cctor(), GraphicsDevice creation, and
                // Main.Initialize() have all completed.
                Type xnaGameType = FindXnaGameType(terrariaAssembly);
                if (settings.DisableVSync) VSyncHooks.Install(_harmony, xnaGameType, settings);
                const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                MethodInfo bootstrapMethod = xnaGameType?.GetMethod("BeginRun", InstanceAny, null, Type.EmptyTypes, null)
                                             ?? xnaGameType?.GetMethod("Run", InstanceAny, null, Type.EmptyTypes, null)
                                             ?? xnaGameType?.GetMethod("RunForMilliseconds", InstanceAny);

                if (bootstrapMethod != null)
                {
                    _harmony.Patch(
                        bootstrapMethod,
                        prefix: new HarmonyMethod(typeof(TerrariaHooks), nameof(GameBeginRunPrefix)));
                    _settings.HookStatus = $"Waiting for Game.{bootstrapMethod.Name}";
                    StubLogger.Info($"Deferred Terraria.Main hook installed on {xnaGameType.FullName}.{bootstrapMethod.Name}().");
                }
                else
                {
                    StubLogger.Warn("Microsoft.Xna.Framework.Game.BeginRun() not found; installing hooks directly.");
                    InstallMainHooks(null);
                }
            }
            catch (Exception ex)
            {
                _settings.HookStatus = "Error: " + ex.Message;
                StubLogger.Error("Failed to install Terraria bootstrap hook", ex);
            }
        }

        private static Type FindXnaGameType(Assembly terrariaAssembly)
        {
            try
            {
                Assembly xnaGameAsm = Assembly.Load("Microsoft.Xna.Framework.Game, Version=4.0.0.0, Culture=neutral, PublicKeyToken=842cf8be1de50553");
                Type t = xnaGameAsm?.GetType("Microsoft.Xna.Framework.Game", throwOnError: false);
                if (t != null) return t;
            }
            catch
            {
            }

            return terrariaAssembly?.GetType("Microsoft.Xna.Framework.Game", throwOnError: false);
        }

        private static string ReadGameVersion(string gamePath)
        {
            try
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(gamePath);
                if (!string.IsNullOrWhiteSpace(info.FileVersion)) return info.FileVersion.Trim();
                if (!string.IsNullOrWhiteSpace(info.ProductVersion)) return info.ProductVersion.Trim();
            }
            catch
            {
            }
            return "unknown";
        }

        private static string NormalizeVersion(string version)
        {
            if (string.IsNullOrWhiteSpace(version)) return string.Empty;
            string v = version.Trim();
            if (v.StartsWith("v", StringComparison.OrdinalIgnoreCase)) v = v.Substring(1);
            int space = v.IndexOf(' ');
            if (space > 0) v = v.Substring(0, space);
            return v;
        }

        private static bool IsSupportedVersion(string version)
        {
            string v = NormalizeVersion(version);
            return v == SupportedTerrariaVersion ||
                   v.StartsWith(SupportedTerrariaVersion + ".", StringComparison.Ordinal);
        }

        private static void GameBeginRunPrefix(object __instance)
        {
            if (_mainHooksInstalled) return;
            // BeginRun follows Terraria's LoadSettings and FullscreenStartup. Apply once,
            // before installing rendering hooks, so later manual resolution changes still work.
            if (_settings.ResolutionWidth > 0)
                GraphicsDeviceHooks.ApplyResolution(__instance, _settings.ResolutionWidth, _settings.ResolutionHeight);
            GraphicsDeviceHooks.ApplyDarkWindowBackground(__instance);
            InstallMainHooks(__instance?.GetType());
            try
            {
                var type = __instance.GetType();
                type.GetEvent("Activated").AddEventHandler(__instance, new EventHandler<EventArgs>((_, e) => GraphicsDeviceHooks.ObserveFocus(true)));
                type.GetEvent("Deactivated").AddEventHandler(__instance, new EventHandler<EventArgs>((_, e) => GraphicsDeviceHooks.ObserveFocus(false)));
            }
            catch (Exception ex) { StubLogger.Warn("Window focus events unavailable; sampling focus: " + ex.Message); }
        }

        private static void InstallMainHooks(Type mainTypeOverride)
        {
            if (_mainHooksInstalled || _terrariaAssembly == null) return;
            _mainHooksInstalled = true;

            try
            {
                Type mainType = mainTypeOverride ?? _terrariaAssembly.GetType("Terraria.Main", throwOnError: false);
                if (mainType == null)
                {
                    _settings.HookStatus = "Error: Terraria.Main not found";
                    StubLogger.Error("Could not locate Terraria.Main in Terraria assembly.");
                    return;
                }

                BindReflectionMembers(mainType);
                BindMouseRefresh(mainType.Assembly);
                _interpolation.Bind(mainType);

                var warnings = new List<string>();
                try { GraphicsDeviceHooks.BindMonitor(mainType); }
                catch (Exception ex)
                {
                    warnings.Add("device diagnostics unavailable");
                    StubLogger.Warn("Graphics monitor unavailable: " + ex.Message);
                }
                if (_settings.DisableVSync && !VSyncHooks.Applied) warnings.Add("VSync override unavailable");
                if (!_versionSupported)
                    warnings.Add($"untested Terraria version {_detectedGameVersion}");

                bool hasUpdateCount = _getGameUpdateCount != null || _gameUpdateCountProp != null || _gameUpdateCountField != null;
                bool hasAccumulator = _getUpdateTimeAccumulator != null || _updateTimeAccumulatorField != null;
                _interpolationCoreBound = hasUpdateCount && hasAccumulator;
                if (!hasUpdateCount) warnings.Add("GameUpdateCount not found, interpolation disabled");
                if (!hasAccumulator) warnings.Add("UpdateTimeAccumulator not found, interpolation disabled");
                if (_interpolationCoreBound && !_interpolation.IsBound) warnings.Add("no entity pools bound, interpolation disabled");

                const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                MethodInfo mainUpdateMethod = FindGameTimeMethod(mainType, "Update", InstanceAny);
                if (mainUpdateMethod != null)
                {
                    _harmony.Patch(
                        mainUpdateMethod,
                        prefix: new HarmonyMethod(typeof(TerrariaHooks), nameof(UpdatePrefix)));
                }

                MethodInfo doDrawMethod = FindGameTimeMethod(mainType, "DoDraw", InstanceAny)
                                          ?? FindGameTimeMethod(mainType, "Draw", InstanceAny);

                if (doDrawMethod == null)
                {
                    _settings.HookStatus = "Error: DoDraw/Draw not found";
                    StubLogger.Error("Could not locate Main.DoDraw or Main.Draw.");
                    return;
                }

                HarmonyMethod transpiler = (!_settings.VanillaBaseline && _lightTilesMethod != null && _renderCountField != null && _usingNewLightingProp != null)
                    ? new HarmonyMethod(typeof(TerrariaHooks), nameof(DoDrawTranspiler))
                    : null;
                if (!_settings.VanillaBaseline && transpiler == null) warnings.Add("lighting cadence unavailable");

                _lightingCadencePatched = false;
                _harmony.Patch(
                    doDrawMethod,
                    prefix: new HarmonyMethod(typeof(TerrariaHooks), nameof(PreDraw)),
                    transpiler: transpiler,
                    finalizer: new HarmonyMethod(typeof(TerrariaHooks), nameof(PostDrawFinalizer)));

                if (!_settings.VanillaBaseline && transpiler != null && !_lightingCadencePatched)
                    warnings.Add("lighting cadence unavailable, LightTiles IL did not match");

                _endDrawPacingPatched = false;
                MethodInfo endDrawMethod = mainType.GetMethod("EndDraw", InstanceAny, null, Type.EmptyTypes, null)
                                           ?? FindXnaGameType(_terrariaAssembly)?.GetMethod("EndDraw", InstanceAny, null, Type.EmptyTypes, null);
                if (endDrawMethod != null)
                {
                    try
                    {
                        _harmony.Patch(
                            endDrawMethod,
                            postfix: new HarmonyMethod(typeof(TerrariaHooks), nameof(EndDrawPostfix)),
                            finalizer: new HarmonyMethod(typeof(TerrariaHooks), nameof(EndDrawFinalizer)));
                        _endDrawPacingPatched = true;
                    }
                    catch (Exception ex)
                    {
                        _endDrawPacingPatched = false;
                        StubLogger.Warn($"EndDraw pacing hook failed ({ex.Message}); falling back to PreDraw pacing.");
                    }
                }
                else
                {
                    StubLogger.Warn("Game.EndDraw() not found; falling back to PreDraw pacing.");
                }

                if (!_settings.VanillaBaseline)
                {
                    WorkerThreadBudgetHooks.Install(_harmony, _terrariaAssembly, _settings.DxvkActive);
                }
                if (!_settings.VanillaBaseline && (_settings.EnableRtStagger || _settings.EnableGpuLighting))
                {
                    RenderTargetPacerHooks.Install(_harmony, _terrariaAssembly, _settings);
                    if (!RenderTargetPacerHooks.Installed) warnings.Add("world redraw recovery unavailable");
                    PlacementPreviewHooks.Install(_harmony, _terrariaAssembly);
                }
                if (!_settings.VanillaBaseline && _settings.EnableGpuLighting)
                {
                    GpuLightingHooks.Install(_harmony, _terrariaAssembly, _settings);
                    if (!GpuLightingHooks.Installed) warnings.Add("GPU lighting unavailable");
                    else AsyncLightingHooks.Install(_harmony, _terrariaAssembly);
                }
                if (!_settings.VanillaBaseline)
                {
                    if (_versionSupported && !HudRefreshHooks.Install(_harmony, mainType, _settings))
                        warnings.Add("UI refresh limit unavailable");
                    if (_settings.EnableParticleCache)
                    {
                        EntityCullingHooks.Install(_harmony, _terrariaAssembly);
                        DustBatchCacheHooks.Install(_harmony, _terrariaAssembly);
                        PostDrawTilesCacheHooks.Install(_harmony, _terrariaAssembly);
                        NatureBatchHooks.Install(_harmony, _terrariaAssembly);
                    }
                    if (_settings.EnableEntityOpt)
                    {
                        ActiveNpcCompactionHooks.Install(_harmony, _terrariaAssembly);
                        ActivePlayerCompactionHooks.Install(_harmony, _terrariaAssembly);
                    }
                    if (_settings.EnableTextCache)
                    {
                        TextLayoutCacheHooks.Install(_harmony, _terrariaAssembly);
                    }
                    if (_settings.EnableWaterOpt)
                    {
                        WaterOptimizationHooks.Install(_harmony, _terrariaAssembly);
                    }
                    // Note: ChunkGeometryHooks (#19), AsyncLiquidPrepHooks (#20), and AsyncMinimapHooks (#21)
                    // are kept as tested foundations and intentionally not auto-installed until their
                    // render-side consumers / pre-submit pipelines are wired (benchmarking showed pure
                    // overhead without active consumers).
                    ScreenPassOptimizationHooks.Install(_harmony, _terrariaAssembly);
                }
                if (_settings.Bench != null && _settings.Bench.Enabled)
                {
                    BenchmarkHooks.Install(_harmony, _terrariaAssembly, _settings, _detectedGameVersion);
                }

                _telemetryWindowStart = Stopwatch.GetTimestamp();
                _settings.HookStatus = warnings.Count == 0
                    ? "Active"
                    : "Active (degraded: " + string.Join("; ", warnings) + ")";

                StubLogger.Info(
                    $"TerrariaHighFPS-style hooks installed: update={mainType.Name}.{mainUpdateMethod?.Name}, " +
                    $"draw={mainType.Name}.{doDrawMethod.Name}, pace={(_endDrawPacingPatched ? "EndDraw" : "PreDraw")}, " +
                    $"mouseRefresh={_mouseRefreshReady}, vanillaBaseline={_settings.VanillaBaseline}, lightingCadence={_lightingCadencePatched}, rtStagger={RenderTargetPacerHooks.Installed}, gpuLight={GpuLightingHooks.Installed}, " +
                    $"interpolationCore={_interpolationCoreBound}, targetFrameTime={_targetFrameTime:F6}s, status='{_settings.HookStatus}'.");
            }
            catch (Exception ex)
            {
                _settings.HookStatus = "Error: " + ex.Message;
                StubLogger.Error("Failed to install Terraria hooks", ex);
            }
        }

        public static void Uninstall()
        {
            try { WorkerThreadBudgetHooks.Shutdown(); } catch { }
            try { AsyncLightingHooks.Shutdown(); } catch { }
            try { ChunkGeometryHooks.Shutdown(); } catch { }
            try { AsyncLiquidPrepHooks.Shutdown(); } catch { }
            try { AsyncMinimapHooks.Shutdown(); } catch { }

            try
            {
                _harmony?.UnpatchAll("com.terrariafpsunlocker.hooks");
            }
            catch
            {
            }

            try
            {
                _pacer?.Dispose();
            }
            catch
            {
            }
        }

        private static void BindReflectionMembers(Type mainType)
        {
            const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            Type gameType = mainType.BaseType;
            if (gameType != null)
            {
                _isActiveProp = gameType.GetProperty("IsActive", InstanceAny);
            }

            _frameSkipModeField = mainType.GetField("FrameSkipMode", StaticAny);
            if (_frameSkipModeField != null && _frameSkipModeField.FieldType.IsEnum)
            {
                try
                {
                    _frameSkipOffValue = Enum.Parse(_frameSkipModeField.FieldType, "Off", true);
                }
                catch
                {
                    _frameSkipOffValue = Enum.ToObject(_frameSkipModeField.FieldType, 0);
                }
                try { _frameSkipOffInt = Convert.ToInt32(_frameSkipOffValue); } catch { _frameSkipOffInt = 0; }
            }

            _updateTimeAccumulatorField = mainType.GetField("UpdateTimeAccumulator", StaticAny);
            _showSplashField = mainType.GetField("showSplash", StaticAny);
            _renderCountField = mainType.GetField("renderCount", StaticAny);
            _gameUpdateCountProp = mainType.GetProperty("GameUpdateCount", StaticAny);
            _gameUpdateCountField = mainType.GetField("GameUpdateCount", StaticAny) ?? mainType.GetField("_gameUpdateCount", StaticAny);

            FieldInfo targetField = mainType.GetField("TARGET_FRAME_TIME", StaticAny);
            if (targetField != null && targetField.FieldType == typeof(double))
            {
                try
                {
                    double val = (double)targetField.GetValue(null);
                    if (val > 0.001 && val < 0.1) _targetFrameTime = val;
                }
                catch
                {
                }
            }

            Type lightingType = mainType.Assembly.GetType("Terraria.Lighting", throwOnError: false);
            if (lightingType != null)
            {
                _usingNewLightingProp = lightingType.GetProperty("UsingNewLighting", StaticAny);
                _lightingModeProp = lightingType.GetProperty("Mode", StaticAny);
                foreach (MethodInfo m in lightingType.GetMethods(StaticAny))
                {
                    if (m.Name == "LightTiles" && m.GetParameters().Length == 1)
                    {
                        _lightTilesMethod = m;
                        break;
                    }
                }
            }

            _getFrameSkipMode = null;
            _setFrameSkipMode = null;
            if (_frameSkipModeField != null && _frameSkipModeField.FieldType.IsEnum &&
                Enum.GetUnderlyingType(_frameSkipModeField.FieldType) == typeof(int))
            {
                _getFrameSkipMode = BuildStaticFieldGetter<int>(_frameSkipModeField);
                _setFrameSkipMode = BuildStaticFieldSetter<int>(_frameSkipModeField);
            }

            _getUpdateTimeAccumulator = _updateTimeAccumulatorField != null && _updateTimeAccumulatorField.FieldType == typeof(double)
                ? BuildStaticFieldGetter<double>(_updateTimeAccumulatorField)
                : null;
            _setUpdateTimeAccumulator = _updateTimeAccumulatorField != null && _updateTimeAccumulatorField.FieldType == typeof(double)
                ? BuildStaticFieldSetter<double>(_updateTimeAccumulatorField)
                : null;
            _setRenderCount = _renderCountField != null && _renderCountField.FieldType == typeof(int)
                ? BuildStaticFieldSetter<int>(_renderCountField)
                : null;

            _getIsActive = null;
            MethodInfo isActiveGetter = _isActiveProp?.GetGetMethod(true);
            if (isActiveGetter != null && _isActiveProp.PropertyType == typeof(bool))
            {
                _getIsActive = BuildInstanceMethodGetter<bool>(isActiveGetter);
            }

            _getGameUpdateCount = null;
            if (_gameUpdateCountProp != null && _gameUpdateCountProp.PropertyType == typeof(uint))
            {
                MethodInfo getter = _gameUpdateCountProp.GetGetMethod(true);
                if (getter != null) _getGameUpdateCount = BuildStaticMethodGetter<uint>(getter);
            }
            if (_getGameUpdateCount == null && _gameUpdateCountField != null && _gameUpdateCountField.FieldType == typeof(uint))
            {
                _getGameUpdateCount = BuildStaticFieldGetter<uint>(_gameUpdateCountField);
            }

            _getShowSplash = _showSplashField != null && _showSplashField.FieldType == typeof(bool)
                ? BuildStaticFieldGetter<bool>(_showSplashField)
                : null;

            _getUsingNewLighting = null;
            var modeGetter = _lightingModeProp?.GetGetMethod(true);
            if (modeGetter != null && (_lightingModeProp.PropertyType == typeof(int) ||
                (_lightingModeProp.PropertyType.IsEnum && Enum.GetUnderlyingType(_lightingModeProp.PropertyType) == typeof(int))))
                _getLightingMode = BuildStaticMethodGetter<int>(modeGetter);
            if (_usingNewLightingProp != null && _usingNewLightingProp.PropertyType == typeof(bool))
            {
                MethodInfo getter = _usingNewLightingProp.GetGetMethod(true);
                if (getter != null) _getUsingNewLighting = BuildStaticMethodGetter<bool>(getter);
            }
        }

        private static void BindMouseRefresh(Assembly terrariaAssembly)
        {
            try
            {
                const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                Type piType = terrariaAssembly.GetType("Terraria.GameInput.PlayerInput", throwOnError: false);
                if (piType == null) return;

                _piMouseXField = piType.GetField("MouseX", StaticAny);
                _piMouseYField = piType.GetField("MouseY", StaticAny);
                _piMouseInfoField = piType.GetField("MouseInfo", StaticAny);
                _piRawMouseScaleField = piType.GetField("RawMouseScale", StaticAny);
                _piUpdateMainMouseMethod = piType.GetMethod("UpdateMainMouse", StaticAny, null, Type.EmptyTypes, null);
                _piCacheMouseForZoomMethod = piType.GetMethod("CacheMousePositionForZoom", StaticAny, null, Type.EmptyTypes, null);

                if (_piMouseXField == null || _piMouseYField == null || _piMouseInfoField == null ||
                    _piRawMouseScaleField == null || _piUpdateMainMouseMethod == null || _piCacheMouseForZoomMethod == null)
                    return;

                Type vecType = _piRawMouseScaleField.FieldType;
                _vecXField = vecType.GetField("X", InstanceAny);
                _vecYField = vecType.GetField("Y", InstanceAny);

                Type mouseStateType = _piMouseInfoField.FieldType;
                Type mouseType = mouseStateType.Assembly.GetType("Microsoft.Xna.Framework.Input.Mouse", throwOnError: false);
                _mouseGetStateMethod = mouseType?.GetMethod("GetState", StaticAny, null, Type.EmptyTypes, null);

                _mouseXProp = mouseStateType.GetProperty("X");
                _mouseYProp = mouseStateType.GetProperty("Y");
                _mouseScrollProp = mouseStateType.GetProperty("ScrollWheelValue");
                _mouseLeftProp = mouseStateType.GetProperty("LeftButton");
                _mouseMidProp = mouseStateType.GetProperty("MiddleButton");
                _mouseRightProp = mouseStateType.GetProperty("RightButton");
                _mouseXb1Prop = mouseStateType.GetProperty("XButton1");
                _mouseXb2Prop = mouseStateType.GetProperty("XButton2");

                foreach (ConstructorInfo ctor in mouseStateType.GetConstructors())
                {
                    if (ctor.GetParameters().Length == 8)
                    {
                        _mouseStateCtor = ctor;
                        break;
                    }
                }

                _mouseRefreshReady = _mouseGetStateMethod != null && _mouseStateCtor != null &&
                                     _vecXField != null && _vecYField != null &&
                                     _mouseXProp != null && _mouseYProp != null && _mouseScrollProp != null &&
                                     _mouseLeftProp != null && _mouseMidProp != null && _mouseRightProp != null &&
                                     _mouseXb1Prop != null && _mouseXb2Prop != null;
                if (_mouseRefreshReady)
                {
                    _refreshMouseAction = BuildMouseRefreshDelegate(piType, mouseStateType, vecType);
                }
            }
            catch (Exception ex)
            {
                StubLogger.Warn($"Could not bind mouse refresh: {ex.Message}");
                _mouseRefreshReady = false;
                _refreshMouseAction = null;
            }
        }

        private static Action BuildMouseRefreshDelegate(Type piType, Type mouseStateType, Type vecType)
        {
            try
            {
                if (!mouseStateType.IsValueType || !vecType.IsValueType) return null;
                if (_piMouseXField.FieldType != typeof(int) || _piMouseYField.FieldType != typeof(int)) return null;
                if (_vecXField.FieldType != typeof(float) || _vecYField.FieldType != typeof(float)) return null;

                MethodInfo getX = _mouseXProp.GetGetMethod(true);
                MethodInfo getY = _mouseYProp.GetGetMethod(true);
                MethodInfo getScroll = _mouseScrollProp.GetGetMethod(true);
                MethodInfo getLeft = _mouseLeftProp.GetGetMethod(true);
                MethodInfo getMid = _mouseMidProp.GetGetMethod(true);
                MethodInfo getRight = _mouseRightProp.GetGetMethod(true);
                MethodInfo getXb1 = _mouseXb1Prop.GetGetMethod(true);
                MethodInfo getXb2 = _mouseXb2Prop.GetGetMethod(true);
                if (getX == null || getY == null || getScroll == null || getLeft == null
                    || getMid == null || getRight == null || getXb1 == null || getXb2 == null)
                    return null;

                ParameterInfo[] ctorParams = _mouseStateCtor.GetParameters();
                if (ctorParams.Length != 8
                    || ctorParams[0].ParameterType != typeof(int)
                    || ctorParams[1].ParameterType != typeof(int)
                    || ctorParams[2].ParameterType != getScroll.ReturnType
                    || ctorParams[3].ParameterType != getLeft.ReturnType
                    || ctorParams[4].ParameterType != getMid.ReturnType
                    || ctorParams[5].ParameterType != getRight.ReturnType
                    || ctorParams[6].ParameterType != getXb1.ReturnType
                    || ctorParams[7].ParameterType != getXb2.ReturnType)
                    return null;

                var dm = new DynamicMethod("RefreshHardwareMouse", typeof(void), Type.EmptyTypes, piType.Module, true);
                var il = dm.GetILGenerator();
                LocalBuilder locState = il.DeclareLocal(mouseStateType);
                LocalBuilder locOld = il.DeclareLocal(mouseStateType);
                LocalBuilder locSx = il.DeclareLocal(typeof(int));
                LocalBuilder locSy = il.DeclareLocal(typeof(int));

                // MouseState state = Mouse.GetState();
                il.Emit(OpCodes.Call, _mouseGetStateMethod);
                il.Emit(OpCodes.Stloc, locState);

                // MouseState old = PlayerInput.MouseInfo;
                il.Emit(OpCodes.Ldsfld, _piMouseInfoField);
                il.Emit(OpCodes.Stloc, locOld);

                // int sx = state.X; int sy = state.Y;
                il.Emit(OpCodes.Ldloca, locState);
                il.Emit(OpCodes.Call, getX);
                il.Emit(OpCodes.Stloc, locSx);

                il.Emit(OpCodes.Ldloca, locState);
                il.Emit(OpCodes.Call, getY);
                il.Emit(OpCodes.Stloc, locSy);

                // PlayerInput.MouseX = (int)(sx * PlayerInput.RawMouseScale.X);
                il.Emit(OpCodes.Ldloc, locSx);
                il.Emit(OpCodes.Conv_R4);
                il.Emit(OpCodes.Ldsflda, _piRawMouseScaleField);
                il.Emit(OpCodes.Ldfld, _vecXField);
                il.Emit(OpCodes.Mul);
                il.Emit(OpCodes.Conv_I4);
                il.Emit(OpCodes.Stsfld, _piMouseXField);

                // PlayerInput.MouseY = (int)(sy * PlayerInput.RawMouseScale.Y);
                il.Emit(OpCodes.Ldloc, locSy);
                il.Emit(OpCodes.Conv_R4);
                il.Emit(OpCodes.Ldsflda, _piRawMouseScaleField);
                il.Emit(OpCodes.Ldfld, _vecYField);
                il.Emit(OpCodes.Mul);
                il.Emit(OpCodes.Conv_I4);
                il.Emit(OpCodes.Stsfld, _piMouseYField);

                // PlayerInput.MouseInfo = new MouseState(sx, sy, old.ScrollWheelValue, old.LeftButton, ...);
                il.Emit(OpCodes.Ldloc, locSx);
                il.Emit(OpCodes.Ldloc, locSy);
                il.Emit(OpCodes.Ldloca, locOld); il.Emit(OpCodes.Call, getScroll);
                il.Emit(OpCodes.Ldloca, locOld); il.Emit(OpCodes.Call, getLeft);
                il.Emit(OpCodes.Ldloca, locOld); il.Emit(OpCodes.Call, getMid);
                il.Emit(OpCodes.Ldloca, locOld); il.Emit(OpCodes.Call, getRight);
                il.Emit(OpCodes.Ldloca, locOld); il.Emit(OpCodes.Call, getXb1);
                il.Emit(OpCodes.Ldloca, locOld); il.Emit(OpCodes.Call, getXb2);
                il.Emit(OpCodes.Newobj, _mouseStateCtor);
                il.Emit(OpCodes.Stsfld, _piMouseInfoField);

                il.Emit(OpCodes.Call, _piUpdateMainMouseMethod);
                il.Emit(OpCodes.Call, _piCacheMouseForZoomMethod);
                il.Emit(OpCodes.Ret);

                return (Action)dm.CreateDelegate(typeof(Action));
            }
            catch (Exception ex)
            {
                StubLogger.Warn($"Falling back to reflection for mouse refresh: {ex.Message}");
                return null;
            }
        }

        private static void ClampUpdateAccumulator()
        {
            if (_getUpdateTimeAccumulator != null && _setUpdateTimeAccumulator != null)
            {
                if (_getUpdateTimeAccumulator() > 0.017)
                {
                    _setUpdateTimeAccumulator(0.016666666666666666);
                }
                return;
            }

            if (_updateTimeAccumulatorField == null) return;
            try
            {
                object val = _updateTimeAccumulatorField.GetValue(null);
                if (val is double d && d > 0.017)
                {
                    _updateTimeAccumulatorField.SetValue(null, 0.016666666666666666);
                }
            }
            catch { }
        }

        private static MethodInfo FindGameTimeMethod(Type type, string name, BindingFlags flags)
        {
            foreach (MethodInfo m in type.GetMethods(flags))
            {
                if (m.Name != name) continue;
                ParameterInfo[] p = m.GetParameters();
                if (p.Length != 1) continue;
                Type pt = p[0].ParameterType.IsByRef ? p[0].ParameterType.GetElementType() : p[0].ParameterType;
                if (pt != null && pt.Name == "GameTime") return m;
            }
            return null;
        }

        private static void UpdatePrefix(object __instance)
        {
            if (_settings == null) return;
            ObserveTelemetryContext();

            if (__instance != null)
            {
                if (_getIsActive != null)
                {
                    try { _settings.IsGameFocused = _getIsActive(__instance); } catch { }
                }
                else if (_isActiveProp != null)
                {
                    try { _settings.IsGameFocused = (bool)_isActiveProp.GetValue(__instance, null); } catch { }
                }
            }

            // Clamp Terraria's UpdateTimeAccumulator on focus return or graphics device recovery
            // so Alt+Tab never causes a 150-200+ TPS fast-forward catch-up burst.
            var rec = GraphicsDeviceHooks.Recovery;
            bool isFocused = _settings.IsGameFocused;
            bool isRecovering = rec.Resetting || rec.Stale || rec.Rebuilding || rec.Validating;
            if ((!_wasFocused && isFocused) || isRecovering || (_wasRecovering && !isRecovering))
            {
                ClampUpdateAccumulator();
            }
            _wasFocused = isFocused;
            _wasRecovering = isRecovering;

            ObserveProfilerContext();

            if (BenchmarkHooks.IsActive)
            {
                BenchmarkHooks.OnUpdate(__instance);
            }

            if (IsShowingSplash()) return;

            if (_settings.ForceFrameSkipOff)
            {
                if (_getFrameSkipMode != null && _setFrameSkipMode != null)
                {
                    if (_getFrameSkipMode() != _frameSkipOffInt)
                        _setFrameSkipMode(_frameSkipOffInt);
                }
                else if (_frameSkipModeField != null && _frameSkipOffValue != null)
                {
                    try
                    {
                        object cur = _frameSkipModeField.GetValue(null);
                        if (!Equals(cur, _frameSkipOffValue))
                            _frameSkipModeField.SetValue(null, _frameSkipOffValue);
                    }
                    catch
                    {
                    }
                }
            }

            // Refresh hardware mouse coordinates before DoUpdate runs so cursor stays responsive
            // on frames where DoUpdate returns early under FrameSkipMode.Off.
            if (_mouseRefreshReady && GetFrameSkipModeInt() == 0)
            {
                try
                {
                    if (_refreshMouseAction != null)
                    {
                        _refreshMouseAction();
                    }
                    else
                    {
                        object state = _mouseGetStateMethod.Invoke(null, null);
                        object old = _piMouseInfoField.GetValue(null);
                        object rawScale = _piRawMouseScaleField.GetValue(null);

                        int sx = (int)_mouseXProp.GetValue(state, null);
                        int sy = (int)_mouseYProp.GetValue(state, null);
                        float rx = (float)_vecXField.GetValue(rawScale);
                        float ry = (float)_vecYField.GetValue(rawScale);

                        _piMouseXField.SetValue(null, (int)(sx * rx));
                        _piMouseYField.SetValue(null, (int)(sy * ry));

                        object merged = _mouseStateCtor.Invoke(new[]
                        {
                            sx, sy,
                            _mouseScrollProp.GetValue(old, null),
                            _mouseLeftProp.GetValue(old, null),
                            _mouseMidProp.GetValue(old, null),
                            _mouseRightProp.GetValue(old, null),
                            _mouseXb1Prop.GetValue(old, null),
                            _mouseXb2Prop.GetValue(old, null)
                        });
                        _piMouseInfoField.SetValue(null, merged);
                        _piUpdateMainMouseMethod.Invoke(null, null);
                        _piCacheMouseForZoomMethod.Invoke(null, null);
                    }
                }
                catch
                {
                }
            }
        }

        private static IEnumerable<CodeInstruction> DoDrawTranspiler(IEnumerable<CodeInstruction> instructions, ILGenerator il)
        {
            var list = new List<CodeInstruction>(instructions);
            if (_lightTilesMethod == null) return list;

            // Find Lighting.LightTiles calls not near a `stsfld Main.renderCount` (the 2 renderNow forced passes).
            int perFrameIndex = -1;
            int perFrameCount = 0;
            for (int i = 0; i < list.Count; i++)
            {
                var ci = list[i];
                if (ci.opcode == OpCodes.Call && ci.operand is MethodInfo mi && mi == _lightTilesMethod)
                {
                    if (!NearRenderCountStore(list, i, 6))
                    {
                        perFrameIndex = i;
                        perFrameCount++;
                    }
                }
            }

            if (perFrameCount != 1 || perFrameIndex < 0)
            {
                StubLogger.Warn($"Lighting cadence transpiler skipped (found {perFrameCount} per-frame LightTiles calls).");
                return list;
            }

            MethodInfo shouldRun = typeof(TerrariaHooks).GetMethod(nameof(ShouldRunLightStage), BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo skipStage = typeof(TerrariaHooks).GetMethod(nameof(SkipLightStage), BindingFlags.Static | BindingFlags.NonPublic);

            Label callLight = il.DefineLabel();
            Label afterLight = il.DefineLabel();

            var original = list[perFrameIndex];
            original.labels.Add(callLight);

            var next = new CodeInstruction(OpCodes.Nop);
            next.labels.Add(afterLight);

            var replacement = new List<CodeInstruction>
            {
                new CodeInstruction(OpCodes.Call, shouldRun),
                new CodeInstruction(OpCodes.Brtrue_S, callLight),
                new CodeInstruction(OpCodes.Pop),
                new CodeInstruction(OpCodes.Call, skipStage),
                new CodeInstruction(OpCodes.Br_S, afterLight),
                original,
                next
            };

            list.RemoveAt(perFrameIndex);
            list.InsertRange(perFrameIndex, replacement);
            _lightingCadencePatched = true;
            StubLogger.Info("Lighting cadence transpiler patched Main.DoDraw per-frame Lighting.LightTiles call (15 Hz).");
            return list;
        }

        private static bool NearRenderCountStore(List<CodeInstruction> list, int at, int window)
        {
            int start = Math.Max(0, at - window);
            int end = Math.Min(list.Count - 1, at + window);
            for (int i = start; i <= end; i++)
            {
                if (list[i].opcode == OpCodes.Stsfld && list[i].operand is FieldInfo fi && fi == _renderCountField)
                    return true;
            }
            return false;
        }

        private static bool ShouldRunLightStage()
        {
            if (GetFrameSkipModeInt() != 0 || !IsUsingNewLighting()
                || GraphicsDeviceHooks.Recovery.IsRecovering
                || (RenderTargetPacerHooks.Installed && GraphicsDeviceHooks.Recovery.Stale))
                return true;

            long now = Stopwatch.GetTimestamp();
            if (_lightStarted)
                _lightCredit += (now - _lightLastStamp) * LightingStagesPerSecond / Stopwatch.Frequency;
            _lightStarted = true;
            _lightLastStamp = now;

            if (_lightCredit > LightingMaxCredit) _lightCredit = LightingMaxCredit;
            if (_lightCredit < 1.0 || (_tickRanThisFrame && _lightCredit < 2.0))
                return false;

            _lightCredit -= 1.0;
            return true;
        }

        private static void SkipLightStage()
        {
            if (_setRenderCount != null)
            {
                _setRenderCount(99);
            }
            else if (_renderCountField != null)
            {
                try { _renderCountField.SetValue(null, 99); } catch { }
            }
        }

        private static long PaceFrame()
        {
            if (_settings == null || _pacer == null || IsShowingSplash())
                return 0;

            long beforePace = Stopwatch.GetTimestamp();
            _pacer.Pace(_settings.GetEffectiveTargetFps());
            long afterPace = Stopwatch.GetTimestamp();
            long paceTicks = afterPace - beforePace;
            _accPaceTicks += paceTicks;
            _accPaceSamples++;
            return paceTicks;
        }

        // XNA can throw during presentation outside DoDraw. Observe, never suppress.
        private static void EndDrawFinalizer(Exception __exception)
        {
            if (__exception != null && _loggedExceptionCount++ < 10)
                StubLogger.Error("Exception inside EndDraw/presentation; " + FailureContext(), __exception);
        }

        private static void EndDrawPostfix()
        {
            try
            {
                _lastPostPresentPaceTicks += PaceFrame();
            }
            catch
            {
            }
        }

        private static void PreDraw()
        {
            GraphicsDeviceHooks.BeginFrame();
            long entryNow = Stopwatch.GetTimestamp();
            if (_lastDrawExitTimestamp != 0)
            {
                long betweenTicks = entryNow - _lastDrawExitTimestamp - _lastPostPresentPaceTicks;
                if (betweenTicks < 0) betweenTicks = 0;
                _accBetweenTicks += betweenTicks;
                _accBetweenSamples++;
            }
            _lastPostPresentPaceTicks = 0;

            bool inSplash = IsShowingSplash();
            if (!_endDrawPacingPatched && !inSplash)
            {
                PaceFrame();
            }

            _drawStartTimestamp = Stopwatch.GetTimestamp();
            ObserveProfilerContext();

            if (_settings == null || _interpolation == null) return;

            if (inSplash)
            {
                _lastSplashState = true;
                return;
            }

#if EXPERIMENTAL
            if (!_settings.VanillaBaseline)
            {
                TileDrawScratchHooks.Refresh(_harmony, _terrariaAssembly, _settings, _versionSupported,
                    _getLightingMode != null ? _getLightingMode() : -1, _interpolation.IsInGameMenu());
                NineSliceBatchHooks.Refresh(_harmony, _terrariaAssembly, _settings, _versionSupported,
                    _getLightingMode != null ? _getLightingMode() : -1, _interpolation.IsInGameMenu());
            }
#endif

            if (_lastSplashState)
            {
                _lastSplashState = false;
                StubLogger.Info("Splash finished — TerrariaHighFPS-style interpolation active.");
            }

            bool profilerEnabled = _settings.EnableProfiler;
            if (profilerEnabled != _lastProfilerEnabled)
            {
                _lastProfilerEnabled = profilerEnabled;
                if (profilerEnabled && _profilerAllowedAtLaunch)
                {
                    FrameProfilerHooks.EnsureInstalled(_harmony, _terrariaAssembly, _profiler, _settings);
                    _profiler?.Reset();
                    if (_profiler != null) _profiler.Enabled = true;
                    StubLogger.Info($"FrameProfiler enabled (logging every 3s to stub.log and '{FrameProfiler.DefaultCsvPath}').");
                }
                else
                {
                    if (_profiler != null)
                    {
                        _profiler.Enabled = false;
                        _profiler.Reset();
                    }
                    StubLogger.Info(profilerEnabled ? "FrameProfiler requires a game restart: enable it before launch to install hooks." : "FrameProfiler disabled.");
                }
            }

            ObserveProfilerContext();
            _profiler?.BeginFrame(_drawStartTimestamp);

            // Detect whether a logic tick ran since the last drawn frame via Main.GameUpdateCount.
            uint updateCount = ReadGameUpdateCount();
            uint tickDelta = _haveUpdateCount ? updateCount - _lastUpdateCount : 0u;
            bool tickRan = !_haveUpdateCount || tickDelta != 0u;
            bool continuous = _haveUpdateCount && tickDelta == 1u;
            _lastUpdateCount = updateCount;
            _haveUpdateCount = true;
            _tickRanThisFrame = tickDelta != 0u;
            _lastFrameTickDelta = tickDelta;

            int curMode = GetFrameSkipModeInt();
            if (curMode != _prevSkipMode)
            {
                _prevSkipMode = curMode;
                if (curMode == 0) _skipNextFrame = true;
            }

            bool inMenu = _interpolation.IsInGameMenu();
            if (inMenu != _lastMenuState)
            {
                _lastMenuState = inMenu;
                ActiveNpcCompactionHooks.Reset();
                ActivePlayerCompactionHooks.Reset();
                if (inMenu)
                {
                    _interpolation.Reset();
                    AsyncMinimapHooks.Reset();
                    AsyncLiquidPrepHooks.Reset();
                    ChunkGeometryHooks.InvalidateAll();
                }
                StubLogger.Info($"Menu state changed: gameMenu={inMenu} (targetFps={_settings.GetEffectiveTargetFps()}, lightingMode={ReadLightingMode()}).");
            }
            _settings.IsInGameMenu = inMenu;
            HudRefreshHooks.BeginFrame(_drawStartTimestamp);
            ObserveFeatures(inMenu, curMode);
            if (!_settings.VanillaBaseline)
            {
                _gcLatency.Update(inWorld: !inMenu, isFocused: _settings.IsGameFocused, inSplash: false);
                var rec = GraphicsDeviceHooks.Recovery;
                bool isRecovering = rec.Resetting || rec.Stale || rec.Rebuilding || rec.Validating;
                if (WorkerThreadBudgetHooks.Installed)
                {
                    WorkerThreadBudgetHooks.UpdateRenderThreadPriority(
                        isFocused: _settings.IsGameFocused,
                        inMenu: inMenu,
                        isRecovering: isRecovering);
                }
                if (!inMenu && AsyncMinimapHooks.Installed)
                {
                    AsyncMinimapHooks.DrainOnFrame();
                }
            }

            if (curMode != 0 || inMenu || _interpolation.IsGamePaused()) return;
            if (_skipNextFrame) { _skipNextFrame = false; return; }
            if (!_interpolationCoreBound) return;

            // Fraction of the way from the previous tick to the next one, in [0, 1].
            double accum = ReadUpdateTimeAccumulator();
            float t = _targetFrameTime > 0.0 ? (float)(accum / _targetFrameTime) : 0f;
            _profiler?.Begin(ProfilePass.Interp);
            try
            {
                bool skipDust = !tickRan && DustBatchCacheHooks.IsCacheValidForReplay;
                _interpolation.PreDraw(t, tickRan, continuous, _settings, skipDust);
            }
            finally
            {
                _profiler?.End(ProfilePass.Interp);
            }
        }

        private static Exception PostDrawFinalizer(Exception __exception)
        {
            ObserveProfilerContext();
            GraphicsDeviceHooks.EndFrame(__exception == null);
            if ((__exception != null || GraphicsDeviceHooks.AbortFrame) && _profiler != null && _profiler.Enabled) _profiler.RejectDraw();
            if (__exception != null && _loggedExceptionCount < 10)
            {
                _loggedExceptionCount++;
                StubLogger.Error("Exception inside DoDraw; " + FailureContext(), __exception);
            }

            _profiler?.Begin(ProfilePass.Interp);
            try
            {
                _interpolation?.PostDraw();
            }
            catch
            {
            }
            finally
            {
                _profiler?.End(ProfilePass.Interp);
            }

            long now = Stopwatch.GetTimestamp();
            if (_drawStartTimestamp != 0)
            {
                long drawTicks = now - _drawStartTimestamp;
                _accDrawTicks += drawTicks;
                _accDrawSamples++;
                _profiler?.RecordFrameDraw(drawTicks);
                if (BenchmarkHooks.IsActive)
                {
                    BenchmarkHooks.OnFrameEnd(now, drawTicks, _lastFrameTickDelta, _settings != null && _settings.IsGameFocused);
                }
                _drawStartTimestamp = 0;
            }

            _renderFrameCount++;
            UpdateTelemetry();
            _lastDrawExitTimestamp = Stopwatch.GetTimestamp();
            return __exception;
        }

        internal static Func<T> BuildStaticFieldGetter<T>(FieldInfo field)
        {
            try
            {
                var dm = new DynamicMethod("GetStatic_" + field.Name, typeof(T), Type.EmptyTypes, field.DeclaringType.Module, true);
                var il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldsfld, field);
                il.Emit(OpCodes.Ret);
                return (Func<T>)dm.CreateDelegate(typeof(Func<T>));
            }
            catch (Exception ex)
            {
                StubLogger.Warn($"Falling back to reflection for static field '{field.Name}': {ex.Message}");
                return null;
            }
        }

        internal static Action<T> BuildStaticFieldSetter<T>(FieldInfo field)
        {
            try
            {
                var dm = new DynamicMethod("SetStatic_" + field.Name, typeof(void), new[] { typeof(T) }, field.DeclaringType.Module, true);
                var il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Stsfld, field);
                il.Emit(OpCodes.Ret);
                return (Action<T>)dm.CreateDelegate(typeof(Action<T>));
            }
            catch (Exception ex)
            {
                StubLogger.Warn($"Falling back to reflection for static field setter '{field.Name}': {ex.Message}");
                return null;
            }
        }

        private static Func<object, T> BuildInstanceMethodGetter<T>(MethodInfo getter)
        {
            try
            {
                var dm = new DynamicMethod("GetInst_" + getter.Name, typeof(T), new[] { typeof(object) }, getter.DeclaringType.Module, true);
                var il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, getter.DeclaringType);
                il.Emit(getter.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, getter);
                il.Emit(OpCodes.Ret);
                return (Func<object, T>)dm.CreateDelegate(typeof(Func<object, T>));
            }
            catch (Exception ex)
            {
                StubLogger.Warn($"Falling back to reflection for instance getter '{getter.Name}': {ex.Message}");
                return null;
            }
        }

        private static Func<T> BuildStaticMethodGetter<T>(MethodInfo getter)
        {
            try
            {
                var dm = new DynamicMethod("GetStatic_" + getter.Name, typeof(T), Type.EmptyTypes, getter.DeclaringType.Module, true);
                var il = dm.GetILGenerator();
                il.Emit(OpCodes.Call, getter);
                il.Emit(OpCodes.Ret);
                return (Func<T>)dm.CreateDelegate(typeof(Func<T>));
            }
            catch (Exception ex)
            {
                StubLogger.Warn($"Falling back to reflection for static getter '{getter.Name}': {ex.Message}");
                return null;
            }
        }

        private static uint ReadGameUpdateCount() => TryReadGameUpdateCount(out uint count) ? count : 0u;

        private static bool TryReadGameUpdateCount(out uint count)
        {
            try
            {
                if (_getGameUpdateCount != null) { count = _getGameUpdateCount(); return true; }
                if (_gameUpdateCountProp != null) { count = (uint)_gameUpdateCountProp.GetValue(null, null); return true; }
                if (_gameUpdateCountField != null) { count = (uint)_gameUpdateCountField.GetValue(null); return true; }
            }
            catch
            {
            }
            count = 0;
            return false;
        }

        private static double ReadUpdateTimeAccumulator()
        {
            try
            {
                if (_getUpdateTimeAccumulator != null) return _getUpdateTimeAccumulator();
                if (_updateTimeAccumulatorField != null) return (double)_updateTimeAccumulatorField.GetValue(null);
            }
            catch
            {
            }
            return 0.0;
        }

        private static int GetFrameSkipModeInt()
        {
            try
            {
                if (_getFrameSkipMode != null) return _getFrameSkipMode();
                if (_frameSkipModeField != null) return Convert.ToInt32(_frameSkipModeField.GetValue(null));
            }
            catch
            {
            }
            return 0;
        }

        private static bool IsShowingSplash()
        {
            try
            {
                if (_getShowSplash != null) return _getShowSplash();
                if (_showSplashField != null) return (bool)_showSplashField.GetValue(null);
            }
            catch
            {
            }
            return false;
        }

        private static bool IsUsingNewLighting()
        {
            try
            {
                if (_getUsingNewLighting != null) return _getUsingNewLighting();
                if (_usingNewLightingProp != null) return (bool)_usingNewLightingProp.GetValue(null, null);
            }
            catch
            {
            }
            return false;
        }

        private static string _rtState, _gpuState, _interpState, _profilerState;
        private static int _observedLighting = -1, _observedSkip = -1, _observedSlices = -1;
        private static bool _featureProbeFailed, _scratchActive, _nineSliceActive;

        // Compare constants and primitive values only. Format a summary on transitions,
        // never on steady-state frames. Installation alone does not imply active use.
        private static void ObserveFeatures(bool menu, int skip)
        {
            if (_featureProbeFailed) return;
            try
            {
                int lighting = _getLightingMode != null ? _getLightingMode() : -1;
                var recovery = GraphicsDeviceHooks.Recovery;
                bool recovering = _settings.EnableRtStagger && RenderTargetPacerHooks.Installed &&
                    (GraphicsDeviceHooks.Suspended || recovery.Stale || recovery.Rebuilding || recovery.Validating);
                string rt = !_settings.EnableRtStagger ? "Disabled" : _settings.VanillaBaseline ? "Baseline" :
                    !RenderTargetPacerHooks.Installed ? "Unavailable (check startup/restart)" : recovery.Disabled ? "Degraded (vanilla)" :
                    GraphicsDeviceHooks.Suspended ? "Suspended" : recovering ? "Recovering" :
                    menu ? "Idle (menu)" : "Active";
                int slices = rt == "Active" && RenderTargetPacerHooks.IsSlicingSupported && _settings.RtSliceCount >= 2 ? _settings.RtSliceCount : 0;
                string gpu = !_settings.EnableGpuLighting ? "Disabled" : _settings.VanillaBaseline ? "Baseline" :
                    !GpuLightingHooks.Installed ? "Unavailable (check startup/restart)" : menu ? "Idle (menu)" :
                    recovering ? "Suspended (recovery)" : !RenderTargetPacerHooks.Installed || !_settings.EnableRtStagger || recovery.Disabled ?
                    "Idle (RT Stagger inactive)" : GpuLightingHooks.RuntimeState;
                string interp = !_settings.EnableInterpolation ? "Disabled" : !_interpolationCoreBound || !_interpolation.IsBound ? "Unavailable" :
                    menu || skip != 0 ? "Idle" : "Active";
                string profiler = !_settings.EnableProfiler ? "Disabled" : !_profilerAllowedAtLaunch ? "Restart required" :
                    !_profiler.Enabled ? "Inactive" : FrameProfilerHooks.PatchedCount == 0 ? "Degraded" : "Active";
#if EXPERIMENTAL
                bool scratch = TileDrawScratchHooks.Active, nineSlice = NineSliceBatchHooks.Active;
#else
                const bool scratch = false, nineSlice = false;
#endif
                if (_scratchActive == scratch && _nineSliceActive == nineSlice && _rtState == rt && _gpuState == gpu && _interpState == interp && _profilerState == profiler &&
                    _observedLighting == lighting && _observedSkip == skip && _observedSlices == slices) return;
                _scratchActive = scratch;
                _nineSliceActive = nineSlice;
                _rtState = rt;
                _gpuState = gpu;
                _interpState = interp;
                _profilerState = profiler;
                _observedLighting = lighting;
                _observedSkip = skip;
                _observedSlices = slices;
                StubLogger.Info($"Features: RT Stagger={rt} scheduledSlices={slices} GPU lighting={gpu} interpolation={interp} profiler={profiler} " +
                    $"tileScratch={scratch} nineSliceBatch={nineSlice} lighting={ReadLightingMode()} frameSkip={skip} cadenceEligible={_lightingCadencePatched && skip == 0 && IsUsingNewLighting()} VSyncOverrideApplied={VSyncHooks.Applied}");
            }
            catch (Exception ex)
            {
                _featureProbeFailed = true;
                StubLogger.Warn("Feature diagnostics unavailable: " + ex.Message);
            }
        }

        internal static string FailureContext()
        {
            try
            {
                return $"{GraphicsDeviceHooks.Context()} menu={_settings.IsInGameMenu} lighting={ReadLightingMode()} frameSkip={GetFrameSkipModeInt()} " +
                    $"EnableRtStagger={_settings.EnableRtStagger} EnableGpuLighting={_settings.EnableGpuLighting} lastObservedRT={_rtState} " +
                    $"lastObservedGpu={_gpuState} interpolation={_interpState} profiler={_profilerState} status={_settings.HookStatus}";
            }
            catch { return "rendering context unavailable"; }
        }

        private static string ReadLightingMode()
        {
            if (_lightingModeProp == null) return "?";
            try { return _lightingModeProp.GetValue(null, null)?.ToString() ?? "null"; } catch { return "?"; }
        }

        private static void ObserveProfilerContext()
        {
            if (_profiler == null || !_profiler.Enabled || _settings == null) return;
            if (_profilerContextFailed)
            {
                _profiler.RejectContext();
                return;
            }
            try
            {
                if (_getLightingMode == null || _isActiveProp == null)
                    throw new InvalidOperationException("Focus or lighting mode getter unavailable.");
                _profiler.ObserveContext(_settings.IsGameFocused, _interpolation.IsInGameMenu(),
                    IsShowingSplash(), _getLightingMode(), Stopwatch.GetTimestamp()
#if EXPERIMENTAL
                    , TileDrawScratchHooks.Active, NineSliceBatchHooks.Active
#endif
                    );
            }
            catch (Exception ex)
            {
                _profiler.RejectContext();
                if (!_profilerContextFailed)
                {
                    _profilerContextFailed = true;
                    _settings.HookStatus = "Active (degraded: profiler context unavailable)";
                    StubLogger.Warn("FrameProfiler capture context degraded: " + ex.Message);
                }
            }
        }

        private static void ObserveTelemetryContext()
        {
            try { _telemetryTicks.ObserveContext(_interpolation == null || _interpolation.IsInGameMenu(), IsShowingSplash()); }
            catch { _telemetryTicks.Reset(); }
        }

        internal static void ResetProfilerForBenchmark()
        {
            long now = Stopwatch.GetTimestamp();
            _profiler?.Reset();
            _accDrawTicks = _accBetweenTicks = _accPaceTicks = 0;
            _accDrawSamples = _accBetweenSamples = _accPaceSamples = 0;
            _renderFrameCount = 0;
            _telemetryWindowStart = now;
            _lastPeriodicDiagTimestamp = now;
        }

        internal static void FlushProfilerForBenchmark()
        {
            if (_profiler == null || !_profiler.Enabled) return;
            try
            {
                string lightingMode = ReadLightingMode();
                FrameProfilerReport report = _profiler.BuildReportAndReset(
                    _settings != null ? _settings.CurrentRenderFps : 0.0,
                    _settings != null ? _settings.CurrentUpdateTps : 0.0,
                    _settings != null && _settings.IsInGameMenu,
                    lightingMode);
                if (report.Exclusion != ProfileExclusion.None)
                {
                    StubLogger.Info($"Prof.Skip: reasons={report.Exclusion} frames={report.FrameCount}");
                }
                else if (report.FrameCount > 0)
                {
                    StubLogger.Info(report.SummaryLine);
                    StubLogger.Info(report.PassesLine);
                    StubLogger.Info(report.RenderTargetsLine);
                    StubLogger.Info(report.RenderDetailsLine);
                    if (!string.IsNullOrEmpty(report.SlowFramesLines)) StubLogger.Info(report.SlowFramesLines);
                    _profilerCsv?.WriteRow(report.CsvRow);
                    _profilerSlowCsv?.WriteRow(report.SlowCsvRows);
                }
            }
            catch
            {
            }
        }

        private static void UpdateTelemetry()
        {
            long now = Stopwatch.GetTimestamp();
            double elapsed = (now - _telemetryWindowStart) / (double)Stopwatch.Frequency;
            if (elapsed < 0.25) return;

            ObserveTelemetryContext();
            bool counterAvailable = TryReadGameUpdateCount(out uint curUpdateCount);

            _settings.CurrentRenderFps = _renderFrameCount / elapsed;
            _settings.CurrentUpdateTps = _telemetryTicks.Sample(counterAvailable, curUpdateCount, elapsed);

            if (_lastPeriodicDiagTimestamp == 0 || (now - _lastPeriodicDiagTimestamp) / (double)Stopwatch.Frequency >= 3.0)
            {
                HudRefreshHooks.Report(now);
                _lastPeriodicDiagTimestamp = now;
                double ticksToMs = 1000.0 / Stopwatch.Frequency;
                double drwMs = _accDrawSamples > 0 ? (_accDrawTicks * ticksToMs / _accDrawSamples) : 0;
                double btwMs = _accBetweenSamples > 0 ? (_accBetweenTicks * ticksToMs / _accBetweenSamples) : 0;
                double paceMs = _accPaceSamples > 0 ? (_accPaceTicks * ticksToMs / _accPaceSamples) : 0;

                string lightingMode = ReadLightingMode();
                StubLogger.Info(
                    $"Diag: fps={_settings.CurrentRenderFps:F1}, tps={_settings.CurrentUpdateTps:F1}, " +
                    $"menu={_settings.IsInGameMenu}, splash={IsShowingSplash()}, frameSkip={GetFrameSkipModeInt()}, " +
                    $"lighting={lightingMode}, drw={drwMs:F2}ms, btw={btwMs:F2}ms, pace={paceMs:F2}ms, " +
                    $"isActive={_settings.IsGameFocused}, target={_settings.GetEffectiveTargetFps()}");

                if (_profiler != null && _profiler.Enabled)
                {
                    FrameProfilerReport report = _profiler.BuildReportAndReset(
                        _settings.CurrentRenderFps,
                        _settings.CurrentUpdateTps,
                        _settings.IsInGameMenu,
                        lightingMode);
                    if (report.Exclusion != ProfileExclusion.None)
                        StubLogger.Info($"Prof.Skip: reasons={report.Exclusion} frames={report.FrameCount}");
                    else if (report.FrameCount > 0)
                    {
                        StubLogger.Info(report.SummaryLine);
                        StubLogger.Info(report.PassesLine);
                        StubLogger.Info(report.RenderTargetsLine);
                        StubLogger.Info(report.RenderDetailsLine);
                        if (!string.IsNullOrEmpty(report.SlowFramesLines)) StubLogger.Info(report.SlowFramesLines);
                        _profilerCsv?.WriteRow(report.CsvRow);
                        _profilerSlowCsv?.WriteRow(report.SlowCsvRows);
#if EXPERIMENTAL
                        TileDrawScratchHooks.LogStatistics();
                        NineSliceBatchHooks.LogStatistics();
#endif
                    }
                }

                _accDrawTicks = _accBetweenTicks = _accPaceTicks = 0;
                _accDrawSamples = _accBetweenSamples = _accPaceSamples = 0;
            }

            _renderFrameCount = 0;
            _telemetryWindowStart = now;
        }
    }
}
