using System;
using System.Reflection;
using System.Reflection.Emit;

#nullable disable

namespace TerrariaFpsStub
{
    /// <summary>
    /// High-FPS entity interpolation engine modeled after Yukurotei/TerrariaHighFPS.
    /// - Samples true tick positions/rotations/gfxOffY once per logic tick (using Main.GameUpdateCount).
    /// - Interpolates Player (including weapon swing), NPC, Projectile, WorldItem, Gore, and Dust
    ///   using Main.UpdateTimeAccumulator / Main.TARGET_FRAME_TIME.
    /// - Never mutates Main.screenPosition.
    /// - Guarded PostDraw restore: only restores fields that still equal what PreDraw wrote, so
    ///   draw-side teleports (pylons, Potion of Return, respawn button) are never reverted.
    /// </summary>
    internal sealed class InterpolationEngine
    {
        private const float TeleportThresholdSq = 300f * 300f;
        private const float TwoPi = 2f * (float)Math.PI;

        private delegate bool GetStaticBoolDelegate();
        private delegate Array GetStaticArrayDelegate();
        private delegate void ReadFullDelegate(
            object obj, out bool active, out float px, out float py, out float vx, out float vy, out float rot, out float offY);
        private delegate void WriteFullDelegate(object obj, float px, float py, float rot, float offY);
        private delegate void ReadSwingDelegate(object player, out int itemType, out int direction, out float lx, out float ly, out float rot);
        private delegate void WriteSwingDelegate(object player, float lx, float ly, float rot);
        private delegate void ReadStaticVector2Delegate(out float x, out float y);
        private delegate void WriteStaticVector2Delegate(float x, float y);
        private delegate float GetStaticFloatDelegate();
        private delegate void ReadPlayerStateDelegate(object player, out int mountActive, out int mountType, out int height);

        private sealed class EntityPool
        {
            public readonly string Name;
            public readonly FieldInfo ArrayField;
            public readonly GetStaticArrayDelegate GetArray;
            public readonly ReadFullDelegate Read;
            public readonly WriteFullDelegate Write;
            public readonly bool HasRotation;
            public readonly bool HasGfxOffY;
            public readonly bool TrackTeleport;

            private readonly ReadPlayerStateDelegate _readPlayerState;
            private float[] _prevX = Array.Empty<float>();
            private float[] _prevY = Array.Empty<float>();
            private float[] _curX = Array.Empty<float>();
            private float[] _curY = Array.Empty<float>();
            private float[] _prevRot = Array.Empty<float>();
            private float[] _curRot = Array.Empty<float>();
            private float[] _prevOff = Array.Empty<float>();
            private float[] _curOff = Array.Empty<float>();
            private bool[] _seen = Array.Empty<bool>();
            private int[] _prevMountActive = Array.Empty<int>();
            private int[] _prevMountType = Array.Empty<int>();
            private int[] _prevHeight = Array.Empty<int>();
            private bool[] _stateChanged = Array.Empty<bool>();

            private float[] _prevFrameX = Array.Empty<float>();
            private float[] _prevFrameY = Array.Empty<float>();
            private float[] _origX = Array.Empty<float>();
            private float[] _origY = Array.Empty<float>();
            private float[] _origRot = Array.Empty<float>();
            private float[] _origOff = Array.Empty<float>();
            private float[] _drawnX = Array.Empty<float>();
            private float[] _drawnY = Array.Empty<float>();
            private float[] _drawnRot = Array.Empty<float>();
            private float[] _drawnOff = Array.Empty<float>();
            private bool[] _touched = Array.Empty<bool>();
            private int[] _activeIndices = Array.Empty<int>();
            private int[] _touchedIndices = Array.Empty<int>();
            private int _activeCount;
            private int _lastArrayLen;
            private bool _hasActiveSnapshot;

            private Array _lastArrayRef;
            public int TouchedCount;
            public bool DisabledDueToError;

            public bool TracksPlayerState => _readPlayerState != null;

            public EntityPool(
                string name,
                FieldInfo arrayField,
                GetStaticArrayDelegate getArray,
                ReadFullDelegate read,
                WriteFullDelegate write,
                bool hasRotation,
                bool hasGfxOffY,
                bool trackTeleport,
                ReadPlayerStateDelegate readPlayerState = null)
            {
                Name = name;
                ArrayField = arrayField;
                GetArray = getArray;
                Read = read;
                Write = write;
                HasRotation = hasRotation;
                HasGfxOffY = hasGfxOffY;
                TrackTeleport = trackTeleport;
                _readPlayerState = readPlayerState;
            }

            private void EnsureCapacity(int len)
            {
                if (_seen.Length >= len) return;
                _prevX = new float[len];
                _prevY = new float[len];
                _curX = new float[len];
                _curY = new float[len];
                _prevRot = new float[len];
                _curRot = new float[len];
                _prevOff = new float[len];
                _curOff = new float[len];
                _seen = new bool[len];
                _prevMountActive = new int[len];
                _prevMountType = new int[len];
                _prevHeight = new int[len];
                _stateChanged = new bool[len];

                _prevFrameX = new float[len];
                _prevFrameY = new float[len];
                _origX = new float[len];
                _origY = new float[len];
                _origRot = new float[len];
                _origOff = new float[len];
                _drawnX = new float[len];
                _drawnY = new float[len];
                _drawnRot = new float[len];
                _drawnOff = new float[len];
                _touched = new bool[len];
                _activeIndices = new int[len];
                _touchedIndices = new int[len];
                _activeCount = 0;
                _hasActiveSnapshot = false;
            }

            public void Apply(float t, bool tickRan, bool continuous, bool useMotionSmoothing)
            {
                if (DisabledDueToError) return;
                try
                {
                    TouchedCount = 0;
                    var arr = GetArray != null ? GetArray() : ArrayField.GetValue(null) as Array;
                    if (arr == null) return;

                    int len = arr.Length;
                    EnsureCapacity(len);
                    bool useCompacted = !tickRan && _hasActiveSnapshot && ReferenceEquals(arr, _lastArrayRef) && len == _lastArrayLen;
                    _lastArrayRef = arr;
                    _lastArrayLen = len;
                    object[] fastArr = arr as object[];

                    if (!useCompacted)
                    {
                        _activeCount = 0;
                    }

                    int iterCount = useCompacted ? _activeCount : len;
                    for (int k = 0; k < iterCount; k++)
                    {
                        int i = useCompacted ? _activeIndices[k] : k;
                        _touched[i] = false;
                        _stateChanged[i] = false;
                        object item = fastArr != null ? fastArr[i] : arr.GetValue(i);
                        if (item == null)
                        {
                            _seen[i] = false;
                            continue;
                        }

                        Read(item, out bool active, out float cx, out float cy, out float vx, out float vy, out float rot, out float offY);
                        if (!active)
                        {
                            _seen[i] = false;
                            continue;
                        }

                        if (!useCompacted)
                        {
                            _activeIndices[_activeCount++] = i;
                        }

                        bool teleported = false;
                        if (TrackTeleport)
                        {
                            float pfx = _prevFrameX[i];
                            float pfy = _prevFrameY[i];
                            if (pfx != 0f || pfy != 0f)
                            {
                                float dx = cx - pfx;
                                float dy = cy - pfy;
                                if (dx * dx + dy * dy > TeleportThresholdSq)
                                    teleported = true;
                            }
                            _prevFrameX[i] = cx;
                            _prevFrameY[i] = cy;
                        }

                        bool stateChanged = false;
                        if (tickRan)
                        {
                            if (_readPlayerState != null)
                            {
                                _readPlayerState(item, out int mountActive, out int mountType, out int height);
                                if (_seen[i] &&
                                    (_prevMountActive[i] != mountActive ||
                                     _prevMountType[i] != mountType ||
                                     _prevHeight[i] != height))
                                {
                                    stateChanged = true;
                                }
                                _prevMountActive[i] = mountActive;
                                _prevMountType[i] = mountType;
                                _prevHeight[i] = height;
                            }

                            bool carry = continuous && !teleported && !stateChanged && _seen[i];
                            _prevX[i] = carry ? _curX[i] : cx;
                            _prevY[i] = carry ? _curY[i] : cy;
                            _curX[i] = cx;
                            _curY[i] = cy;

                            if (HasRotation)
                            {
                                _prevRot[i] = carry ? _curRot[i] : rot;
                                _curRot[i] = rot;
                            }
                            if (HasGfxOffY)
                            {
                                _prevOff[i] = carry ? _curOff[i] : offY;
                                _curOff[i] = offY;
                            }
                            _seen[i] = true;
                        }
                        _stateChanged[i] = stateChanged;

                        _origX[i] = cx;
                        _origY[i] = cy;
                        _origRot[i] = rot;
                        _origOff[i] = offY;

                        float dxPos = cx, dyPos = cy;
                        float dRot = rot;
                        float dOff = offY;

                        if (useMotionSmoothing)
                        {
                            if (_seen[i])
                            {
                                float jx = _curX[i] - _prevX[i];
                                float jy = _curY[i] - _prevY[i];
                                bool jumped = jx * jx + jy * jy > TeleportThresholdSq;
                                if (!jumped)
                                {
                                    dxPos = _prevX[i] + jx * t;
                                    dyPos = _prevY[i] + jy * t;
                                    if (HasRotation)
                                        dRot = _prevRot[i] + WrapAngle(_curRot[i] - _prevRot[i]) * t;
                                    if (HasGfxOffY)
                                        dOff = _prevOff[i] + (_curOff[i] - _prevOff[i]) * t;
                                }
                                else
                                {
                                    dxPos = _curX[i];
                                    dyPos = _curY[i];
                                    if (HasRotation) dRot = _curRot[i];
                                    if (HasGfxOffY) dOff = _curOff[i];
                                }
                            }
                        }
                        else if (!teleported)
                        {
                            float back = t - 1f;
                            dxPos = cx + vx * back;
                            dyPos = cy + vy * back;
                        }

                        _drawnX[i] = dxPos;
                        _drawnY[i] = dyPos;
                        _drawnRot[i] = dRot;
                        _drawnOff[i] = dOff;

                        Write(item, dxPos, dyPos, dRot, dOff);
                        _touched[i] = true;
                        _touchedIndices[TouchedCount++] = i;
                    }

                    if (!useCompacted)
                    {
                        _hasActiveSnapshot = true;
                    }
                }
                catch (Exception ex)
                {
                    DisabledDueToError = true;
                    StubLogger.Error($"EntityPool '{Name}' disabled after Apply error", ex);
                }
            }

            public bool WasStateChanged(int index)
            {
                if (DisabledDueToError) return false;
                return index >= 0 && index < _stateChanged.Length && _stateChanged[index];
            }

            public void Reset()
            {
                Array.Clear(_seen, 0, _seen.Length);
                Array.Clear(_prevX, 0, _prevX.Length);
                Array.Clear(_prevY, 0, _prevY.Length);
                Array.Clear(_curX, 0, _curX.Length);
                Array.Clear(_curY, 0, _curY.Length);
                Array.Clear(_prevRot, 0, _prevRot.Length);
                Array.Clear(_curRot, 0, _curRot.Length);
                Array.Clear(_prevOff, 0, _prevOff.Length);
                Array.Clear(_curOff, 0, _curOff.Length);
                Array.Clear(_prevFrameX, 0, _prevFrameX.Length);
                Array.Clear(_prevFrameY, 0, _prevFrameY.Length);
                Array.Clear(_prevMountActive, 0, _prevMountActive.Length);
                Array.Clear(_prevMountType, 0, _prevMountType.Length);
                Array.Clear(_prevHeight, 0, _prevHeight.Length);
                Array.Clear(_stateChanged, 0, _stateChanged.Length);
                Array.Clear(_touched, 0, _touched.Length);
                _activeCount = 0;
                _lastArrayLen = 0;
                _hasActiveSnapshot = false;
                _lastArrayRef = null;
                TouchedCount = 0;
            }

            public void Restore()
            {
                if (TouchedCount == 0) return;
                try
                {
                    var arr = _lastArrayRef;
                    if (arr == null) return;
                    object[] fastArr = arr as object[];

                    int len = Math.Min(arr.Length, _touched.Length);
                    for (int k = 0; k < TouchedCount; k++)
                    {
                        int i = _touchedIndices[k];
                        if (i < 0 || i >= len || !_touched[i]) continue;
                        _touched[i] = false;

                        object item = fastArr != null ? fastArr[i] : arr.GetValue(i);
                        if (item == null) continue;

                        Read(item, out _, out float curX, out float curY, out _, out _, out float curRot, out float curOff);

                        // Only restore if game code did not modify this slot during DoDraw.
                        float restoreX = curX, restoreY = curY, restoreRot = curRot, restoreOff = curOff;
                        if (curX == _drawnX[i] && curY == _drawnY[i])
                        {
                            restoreX = _origX[i];
                            restoreY = _origY[i];
                            if (TrackTeleport)
                            {
                                _prevFrameX[i] = restoreX;
                                _prevFrameY[i] = restoreY;
                            }
                        }
                        else
                        {
                            if (TrackTeleport)
                            {
                                _prevFrameX[i] = curX;
                                _prevFrameY[i] = curY;
                            }
                            _seen[i] = false;
                        }

                        if (HasRotation && curRot == _drawnRot[i])
                            restoreRot = _origRot[i];
                        if (HasGfxOffY && curOff == _drawnOff[i])
                            restoreOff = _origOff[i];

                        Write(item, restoreX, restoreY, restoreRot, restoreOff);
                    }
                }
                catch (Exception ex)
                {
                    DisabledDueToError = true;
                    StubLogger.Error($"EntityPool '{Name}' disabled after Restore error", ex);
                }
                finally
                {
                    TouchedCount = 0;
                }
            }
        }

        private sealed class PlayerSwingTracker
        {
            private readonly EntityPool _playerPool;
            private readonly FieldInfo _playerArrayField;
            private readonly GetStaticArrayDelegate _getArray;
            private readonly ReadSwingDelegate _readSwing;
            private readonly WriteSwingDelegate _writeSwing;
            private readonly ReadFullDelegate _readActive;

            private float[] _prevX = Array.Empty<float>();
            private float[] _prevY = Array.Empty<float>();
            private float[] _curX = Array.Empty<float>();
            private float[] _curY = Array.Empty<float>();
            private float[] _prevRot = Array.Empty<float>();
            private float[] _curRot = Array.Empty<float>();
            private bool[] _seen = Array.Empty<bool>();
            private int[] _itemTypes = Array.Empty<int>();
            private int[] _directions = Array.Empty<int>();
            private object[] _owners = Array.Empty<object>();

            private float[] _origX = Array.Empty<float>();
            private float[] _origY = Array.Empty<float>();
            private float[] _origRot = Array.Empty<float>();
            private float[] _drawnX = Array.Empty<float>();
            private float[] _drawnY = Array.Empty<float>();
            private float[] _drawnRot = Array.Empty<float>();
            private bool[] _touched = Array.Empty<bool>();
            private Array _lastArrayRef;
            private int _touchedCount;
            private bool _disabled;

            public PlayerSwingTracker(EntityPool playerPool, FieldInfo playerArrayField, GetStaticArrayDelegate getArray, ReadFullDelegate readActive, ReadSwingDelegate readSwing, WriteSwingDelegate writeSwing)
            {
                _playerPool = playerPool;
                _playerArrayField = playerArrayField;
                _getArray = getArray;
                _readActive = readActive;
                _readSwing = readSwing;
                _writeSwing = writeSwing;
            }

            private void EnsureCapacity(int len)
            {
                if (_seen.Length >= len) return;
                _prevX = new float[len]; _prevY = new float[len];
                _curX = new float[len]; _curY = new float[len];
                _prevRot = new float[len]; _curRot = new float[len];
                _seen = new bool[len];
                _itemTypes = new int[len]; _directions = new int[len];
                _owners = new object[len];
                _origX = new float[len]; _origY = new float[len]; _origRot = new float[len];
                _drawnX = new float[len]; _drawnY = new float[len]; _drawnRot = new float[len];
                _touched = new bool[len];
            }

            public void Apply(float t, bool tickRan, bool continuous, bool useMotionSmoothing)
            {
                if (_disabled) return;
                try
                {
                    _touchedCount = 0;
                    var arr = _getArray != null ? _getArray() : _playerArrayField.GetValue(null) as Array;
                    if (arr == null) return;
                    int len = arr.Length;
                    EnsureCapacity(len);
                    _lastArrayRef = arr;
                    object[] fastArr = arr as object[];

                    for (int i = 0; i < len; i++)
                    {
                        _touched[i] = false;
                        object p = fastArr != null ? fastArr[i] : arr.GetValue(i);
                        if (p == null) { _seen[i] = false; _owners[i] = null; continue; }
                        if (!ReferenceEquals(p, _owners[i])) _seen[i] = false;
                        _owners[i] = p;

                        _readActive(p, out bool active, out _, out _, out _, out _, out _, out _);
                        if (!active) { _seen[i] = false; continue; }

                        _readSwing(p, out int itemType, out int direction, out float lx, out float ly, out float rot);
                        if (itemType <= 0 || itemType != _itemTypes[i] || direction != _directions[i]) _seen[i] = false;
                        _itemTypes[i] = itemType;
                        _directions[i] = direction;

                        if (tickRan)
                        {
                            // Hold-style items and the first/last swing ticks use
                            // the same tick history as the body, even at anim=0/1.
                            bool stateChanged = _playerPool != null && _playerPool.WasStateChanged(i);
                            bool carry = continuous && !stateChanged && _seen[i];
                            _prevX[i] = carry ? _curX[i] : lx;
                            _prevY[i] = carry ? _curY[i] : ly;
                            _curX[i] = lx;
                            _curY[i] = ly;
                            _prevRot[i] = carry ? _curRot[i] : rot;
                            _curRot[i] = rot;
                            _seen[i] = itemType > 0;
                        }

                        if (!useMotionSmoothing || !_seen[i]) continue;

                        _origX[i] = lx;
                        _origY[i] = ly;
                        _origRot[i] = rot;

                        float dx = _curX[i] - _prevX[i];
                        float dy = _curY[i] - _prevY[i];
                        float drawLx = _curX[i], drawLy = _curY[i], drawRot = _curRot[i];
                        if (dx * dx + dy * dy <= TeleportThresholdSq)
                        {
                            drawLx = _prevX[i] + dx * t;
                            drawLy = _prevY[i] + dy * t;
                            drawRot = _prevRot[i] + WrapAngle(_curRot[i] - _prevRot[i]) * t;
                        }

                        _drawnX[i] = drawLx;
                        _drawnY[i] = drawLy;
                        _drawnRot[i] = drawRot;
                        _writeSwing(p, drawLx, drawLy, drawRot);
                        _touched[i] = true;
                        _touchedCount++;
                    }
                }
                catch (Exception ex)
                {
                    _disabled = true;
                    StubLogger.Error("PlayerSwingTracker disabled after Apply error", ex);
                }
            }

            public void Reset()
            {
                Array.Clear(_seen, 0, _seen.Length);
                Array.Clear(_prevX, 0, _prevX.Length);
                Array.Clear(_prevY, 0, _prevY.Length);
                Array.Clear(_curX, 0, _curX.Length);
                Array.Clear(_curY, 0, _curY.Length);
                Array.Clear(_prevRot, 0, _prevRot.Length);
                Array.Clear(_curRot, 0, _curRot.Length);
                Array.Clear(_itemTypes, 0, _itemTypes.Length);
                Array.Clear(_directions, 0, _directions.Length);
                Array.Clear(_owners, 0, _owners.Length);
                Array.Clear(_touched, 0, _touched.Length);
                _lastArrayRef = null;
                _touchedCount = 0;
            }

            public void Restore()
            {
                if (_touchedCount == 0) return;
                try
                {
                    var arr = _lastArrayRef;
                    if (arr == null) return;
                    object[] fastArr = arr as object[];
                    int len = Math.Min(arr.Length, _touched.Length);
                    for (int i = 0; i < len; i++)
                    {
                        if (!_touched[i]) continue;
                        _touched[i] = false;
                        object p = fastArr != null ? fastArr[i] : arr.GetValue(i);
                        if (p == null) continue;
                        _readSwing(p, out int itemType, out int direction, out float lx, out float ly, out float rot);
                        if (!ReferenceEquals(p, _owners[i]) || itemType != _itemTypes[i] || direction != _directions[i])
                        {
                            _seen[i] = false;
                            continue;
                        }
                        if (lx != _drawnX[i] || ly != _drawnY[i] || rot != _drawnRot[i]) _seen[i] = false;

                        float rx = (lx == _drawnX[i] && ly == _drawnY[i]) ? _origX[i] : lx;
                        float ry = (lx == _drawnX[i] && ly == _drawnY[i]) ? _origY[i] : ly;
                        float rRot = (rot == _drawnRot[i]) ? _origRot[i] : rot;
                        _writeSwing(p, rx, ry, rRot);
                    }
                }
                catch (Exception ex)
                {
                    _disabled = true;
                    StubLogger.Error("PlayerSwingTracker disabled after Restore error", ex);
                }
                finally
                {
                    _touchedCount = 0;
                }
            }
        }

        private GetStaticBoolDelegate _getGameMenu;
        private GetStaticBoolDelegate _getGamePaused;

        private EntityPool _players;
        private PlayerSwingTracker _playerSwing;
        private EntityPool _npcs;
        private EntityPool _projectiles;
        private EntityPool _items;
        private EntityPool _gores;
        private EntityPool _dusts;

        // Camera pan (scope zoom / right-click hold) is stepped once per logic tick in
        // Main.UpdateCameraPan. Smooth it between ticks so the scope camera moves at render FPS.
        private ReadStaticVector2Delegate _readCurrentPan;
        private WriteStaticVector2Delegate _writeCurrentPan;
        private GetStaticFloatDelegate _getCameraLerp;
        private float _panPrevX, _panPrevY;
        private float _panCurX, _panCurY;
        private float _panOrigX, _panOrigY;
        private float _panDrawnX, _panDrawnY;
        private bool _panSeen;
        private bool _panSaved;
        private bool _panDisabled;

        private bool _didSave;

        public bool IsBound { get; private set; }

        public void Bind(Type mainType)
        {
            if (mainType == null) return;

            const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            try
            {
                var gameMenuField = mainType.GetField("gameMenu", StaticAny);
                if (gameMenuField != null && gameMenuField.FieldType == typeof(bool))
                    _getGameMenu = BuildStaticBoolGetter(gameMenuField);

                var gamePausedField = mainType.GetField("gamePaused", StaticAny);
                if (gamePausedField != null && gamePausedField.FieldType == typeof(bool))
                    _getGamePaused = BuildStaticBoolGetter(gamePausedField);

                _players = TryCreatePool(mainType, "player", hasRotation: false, hasGfxOffY: true, trackTeleport: true, trackPlayerState: true);
                _playerSwing = TryCreatePlayerSwing(mainType, _players);
                _npcs = TryCreatePool(mainType, "npc", hasRotation: true, hasGfxOffY: true, trackTeleport: true);
                _projectiles = TryCreatePool(mainType, "projectile", hasRotation: true, hasGfxOffY: true, trackTeleport: true);
                _items = TryCreatePool(mainType, "item", hasRotation: false, hasGfxOffY: false, trackTeleport: false);
                _gores = TryCreatePool(mainType, "gore", hasRotation: true, hasGfxOffY: false, trackTeleport: false);
                _dusts = TryCreatePool(mainType, "dust", hasRotation: true, hasGfxOffY: false, trackTeleport: false);
                BindCameraPan(mainType);

                IsBound = _players != null || _npcs != null || _projectiles != null;
                StubLogger.Info(
                    $"InterpolationEngine bound: player={_players != null}, swing={_playerSwing != null}, " +
                    $"mountState={_players != null && _players.TracksPlayerState}, " +
                    $"cameraPan={_writeCurrentPan != null}, " +
                    $"npc={_npcs != null}, proj={_projectiles != null}, item={_items != null}, " +
                    $"gore={_gores != null}, dust={_dusts != null}");
            }
            catch (Exception ex)
            {
                StubLogger.Error("Failed to bind InterpolationEngine", ex);
                IsBound = false;
            }
        }

        public bool IsInGameMenu() => _getGameMenu != null && _getGameMenu();

        public bool IsGamePaused() => _getGamePaused != null && _getGamePaused();

        public void Reset()
        {
            _players?.Reset();
            _playerSwing?.Reset();
            _npcs?.Reset();
            _projectiles?.Reset();
            _items?.Reset();
            _gores?.Reset();
            _dusts?.Reset();
            _panPrevX = _panPrevY = 0f;
            _panCurX = _panCurY = 0f;
            _panOrigX = _panOrigY = 0f;
            _panDrawnX = _panDrawnY = 0f;
            _panSeen = false;
            _panSaved = false;
            _didSave = false;
        }

        // A negative dustT means dust uses the live fraction like everything else.
        public void PreDraw(float t, bool tickRan, bool continuous, RuntimeSettings settings, bool skipDust = false, float dustT = -1f)
        {
            _didSave = false;
            if (!IsBound || !settings.EnableInterpolation || IsInGameMenu() || IsGamePaused())
            {
                _panSeen = false;
                return;
            }

            if (t < 0f) t = 0f;
            else if (t > 1f) t = 1f;

            bool smooth = true;

            if (settings.InterpolateEntities)
            {
                _players?.Apply(t, tickRan, continuous, smooth);
                _playerSwing?.Apply(t, tickRan, continuous, smooth);
                _npcs?.Apply(t, tickRan, continuous, smooth);
                _projectiles?.Apply(t, tickRan, continuous, smooth);
                _items?.Apply(t, tickRan, continuous, smooth);
                if (!skipDust)
                    _dusts?.Apply(dustT >= 0f ? dustT : t, tickRan, continuous, smooth);
                if (_writeCurrentPan != null && !_panDisabled)
                    ApplyCameraPan(t, tickRan, continuous);
                else
                    _panSeen = false;
            }
            else
            {
                _panSeen = false;
            }

            if (settings.InterpolateGore)
            {
                _gores?.Apply(t, tickRan, continuous, smooth);
            }

            _didSave = true;
        }

        public void PostDraw()
        {
            // Deliberately no FrameSkipMode / gameMenu check here: either can flip during DoDraw
            // and skipping the restore would leave entities permanently offset.
            if (!_didSave) return;
            _didSave = false;

            _players?.Restore();
            _playerSwing?.Restore();
            _npcs?.Restore();
            _projectiles?.Restore();
            _items?.Restore();
            _gores?.Restore();
            _dusts?.Restore();
            RestoreCameraPan();
        }

        internal void ApplyCameraPan(float t, bool tickRan, bool continuous)
        {
            if (_writeCurrentPan == null || _panDisabled) return;
            try
            {
                _readCurrentPan(out float cx, out float cy);
                bool cameraTransition = _getCameraLerp != null && _getCameraLerp() > 0f;

                if (!_panSeen)
                {
                    _panPrevX = _panCurX = cx;
                    _panPrevY = _panCurY = cy;
                    _panSeen = true;
                }
                else if (tickRan)
                {
                    float jx = cx - _panCurX;
                    float jy = cy - _panCurY;
                    bool jumped = jx * jx + jy * jy > TeleportThresholdSq;
                    if (!continuous || cameraTransition || jumped)
                    {
                        _panPrevX = cx;
                        _panPrevY = cy;
                    }
                    else
                    {
                        _panPrevX = _panCurX;
                        _panPrevY = _panCurY;
                    }
                    _panCurX = cx;
                    _panCurY = cy;
                }
                else if (cx != _panCurX || cy != _panCurY || cameraTransition)
                {
                    // Pan changed outside a tick (or a camera transition started): snap.
                    _panPrevX = _panCurX = cx;
                    _panPrevY = _panCurY = cy;
                }

                float dx = _panCurX - _panPrevX;
                float dy = _panCurY - _panPrevY;
                float drawX = _panPrevX + dx * t;
                float drawY = _panPrevY + dy * t;

                _panOrigX = cx;
                _panOrigY = cy;
                _panDrawnX = drawX;
                _panDrawnY = drawY;
                _panSaved = true;
                _writeCurrentPan(drawX, drawY);
            }
            catch (Exception ex)
            {
                _panDisabled = true;
                _panSaved = false;
                StubLogger.Error("Camera pan interpolation disabled after error", ex);
            }
        }

        internal void RestoreCameraPan()
        {
            if (!_panSaved) return;
            _panSaved = false;
            try
            {
                _readCurrentPan(out float curX, out float curY);
                if (curX == _panDrawnX && curY == _panDrawnY)
                {
                    _writeCurrentPan(_panOrigX, _panOrigY);
                }
                else
                {
                    // Game code changed the pan during DoDraw; keep its value and resync.
                    _panPrevX = _panCurX = curX;
                    _panPrevY = _panCurY = curY;
                }
            }
            catch (Exception ex)
            {
                _panDisabled = true;
                StubLogger.Error("Camera pan restore disabled after error", ex);
            }
        }

        internal static float WrapAngle(float a)
        {
            a %= TwoPi;
            if (a > (float)Math.PI) a -= TwoPi;
            if (a < -(float)Math.PI) a += TwoPi;
            return a;
        }

        private static EntityPool TryCreatePool(Type mainType, string staticFieldName, bool hasRotation, bool hasGfxOffY, bool trackTeleport, bool trackPlayerState = false)
        {
            try
            {
                const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                var arrayField = mainType.GetField(staticFieldName, StaticAny);
                if (arrayField == null || !arrayField.FieldType.IsArray) return null;

                var elemType = arrayField.FieldType.GetElementType();
                if (elemType == null) return null;

                var activeField = FindFieldInHierarchy(elemType, "active", InstanceAny);
                if (activeField != null && activeField.FieldType != typeof(bool)) activeField = null;
                var activeGetter = activeField == null ? FindPropertyGetterInHierarchy(elemType, "active", typeof(bool), InstanceAny) : null;
                var posField = FindFieldInHierarchy(elemType, "position", InstanceAny);
                var velField = FindFieldInHierarchy(elemType, "velocity", InstanceAny);
                if ((activeField == null && activeGetter == null) || posField == null) return null;

                var vecType = posField.FieldType;
                var xField = vecType.GetField("X", InstanceAny);
                var yField = vecType.GetField("Y", InstanceAny);
                if (xField == null || yField == null) return null;

                var rotField = hasRotation ? FindFieldInHierarchy(elemType, "rotation", InstanceAny) : null;
                if (rotField != null && rotField.FieldType != typeof(float)) rotField = null;

                var offField = hasGfxOffY ? FindFieldInHierarchy(elemType, "gfxOffY", InstanceAny) : null;
                if (offField != null && offField.FieldType != typeof(float)) offField = null;

                var read = BuildFullReader(elemType, activeField, activeGetter, posField, velField, xField, yField, rotField, offField);
                var write = BuildFullWriter(elemType, posField, xField, yField, rotField, offField);
                var getArray = BuildStaticArrayGetter(arrayField);
                var readPlayerState = trackPlayerState ? TryBuildPlayerStateReader(elemType) : null;
                return new EntityPool(staticFieldName, arrayField, getArray, read, write, rotField != null, offField != null, trackTeleport, readPlayerState);
            }
            catch (Exception ex)
            {
                StubLogger.Warn($"Could not bind entity pool '{staticFieldName}': {ex.Message}");
                return null;
            }
        }

        private static PlayerSwingTracker TryCreatePlayerSwing(Type mainType, EntityPool playerPool)
        {
            if (playerPool == null) return null;
            try
            {
                const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var elemType = playerPool.ArrayField.FieldType.GetElementType();
                if (elemType == null) return null;

                var heldItemGetter = elemType.GetProperty("HeldItem", InstanceAny)?.GetGetMethod(true);
                var itemTypeField = heldItemGetter == null ? null : FindFieldInHierarchy(heldItemGetter.ReturnType, "type", InstanceAny);
                var directionField = FindFieldInHierarchy(elemType, "direction", InstanceAny);
                var locField = FindFieldInHierarchy(elemType, "itemLocation", InstanceAny);
                var rotField = FindFieldInHierarchy(elemType, "itemRotation", InstanceAny);
                if (heldItemGetter == null || itemTypeField?.FieldType != typeof(int) || directionField?.FieldType != typeof(int) || locField == null || rotField == null)
                    throw new MissingMemberException("Held-item interpolation fields unavailable.");

                var xField = locField.FieldType.GetField("X", InstanceAny);
                var yField = locField.FieldType.GetField("Y", InstanceAny);
                if (xField == null || yField == null) return null;

                var readSwing = BuildSwingReader(elemType, heldItemGetter, itemTypeField, directionField, locField, xField, yField, rotField);
                var writeSwing = BuildSwingWriter(elemType, locField, xField, yField, rotField);
                return new PlayerSwingTracker(playerPool, playerPool.ArrayField, playerPool.GetArray, playerPool.Read, readSwing, writeSwing);
            }
            catch (Exception ex)
            {
                StubLogger.Warn($"Could not bind PlayerSwingTracker: {ex.Message}");
                return null;
            }
        }

        private void BindCameraPan(Type mainType)
        {
            const BindingFlags StaticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            try
            {
                var panField = mainType.GetField("CurrentPan", StaticAny);
                if (panField == null || !panField.FieldType.IsValueType) return;

                var xField = panField.FieldType.GetField("X", InstanceAny);
                var yField = panField.FieldType.GetField("Y", InstanceAny);
                if (xField == null || yField == null || xField.FieldType != typeof(float) || yField.FieldType != typeof(float))
                    return;

                _readCurrentPan = BuildStaticVector2Reader(panField, xField, yField);
                _writeCurrentPan = BuildStaticVector2Writer(panField, xField, yField);

                var lerpField = mainType.GetField("cameraLerp", StaticAny);
                if (lerpField != null && lerpField.FieldType == typeof(float))
                    _getCameraLerp = BuildStaticFloatGetter(lerpField);
            }
            catch (Exception ex)
            {
                StubLogger.Warn($"Could not bind camera pan interpolation: {ex.Message}");
                _readCurrentPan = null;
                _writeCurrentPan = null;
                _getCameraLerp = null;
            }
        }

        private static ReadStaticVector2Delegate BuildStaticVector2Reader(FieldInfo field, FieldInfo xField, FieldInfo yField)
        {
            var dm = new DynamicMethod(
                "ReadStaticVec2_" + field.Name,
                typeof(void),
                new[] { typeof(float).MakeByRefType(), typeof(float).MakeByRefType() },
                field.DeclaringType.Module,
                true);
            var il = dm.GetILGenerator();
            var local = il.DeclareLocal(field.FieldType);
            il.Emit(OpCodes.Ldsfld, field);
            il.Emit(OpCodes.Stloc, local);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloca, local);
            il.Emit(OpCodes.Ldfld, xField);
            il.Emit(OpCodes.Stind_R4);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloca, local);
            il.Emit(OpCodes.Ldfld, yField);
            il.Emit(OpCodes.Stind_R4);
            il.Emit(OpCodes.Ret);
            return (ReadStaticVector2Delegate)dm.CreateDelegate(typeof(ReadStaticVector2Delegate));
        }

        private static WriteStaticVector2Delegate BuildStaticVector2Writer(FieldInfo field, FieldInfo xField, FieldInfo yField)
        {
            var dm = new DynamicMethod(
                "WriteStaticVec2_" + field.Name,
                typeof(void),
                new[] { typeof(float), typeof(float) },
                field.DeclaringType.Module,
                true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldsflda, field);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Stfld, xField);
            il.Emit(OpCodes.Ldsflda, field);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, yField);
            il.Emit(OpCodes.Ret);
            return (WriteStaticVector2Delegate)dm.CreateDelegate(typeof(WriteStaticVector2Delegate));
        }

        private static GetStaticFloatDelegate BuildStaticFloatGetter(FieldInfo field)
        {
            var dm = new DynamicMethod("GetStaticFloat_" + field.Name, typeof(float), Type.EmptyTypes, field.DeclaringType.Module, true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, field);
            il.Emit(OpCodes.Ret);
            return (GetStaticFloatDelegate)dm.CreateDelegate(typeof(GetStaticFloatDelegate));
        }

        private static FieldInfo FindFieldInHierarchy(Type type, string fieldName, BindingFlags flags)
        {
            for (Type t = type; t != null && t != typeof(object); t = t.BaseType)
            {
                var fi = t.GetField(fieldName, flags | BindingFlags.DeclaredOnly);
                if (fi != null) return fi;
            }
            return null;
        }

        private static MethodInfo FindPropertyGetterInHierarchy(Type type, string propName, Type propType, BindingFlags flags)
        {
            for (Type t = type; t != null && t != typeof(object); t = t.BaseType)
            {
                var pi = t.GetProperty(propName, flags | BindingFlags.DeclaredOnly);
                if (pi != null && pi.PropertyType == propType)
                {
                    var getter = pi.GetGetMethod(true);
                    if (getter != null) return getter;
                }
            }
            return null;
        }

        private static ReadPlayerStateDelegate TryBuildPlayerStateReader(Type playerType)
        {
            try
            {
                const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                var mountField = FindFieldInHierarchy(playerType, "mount", InstanceAny);
                if (mountField != null && !mountField.FieldType.IsClass) mountField = null;

                var heightField = FindFieldInHierarchy(playerType, "height", InstanceAny);
                if (heightField != null && heightField.FieldType != typeof(int)) heightField = null;
                var heightGetter = heightField == null
                    ? FindPropertyGetterInHierarchy(playerType, "height", typeof(int), InstanceAny)
                    : null;

                Type mountType = mountField?.FieldType;
                FieldInfo activeField = null;
                MethodInfo activeGetter = null;
                FieldInfo typeField = null;
                MethodInfo typeGetter = null;

                if (mountType != null)
                {
                    activeField = FindFieldInHierarchy(mountType, "Active", InstanceAny);
                    if (activeField != null && activeField.FieldType != typeof(bool)) activeField = null;
                    if (activeField == null)
                        activeGetter = FindPropertyGetterInHierarchy(mountType, "Active", typeof(bool), InstanceAny);

                    typeField = FindFieldInHierarchy(mountType, "Type", InstanceAny);
                    if (typeField != null && typeField.FieldType != typeof(int)) typeField = null;
                    if (typeField == null)
                        typeGetter = FindPropertyGetterInHierarchy(mountType, "Type", typeof(int), InstanceAny);
                }

                bool hasMountSignal = mountField != null &&
                    (activeField != null || activeGetter != null || typeField != null || typeGetter != null);
                bool hasHeightSignal = heightField != null || heightGetter != null;
                if (!hasMountSignal && !hasHeightSignal)
                {
                    StubLogger.Warn("Player mount transition tracking unavailable (height and mount state not found).");
                    return null;
                }

                var dm = new DynamicMethod(
                    "ReadPlayerState_" + playerType.Name,
                    typeof(void),
                    new[]
                    {
                        typeof(object),
                        typeof(int).MakeByRefType(),
                        typeof(int).MakeByRefType(),
                        typeof(int).MakeByRefType()
                    },
                    playerType.Module,
                    true);

                var il = dm.GetILGenerator();
                var typed = il.DeclareLocal(playerType);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, playerType);
                il.Emit(OpCodes.Stloc, typed);

                // out int height
                il.Emit(OpCodes.Ldarg_3);
                if (heightField != null)
                {
                    il.Emit(OpCodes.Ldloc, typed);
                    il.Emit(OpCodes.Ldfld, heightField);
                }
                else if (heightGetter != null)
                {
                    il.Emit(OpCodes.Ldloc, typed);
                    il.Emit(OpCodes.Callvirt, heightGetter);
                }
                else
                {
                    il.Emit(OpCodes.Ldc_I4_0);
                }
                il.Emit(OpCodes.Stind_I4);

                if (hasMountSignal)
                {
                    var mountLocal = il.DeclareLocal(mountType);
                    il.Emit(OpCodes.Ldloc, typed);
                    il.Emit(OpCodes.Ldfld, mountField);
                    il.Emit(OpCodes.Stloc, mountLocal);

                    var mountNull = il.DefineLabel();
                    var mountDone = il.DefineLabel();
                    il.Emit(OpCodes.Ldloc, mountLocal);
                    il.Emit(OpCodes.Brfalse, mountNull);

                    // out int mountActive
                    il.Emit(OpCodes.Ldarg_1);
                    if (activeField != null)
                    {
                        il.Emit(OpCodes.Ldloc, mountLocal);
                        il.Emit(OpCodes.Ldfld, activeField);
                    }
                    else if (activeGetter != null)
                    {
                        il.Emit(OpCodes.Ldloc, mountLocal);
                        il.Emit(OpCodes.Callvirt, activeGetter);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldc_I4_0);
                    }
                    il.Emit(OpCodes.Stind_I4);

                    // out int mountType
                    il.Emit(OpCodes.Ldarg_2);
                    if (typeField != null)
                    {
                        il.Emit(OpCodes.Ldloc, mountLocal);
                        il.Emit(OpCodes.Ldfld, typeField);
                    }
                    else if (typeGetter != null)
                    {
                        il.Emit(OpCodes.Ldloc, mountLocal);
                        il.Emit(OpCodes.Callvirt, typeGetter);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldc_I4_M1);
                    }
                    il.Emit(OpCodes.Stind_I4);

                    il.Emit(OpCodes.Br, mountDone);

                    il.MarkLabel(mountNull);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Stind_I4);
                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(OpCodes.Ldc_I4_M1);
                    il.Emit(OpCodes.Stind_I4);

                    il.MarkLabel(mountDone);
                }
                else
                {
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Stind_I4);
                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(OpCodes.Ldc_I4_M1);
                    il.Emit(OpCodes.Stind_I4);
                }

                il.Emit(OpCodes.Ret);
                return (ReadPlayerStateDelegate)dm.CreateDelegate(typeof(ReadPlayerStateDelegate));
            }
            catch (Exception ex)
            {
                StubLogger.Warn($"Could not bind player mount transition tracking: {ex.Message}");
                return null;
            }
        }

        private static GetStaticBoolDelegate BuildStaticBoolGetter(FieldInfo field)
        {
            var dm = new DynamicMethod("GetStaticBool_" + field.Name, typeof(bool), Type.EmptyTypes, field.DeclaringType.Module, true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, field);
            il.Emit(OpCodes.Ret);
            return (GetStaticBoolDelegate)dm.CreateDelegate(typeof(GetStaticBoolDelegate));
        }

        private static GetStaticArrayDelegate BuildStaticArrayGetter(FieldInfo field)
        {
            var dm = new DynamicMethod("GetStaticArray_" + field.Name, typeof(Array), Type.EmptyTypes, field.DeclaringType.Module, true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, field);
            il.Emit(OpCodes.Ret);
            return (GetStaticArrayDelegate)dm.CreateDelegate(typeof(GetStaticArrayDelegate));
        }

        private static ReadFullDelegate BuildFullReader(
            Type elemType,
            FieldInfo activeField,
            MethodInfo activeGetter,
            FieldInfo posField,
            FieldInfo velField,
            FieldInfo xField,
            FieldInfo yField,
            FieldInfo rotField,
            FieldInfo offField)
        {
            var dm = new DynamicMethod(
                "ReadFull_" + elemType.Name,
                typeof(void),
                new[]
                {
                    typeof(object),
                    typeof(bool).MakeByRefType(),
                    typeof(float).MakeByRefType(),
                    typeof(float).MakeByRefType(),
                    typeof(float).MakeByRefType(),
                    typeof(float).MakeByRefType(),
                    typeof(float).MakeByRefType(),
                    typeof(float).MakeByRefType()
                },
                elemType.Module,
                true);

            var il = dm.GetILGenerator();
            var typed = il.DeclareLocal(elemType);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, elemType);
            il.Emit(OpCodes.Stloc, typed);

            // active
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, typed);
            if (activeField != null) il.Emit(OpCodes.Ldfld, activeField);
            else il.Emit(OpCodes.Callvirt, activeGetter);
            il.Emit(OpCodes.Stind_I1);

            // position.X, position.Y
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldloc, typed);
            il.Emit(OpCodes.Ldflda, posField);
            il.Emit(OpCodes.Ldfld, xField);
            il.Emit(OpCodes.Stind_R4);

            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldloc, typed);
            il.Emit(OpCodes.Ldflda, posField);
            il.Emit(OpCodes.Ldfld, yField);
            il.Emit(OpCodes.Stind_R4);

            // velocity.X, velocity.Y
            il.Emit(OpCodes.Ldarg_S, (byte)4);
            if (velField != null)
            {
                il.Emit(OpCodes.Ldloc, typed);
                il.Emit(OpCodes.Ldflda, velField);
                il.Emit(OpCodes.Ldfld, xField);
            }
            else il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Stind_R4);

            il.Emit(OpCodes.Ldarg_S, (byte)5);
            if (velField != null)
            {
                il.Emit(OpCodes.Ldloc, typed);
                il.Emit(OpCodes.Ldflda, velField);
                il.Emit(OpCodes.Ldfld, yField);
            }
            else il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Stind_R4);

            // rotation
            il.Emit(OpCodes.Ldarg_S, (byte)6);
            if (rotField != null)
            {
                il.Emit(OpCodes.Ldloc, typed);
                il.Emit(OpCodes.Ldfld, rotField);
            }
            else il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Stind_R4);

            // gfxOffY
            il.Emit(OpCodes.Ldarg_S, (byte)7);
            if (offField != null)
            {
                il.Emit(OpCodes.Ldloc, typed);
                il.Emit(OpCodes.Ldfld, offField);
            }
            else il.Emit(OpCodes.Ldc_R4, 0f);
            il.Emit(OpCodes.Stind_R4);

            il.Emit(OpCodes.Ret);
            return (ReadFullDelegate)dm.CreateDelegate(typeof(ReadFullDelegate));
        }

        private static WriteFullDelegate BuildFullWriter(
            Type elemType,
            FieldInfo posField,
            FieldInfo xField,
            FieldInfo yField,
            FieldInfo rotField,
            FieldInfo offField)
        {
            var dm = new DynamicMethod(
                "WriteFull_" + elemType.Name,
                typeof(void),
                new[] { typeof(object), typeof(float), typeof(float), typeof(float), typeof(float) },
                elemType.Module,
                true);

            var il = dm.GetILGenerator();
            var typed = il.DeclareLocal(elemType);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, elemType);
            il.Emit(OpCodes.Stloc, typed);

            il.Emit(OpCodes.Ldloc, typed);
            il.Emit(OpCodes.Ldflda, posField);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, xField);

            il.Emit(OpCodes.Ldloc, typed);
            il.Emit(OpCodes.Ldflda, posField);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Stfld, yField);

            if (rotField != null)
            {
                il.Emit(OpCodes.Ldloc, typed);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Stfld, rotField);
            }

            if (offField != null)
            {
                il.Emit(OpCodes.Ldloc, typed);
                il.Emit(OpCodes.Ldarg_S, (byte)4);
                il.Emit(OpCodes.Stfld, offField);
            }

            il.Emit(OpCodes.Ret);
            return (WriteFullDelegate)dm.CreateDelegate(typeof(WriteFullDelegate));
        }

        private static ReadSwingDelegate BuildSwingReader(
            Type elemType, MethodInfo heldItemGetter, FieldInfo itemTypeField, FieldInfo directionField,
            FieldInfo locField, FieldInfo xField, FieldInfo yField, FieldInfo rotField)
        {
            var dm = new DynamicMethod(
                "ReadSwing_" + elemType.Name,
                typeof(void),
                new[]
                {
                    typeof(object),
                    typeof(int).MakeByRefType(),
                    typeof(int).MakeByRefType(),
                    typeof(float).MakeByRefType(),
                    typeof(float).MakeByRefType(),
                    typeof(float).MakeByRefType()
                },
                elemType.Module,
                true);

            var il = dm.GetILGenerator();
            var typed = il.DeclareLocal(elemType);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, elemType);
            il.Emit(OpCodes.Stloc, typed);

            var heldItem = il.DeclareLocal(heldItemGetter.ReturnType);
            il.Emit(OpCodes.Ldloc, typed);
            il.Emit(OpCodes.Call, heldItemGetter);
            il.Emit(OpCodes.Stloc, heldItem);
            var empty = il.DefineLabel();
            var storeType = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, heldItem);
            il.Emit(OpCodes.Brfalse, empty);
            il.Emit(OpCodes.Ldloc, heldItem);
            il.Emit(OpCodes.Ldfld, itemTypeField);
            il.Emit(OpCodes.Br, storeType);
            il.MarkLabel(empty);
            il.Emit(OpCodes.Ldc_I4_0);
            il.MarkLabel(storeType);
            il.Emit(OpCodes.Stind_I4);

            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldloc, typed);
            il.Emit(OpCodes.Ldfld, directionField);
            il.Emit(OpCodes.Stind_I4);

            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldloc, typed);
            il.Emit(OpCodes.Ldflda, locField);
            il.Emit(OpCodes.Ldfld, xField);
            il.Emit(OpCodes.Stind_R4);

            il.Emit(OpCodes.Ldarg_S, (byte)4);
            il.Emit(OpCodes.Ldloc, typed);
            il.Emit(OpCodes.Ldflda, locField);
            il.Emit(OpCodes.Ldfld, yField);
            il.Emit(OpCodes.Stind_R4);

            il.Emit(OpCodes.Ldarg_S, (byte)5);
            il.Emit(OpCodes.Ldloc, typed);
            il.Emit(OpCodes.Ldfld, rotField);
            il.Emit(OpCodes.Stind_R4);

            il.Emit(OpCodes.Ret);
            return (ReadSwingDelegate)dm.CreateDelegate(typeof(ReadSwingDelegate));
        }

        private static WriteSwingDelegate BuildSwingWriter(
            Type elemType, FieldInfo locField, FieldInfo xField, FieldInfo yField, FieldInfo rotField)
        {
            var dm = new DynamicMethod(
                "WriteSwing_" + elemType.Name,
                typeof(void),
                new[] { typeof(object), typeof(float), typeof(float), typeof(float) },
                elemType.Module,
                true);

            var il = dm.GetILGenerator();
            var typed = il.DeclareLocal(elemType);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, elemType);
            il.Emit(OpCodes.Stloc, typed);

            il.Emit(OpCodes.Ldloc, typed);
            il.Emit(OpCodes.Ldflda, locField);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, xField);

            il.Emit(OpCodes.Ldloc, typed);
            il.Emit(OpCodes.Ldflda, locField);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Stfld, yField);

            il.Emit(OpCodes.Ldloc, typed);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Stfld, rotField);

            il.Emit(OpCodes.Ret);
            return (WriteSwingDelegate)dm.CreateDelegate(typeof(WriteSwingDelegate));
        }
    }
}
