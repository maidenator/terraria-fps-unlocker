using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests.MouseFixture;

public enum ButtonState { Released, Pressed }

public struct Scale { public float X, Y; }

public struct MouseState
{
    public MouseState(int x, int y, int scrollWheel, ButtonState left, ButtonState middle, ButtonState right, ButtonState x1, ButtonState x2)
    {
        X = x; Y = y; ScrollWheelValue = scrollWheel;
        LeftButton = left; MiddleButton = middle; RightButton = right; XButton1 = x1; XButton2 = x2;
    }

    public int X { get; }
    public int Y { get; }
    public int ScrollWheelValue { get; }
    public ButtonState LeftButton { get; }
    public ButtonState MiddleButton { get; }
    public ButtonState RightButton { get; }
    public ButtonState XButton1 { get; }
    public ButtonState XButton2 { get; }
}

public static class Mouse
{
    public static MouseState Hardware;
    public static MouseState GetState() => Hardware;
}

public static class PlayerInput
{
    public static int MouseX, MouseY, Updates, Caches;
    public static MouseState MouseInfo;
    public static Scale RawMouseScale;
    private static void UpdateMainMouse() => Updates = MouseX * 10000 + MouseY;
    private static void CacheMousePositionForZoom() => Caches = Updates + 1;
}

public class MouseRefreshDelegateTests
{
    private sealed class MissingMembers { }

    [Fact]
    public void Refresh_MovesCursorButKeepsButtonsAndScroll_WithoutAllocating()
    {
        PlayerInput.RawMouseScale = new Scale { X = 1.5f, Y = 0.5f };
        PlayerInput.MouseInfo = new MouseState(1, 2, 240, ButtonState.Pressed, ButtonState.Released, ButtonState.Pressed, ButtonState.Released, ButtonState.Pressed);
        // Different buttons and scroll on the hardware must wait for the next tick.
        Mouse.Hardware = new MouseState(101, 51, 999, ButtonState.Released, ButtonState.Pressed, ButtonState.Released, ButtonState.Pressed, ButtonState.Released);

        Action? refresh = MouseRefreshDelegate.Build(typeof(PlayerInput));
        Assert.NotNull(refresh);
        refresh();

        Assert.Equal(151, PlayerInput.MouseX); // 151.5 truncates, as the reflection path did.
        Assert.Equal(25, PlayerInput.MouseY);
        Assert.Equal(new MouseState(101, 51, 240, ButtonState.Pressed, ButtonState.Released, ButtonState.Pressed, ButtonState.Released, ButtonState.Pressed), PlayerInput.MouseInfo);
        Assert.Equal(1510025, PlayerInput.Updates);
        Assert.Equal(1510026, PlayerInput.Caches); // Runs after UpdateMainMouse.

        AllocationTestHelper.AssertZeroAllocations(() => { for (int i = 0; i < 1000; i++) refresh(); });
    }

    [Fact]
    public void Build_ReturnsNull_WhenMembersAreMissing()
    {
        Assert.Null(MouseRefreshDelegate.Build(typeof(MissingMembers)));
        Assert.Null(MouseRefreshDelegate.Build(null));
    }
}
