using UNotes.Core.Model;
using UNotes.Core.Pdf;

namespace UNotes.App.Rendering;

public abstract record RenderCmd;

public sealed record ResizeCmd(float WidthDip, float HeightDip, float Dpi, long Generation, bool IsZoomWindow = false) : RenderCmd;
public sealed record SetToolCmd(StrokeTool Tool, bool IsEraser) : RenderCmd;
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
public sealed record ClearPageCmd(int? PageIndex = null) : RenderCmd;
public sealed record SetPdfBackgroundCmd(PdfRenderedTile? Tile) : RenderCmd;
public sealed record SetZoomWindowEnabledCmd(bool Enabled) : RenderCmd;
public sealed record AdvanceZoomWindowCmd(double DeltaWorldX, double DeltaWorldY) : RenderCmd;
public sealed record FocusLostCmd : RenderCmd;
public sealed record SimulateDeviceLostCmd(TaskCompletionSource<(bool Succeeded, double ElapsedMs)> Completion) : RenderCmd;
public sealed record SnapshotDocumentCmd(TaskCompletionSource<IReadOnlyList<Stroke>> Completion) : RenderCmd;
public sealed record ResetFrameStatsCmd : RenderCmd;
public sealed record ShutdownCmd : RenderCmd;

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
    string ActiveToolLabel);
