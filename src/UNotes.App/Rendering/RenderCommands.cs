using UNotes.Core.Geometry;
using UNotes.Core.Model;
using UNotes.Core.Pdf;
using UNotes.Core.Settings;

namespace UNotes.App.Rendering;

public enum ActiveInteractionMode : byte
{
    Ink = 0,
    Eraser = 1,
    Shapes = 2,
    Lasso = 3,
    TextBox = 4,
    Tape = 5,
    Laser = 6,
    SelectMove = 7
}

public enum LaserMode : byte
{
    Dot = 0,
    Trail = 1
}

public enum DirectShapeTool : byte
{
    AutoSnap = 0,
    Line = 1,
    Rectangle = 2,
    Circle = 3,
    Triangle = 4
}

public enum BinderTabButton : byte
{
    None = 0,
    AddAfter = 1,
    Menu = 2,
    MoveUp = 3,
    MoveDown = 4
}

public sealed record BinderTabOverlayState(
    int HoveredPageIndex,
    BinderTabButton HoveredButton,
    int TotalPageCount);

public static class BinderTabLayout
{
    public const float TabHeight = 24f;
    public const float TagWidth = 32f;
    public const float ButtonWidth = 25f;
    public const float TabWidth = TagWidth + ButtonWidth * 4f; // 132 DIP
    public const float BottomCornerRadius = 8f;

    public static (float X, float Y) GetZoneHorizontalBounds(float tabX, BinderTabButton button) => button switch
    {
        BinderTabButton.AddAfter => (tabX + TagWidth, ButtonWidth),
        BinderTabButton.Menu => (tabX + TagWidth + ButtonWidth, ButtonWidth),
        BinderTabButton.MoveUp => (tabX + TagWidth + ButtonWidth * 2f, ButtonWidth),
        BinderTabButton.MoveDown => (tabX + TagWidth + ButtonWidth * 3f, ButtonWidth),
        _ => (tabX, TagWidth)
    };

    public static BinderTabButton HitTestZone(float localX)
    {
        if (localX < 0f || localX > TabWidth) return BinderTabButton.None;
        if (localX < TagWidth) return BinderTabButton.None;
        int idx = (int)((localX - TagWidth) / ButtonWidth);
        return idx switch
        {
            0 => BinderTabButton.AddAfter,
            1 => BinderTabButton.Menu,
            2 => BinderTabButton.MoveUp,
            3 => BinderTabButton.MoveDown,
            _ => BinderTabButton.None
        };
    }
}

public abstract record RenderCmd;

public sealed record ResizeCmd(float WidthDip, float HeightDip, float Dpi, long Generation, bool IsZoomWindow = false) : RenderCmd;
public sealed record SetToolCmd(StrokeTool Tool, bool IsEraser) : RenderCmd;
public sealed record SetInteractionModeCmd(ActiveInteractionMode Mode) : RenderCmd;
public sealed record SetDirectShapeToolCmd(DirectShapeTool Shape) : RenderCmd;
public sealed record SetShapeFillCmd(bool Enabled) : RenderCmd;
public sealed record SetShapeFillOpacityCmd(float Opacity) : RenderCmd;
public sealed record SetLassoFilterCmd(LassoFilter Filter) : RenderCmd;
public sealed record SetLaserModeCmd(LaserMode Mode) : RenderCmd;
public sealed record SetEraserModeCmd(EraserMode Mode) : RenderCmd;
public sealed record SetHighlighterOnlyCmd(bool HighlighterOnly) : RenderCmd;
public sealed record SetHighlighterSnapCmd(bool Enabled) : RenderCmd;
public sealed record SetPenStyleCmd(uint ColorArgb, float BaseWidth, float TipSharpness = 0.55f, bool ForHighlighter = false) : RenderCmd;
public sealed record SetPaperStyleCmd(PaperTemplate Template, PaperColor PaperColor) : RenderCmd;
public sealed record SetPagesCmd(IReadOnlyList<PageModel> Pages, ScrollDirection ScrollDirection) : RenderCmd;
public sealed record NavigateToPageCmd(int PageIndex) : RenderCmd;
public sealed record SetReadOnlyCmd(bool ReadOnly) : RenderCmd;
public sealed record SetAutoDeselectEraserCmd(bool Enabled) : RenderCmd;
public sealed record SetZoomAutoAdvanceCmd(bool Enabled) : RenderCmd;
public sealed record SetCanvasModeCmd(CanvasMode Mode) : RenderCmd;
public sealed record LoadStrokesCmd(IReadOnlyList<Stroke> Strokes, bool ReplaceExisting) : RenderCmd;
public sealed record ApplyStrokeMutationCmd(IReadOnlyList<Stroke>? Added, IReadOnlyList<Guid>? DeletedIds) : RenderCmd;
public sealed record LoadCanvasObjectsCmd(IReadOnlyList<CanvasObject> Objects, bool ReplaceExisting) : RenderCmd;
public sealed record UpsertCanvasObjectsCmd(IReadOnlyList<CanvasObject> Objects) : RenderCmd;
public sealed record DeleteCanvasObjectsCmd(IReadOnlyList<Guid> Ids) : RenderCmd;
public sealed record ClearPageCmd(int? PageIndex = null) : RenderCmd;
public sealed record SetPdfBackgroundCmd(PdfRenderedTile? Tile) : RenderCmd;
public sealed record SetPdfPageTileCmd(int PageIndex, PdfRenderedTile Tile) : RenderCmd;
public sealed record SetHasPdfDocumentCmd(bool HasPdf, int PdfPageCount) : RenderCmd;
public sealed record SetPdfTextSelectionCmd(IReadOnlyList<RectD> WorldRects) : RenderCmd;
public sealed record LassoRecolorCmd(uint ColorArgb) : RenderCmd;
public sealed record LassoDeleteCmd : RenderCmd;
public sealed record LassoCutCmd : RenderCmd;
public sealed record LassoCopyCmd : RenderCmd;
public sealed record LassoPasteCmd(IReadOnlyList<Stroke> Strokes, IReadOnlyList<CanvasObject> Objects) : RenderCmd;
public sealed record ClearLassoSelectionCmd : RenderCmd;
public sealed record QueryCameraStateCmd(TaskCompletionSource<CameraStateSnapshot> Completion) : RenderCmd;
public sealed record SetZoomWindowEnabledCmd(bool Enabled) : RenderCmd;
public sealed record AdvanceZoomWindowCmd(double DeltaWorldX, double DeltaWorldY) : RenderCmd;
public sealed record SetPenButtonMappingsCmd(PenButtonAction Button1, PenButtonAction Button2) : RenderCmd;
public sealed record SetStabilizationCmd(double Strength) : RenderCmd;
public sealed record SetSmartInkGesturesCmd(bool Enabled) : RenderCmd;
public sealed record SetRulerVisibleCmd(bool Visible) : RenderCmd;
public sealed record QueryLassoSelectionCmd(TaskCompletionSource<(IReadOnlyList<Stroke> Strokes, IReadOnlyList<CanvasObject> Objects)> Completion) : RenderCmd;
public sealed record SetCameraZoomCmd(double Zoom, bool FitToWidth = false) : RenderCmd;
public sealed record ZoomByFactorCmd(double Factor) : RenderCmd;
public sealed record SetCanvasBackdropColorCmd(uint Argb) : RenderCmd;
public sealed record SetCameraWorldPosCmd(double? WorldX, double? WorldY, long Generation = 0) : RenderCmd;
public sealed record SetAllowWritingOutsidePageBoundsCmd(bool Allow) : RenderCmd;
public sealed record FocusLostCmd : RenderCmd;
public sealed record SimulateDeviceLostCmd(TaskCompletionSource<(bool Succeeded, double ElapsedMs)> Completion) : RenderCmd;
public sealed record SnapshotDocumentCmd(TaskCompletionSource<IReadOnlyList<Stroke>> Completion) : RenderCmd;
public sealed record ResetFrameStatsCmd : RenderCmd;
public sealed record ShutdownCmd : RenderCmd;

public sealed record CameraStateSnapshot(
    double WorldX,
    double WorldY,
    double Zoom,
    float ViewportWidthDip,
    float ViewportHeightDip,
    int ActivePageIndex,
    RectD ActivePageRect);

public sealed record CameraViewportSnapshot(
    double WorldX,
    double WorldY,
    double Zoom,
    double ViewportWidthDip,
    double ViewportHeightDip,
    RectD TotalWorldBounds,
    RectD AnchorPageWorldRect,
    int ActivePageIndex,
    CanvasMode CanvasMode,
    long LastCameraPosGeneration = 0);

public sealed record LassoOverlayState(
    IReadOnlyList<(double X, double Y)>? DrawingLoop,
    RectD? SelectionBounds);

public sealed record LaserOverlayState(
    LaserMode Mode,
    (double X, double Y)? ActiveDot,
    IReadOnlyList<(double X, double Y, float Alpha)>? TrailPoints);

public sealed record TelemetrySnapshot(
    double InputHz,
    double FrameP50Ms,
    double FrameP95Ms,
    double FrameP99Ms,
    double LastEraseMs,
    int LastDirtyTiles,
    double ResidentVramMb,
    int ResidentTileCount,
    int ActiveStrokeCount,
    long FramesRendered,
    bool SwapChainAttached,
    bool DeviceLostRecoverySucceeded,
    double DeviceLostRecoveryMs,
    CanvasMode CanvasMode,
    string ActiveToolLabel,
    double Zoom = 1.0,
    int ActivePageIndex = 0);
