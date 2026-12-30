using UNotes.Core.Input;
using UNotes.Core.Settings;
using Xunit;

namespace UNotes.Core.Tests;

public sealed class GestureArbiterTests
{
    private static RawInputSample Touch(uint id, PointerAction action, float x, float y, long ts = 1000) =>
        new(id, InputDeviceKind.Touch, action, x, y, 0.5f, 0f, 0f,
            isBarrelButtonPressed: false, isEraserTail: false, isMiddleButtonPressed: false,
            isCtrlPressed: false, isSpacePressed: false, wheelDelta: 0, timestampUs: ts);

    private static RawInputSample Pen(uint id, PointerAction action, float x, float y, long ts = 1000) =>
        new(id, InputDeviceKind.Pen, action, x, y, 0.6f, 0f, 0f,
            isBarrelButtonPressed: false, isEraserTail: false, isMiddleButtonPressed: false,
            isCtrlPressed: false, isSpacePressed: false, wheelDelta: 0, timestampUs: ts);

    [Fact]
    public void AppSettings_SingleFingerTouchScroll_DefaultsTrue_ClonesAndPersists()
    {
        var defaults = new AppSettings();
        Assert.True(defaults.SingleFingerTouchScroll);

        defaults.SingleFingerTouchScroll = false;
        var clone = defaults.Clone();
        Assert.False(clone.SingleFingerTouchScroll);

        string tempFile = Path.Combine(Path.GetTempPath(), $"unotes-settings-{Guid.NewGuid():N}.json");
        try
        {
            defaults.Save(tempFile);
            var reloaded = AppSettings.Load(tempFile);
            Assert.False(reloaded.SingleFingerTouchScroll);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void GestureArbiter_SingleFingerTouchScrollOn_PansInsteadOfDrawing_WhilePenWrites()
    {
        var arbiter = new GestureArbiter();
        Assert.True(arbiter.SingleFingerTouchScroll);

        // Single-finger touch pans/scrolls directly
        var down = arbiter.Process(Touch(10, PointerAction.Pressed, 100, 200));
        Assert.Equal(ArbiterActionKind.None, down.Kind);

        var move = arbiter.Process(Touch(10, PointerAction.Moved, 125, 160));
        Assert.Equal(ArbiterActionKind.PanDelta, move.Kind);
        Assert.Equal(25f, move.DeltaX, precision: 3);
        Assert.Equal(-40f, move.DeltaY, precision: 3);

        var up = arbiter.Process(Touch(10, PointerAction.Released, 125, 160));
        Assert.Equal(ArbiterActionKind.None, up.Kind);

        // Pen still draws normally
        var penDown = arbiter.Process(Pen(20, PointerAction.Pressed, 50, 50));
        Assert.Equal(ArbiterActionKind.DrawStart, penDown.Kind);
        var penMove = arbiter.Process(Pen(20, PointerAction.Moved, 60, 65));
        Assert.Equal(ArbiterActionKind.DrawMove, penMove.Kind);
        var penUp = arbiter.Process(Pen(20, PointerAction.Released, 60, 65));
        Assert.Equal(ArbiterActionKind.DrawEnd, penUp.Kind);
    }

    [Fact]
    public void GestureArbiter_SingleFingerTouchScrollOff_DrawsWithFinger_AndTwoFingerPinchStillWorks()
    {
        var arbiter = new GestureArbiter { SingleFingerTouchScroll = false };

        var down = arbiter.Process(Touch(1, PointerAction.Pressed, 100, 100));
        Assert.Equal(ArbiterActionKind.DrawStart, down.Kind);

        var move = arbiter.Process(Touch(1, PointerAction.Moved, 120, 110));
        Assert.Equal(ArbiterActionKind.DrawMove, move.Kind);

        var up = arbiter.Process(Touch(1, PointerAction.Released, 120, 110));
        Assert.Equal(ArbiterActionKind.DrawEnd, up.Kind);

        // Second finger landing mid-stroke cancels ink and transitions seamlessly to pinch-zoom
        var down1 = arbiter.Process(Touch(2, PointerAction.Pressed, 100, 100));
        Assert.Equal(ArbiterActionKind.DrawStart, down1.Kind);

        var down2 = arbiter.Process(Touch(3, PointerAction.Pressed, 200, 100));
        Assert.Equal(ArbiterActionKind.DrawCancel, down2.Kind);

        var pinch = arbiter.Process(Touch(3, PointerAction.Moved, 260, 100));
        Assert.Equal(ArbiterActionKind.ZoomAt, pinch.Kind);
        Assert.True(pinch.ZoomFactor > 1.0f);
    }
}
