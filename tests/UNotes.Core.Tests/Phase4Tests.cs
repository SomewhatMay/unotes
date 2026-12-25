using UNotes.Core.Camera;
using UNotes.Core.Geometry;
using UNotes.Core.Model;
using UNotes.Core.Settings;
using Xunit;

namespace UNotes.Core.Tests;

public sealed class Phase4Tests
{
    [Fact]
    public void AppSettings_ThemeMode_AllowOutsidePageBounds_AndSwappedPenButtons_RoundTripAndClone()
    {
        var defaults = new AppSettings();
        Assert.Equal(AppThemeMode.System, defaults.ThemeMode);
        Assert.False(defaults.AllowWritingOutsidePageBounds);
        Assert.Equal(PenButtonAction.Lasso, defaults.PenButton1Action);
        Assert.Equal(PenButtonAction.Eraser, defaults.PenButton2Action);

        var custom = defaults.Clone();
        custom.ThemeMode = AppThemeMode.Dark;
        custom.AllowWritingOutsidePageBounds = true;

        var cloned = custom.Clone();
        Assert.Equal(AppThemeMode.Dark, cloned.ThemeMode);
        Assert.True(cloned.AllowWritingOutsidePageBounds);
        Assert.Equal(PenButtonAction.Lasso, cloned.PenButton1Action);
        Assert.Equal(PenButtonAction.Eraser, cloned.PenButton2Action);

        string tempPath = Path.Combine(Path.GetTempPath(), $"unotes-phase4-settings-{Guid.NewGuid():N}.json");
        try
        {
            custom.Save(tempPath);
            var loaded = AppSettings.Load(tempPath);
            Assert.Equal(AppThemeMode.Dark, loaded.ThemeMode);
            Assert.True(loaded.AllowWritingOutsidePageBounds);
            Assert.Equal(PenButtonAction.Lasso, loaded.PenButton1Action);
            Assert.Equal(PenButtonAction.Eraser, loaded.PenButton2Action);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void RulerState_ProjectOntoAngleRay_ProjectsArbitraryAnchorForwardAndBackward()
    {
        var ruler = new RulerState { IsVisible = true, CenterX = 900, CenterY = 900 };

        // 0 degrees (horizontal): anchor at (120, 240), pointer at (320, 310) -> (320, 240)
        ruler.AngleDegrees = 0.0;
        ruler.ProjectOntoAngleRay(120, 240, 320, 310, out double sx, out double sy);
        Assert.Equal(320.0, sx, 6);
        Assert.Equal(240.0, sy, 6);

        // Moving left (negative direction along ray) works identically
        ruler.ProjectOntoAngleRay(120, 240, 20, 190, out sx, out sy);
        Assert.Equal(20.0, sx, 6);
        Assert.Equal(240.0, sy, 6);

        // 90 degrees (vertical): anchor at (100, 100), pointer at (180, 250) -> (100, 250)
        ruler.AngleDegrees = 90.0;
        ruler.ProjectOntoAngleRay(100, 100, 180, 250, out sx, out sy);
        Assert.Equal(100.0, sx, 6);
        Assert.Equal(250.0, sy, 6);

        // 45 degrees: anchor at (0, 0), pointer at (100, 0) -> projection onto (1/sqrt2, 1/sqrt2) is (50, 50)
        ruler.AngleDegrees = 45.0;
        ruler.ProjectOntoAngleRay(0, 0, 100, 0, out sx, out sy);
        Assert.Equal(50.0, sx, 6);
        Assert.Equal(50.0, sy, 6);
    }

    [Fact]
    public void ViewportCamera_ClampToBounds_CentersWideViewportAndClampsFixedPagesOnly()
    {
        var bounds = new RectD(0, 0, 794, 1123);

        // 1. Viewport wider than padded bounds -> centers horizontally
        var wideCam = new ViewportCamera
        {
            Mode = CanvasMode.FixedPages,
            ViewportWidthDip = 1280,
            ViewportHeightDip = 800,
            WorldX = -5000,
            WorldY = -5000
        };
        wideCam.ClampToBounds(bounds, padX: 80, padTop: 64, padBottom: 110);
        Assert.Equal((794.0 - 1280.0) * 0.5, wideCam.WorldX, 6);
        Assert.Equal(-64.0, wideCam.WorldY, 6);

        // 2. Scroll past bottom -> clamps to maxY = 1123 + 110 - 800 = 433
        wideCam.WorldY = 9999;
        wideCam.ClampToBounds(bounds, padX: 80, padTop: 64, padBottom: 110);
        Assert.Equal(1123.0 + 110.0 - 800.0, wideCam.WorldY, 6);

        // 3. Zoomed-in viewport narrower than padded bounds -> clamps X to [minX, maxX]
        var zoomedCam = new ViewportCamera
        {
            Mode = CanvasMode.FixedPages,
            ViewportWidthDip = 800,
            ViewportHeightDip = 600,
            WorldX = 5000,
            WorldY = 5000
        };
        zoomedCam.SetZoomDirect(2.0); // viewW = 400, viewH = 300
        zoomedCam.ClampToBounds(bounds, padX: 80, padTop: 64, padBottom: 110);
        Assert.Equal(794.0 + 80.0 - 400.0, zoomedCam.WorldX, 6);
        Assert.Equal(1123.0 + 110.0 - 300.0, zoomedCam.WorldY, 6);

        // 4. InfiniteCanvas mode -> never clamps
        var infCam = new ViewportCamera
        {
            Mode = CanvasMode.InfiniteCanvas,
            ViewportWidthDip = 1280,
            ViewportHeightDip = 800,
            WorldX = 50000,
            WorldY = -50000
        };
        infCam.ClampToBounds(bounds);
        Assert.Equal(50000.0, infCam.WorldX, 6);
        Assert.Equal(-50000.0, infCam.WorldY, 6);
    }
}
