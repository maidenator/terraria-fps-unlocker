using System.Reflection;
using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

[Collection("Runtime hook fixture")]
public class PostDrawTilesCacheTests
{
    private const BindingFlags Any =
        BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly Type Hooks = typeof(PostDrawTilesCacheHooks);

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)] // Foliage drawn outside SpriteBatch: replaying would make it vanish.
    public void PassIsCachedOnlyWhenAllFoliageWentThroughSpriteBatch(bool litNatureShader, bool expectCached)
    {
        Type slotType = Hooks.GetNestedType("LayerSlot", Any)!;
        object slot = Activator.CreateInstance(slotType, typeof(int), typeof(object), false)!;
        Set("_activeSlot", slot);
        Set("_inPostDraw", true);
        Set("_captureAborted", false);
        Set("_captureBatchCount", 1); // First batch (vines, banners...) was already captured.
        try
        {
            if (litNatureShader) Call("DrawWithLitNatureShaderPrefix");
            Call("PostDrawTilesFinalizer", new object?[] { null });

            Assert.Equal(expectCached, (bool)slotType.GetField("Valid", Any)!.GetValue(slot)!);
        }
        finally
        {
            Set("_captureAborted", false);
            Set("_captureBatchCount", 0);
            PostDrawTilesCacheHooks.Reset();
            PostDrawTilesCacheHooks.ResetStats();
        }
    }

    private static void Set(string field, object value) => Hooks.GetField(field, Any)!.SetValue(null, value);

    private static void Call(string method, object?[]? args = null) => Hooks.GetMethod(method, Any)!.Invoke(null, args);
}
