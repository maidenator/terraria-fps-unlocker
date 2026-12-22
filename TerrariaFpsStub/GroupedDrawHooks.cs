using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

#nullable disable

namespace TerrariaFpsStub
{
    // Whole-method coverage only. No hooks on individual particles, entities,
    // graphics-device state changes or sprite submissions.
    internal static class GroupedDrawHooks
    {
        internal sealed class Target
        {
            public readonly string Type, Method;
            public readonly int Parameters;
            public readonly ProfilePass Pass;
            public Target(string type, string method, int parameters, ProfilePass pass)
            { Type = type; Method = method; Parameters = parameters; Pass = pass; }
        }
        internal static readonly Target[] Targets =
        {
            new Target("Terraria.Main","DrawCachedProjs",2,ProfilePass.CachedEntities),
            new Target("Terraria.Main","DrawCachedNPCs",2,ProfilePass.CachedEntities),
            new Target("Terraria.Main","CacheProjDraws",0,ProfilePass.CachedEntities),
            new Target("Terraria.Main","CacheNPCDraws",0,ProfilePass.CachedEntities),
            new Target("Terraria.Main","DrawSuperSpecialProjectiles",2,ProfilePass.CachedEntities),
            new Target("Terraria.Main","SortDrawCacheWorms",0,ProfilePass.CachedEntities),
            new Target("Terraria.Graphics.Renderers.ParticleRenderer","Draw",1,ProfilePass.Particles),
            new Target("Terraria.Graphics.Effects.OverlayManager","Draw",2,ProfilePass.Particles),
            new Target("Terraria.Main","DrawRain",0,ProfilePass.WorldFx),
            new Target("Terraria.Main","DrawWires",0,ProfilePass.WorldFx),
            new Target("Terraria.Main","DrawInfernoRings",0,ProfilePass.WorldFx),
            new Target("Terraria.Main","DrawBackgroundBlackFill",0,ProfilePass.WorldFx),
            new Target("Terraria.Main","DoDraw_Waterfalls",0,ProfilePass.WorldFx),
            new Target("Terraria.Main","DrawWoF",0,ProfilePass.WorldFx),
            new Target("Terraria.GameContent.Events.MoonlordDeathDrama","DrawExplosions",1,ProfilePass.WorldFx),
            new Target("Terraria.GameContent.Events.MoonlordDeathDrama","DrawPieces",1,ProfilePass.WorldFx),
            new Target("Terraria.GameContent.Events.MoonlordDeathDrama","DrawWhite",1,ProfilePass.WorldFx),
            new Target("Terraria.GameContent.Events.ScreenDarkness","DrawBack",1,ProfilePass.WorldFx),
            new Target("Terraria.GameContent.Events.ScreenDarkness","DrawFront",1,ProfilePass.WorldFx),
            new Target("Terraria.GameContent.Events.ScreenObstruction","Draw",1,ProfilePass.WorldFx),
            new Target("Terraria.Graphics.Effects.FilterManager","BeginCapture",1,ProfilePass.Capture),
            new Target("Terraria.GameContent.TilePaintSystemV2","PrepareAllRequests",0,ProfilePass.Capture),
            new Target("Terraria.GameContent.ARenderTargetContentByRequest","PrepareRenderTarget",2,ProfilePass.Capture),
            new Target("Terraria.Graphics.Capture.CaptureManager","Draw",1,ProfilePass.Capture),
            new Target("Terraria.Main","DrawMap",1,ProfilePass.Map),
            new Target("Terraria.MapRenderer","DrawToMap",1,ProfilePass.Map),
            new Target("Terraria.MapRenderer","DrawToMap_Section",2,ProfilePass.Map),
            new Target("Terraria.Map.MapUpdateQueue","Update",0,ProfilePass.Map)
        };
        private static FrameProfiler _profiler;
        private static bool _attempted;

        internal static MethodInfo Resolve(Assembly game, Target target)
        {
            var type = game.GetType(target.Type, false);
            if (type == null) return null;
            MethodInfo found = null;
            foreach (var method in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (method.Name == target.Method && method.GetParameters().Length == target.Parameters && !method.IsAbstract && !method.ContainsGenericParameters && method.GetMethodBody() != null)
                { if (found != null) return null; found = method; }
            return found;
        }

        public static void Install(Harmony harmony, Assembly game, FrameProfiler profiler, RuntimeSettings settings, Target[] targets = null)
        {
            if (_attempted || harmony == null || game == null || profiler == null) return;
            _attempted = true; _profiler = profiler;
            var missing = new List<string>(); int bound = 0;
            var list = targets ?? Targets;
            foreach (var target in list)
            {
                try
                {
                    var method = Resolve(game, target);
                    if (method == null) { missing.Add(target.Type + "." + target.Method); continue; }
                    string bucket = FrameProfiler.GetPassName(target.Pass);
                    harmony.Patch(method, prefix: new HarmonyMethod(typeof(GroupedDrawHooks), "Begin" + bucket),
                        finalizer: new HarmonyMethod(typeof(GroupedDrawHooks), "End" + bucket));
                    bound++;
                }
                catch (Exception ex) { missing.Add(target.Type + "." + target.Method + ": " + ex.Message); }
            }
            if (missing.Count > 0)
            {
                if (settings != null) settings.HookStatus = "Active (degraded: grouped profiler coverage incomplete)";
                StubLogger.Warn("Grouped draw profiler hooks installed (" + bound + "/" + list.Length + "; missing: " + string.Join(", ", missing) + ").");
            }
            else StubLogger.Info("Grouped draw profiler hooks installed (" + bound + "/" + list.Length + "; CachedEntities, Particles, WorldFx, Capture, Map; draw scope only).");
        }

        private static void Begin(ProfilePass pass, out bool state)
        {
            // Some targets also execute in Update. They must not contribute to
            // draw coverage or hide work from Other outside a tracked draw.
            state = _profiler != null && _profiler.Enabled && _profiler.IsFrameOpen;
            if (state) _profiler.Begin(pass);
        }
        private static Exception End(Exception exception, ProfilePass pass, bool state)
        { if (state) _profiler.End(pass); return exception; }
        private static void BeginCachedEntities(out bool __state) => Begin(ProfilePass.CachedEntities,out __state);
        private static Exception EndCachedEntities(Exception __exception,bool __state) => End(__exception,ProfilePass.CachedEntities,__state);
        private static void BeginParticles(out bool __state) => Begin(ProfilePass.Particles,out __state);
        private static Exception EndParticles(Exception __exception,bool __state) => End(__exception,ProfilePass.Particles,__state);
        private static void BeginWorldFx(out bool __state) => Begin(ProfilePass.WorldFx,out __state);
        private static Exception EndWorldFx(Exception __exception,bool __state) => End(__exception,ProfilePass.WorldFx,__state);
        private static void BeginCapture(out bool __state) => Begin(ProfilePass.Capture,out __state);
        private static Exception EndCapture(Exception __exception,bool __state) => End(__exception,ProfilePass.Capture,__state);
        private static void BeginMap(out bool __state) => Begin(ProfilePass.Map,out __state);
        private static Exception EndMap(Exception __exception,bool __state) => End(__exception,ProfilePass.Map,__state);
    }
}
