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
        private delegate void ReadSwingDelegate(object player, out int anim, out float lx, out float ly, out float rot);
        private delegate void WriteSwingDelegate(object player, float lx, float ly, float rot);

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

            private float[] _prevX = Array.Empty<float>();
            private float[] _prevY = Array.Empty<float>();
            private float[] _curX = Array.Empty<float>();
            private float[] _curY = Array.Empty<float>();
            private float[] _prevRot = Array.Empty<float>();
            private float[] _curRot = Array.Empty<float>();
            private float[] _prevOff = Array.Empty<float>();
            private float[] _curOff = Array.Empty<float>();
            private bool[] _seen = Array.Empty<bool>();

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

            private Array _lastArrayRef;
            public int TouchedCount;
            public bool DisabledDueToError;

            public EntityPool(
                string name,
                FieldInfo arrayField,
                GetStaticArrayDelegate getArray,
                ReadFullDelegate read,
                WriteFullDelegate write,
                bool hasRotation,
                bool hasGfxOffY,
                bool trackTeleport)
            {
                Name = name;
                ArrayField = arrayField;
                GetArray = getArray;
                Read = read;
                Write = write;
                HasRotation = hasRotation;
                HasGfxOffY = hasGfxOffY;
                TrackTeleport = trackTeleport;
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
                    _lastArrayRef = arr;
                    object[] fastArr = arr as object[];

                    for (int i = 0; i < len; i++)
                    {
                        _touched[i] = false;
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

                        if (tickRan)
                        {
                            bool carry = continuous && !teleported && _seen[i];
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
                        TouchedCount++;
                    }
                }
                catch (Exception ex)
                {
                    DisabledDueToError = true;
                    StubLogger.Error($"EntityPool '{Name}' disabled after Apply error", ex);
                }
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
                    for (int i = 0; i < len; i++)
                    {
                        if (!_touched[i]) continue;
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
            private int[] _lastAnim = Array.Empty<int>();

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

            public PlayerSwingTracker(FieldInfo playerArrayField, GetStaticArrayDelegate getArray, ReadFullDelegate readActive, ReadSwingDelegate readSwing, WriteSwingDelegate writeSwing)
            {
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
                _lastAnim = new int[len];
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
                        if (p == null) { _seen[i] = false; continue; }

                        _readActive(p, out bool active, out _, out _, out _, out _, out _, out _);
                        if (!active) { _seen[i] = false; continue; }

                        _readSwing(p, out int anim, out float lx, out float ly, out float rot);

                        if (tickRan)
                        {
                            bool swinging = anim > 1 && _lastAnim[i] > 1;
                            _lastAnim[i] = anim;
                            if (swinging)
                            {
                                bool carry = continuous && _seen[i];
                                _prevX[i] = carry ? _curX[i] : lx;
                                _prevY[i] = carry ? _curY[i] : ly;
                                _curX[i] = lx;
                                _curY[i] = ly;
                                _prevRot[i] = carry ? _curRot[i] : rot;
                                _curRot[i] = rot;
                                _seen[i] = true;
                            }
                            else
                            {
                                _seen[i] = false;
                            }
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
                        _readSwing(p, out _, out float lx, out float ly, out float rot);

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

                _players = TryCreatePool(mainType, "player", hasRotation: false, hasGfxOffY: true, trackTeleport: true);
                _playerSwing = TryCreatePlayerSwing(mainType, _players);
                _npcs = TryCreatePool(mainType, "npc", hasRotation: true, hasGfxOffY: true, trackTeleport: true);
                _projectiles = TryCreatePool(mainType, "projectile", hasRotation: true, hasGfxOffY: true, trackTeleport: true);
                _items = TryCreatePool(mainType, "item", hasRotation: false, hasGfxOffY: false, trackTeleport: false);
                _gores = TryCreatePool(mainType, "gore", hasRotation: true, hasGfxOffY: false, trackTeleport: false);
                _dusts = TryCreatePool(mainType, "dust", hasRotation: true, hasGfxOffY: false, trackTeleport: false);

                IsBound = _players != null || _npcs != null || _projectiles != null;
                StubLogger.Info(
                    $"InterpolationEngine bound: player={_players != null}, swing={_playerSwing != null}, " +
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

        public void PreDraw(float t, bool tickRan, bool continuous, RuntimeSettings settings)
        {
            _didSave = false;
            if (!IsBound || !settings.EnableInterpolation || IsInGameMenu())
                return;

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
                _dusts?.Apply(t, tickRan, continuous, smooth);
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
        }

        internal static float WrapAngle(float a)
        {
            a %= TwoPi;
            if (a > (float)Math.PI) a -= TwoPi;
            if (a < -(float)Math.PI) a += TwoPi;
            return a;
        }

        private static EntityPool TryCreatePool(Type mainType, string staticFieldName, bool hasRotation, bool hasGfxOffY, bool trackTeleport)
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
                var activeGetter = activeField == null ? FindBoolPropertyGetterInHierarchy(elemType, "active", InstanceAny) : null;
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
                return new EntityPool(staticFieldName, arrayField, getArray, read, write, rotField != null, offField != null, trackTeleport);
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

                var animField = FindFieldInHierarchy(elemType, "itemAnimation", InstanceAny);
                var locField = FindFieldInHierarchy(elemType, "itemLocation", InstanceAny);
                var rotField = FindFieldInHierarchy(elemType, "itemRotation", InstanceAny);
                if (animField == null || locField == null || rotField == null) return null;

                var xField = locField.FieldType.GetField("X", InstanceAny);
                var yField = locField.FieldType.GetField("Y", InstanceAny);
                if (xField == null || yField == null) return null;

                var readSwing = BuildSwingReader(elemType, animField, locField, xField, yField, rotField);
                var writeSwing = BuildSwingWriter(elemType, locField, xField, yField, rotField);
                return new PlayerSwingTracker(playerPool.ArrayField, playerPool.GetArray, playerPool.Read, readSwing, writeSwing);
            }
            catch (Exception ex)
            {
                StubLogger.Warn($"Could not bind PlayerSwingTracker: {ex.Message}");
                return null;
            }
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

        private static MethodInfo FindBoolPropertyGetterInHierarchy(Type type, string propName, BindingFlags flags)
        {
            for (Type t = type; t != null && t != typeof(object); t = t.BaseType)
            {
                var pi = t.GetProperty(propName, flags | BindingFlags.DeclaredOnly);
                if (pi != null && pi.PropertyType == typeof(bool))
                {
                    var getter = pi.GetGetMethod(true);
                    if (getter != null) return getter;
                }
            }
            return null;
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
            Type elemType, FieldInfo animField, FieldInfo locField, FieldInfo xField, FieldInfo yField, FieldInfo rotField)
        {
            var dm = new DynamicMethod(
                "ReadSwing_" + elemType.Name,
                typeof(void),
                new[]
                {
                    typeof(object),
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

            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, typed);
            il.Emit(OpCodes.Ldfld, animField);
            il.Emit(OpCodes.Stind_I4);

            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldloc, typed);
            il.Emit(OpCodes.Ldflda, locField);
            il.Emit(OpCodes.Ldfld, xField);
            il.Emit(OpCodes.Stind_R4);

            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldloc, typed);
            il.Emit(OpCodes.Ldflda, locField);
            il.Emit(OpCodes.Ldfld, yField);
            il.Emit(OpCodes.Stind_R4);

            il.Emit(OpCodes.Ldarg_S, (byte)4);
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
