using System;
using System.IO;
using System.Reflection;
using TerrariaFpsStub;

internal static class Program
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    private static void Main(string[] args)
    {
        try { Run(args); }
        catch (Exception ex) { Console.WriteLine("FAIL: " + ex); Environment.ExitCode = 1; }
    }
    private static void Run(string[] args)
    {
        if (IntPtr.Size != 4) throw new Exception("Expected x86.");
        var settings = new RuntimeSettings { EnableInterpolation = true, InterpolateEntities = true };
        int cases = 0;
        foreach (int first in new[] { 0, 1, 2, 10 })
        foreach (int next in new[] { 0, 1, 2, 9 })
        {
            var player = new Player { itemAnimation = first, position = new Vector { X = 100, Y = 200 }, itemLocation = new Vector { X = 112, Y = 216 } };
            MainFixture.player = new[] { player };
            var engine = new InterpolationEngine(); engine.Bind(typeof(MainFixture));
            engine.PreDraw(0, true, false, settings); engine.PostDraw();
            player.itemAnimation = next; player.position = new Vector { X = 110, Y = 220 }; player.itemLocation = new Vector { X = 122, Y = 236 };
            engine.PreDraw(0.25f, true, true, settings);
            Equal(114.5f, player.itemLocation.X); Equal(12, player.itemLocation.X - player.position.X); Equal(16, player.itemLocation.Y - player.position.Y);
            engine.PostDraw(); Equal(122, player.itemLocation.X); Equal(236, player.itemLocation.Y);
            engine.PreDraw(0.75f, false, true, settings); Equal(119.5f, player.itemLocation.X); engine.PostDraw(); cases++;
        }
        Console.WriteLine("PASS: " + cases + " net48 x86 idle/swing-boundary cases; body/item alignment, between-tick renders and restore.");
        var game = Assembly.LoadFrom(args[0]);
        AppDomain.CurrentDomain.AssemblyResolve += (sender, e) =>
        {
            string dll = new AssemblyName(e.Name).Name + ".dll";
            foreach (string name in game.GetManifestResourceNames()) if (name.EndsWith(dll, StringComparison.OrdinalIgnoreCase))
                using (var input = game.GetManifestResourceStream(name)) using (var buffer = new MemoryStream())
                { input.CopyTo(buffer); return Assembly.Load(buffer.ToArray()); }
            return null;
        };
        var nativeEngine = new InterpolationEngine(); nativeEngine.Bind(game.GetType("Terraria.Main", true));
        if (!nativeEngine.IsBound || typeof(InterpolationEngine).GetField("_playerSwing", All).GetValue(nativeEngine) == null)
            throw new Exception("Native held-item bindings unavailable.");
        Console.WriteLine("PASS: interpolation and held-item accessors bind against installed Terraria " + game.GetName().Version + ". Game methods not invoked; no game launched.");
    }
    private static void Equal(float expected, float actual)
    { if (Math.Abs(expected - actual) > 0.001f) throw new Exception("Expected " + expected + ", got " + actual); }
    private struct Vector { public float X, Y; }
    private class Item { public int type = 8; }
    private class Player
    {
        public bool active = true;
        public Vector position, itemLocation;
        public Vector velocity = default(Vector);
        public float gfxOffY = 0, itemRotation = 0;
        public int itemAnimation, direction = 1;
        public Item HeldItem { get; set; } = new Item();
    }
    private static class MainFixture
    {
        public static bool gameMenu = false, gamePaused = false;
        public static Player[] player;
    }
}
