using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.Graphics.Canvas;
using UNotes.App.Input;
using UNotes.Core.Benchmarks;
using UNotes.Core.Camera;
using UNotes.Core.Geometry;
using UNotes.Core.Model;

namespace UNotes.App.Rendering;

/// <summary>
/// Strict single-owner render thread consuming immutable RenderCmds and RawInputSamples.
/// Owns TiledInkRenderer, RTreeIndex, EraseEngine, ViewportCamera, ZoomCamera, and PageLayoutEngine.
/// </summary>
public sealed class RenderThread : IDisposable
{
    private readonly Channel<RenderCmd> _cmdChannel = Channel.CreateUnbounded<RenderCmd>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Channel<RawInputSample> _inputChannel = Channel.CreateUnbounded<RawInputSample>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    private readonly TiledInkRenderer _renderer;
    private readonly Thread _thread;
    private readonly RTreeIndex _spatialIndex = new();
    private readonly EraseEngine _eraseEngine = new();
    private readonly GestureArbiter _arbiter = new();
    private readonly StrokeStabilizer _stabilizer = new();
    private readonly PageLayoutEngine _pageLayout = new();
    private readonly List<Stroke> _strokes = new();
    private readonly Dictionary<Guid, Stroke> _strokesById = new();
    private List<PageModel> _pages = new();

    private readonly ViewportCamera _mainCamera = new();
    private readonly ViewportCamera _zoomCamera = new() { ViewportWidthDip = 420, ViewportHeightDip = 200 };

    private StrokeTool _activeTool = StrokeTool.FountainPen;
    private StrokeTool _lastNonEraserTool = StrokeTool.FountainPen;
    private EraserMode _eraserMode = EraserMode.Stroke;
    private bool _highlighterOnly;
    private bool _highlighterSnap;
    private bool _autoDeselectEraser;
    private bool _zoomWindowEnabled;
    private bool _zoomAutoAdvance = true;
    private PaperTemplate _paperTemplate = PaperTemplate.Ruled;
    private PaperColor _paperColor = PaperColor.White;

    private uint _penColorArgb = 0xFF1A1A2E;
    private float _penBaseWidth = 2.8f;
    private float _penTipSharpness = 0.55f;
    private uint _highlighterColorArgb = 0x66FFE600;
    private float _highlighterBaseWidth = 18.0f;

    private long _nextZOrder = 1;
    private long _latestMainResizeGen;
    private long _latestZoomResizeGen;

    // Wet active stroke state
    private readonly List<(double X, double Y, float Pressure, float TiltX, float TiltY, long TsUs)> _wetPoints = new(256);
    private Stroke? _wetStrokePreview;
    private bool _isErasing;
    private double _lastEraseWorldX;
    private double _lastEraseWorldY;
    private readonly List<Stroke> _eraseGestureRemoved = new();
    private readonly List<Stroke> _eraseGestureAdded = new();

    // Telemetry ring buffers
    private readonly double[] _frameTimesMs = new double[240];
    private int _frameTimeIdx;
    private int _frameTimeCount;
    private long _framesRendered;
    private long _inputSamplesInWindow;
    private long _inputWindowStartTicks = Stopwatch.GetTimestamp();
    private double _currentInputHz;
    private double _lastEraseMs;
    private int _lastDirtyTiles;
    private bool _deviceLostRecovered;
    private double _deviceLostRecoveryMs;
    private volatile bool _running;

    private TelemetrySnapshot _latestTelemetry;

    public ChannelWriter<RenderCmd> Commands => _cmdChannel.Writer;
    public ChannelWriter<RawInputSample> Inputs => _inputChannel.Writer;
    public TelemetrySnapshot LatestTelemetry => _latestTelemetry;

    public Action<Stroke, Guid?>? OnStrokeCommitted { get; set; }
    public Action<IReadOnlyList<Stroke>, IReadOnlyList<Stroke>>? OnEraseCommitted { get; set; }
    public Action? OnEraserAutoDeselected { get; set; }

    public RenderThread(
        Action<CanvasSwapChain?> attachMainSwapChain,
        Action<CanvasSwapChain?> attachZoomSwapChain)
    {
        _renderer = new TiledInkRenderer(attachMainSwapChain, attachZoomSwapChain);
        _zoomCamera.SetZoomDirect(2.5);
        _zoomCamera.WorldX = 60;
        _zoomCamera.WorldY = 60;

        _pages.Add(new PageModel { PageIndex = 0 });
        _pageLayout.UpdateLayout(_pages, ScrollDirection.Vertical);

        _latestTelemetry = new TelemetrySnapshot(
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, false, false, 0, CanvasMode.FixedPages, "Fountain Pen");

        _thread = new Thread(RunLoop)
        {
            IsBackground = true,
            Name = "UNotes.RenderThread",
            Priority = ThreadPriority.AboveNormal
        };
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        _thread.Start();
    }

    private void RunLoop()
    {
        try
        {
            _renderer.InitializeDevice(1280, 800, 96);
            double ticksToMs = 1000.0 / Stopwatch.Frequency;
            bool dirty = true;

            while (_running)
            {
                bool processedAny = false;

                while (_cmdChannel.Reader.TryRead(out var cmd))
                {
                    processedAny = true;
                    if (cmd is ShutdownCmd)
                    {
                        _running = false;
                        break;
                    }
                    HandleCommand(cmd);
                    dirty = true;
                }

                if (!_running) break;

                while (_inputChannel.Reader.TryRead(out var sample))
                {
                    processedAny = true;
                    _inputSamplesInWindow++;
                    HandleInputSample(in sample);
                    dirty = true;
                }

                long nowTicks = Stopwatch.GetTimestamp();
                double elapsedSec = (nowTicks - _inputWindowStartTicks) / (double)Stopwatch.Frequency;
                if (elapsedSec >= 0.25)
                {
                    _currentInputHz = _inputSamplesInWindow / elapsedSec;
                    _inputSamplesInWindow = 0;
                    _inputWindowStartTicks = nowTicks;
                }

                if (dirty && _renderer.IsDeviceReady)
                {
                    long f0 = Stopwatch.GetTimestamp();
                    RectD? zoomBox = _zoomWindowEnabled ? _zoomCamera.GetVisibleWorldRect() : null;
                    _renderer.RenderMainFrame(
                        _mainCamera, _spatialIndex, _wetStrokePreview, _paperTemplate, zoomBox,
                        _paperColor, _pageLayout.Layouts, _pages);
                    if (_zoomWindowEnabled)
                    {
                        _renderer.RenderZoomFrame(
                            _zoomCamera, _spatialIndex, _wetStrokePreview, _paperTemplate,
                            _paperColor, _pageLayout.Layouts, _pages, _zoomAutoAdvance);
                    }
                    long f1 = Stopwatch.GetTimestamp();

                    double frameMs = (f1 - f0) * ticksToMs;
                    _frameTimesMs[_frameTimeIdx] = frameMs;
                    _frameTimeIdx = (_frameTimeIdx + 1) % _frameTimesMs.Length;
                    if (_frameTimeCount < _frameTimesMs.Length) _frameTimeCount++;
                    _framesRendered++;
                    dirty = false;

                    UpdateTelemetrySnapshot();
                }

                if (!processedAny)
                {
                    Thread.Sleep(2);
                }
            }
        }
        finally
        {
            _renderer.Dispose();
        }
    }

    private void HandleCommand(RenderCmd cmd)
    {
        switch (cmd)
        {
            case ResizeCmd r:
                if (r.IsZoomWindow)
                {
                    if (r.Generation < _latestZoomResizeGen) return;
                    _latestZoomResizeGen = r.Generation;
                    _zoomCamera.ViewportWidthDip = r.WidthDip;
                    _zoomCamera.ViewportHeightDip = r.HeightDip;
                    _renderer.ResizeZoom(r.WidthDip, r.HeightDip, r.Dpi);
                }
                else
                {
                    if (r.Generation < _latestMainResizeGen) return;
                    _latestMainResizeGen = r.Generation;
                    _mainCamera.ViewportWidthDip = r.WidthDip;
                    _mainCamera.ViewportHeightDip = r.HeightDip;
                    _renderer.ResizeMain(r.WidthDip, r.HeightDip, r.Dpi);
                }
                break;

            case SetToolCmd t:
                _activeTool = t.Tool;
                if (!t.IsEraser) _lastNonEraserTool = t.Tool;
                _arbiter.IsPenToolEraser = t.IsEraser;
                break;

            case SetEraserModeCmd em:
                _eraserMode = em.Mode;
                _arbiter.IsPenToolEraser = true;
                break;

            case SetHighlighterOnlyCmd hl:
                _highlighterOnly = hl.HighlighterOnly;
                break;

            case SetHighlighterSnapCmd hs:
                _highlighterSnap = hs.Enabled;
                break;

            case SetPenStyleCmd ps:
                if (ps.ForHighlighter)
                {
                    _highlighterColorArgb = ps.ColorArgb;
                    _highlighterBaseWidth = ps.BaseWidth;
                }
                else
                {
                    _penColorArgb = ps.ColorArgb;
                    _penBaseWidth = ps.BaseWidth;
                    _penTipSharpness = ps.TipSharpness;
                }
                break;

            case SetPaperStyleCmd paper:
                _paperTemplate = paper.Template;
                _paperColor = paper.PaperColor;
                foreach (var p in _pages)
                {
                    p.Template = paper.Template;
                    p.PaperColor = paper.PaperColor;
                }
                _renderer.InvalidateAllTiles();
                break;

            case SetPagesCmd pagesCmd:
                _pages = pagesCmd.Pages.ToList();
                _pageLayout.UpdateLayout(_pages, pagesCmd.ScrollDirection);
                _renderer.InvalidateAllTiles();
                break;

            case NavigateToPageCmd nav:
                if (_mainCamera.Mode == CanvasMode.FixedPages && _pageLayout.Layouts.Count > 0)
                {
                    var rect = _pageLayout.GetPageRect(nav.PageIndex);
                    double viewportWorldWidth = _mainCamera.ViewportWidthDip / _mainCamera.Zoom;
                    _mainCamera.WorldX = viewportWorldWidth >= rect.Width
                        ? rect.MinX + (rect.Width - viewportWorldWidth) * 0.5
                        : rect.MinX - (16.0 / _mainCamera.Zoom);
                    _mainCamera.WorldY = rect.MinY - (84.0 / _mainCamera.Zoom);
                }
                break;

            case SetReadOnlyCmd ro:
                _arbiter.IsReadOnly = ro.ReadOnly;
                if (ro.ReadOnly)
                {
                    _wetPoints.Clear();
                    _wetStrokePreview = null;
                    _isErasing = false;
                }
                break;

            case SetAutoDeselectEraserCmd ad:
                _autoDeselectEraser = ad.Enabled;
                break;

            case SetZoomAutoAdvanceCmd za:
                _zoomAutoAdvance = za.Enabled;
                break;

            case SetCanvasModeCmd cm:
                _mainCamera.Mode = cm.Mode;
                _zoomCamera.Mode = cm.Mode;
                if (cm.Mode == CanvasMode.InfiniteCanvas && _paperTemplate == PaperTemplate.Ruled)
                {
                    _paperTemplate = PaperTemplate.Grid;
                }
                _renderer.ClearHotRing();
                _renderer.InvalidateAllTiles();
                break;

            case LoadStrokesCmd load:
                if (load.ReplaceExisting)
                {
                    _strokes.Clear();
                    _strokesById.Clear();
                    _spatialIndex.Clear();
                }
                foreach (var incoming in load.Strokes)
                {
                    var s = incoming.Clone();
                    _strokes.Add(s);
                    _strokesById[s.Id] = s;
                    if (s.ZOrder >= _nextZOrder) _nextZOrder = s.ZOrder + 1;
                }
                _spatialIndex.BulkLoad(_strokes.Where(s => !s.IsDeleted));
                _renderer.ClearHotRing();
                _renderer.InvalidateAllTiles();
                break;

            case ApplyStrokeMutationCmd mut:
                if (mut.DeletedIds != null)
                {
                    foreach (var id in mut.DeletedIds)
                    {
                        if (_strokesById.TryGetValue(id, out var existing))
                        {
                            existing.IsDeleted = true;
                            _spatialIndex.Remove(id);
                            if (!_renderer.RemoveFromHotRing(id))
                            {
                                _renderer.InvalidateWorldRect(0, existing.Bounds);
                            }
                        }
                    }
                }
                if (mut.Added != null)
                {
                    foreach (var incoming in mut.Added)
                    {
                        var owned = incoming.Clone(isDeleted: false);
                        if (_strokesById.TryGetValue(owned.Id, out var existing))
                        {
                            int idx = _strokes.IndexOf(existing);
                            if (idx >= 0) _strokes[idx] = owned;
                            else _strokes.Add(owned);
                            _strokesById[owned.Id] = owned;
                        }
                        else
                        {
                            _strokes.Add(owned);
                            _strokesById[owned.Id] = owned;
                        }
                        _spatialIndex.Insert(owned);
                        if (owned.Tool != StrokeTool.Highlighter)
                        {
                            _renderer.PromoteToHotRing(owned);
                        }
                        else
                        {
                            _renderer.InvalidateWorldRect(0, owned.Bounds);
                        }
                    }
                }
                break;

            case ClearPageCmd clear:
                if (clear.PageIndex.HasValue)
                {
                    int targetPage = clear.PageIndex.Value;
                    var removed = new List<Stroke>();
                    foreach (var s in _strokes)
                    {
                        if (!s.IsDeleted && s.PageIndex == targetPage)
                        {
                            s.IsDeleted = true;
                            _spatialIndex.Remove(s.Id);
                            removed.Add(s.Clone(isDeleted: true));
                        }
                    }
                    if (removed.Count > 0)
                    {
                        OnEraseCommitted?.Invoke(removed, Array.Empty<Stroke>());
                    }
                }
                else
                {
                    var removed = _strokes.Where(s => !s.IsDeleted).Select(s => s.Clone(isDeleted: true)).ToList();
                    _strokes.Clear();
                    _strokesById.Clear();
                    _spatialIndex.Clear();
                    if (removed.Count > 0)
                    {
                        OnEraseCommitted?.Invoke(removed, Array.Empty<Stroke>());
                    }
                }
                _wetPoints.Clear();
                _wetStrokePreview = null;
                _renderer.ClearHotRing();
                _renderer.InvalidateAllTiles();
                break;

            case SetPdfBackgroundCmd pdf:
                _renderer.SetPdfBackground(pdf.Tile);
                break;

            case SetZoomWindowEnabledCmd z:
                _zoomWindowEnabled = z.Enabled;
                break;

            case AdvanceZoomWindowCmd adv:
                _zoomCamera.WorldX += adv.DeltaWorldX;
                _zoomCamera.WorldY += adv.DeltaWorldY;
                break;

            case FocusLostCmd:
                var cancelAction = _arbiter.ResetOnFocusLoss();
                ApplyArbitratedAction(in cancelAction);
                break;

            case SimulateDeviceLostCmd sim:
                var sw = Stopwatch.StartNew();
                bool ok = _renderer.RecoverFromDeviceLost();
                if (ok)
                {
                    _renderer.RenderMainFrame(
                        _mainCamera, _spatialIndex, _wetStrokePreview, _paperTemplate,
                        null, _paperColor, _pageLayout.Layouts, _pages);
                }
                sw.Stop();
                _deviceLostRecovered = ok;
                _deviceLostRecoveryMs = sw.Elapsed.TotalMilliseconds;
                UpdateTelemetrySnapshot();
                sim.Completion.TrySetResult((ok, _deviceLostRecoveryMs));
                break;

            case SnapshotDocumentCmd snap:
                snap.Completion.TrySetResult(_strokes.Where(s => !s.IsDeleted).ToList());
                break;

            case ResetFrameStatsCmd:
                _frameTimeIdx = 0;
                _frameTimeCount = 0;
                break;
        }
    }

    private void HandleInputSample(in RawInputSample sample)
    {
        var action = _arbiter.Process(in sample);
        ApplyArbitratedAction(in action);
    }

    private void ApplyArbitratedAction(in ArbitratedAction action)
    {
        switch (action.Kind)
        {
            case ArbiterActionKind.DrawStart:
            {
                _stabilizer.Reset();
                _wetPoints.Clear();
                var (wx, wy) = _mainCamera.ScreenToWorld(action.ScreenX, action.ScreenY);
                var (fx, fy, fp) = _stabilizer.Filter(wx, wy, action.Pressure, action.TimestampUs);
                _wetPoints.Add((fx, fy, fp, action.TiltX, action.TiltY, action.TimestampUs));
                RebuildWetPreview();
                break;
            }
            case ArbiterActionKind.DrawMove:
            {
                if (_wetPoints.Count == 0) return;
                var (wx, wy) = _mainCamera.ScreenToWorld(action.ScreenX, action.ScreenY);
                var (fx, fy, fp) = _stabilizer.Filter(wx, wy, action.Pressure, action.TimestampUs);
                _wetPoints.Add((fx, fy, fp, action.TiltX, action.TiltY, action.TimestampUs));
                RebuildWetPreview();
                break;
            }
            case ArbiterActionKind.DrawEnd:
            {
                if (_wetPoints.Count > 0)
                {
                    var (wx, wy) = _mainCamera.ScreenToWorld(action.ScreenX, action.ScreenY);
                    var last = _wetPoints[_wetPoints.Count - 1];
                    double dx = wx - last.X;
                    double dy = wy - last.Y;
                    if (dx * dx + dy * dy > 0.01)
                    {
                        float endPressure = action.Pressure > 0.05f ? action.Pressure : Math.Max(0.15f, last.Pressure * 0.65f);
                        _wetPoints.Add((wx, wy, endPressure, action.TiltX, action.TiltY, action.TimestampUs));
                    }

                    var committed = BuildStrokeFromWetPoints();
                    _strokes.Add(committed);
                    _strokesById[committed.Id] = committed;
                    _spatialIndex.Insert(committed);
                    if (committed.Tool != StrokeTool.Highlighter)
                    {
                        _renderer.PromoteToHotRing(committed);
                    }
                    else
                    {
                        _renderer.InvalidateWorldRect(0, committed.Bounds);
                    }
                    Guid? pageId = _pages.FirstOrDefault(p => p.PageIndex == committed.PageIndex)?.PageId;
                    OnStrokeCommitted?.Invoke(committed.Clone(isDeleted: false), pageId);

                    // GoodNotes Zoom Window Auto-Advance: lifting pen past 70% right edge advances zoom camera
                    if (_zoomWindowEnabled && _zoomAutoAdvance && committed.Points.Length > 0)
                    {
                        var (endX, endY) = committed.GetWorldXY(committed.Points.Length - 1);
                        var zr = _zoomCamera.GetVisibleWorldRect();
                        if (zr.Contains(endX, endY) && endX >= zr.MinX + zr.Width * 0.70)
                        {
                            double stepX = zr.Width * 0.60;
                            double nextX = _zoomCamera.WorldX + stepX;
                            var pageRect = _pageLayout.GetPageRect(committed.PageIndex);
                            if (_mainCamera.Mode == CanvasMode.FixedPages && nextX + zr.Width * 0.4 > pageRect.MaxX)
                            {
                                // Wrap to next line on left margin
                                _zoomCamera.WorldX = pageRect.MinX + 40.0;
                                _zoomCamera.WorldY += Math.Max(48.0, zr.Height * 0.55);
                            }
                            else
                            {
                                _zoomCamera.WorldX = nextX;
                            }
                        }
                    }
                }
                _wetPoints.Clear();
                _wetStrokePreview = null;
                break;
            }
            case ArbiterActionKind.DrawCancel:
                _wetPoints.Clear();
                _wetStrokePreview = null;
                break;

            case ArbiterActionKind.EraseStart:
            {
                var (wx, wy) = _mainCamera.ScreenToWorld(action.ScreenX, action.ScreenY);
                _isErasing = true;
                _eraseGestureRemoved.Clear();
                _eraseGestureAdded.Clear();
                _lastEraseWorldX = wx;
                _lastEraseWorldY = wy;
                RunEraseStep(wx, wy, wx, wy);
                break;
            }
            case ArbiterActionKind.EraseMove:
            {
                if (!_isErasing) return;
                var (wx, wy) = _mainCamera.ScreenToWorld(action.ScreenX, action.ScreenY);
                RunEraseStep(_lastEraseWorldX, _lastEraseWorldY, wx, wy);
                _lastEraseWorldX = wx;
                _lastEraseWorldY = wy;
                break;
            }
            case ArbiterActionKind.EraseEnd:
            {
                _isErasing = false;
                if (_eraseGestureRemoved.Count > 0 || _eraseGestureAdded.Count > 0)
                {
                    var removedCopy = _eraseGestureRemoved.Select(s => s.Clone(isDeleted: true)).ToArray();
                    var addedCopy = _eraseGestureAdded.Select(s => s.Clone(isDeleted: false)).ToArray();
                    _eraseGestureRemoved.Clear();
                    _eraseGestureAdded.Clear();
                    OnEraseCommitted?.Invoke(removedCopy, addedCopy);

                    if (_autoDeselectEraser && _arbiter.IsPenToolEraser)
                    {
                        _arbiter.IsPenToolEraser = false;
                        _activeTool = _lastNonEraserTool;
                        OnEraserAutoDeselected?.Invoke();
                    }
                }
                break;
            }

            case ArbiterActionKind.PanDelta:
                _mainCamera.PanByScreenDelta(action.DeltaX, action.DeltaY);
                break;

            case ArbiterActionKind.ZoomAt:
                if (action.DeltaX != 0 || action.DeltaY != 0)
                {
                    _mainCamera.PanByScreenDelta(action.DeltaX, action.DeltaY);
                }
                _mainCamera.SetZoom(_mainCamera.Zoom * action.ZoomFactor, action.ScreenX, action.ScreenY);
                break;
        }
    }

    private void RunEraseStep(double ax, double ay, double bx, double by)
    {
        double radius = 12.0 / Math.Max(0.5, _mainCamera.Zoom);
        int lod = _mainCamera.GetDiscreteLodBucket();
        int targetPageIndex = 0;
        if (_mainCamera.Mode == CanvasMode.FixedPages && _pageLayout.Layouts.Count > 0)
        {
            targetPageIndex = _pageLayout.WorldToPage(bx, by);
        }
        long t0 = Stopwatch.GetTimestamp();
        var res = _eraseEngine.EraseSegment(_spatialIndex, targetPageIndex, ax, ay, bx, by, radius, _eraserMode, _highlighterOnly, lod);
        long t1 = Stopwatch.GetTimestamp();

        _lastEraseMs = (t1 - t0) * (1000.0 / Stopwatch.Frequency);
        if (res.AnyChanged)
        {
            RectD bakedDirtyRect = RectD.Empty;
            bool anyRemovedWasHot = false;
            foreach (var rem in res.RemovedStrokes)
            {
                _eraseGestureRemoved.Add(rem);
                if (_renderer.RemoveFromHotRing(rem.Id))
                {
                    anyRemovedWasHot = true;
                }
                else
                {
                    bakedDirtyRect = bakedDirtyRect.Union(rem.Bounds);
                }
            }
            foreach (var frag in res.AddedFragments)
            {
                _strokes.Add(frag);
                _strokesById[frag.Id] = frag;
                _eraseGestureAdded.Add(frag);
                if (anyRemovedWasHot && frag.Tool != StrokeTool.Highlighter)
                {
                    _renderer.PromoteToHotRing(frag);
                }
                else
                {
                    bakedDirtyRect = bakedDirtyRect.Union(frag.Bounds);
                }
            }
            _lastDirtyTiles = res.DirtyTiles.Count;
            if (!bakedDirtyRect.IsEmpty)
            {
                _renderer.InvalidateWorldRect(0, bakedDirtyRect);
            }
        }
    }

    private void RebuildWetPreview()
    {
        _wetStrokePreview = BuildStrokeFromWetPoints();
    }

    private Stroke BuildStrokeFromWetPoints()
    {
        bool isHl = _activeTool == StrokeTool.Highlighter;
        uint color = isHl ? _highlighterColorArgb : _penColorArgb;
        float width = isHl ? _highlighterBaseWidth : _penBaseWidth;
        float sharp = _activeTool == StrokeTool.FountainPen ? _penTipSharpness : 0.55f;

        ReadOnlySpan<(double X, double Y, float Pressure, float TiltX, float TiltY, long TsUs)> span;
        List<(double X, double Y, float Pressure, float TiltX, float TiltY, long TimestampUs)>? snapped = null;

        if (isHl && _highlighterSnap && _wetPoints.Count >= 2)
        {
            snapped = HighlighterSnap.SnapToStraightLine(CollectionsMarshal.AsSpan(_wetPoints), snapToAxis: true);
            span = CollectionsMarshal.AsSpan(snapped);
        }
        else
        {
            span = CollectionsMarshal.AsSpan(_wetPoints);
        }

        int pageIndex = 0;
        if (_mainCamera.Mode == CanvasMode.FixedPages && span.Length > 0 && _pageLayout.Layouts.Count > 0)
        {
            pageIndex = _pageLayout.WorldToPage(span[0].X, span[0].Y);
        }

        return Stroke.CreateFromWorldPoints(pageIndex, _activeTool, color, width, sharp, span, _nextZOrder++);
    }

    private void UpdateTelemetrySnapshot()
    {
        var stats = LatencyStats.Compute(_frameTimesMs.AsSpan(0, _frameTimeCount));
        string toolLabel = _arbiter.IsReadOnly
            ? "Read-Only"
            : (_arbiter.IsPenToolEraser
                ? $"Eraser ({_eraserMode}{(_highlighterOnly ? ", HL-only" : "")})"
                : _activeTool.ToString());

        _latestTelemetry = new TelemetrySnapshot(
            Math.Round(_currentInputHz, 1),
            Math.Round(stats.P50Ms, 2),
            Math.Round(stats.P95Ms, 2),
            Math.Round(stats.P99Ms, 2),
            Math.Round(_lastEraseMs, 3),
            _lastDirtyTiles,
            Math.Round(_renderer.ResidentBytes / (1024.0 * 1024.0), 2),
            _renderer.ResidentTileCount,
            _spatialIndex.Count,
            _framesRendered,
            _renderer.IsDeviceReady,
            _deviceLostRecovered,
            Math.Round(_deviceLostRecoveryMs, 2),
            _mainCamera.Mode,
            toolLabel);
    }

    public void Dispose()
    {
        if (!_running) return;
        _cmdChannel.Writer.TryWrite(new ShutdownCmd());
        _thread.Join(TimeSpan.FromSeconds(3));
    }
}
