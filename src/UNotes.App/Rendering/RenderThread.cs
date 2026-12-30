using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.Graphics.Canvas;
using UNotes.Core.Input;
using UNotes.Core.Benchmarks;
using UNotes.Core.Camera;
using UNotes.Core.Geometry;
using UNotes.Core.Model;
using UNotes.Core.Settings;

namespace UNotes.App.Rendering;

/// <summary>
/// Strict single-owner render thread consuming immutable RenderCmds and RawInputSamples.
/// Owns TiledInkRenderer, RTreeIndex, EraseEngine, ViewportCamera, ZoomCamera, PageLayoutEngine,
/// CanvasObjects, Hold-to-Snap ShapeRecognizer, Lasso state machine, Tape, and Laser Pointer.
/// </summary>
public sealed class RenderThread : IDisposable
{
    private enum LassoDragMode : byte
    {
        None = 0,
        DrawingLoop = 1,
        Moving = 2,
        Scaling = 3,
        Rotating = 4
    }

    private enum RulerDragMode : byte
    {
        None = 0,
        Moving = 1,
        Rotating = 2
    }

    private sealed class WakingChannelWriter<T> : ChannelWriter<T>
    {
        private readonly ChannelWriter<T> _inner;
        private readonly ManualResetEventSlim _wakeEvent;

        public WakingChannelWriter(ChannelWriter<T> inner, ManualResetEventSlim wakeEvent)
        {
            _inner = inner;
            _wakeEvent = wakeEvent;
        }

        public override bool TryWrite(T item)
        {
            if (_inner.TryWrite(item))
            {
                SignalWake();
                return true;
            }
            return false;
        }

        public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default)
            => _inner.WaitToWriteAsync(cancellationToken);

        public override bool TryComplete(Exception? error = null)
        {
            bool ok = _inner.TryComplete(error);
            if (ok) SignalWake();
            return ok;
        }

        private void SignalWake()
        {
            try
            {
                _wakeEvent.Set();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private readonly Channel<RenderCmd> _cmdChannel = Channel.CreateUnbounded<RenderCmd>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Channel<RawInputSample> _inputChannel = Channel.CreateUnbounded<RawInputSample>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly ManualResetEventSlim _wakeEvent = new(false);
    private readonly WakingChannelWriter<RenderCmd> _cmdWriter;
    private readonly WakingChannelWriter<RawInputSample> _inputWriter;

    private readonly TiledInkRenderer _renderer;
    private readonly Thread _thread;
    private readonly RTreeIndex _spatialIndex = new();
    private readonly EraseEngine _eraseEngine = new();
    private readonly GestureArbiter _arbiter = new();
    private readonly StrokeStabilizer _stabilizer = new();
    private readonly PageLayoutEngine _pageLayout = new();
    private readonly List<Stroke> _strokes = new();
    private readonly Dictionary<Guid, Stroke> _strokesById = new();
    private readonly List<CanvasObject> _canvasObjects = new();
    private readonly Dictionary<Guid, CanvasObject> _canvasObjectsById = new();
    private readonly List<CanvasObject> _activeInfiniteObjectsScratch = new();
    private List<PageModel> _pages = new();
    private int _activeInfinitePageIndex;
    private readonly Dictionary<Guid, (double WorldX, double WorldY, float Zoom)> _infinitePageCameras = new();

    private readonly ViewportCamera _mainCamera = new();
    private readonly ViewportCamera _zoomCamera = new() { ViewportWidthDip = 420, ViewportHeightDip = 200 };

    private ActiveInteractionMode _interactionMode = ActiveInteractionMode.Ink;
    private StrokeTool _activeTool = StrokeTool.FountainPen;
    private StrokeTool _lastNonEraserTool = StrokeTool.FountainPen;
    private EraserMode _eraserMode = EraserMode.Stroke;
    private bool _highlighterOnly;
    private bool _highlighterSnap;
    private DirectShapeTool _directShapeTool = DirectShapeTool.AutoSnap;
    private double _shapeStartWorldX;
    private double _shapeStartWorldY;
    private bool _shapeFillEnabled;
    private float _shapeFillOpacity = 0.20f;
    private LassoFilter _lassoFilter = LassoFilter.All;
    private LaserMode _laserMode = LaserMode.Trail;
    private bool _autoDeselectEraser;
    private bool _enableSmartInkGestures = true;
    private bool _allowWritingOutsidePageBounds;
    private bool _zoomWindowEnabled;
    private bool _zoomAutoAdvance = true;

    // On-screen Ruler & Protractor state (global angle-guide projection)
    private readonly RulerState _ruler = new();
    private RulerDragMode _rulerDragMode = RulerDragMode.None;
    private uint? _rulerDragPointerId;
    private double _rulerDragStartWorldX;
    private double _rulerDragStartWorldY;
    private double _rulerStartCenterX;
    private double _rulerStartCenterY;
    private double _rulerStartAngleDeg;
    private double _rulerStartPointerAngleRad;
    private double _rulerAnchorX;
    private double _rulerAnchorY;
    private bool _hasRulerAnchor;
    private RectD? _activeDrawPageBounds;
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
    private long _lastCameraPosGen;
    private float _initialMainWidth = 1280f;
    private float _initialMainHeight = 800f;
    private float _initialMainDpi = 96f;

    // Wet active stroke & Hold-to-Snap state
    private readonly List<(double X, double Y, float Pressure, float TiltX, float TiltY, long TsUs)> _wetPoints = new(256);
    private readonly WetStrokeBuffer _wetStrokeBuffer = new();
    private Guid _activeWetStrokeId;
    private bool _wetPreviewDirty;
    private float _holdAnchorScreenX;
    private float _holdAnchorScreenY;
    private long _holdStartTicks;
    private bool _wetSnapped;
    private bool _wetSnappedIsClosed;

    // Erase gesture state
    private bool _isErasing;
    private double _lastEraseWorldX;
    private double _lastEraseWorldY;
    private readonly List<Stroke> _eraseGestureRemoved = new();
    private readonly List<Stroke> _eraseGestureAdded = new();
    private readonly EraseResult _reusableEraseResult = new();
    private readonly List<RectD> _eraseBakedDirtyRects = new(16);

    // Lasso state machine
    private LassoDragMode _lassoDragMode = LassoDragMode.None;
    private readonly List<(double X, double Y)> _lassoLoop = new(128);
    private LassoSelection? _lassoSelection;
    private LassoSelection? _lassoDragStartSnapshot;
    private double _lassoDragStartWorldX;
    private double _lassoDragStartWorldY;
    private double _lassoPivotX;
    private double _lassoPivotY;
    private double _lassoStartAngleRad;
    private double _lassoStartDist;
    private bool _lassoTransformMoved;

    // Tape drawing state
    private bool _isDrawingTape;
    private double _tapeStartWorldX;
    private double _tapeStartWorldY;
    private float _tapeStartScreenX;
    private float _tapeStartScreenY;
    private CanvasObject? _tapePreview;
    private readonly List<CanvasObject> _renderObjectsWithTape = new();

    // Laser pointer state (100% solid while pressed, 900ms fade only after release)
    private bool _laserDotActive;
    private (double X, double Y) _laserDotWorld;
    private readonly LaserTrailState _laserTrailState = new(fadeDurationMs: 900.0);

    // Select/Move empty-canvas pan state
    private bool _isSelectMovePanning;
    private float _selectMoveLastScreenX;
    private float _selectMoveLastScreenY;
    private bool _activePenOverrideHighlighter;

    // Multi-page PDF streaming & Read-Only PDF text selection/links
    private bool _hasPdfDocument;
    private int _pdfPageCount;
    private readonly HashSet<int> _requestedPdfPages = new();
    private IReadOnlyList<RectD>? _pdfTextSelectionRects;
    private uint? _readOnlyPointerId;
    private float _readOnlyStartScreenX;
    private float _readOnlyStartScreenY;
    private double _readOnlyStartWorldX;
    private double _readOnlyStartWorldY;
    private int _readOnlyStartPageIndex;
    private bool _readOnlyDraggingText;

    // Double-tap detection for TextBox editing
    private long _lastTapTicks;
    private float _lastTapScreenX;
    private float _lastTapScreenY;

    // Binder Divider Tab hover & click capture state (zero-lag RenderThread overlay)
    private int _hoveredBinderTabPageIndex = -1;
    private BinderTabButton _hoveredBinderTabButton = BinderTabButton.None;
    private uint? _activeBinderTabPointerId;

    // Telemetry ring buffers
    private readonly double[] _frameTimesMs = new double[240];
    private int _frameTimeIdx;
    private int _frameTimeCount;
    private long _framesRendered;
    private long _loopIterations;
    private long _processedCmdCount;
    private long _processedInputCount;
    private double _lastFrameWorkMs;
    private int _lastFrameWetPointCount;
    private long _inputSamplesInWindow;
    private long _inputWindowStartTicks = Stopwatch.GetTimestamp();
    private double _currentInputHz;
    private double _lastEraseMs;
    private int _lastDirtyTiles;
    private bool _deviceLostRecovered;
    private double _deviceLostRecoveryMs;
    private volatile bool _running;
    private readonly object _suspendLock = new();
    private readonly ManualResetEventSlim _resumeEvent = new(initialState: true);
    private volatile bool _suspended;
    private volatile bool _needsRedrawOnResume;
    private volatile bool _disposed;

    private TelemetrySnapshot _latestTelemetry;
    private CameraViewportSnapshot _latestViewport;

    public ChannelWriter<RenderCmd> Commands => _cmdWriter;
    public ChannelWriter<RawInputSample> Inputs => _inputWriter;
    public TelemetrySnapshot LatestTelemetry => _latestTelemetry;
    public CameraViewportSnapshot LatestViewport => _latestViewport;
    public long LoopIterations => Interlocked.Read(ref _loopIterations);
    public long ProcessedCmdCount => Volatile.Read(ref _processedCmdCount);
    public long ProcessedInputCount => Volatile.Read(ref _processedInputCount);
    public double LastFrameWorkMs => Volatile.Read(ref _lastFrameWorkMs);
    public int LastFrameWetPointCount => Volatile.Read(ref _lastFrameWetPointCount);
    public event Action<TelemetrySnapshot, long>? OnFramePresented;

    public Action<Stroke, Guid?>? OnStrokeCommitted { get; set; }
    public Action<IReadOnlyList<Stroke>, IReadOnlyList<Stroke>>? OnEraseCommitted { get; set; }
    public Action? OnEraserAutoDeselected { get; set; }
    public Action<CanvasObject>? OnCanvasObjectAdded { get; set; }
    public Action<CanvasObject, CanvasObject>? OnCanvasObjectUpdated { get; set; }
    public Action<IReadOnlyList<Stroke>, IReadOnlyList<Stroke>, IReadOnlyList<CanvasObject>, IReadOnlyList<CanvasObject>>? OnSelectionTransformed { get; set; }
    public Action<IReadOnlyList<Stroke>, IReadOnlyList<CanvasObject>>? OnSelectionDeleted { get; set; }
    public Action<IReadOnlyList<Stroke>, IReadOnlyList<CanvasObject>>? OnSelectionCopied { get; set; }
    public Action<bool, RectD, CanvasObject?>? OnLassoSelectionChanged { get; set; }
    public Action<CanvasObject?, double, double, float, float, int>? OnTextBoxEditRequested { get; set; }
    public Action<IReadOnlyList<int>>? OnPdfPagesNeeded { get; set; }
    public Action<double, double, int, RectD>? OnReadOnlyTap { get; set; }
    public Action<double, double, double, double, int, RectD, bool>? OnReadOnlyTextDrag { get; set; }
    public Action<int, BinderTabButton, double, double>? OnBinderTabAction { get; set; }
    public Action<int, BinderTabButton, double, double>? OnBinderTabHoverChanged { get; set; }
    public Action<Guid, double, double, float>? OnPageCameraChanged { get; set; }

    public RenderThread(
        Action<CanvasSwapChain?> attachMainSwapChain,
        Action<CanvasSwapChain?> attachZoomSwapChain)
    {
        _cmdWriter = new WakingChannelWriter<RenderCmd>(_cmdChannel.Writer, _wakeEvent);
        _inputWriter = new WakingChannelWriter<RawInputSample>(_inputChannel.Writer, _wakeEvent);
        _renderer = new TiledInkRenderer(
            attachMainSwapChain,
            attachZoomSwapChain,
            onDeviceRecreated: () => _requestedPdfPages.Clear(),
            onAsyncAssetReady: () =>
            {
                if (_disposed) return;
                try { _wakeEvent.Set(); } catch { }
            });
        _zoomCamera.SetZoomDirect(2.5);
        _zoomCamera.WorldX = 60;
        _zoomCamera.WorldY = 60;

        _pages.Add(new PageModel { PageIndex = 0 });
        _pageLayout.UpdateLayout(_pages, ScrollDirection.Vertical);

        _latestTelemetry = new TelemetrySnapshot(
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, false, false, 0, CanvasMode.FixedPages, "Fountain Pen");
        _latestViewport = new CameraViewportSnapshot(
            0, 0, 1.0, 1280, 800, _pageLayout.TotalBounds, _pageLayout.GetPageRect(0), 0, CanvasMode.FixedPages);

        _thread = new Thread(RunLoop)
        {
            IsBackground = true,
            Name = "UNotes.RenderThread",
            Priority = ThreadPriority.AboveNormal
        };
    }

    public void Start(float initialWidthDip = 1280f, float initialHeightDip = 800f, float initialDpi = 96f)
    {
        if (_running) return;
        _initialMainWidth = Math.Max(64f, initialWidthDip);
        _initialMainHeight = Math.Max(64f, initialHeightDip);
        _initialMainDpi = Math.Max(96f, initialDpi);
        _mainCamera.ViewportWidthDip = _initialMainWidth;
        _mainCamera.ViewportHeightDip = _initialMainHeight;
        _running = true;
        _thread.Start();
    }

    private int _trimCachesRequested;

    public void RequestTrimInactiveCaches()
    {
        lock (_suspendLock)
        {
            if (_disposed) return;
            Interlocked.Exchange(ref _trimCachesRequested, 1);
            if (_suspended)
            {
                _resumeEvent.Set();
                _wakeEvent.Set();
            }
        }
    }

    public void SetSuspended(bool suspended)
    {
        lock (_suspendLock)
        {
            if (_disposed || _suspended == suspended) return;
            _suspended = suspended;
            if (suspended)
            {
                _resumeEvent.Reset();
                _wakeEvent.Set();
            }
            else
            {
                Interlocked.Exchange(ref _trimCachesRequested, 0);
                _needsRedrawOnResume = true;
                _resumeEvent.Set();
                _wakeEvent.Set();
            }
        }
    }

    private void RunLoop()
    {
        try
        {
            _renderer.InitializeDevice(_initialMainWidth, _initialMainHeight, _initialMainDpi);
            double ticksToMs = 1000.0 / Stopwatch.Frequency;
            bool dirty = true;

            while (_running)
            {
                if (_suspended)
                {
                    bool doTrim = false;
                    lock (_suspendLock)
                    {
                        if (_suspended)
                        {
                            if (Interlocked.Exchange(ref _trimCachesRequested, 0) != 0)
                            {
                                doTrim = true;
                            }
                            else
                            {
                                _resumeEvent.Reset();
                            }
                        }
                    }
                    if (doTrim)
                    {
                        _renderer.TrimInactiveCaches();
                        _requestedPdfPages.Clear();
                        continue;
                    }
                    _resumeEvent.Wait();
                    if (!_running) break;
                    if (!_suspended && _needsRedrawOnResume)
                    {
                        _needsRedrawOnResume = false;
                        dirty = true;
                    }
                    continue;
                }

                _wakeEvent.Reset();
                Interlocked.Increment(ref _loopIterations);
                long iterWorkStart = Stopwatch.GetTimestamp();
                bool processedAny = false;

                if (_renderer.DrainCompletedImageLoads())
                {
                    processedAny = true;
                    dirty = true;
                }

                while (_cmdChannel.Reader.TryRead(out var cmd))
                {
                    processedAny = true;
                    if (cmd is ShutdownCmd)
                    {
                        SaveCurrentInfinitePageCamera(notifyPersist: true);
                        _running = false;
                        break;
                    }
                    HandleCommand(cmd);
                    Volatile.Write(ref _processedCmdCount, _processedCmdCount + 1);
                    dirty = true;
                }

                if (!_running) break;

                while (_inputChannel.Reader.TryRead(out var sample))
                {
                    processedAny = true;
                    _inputSamplesInWindow++;
                    HandleInputSample(in sample);
                    Volatile.Write(ref _processedInputCount, _processedInputCount + 1);
                    dirty = true;
                }

                long nowTicks = Stopwatch.GetTimestamp();

                // Hold-to-Snap & Circle-to-Lasso check (~450ms stationary pause during Pen/Highlighter stroke)
                if (_interactionMode is ActiveInteractionMode.Ink or ActiveInteractionMode.Shapes &&
                    _wetPoints.Count >= 6 && !_wetSnapped && _holdStartTicks > 0)
                {
                    double heldMs = (nowTicks - _holdStartTicks) * ticksToMs;
                    if (heldMs >= 450.0)
                    {
                        bool convertedToLasso = false;
                        if (_enableSmartInkGestures &&
                            _interactionMode == ActiveInteractionMode.Ink &&
                            !_activePenOverrideHighlighter &&
                            _activeTool != StrokeTool.Highlighter &&
                            InkGestureRecognizer.IsClosedLoopGesture(CollectionsMarshal.AsSpan(_wetPoints)))
                        {
                            var loop = new List<(double X, double Y)>(_wetPoints.Count);
                            for (int i = 0; i < _wetPoints.Count; i++) loop.Add((_wetPoints[i].X, _wetPoints[i].Y));
                            var sel = SelectLassoInCurrentMode(CollectionsMarshal.AsSpan(loop));
                            if (!sel.IsEmpty)
                            {
                                _wetPoints.Clear();
                                _wetStrokeBuffer.Clear();
                                _activeWetStrokeId = Guid.Empty;
                                _wetPreviewDirty = false;
                                _holdStartTicks = 0;
                                _lassoSelection = sel;
                                _interactionMode = ActiveInteractionMode.Lasso;
                                NotifyLassoSelectionChanged();
                                convertedToLasso = true;
                                dirty = true;
                            }
                        }

                        if (!convertedToLasso)
                        {
                            if (TrySnapWetPointsToShape(minConfidence: 0.65))
                            {
                                dirty = true;
                            }
                            else
                            {
                                // Prevent re-running every 2ms until pointer moves again
                                _holdStartTicks = 0;
                            }
                        }
                    }
                }

                // Laser trail decay tick (100% solid while held; fades 900ms after release, zero idle burn)
                long nowMs = Environment.TickCount64;
                if (_laserTrailState.IsActive)
                {
                    _laserTrailState.Tick(nowMs);
                    dirty = true;
                }

                double elapsedSec = (nowTicks - _inputWindowStartTicks) / (double)Stopwatch.Frequency;
                if (elapsedSec >= 0.25)
                {
                    _currentInputHz = _inputSamplesInWindow / elapsedSec;
                    _inputSamplesInWindow = 0;
                    _inputWindowStartTicks = nowTicks;
                }

                if (dirty && _renderer.IsDeviceReady)
                {
                    if (_wetPreviewDirty && _wetPoints.Count > 0)
                    {
                        RebuildWetPreview();
                    }

                    long f0 = Stopwatch.GetTimestamp();
                    Volatile.Write(ref _lastFrameWetPointCount, _wetPoints.Count);
                    RectD? zoomBox = _zoomWindowEnabled ? _zoomCamera.GetVisibleWorldRect() : null;

                    var lassoOverlay = BuildLassoOverlayState();
                    var laserOverlay = BuildLaserOverlayState(nowMs);
                    var renderObjects = BuildRenderObjectsForCurrentMode(includeTapePreview: true);

                    var binderTabOverlay = (!_arbiter.IsReadOnly && _mainCamera.Mode == CanvasMode.FixedPages && _pageLayout.Layouts.Count > 0)
                        ? new BinderTabOverlayState(_hoveredBinderTabPageIndex, _hoveredBinderTabButton, _pages.Count)
                        : null;

                    int activeInfIdx = GetActiveInfinitePageIndexClamped();
                    var wetPreview = _wetStrokeBuffer.Count > 0 ? _wetStrokeBuffer : null;
                    _renderer.RenderMainFrame(
                        _mainCamera, _spatialIndex, wetPreview, _paperTemplate, zoomBox,
                        _paperColor, _pageLayout.Layouts, _pages, renderObjects,
                        lassoOverlay, _pdfTextSelectionRects, laserOverlay,
                        _ruler.IsVisible ? _ruler : null,
                        binderTabOverlay,
                        activeInfIdx);

                    if (_zoomWindowEnabled)
                    {
                        _renderer.RenderZoomFrame(
                            _zoomCamera, _spatialIndex, wetPreview, _paperTemplate,
                            _paperColor, _pageLayout.Layouts, _pages, _zoomAutoAdvance, renderObjects,
                            activeInfIdx);
                    }
                    long f1 = Stopwatch.GetTimestamp();

                    double frameMs = (f1 - f0) * ticksToMs;
                    Volatile.Write(ref _lastFrameWorkMs, (f1 - iterWorkStart) * ticksToMs);
                    _frameTimesMs[_frameTimeIdx] = frameMs;
                    _frameTimeIdx = (_frameTimeIdx + 1) % _frameTimesMs.Length;
                    if (_frameTimeCount < _frameTimesMs.Length) _frameTimeCount++;
                    _framesRendered++;
                    dirty = _renderer.HasPendingTileWork;

                    RequestMissingVisiblePdfPages();
                    UpdateTelemetrySnapshot();
                    OnFramePresented?.Invoke(_latestTelemetry, Stopwatch.GetTimestamp());
                }

                if (!processedAny && !dirty)
                {
                    if (_running && !_suspended &&
                        !_cmdChannel.Reader.TryPeek(out _) &&
                        !_inputChannel.Reader.TryPeek(out _))
                    {
                        int waitMs = Timeout.Infinite;
                        if (_laserTrailState.IsActive && !_laserTrailState.IsPointerDown)
                        {
                            waitMs = 14;
                        }
                        else if (_interactionMode is ActiveInteractionMode.Ink or ActiveInteractionMode.Shapes &&
                                 _wetPoints.Count >= 6 && !_wetSnapped && _holdStartTicks > 0)
                        {
                            double heldMs = (Stopwatch.GetTimestamp() - _holdStartTicks) * ticksToMs;
                            waitMs = Math.Max(1, (int)Math.Ceiling(450.0 - heldMs));
                        }

                        try
                        {
                            _wakeEvent.Wait(waitMs);
                        }
                        catch (ObjectDisposedException)
                        {
                            break;
                        }
                    }
                }
            }
        }
        finally
        {
            _renderer.Dispose();
        }
    }

    private void RequestMissingVisiblePdfPages()
    {
        if (!_hasPdfDocument || _pdfPageCount <= 0 || OnPdfPagesNeeded == null) return;

        if (_mainCamera.Mode == CanvasMode.InfiniteCanvas)
        {
            int activeIdx = GetActiveInfinitePageIndexClamped();
            if (activeIdx >= 0 && activeIdx < _pages.Count && _pages[activeIdx].PdfPageIndex is int pdfIdx)
            {
                if (pdfIdx >= 0 && pdfIdx < _pdfPageCount && !_renderer.HasPdfPageTile(pdfIdx) && _requestedPdfPages.Add(pdfIdx))
                {
                    OnPdfPagesNeeded.Invoke([pdfIdx]);
                }
            }
            return;
        }

        if (_pageLayout.Layouts.Count == 0) return;

        var visible = _mainCamera.GetVisibleWorldRect();
        List<int>? needed = null;

        for (int i = 0; i < _pageLayout.Layouts.Count; i++)
        {
            var pl = _pageLayout.Layouts[i];
            if (!pl.WorldRect.Intersects(visible)) continue;

            int pdfIdx = (i < _pages.Count && _pages[i].PdfPageIndex.HasValue)
                ? _pages[i].PdfPageIndex!.Value
                : pl.PageIndex;

            for (int delta = -1; delta <= 1; delta++)
            {
                int target = pdfIdx + delta;
                if (target < 0 || target >= _pdfPageCount) continue;
                if (!_renderer.HasPdfPageTile(target) && _requestedPdfPages.Add(target))
                {
                    needed ??= new List<int>(4);
                    needed.Add(target);
                }
            }
        }

        if (needed != null && needed.Count > 0)
        {
            OnPdfPagesNeeded.Invoke(needed);
        }
    }

    private LassoOverlayState? BuildLassoOverlayState()
    {
        bool hasLoop = _lassoDragMode == LassoDragMode.DrawingLoop && _lassoLoop.Count >= 2;
        bool hasSel = _lassoSelection != null && !_lassoSelection.IsEmpty;
        if (!hasLoop && !hasSel) return null;
        return new LassoOverlayState(
            hasLoop ? _lassoLoop : null,
            hasSel ? _lassoSelection!.Bounds : null);
    }

    private LaserOverlayState? BuildLaserOverlayState(long nowMs)
    {
        if (!_laserDotActive && !_laserTrailState.IsActive) return null;
        List<(double X, double Y, float Alpha)>? trail = null;
        var pts = _laserTrailState.Points;
        if (pts.Count >= 2)
        {
            float alpha = _laserTrailState.ComputeAlpha(nowMs);
            if (alpha > 0.005f)
            {
                trail = new List<(double X, double Y, float Alpha)>(pts.Count);
                for (int i = 0; i < pts.Count; i++)
                {
                    trail.Add((pts[i].X, pts[i].Y, alpha));
                }
            }
        }
        return new LaserOverlayState(_laserMode, _laserDotActive ? _laserDotWorld : null, trail);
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
                    ClampMainCameraIfFixedPages();
                    _renderer.ResizeMain(r.WidthDip, r.HeightDip, r.Dpi);
                }
                break;

            case SetToolCmd t:
                _activeTool = t.Tool;
                if (!t.IsEraser) _lastNonEraserTool = t.Tool;
                _arbiter.IsPenToolEraser = t.IsEraser;
                _interactionMode = t.IsEraser ? ActiveInteractionMode.Eraser : ActiveInteractionMode.Ink;
                ClearLassoSelectionInternal();
                break;

            case SetInteractionModeCmd im:
                _interactionMode = im.Mode;
                _arbiter.IsPenToolEraser = im.Mode == ActiveInteractionMode.Eraser;
                _isSelectMovePanning = false;
                if (im.Mode is not (ActiveInteractionMode.Lasso or ActiveInteractionMode.SelectMove))
                    ClearLassoSelectionInternal();
                if (im.Mode != ActiveInteractionMode.Laser)
                {
                    _laserDotActive = false;
                    _laserTrailState.Clear();
                }
                break;

            case SetDirectShapeToolCmd dst:
                _directShapeTool = dst.Shape;
                _interactionMode = ActiveInteractionMode.Shapes;
                _arbiter.IsPenToolEraser = false;
                _isSelectMovePanning = false;
                ClearLassoSelectionInternal();
                break;

            case SetShapeFillCmd sf:
                _shapeFillEnabled = sf.Enabled;
                break;

            case SetShapeFillOpacityCmd sfo:
                _shapeFillOpacity = Math.Clamp(sfo.Opacity, 0.05f, 1.0f);
                break;

            case SetLassoFilterCmd lf:
                _lassoFilter = lf.Filter;
                break;

            case SetLaserModeCmd lm:
                _laserMode = lm.Mode;
                if (lm.Mode == LaserMode.Dot) _laserTrailState.Clear();
                break;

            case SetEraserModeCmd em:
                _eraserMode = em.Mode;
                _arbiter.IsPenToolEraser = true;
                _interactionMode = ActiveInteractionMode.Eraser;
                ClearLassoSelectionInternal();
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
                _renderer.InvalidateAllTiles();
                break;

            case SetPagesCmd pagesCmd:
            {
                Guid? prevActivePageId = _mainCamera.Mode == CanvasMode.InfiniteCanvas ? GetActiveInfinitePageId() : null;
                if (_mainCamera.Mode == CanvasMode.InfiniteCanvas && prevActivePageId.HasValue)
                {
                    SaveCurrentInfinitePageCamera(notifyPersist: false);
                }

                _pages = pagesCmd.Pages.ToList();
                for (int i = 0; i < _pages.Count; i++)
                {
                    var p = _pages[i];
                    if (p.HasSavedCamera && !_infinitePageCameras.ContainsKey(p.PageId))
                    {
                        _infinitePageCameras[p.PageId] = (p.CameraWorldX!.Value, p.CameraWorldY!.Value, p.CameraZoom!.Value);
                    }
                }

                _pageLayout.UpdateLayout(_pages, pagesCmd.ScrollDirection);

                if (_mainCamera.Mode == CanvasMode.InfiniteCanvas)
                {
                    int newIdx = -1;
                    if (prevActivePageId.HasValue)
                    {
                        newIdx = _pages.FindIndex(p => p.PageId == prevActivePageId.Value);
                    }
                    if (newIdx >= 0)
                    {
                        _activeInfinitePageIndex = newIdx;
                    }
                    else
                    {
                        _activeInfinitePageIndex = Math.Clamp(_activeInfinitePageIndex, 0, Math.Max(0, _pages.Count - 1));
                        RestoreInfinitePageCamera(_activeInfinitePageIndex);
                    }
                    RebuildSpatialIndexForCurrentMode();
                    _renderer.ClearHotRing();
                    _renderer.InvalidateAllTiles();
                }
                else
                {
                    ClampMainCameraIfFixedPages();
                    _renderer.InvalidateAllTiles();
                }
                break;
            }

            case NavigateToPageCmd nav:
                if (_mainCamera.Mode == CanvasMode.InfiniteCanvas)
                {
                    SwitchActiveInfinitePage(nav.PageIndex, saveOutgoingCamera: true);
                }
                else if (_mainCamera.Mode == CanvasMode.FixedPages && _pageLayout.Layouts.Count > 0)
                {
                    var rect = _pageLayout.GetPageRect(nav.PageIndex);
                    double viewportWorldWidth = _mainCamera.ViewportWidthDip / _mainCamera.Zoom;
                    _mainCamera.WorldX = viewportWorldWidth >= rect.Width
                        ? rect.MinX + (rect.Width - viewportWorldWidth) * 0.5
                        : rect.MinX - (16.0 / _mainCamera.Zoom);
                    _mainCamera.WorldY = rect.MinY - (64.0 / _mainCamera.Zoom);
                    ClampMainCameraIfFixedPages();
                }
                break;

            case SetReadOnlyCmd ro:
                _arbiter.IsReadOnly = ro.ReadOnly;
                if (ro.ReadOnly)
                {
                    _wetPoints.Clear();
                    _wetStrokeBuffer.Clear();
                    _activeWetStrokeId = Guid.Empty;
                    _wetPreviewDirty = false;
                    _isErasing = false;
                    _hoveredBinderTabPageIndex = -1;
                    _hoveredBinderTabButton = BinderTabButton.None;
                    _activeBinderTabPointerId = null;
                    ClearLassoSelectionInternal();
                }
                else
                {
                    _pdfTextSelectionRects = null;
                }
                break;

            case SetAutoDeselectEraserCmd ad:
                _autoDeselectEraser = ad.Enabled;
                break;

            case SetZoomAutoAdvanceCmd za:
                _zoomAutoAdvance = za.Enabled;
                break;

            case SetCanvasModeCmd cm:
            {
                var prevMode = _mainCamera.Mode;
                if (prevMode == cm.Mode)
                {
                    _renderer.InvalidateAllTiles();
                    break;
                }

                if (prevMode == CanvasMode.FixedPages && cm.Mode == CanvasMode.InfiniteCanvas)
                {
                    int currentFixedPage = 0;
                    if (_pageLayout.Layouts.Count > 0)
                    {
                        double cx = _mainCamera.WorldX + (_mainCamera.ViewportWidthDip * 0.5) / _mainCamera.Zoom;
                        double cy = _mainCamera.WorldY + (_mainCamera.ViewportHeightDip * 0.5) / _mainCamera.Zoom;
                        currentFixedPage = _pageLayout.WorldToPage(cx, cy);
                    }
                    _mainCamera.Mode = CanvasMode.InfiniteCanvas;
                    _zoomCamera.Mode = CanvasMode.InfiniteCanvas;
                    _hoveredBinderTabPageIndex = -1;
                    _hoveredBinderTabButton = BinderTabButton.None;
                    _activeBinderTabPointerId = null;
                    ClearLassoSelectionInternal();

                    _activeInfinitePageIndex = Math.Clamp(currentFixedPage, 0, Math.Max(0, _pages.Count - 1));
                    var activePage = _pages.Count > 0 ? _pages[_activeInfinitePageIndex] : null;
                    if (activePage != null && (_infinitePageCameras.ContainsKey(activePage.PageId) || activePage.HasSavedCamera))
                    {
                        RestoreInfinitePageCamera(_activeInfinitePageIndex);
                    }
                    else if (_pageLayout.Layouts.Count > 0 && HasContentOnPage(_activeInfinitePageIndex))
                    {
                        var rect = _pageLayout.GetPageRect(_activeInfinitePageIndex);
                        _mainCamera.WorldX = rect.MinX;
                        _mainCamera.WorldY = rect.MinY;
                        _mainCamera.SetZoomDirect(1.0);
                    }
                    else
                    {
                        _mainCamera.WorldX = 0.0;
                        _mainCamera.WorldY = 0.0;
                        _mainCamera.SetZoomDirect(1.0);
                    }

                    RebuildSpatialIndexForCurrentMode();
                    _renderer.ClearHotRing();
                    _renderer.InvalidateAllTiles();
                }
                else if (prevMode == CanvasMode.InfiniteCanvas && cm.Mode == CanvasMode.FixedPages)
                {
                    SaveCurrentInfinitePageCamera(notifyPersist: true);
                    _mainCamera.Mode = CanvasMode.FixedPages;
                    _zoomCamera.Mode = CanvasMode.FixedPages;
                    ClearLassoSelectionInternal();
                    RebuildSpatialIndexForCurrentMode();

                    if (_pageLayout.Layouts.Count > 0)
                    {
                        int targetIdx = Math.Clamp(_activeInfinitePageIndex, 0, _pageLayout.Layouts.Count - 1);
                        var rect = _pageLayout.GetPageRect(targetIdx);
                        double viewportWorldWidth = _mainCamera.ViewportWidthDip / _mainCamera.Zoom;
                        _mainCamera.WorldX = viewportWorldWidth >= rect.Width
                            ? rect.MinX + (rect.Width - viewportWorldWidth) * 0.5
                            : rect.MinX - (16.0 / _mainCamera.Zoom);
                        _mainCamera.WorldY = rect.MinY - (64.0 / _mainCamera.Zoom);
                    }
                    ClampMainCameraIfFixedPages();
                    _renderer.ClearHotRing();
                    _renderer.InvalidateAllTiles();
                }
                break;
            }

            case LoadStrokesCmd load:
                if (load.ReplaceExisting)
                {
                    _strokes.Clear();
                    _strokesById.Clear();
                    _spatialIndex.Clear();
                }
                if (_strokes.Capacity < _strokes.Count + load.Strokes.Count)
                {
                    _strokes.Capacity = _strokes.Count + load.Strokes.Count;
                }
                _strokesById.EnsureCapacity(_strokesById.Count + load.Strokes.Count);
                for (int i = 0; i < load.Strokes.Count; i++)
                {
                    var incoming = load.Strokes[i];
                    var s = load.TakeOwnership ? incoming : incoming.Clone();
                    _strokes.Add(s);
                    _strokesById[s.Id] = s;
                    if (s.ZOrder >= _nextZOrder) _nextZOrder = s.ZOrder + 1;
                }
                RebuildSpatialIndexForCurrentMode();
                _renderer.ClearHotRing();
                _renderer.InvalidateAllTiles();
                break;

            case ApplyStrokeMutationCmd mut:
            {
                bool isInfinite = _mainCamera.Mode == CanvasMode.InfiniteCanvas;
                int activeInf = GetActiveInfinitePageIndexClamped();
                if (mut.DeletedIds != null)
                {
                    foreach (var id in mut.DeletedIds)
                    {
                        if (_strokesById.TryGetValue(id, out var existing))
                        {
                            existing.IsDeleted = true;
                            if (!isInfinite || existing.PageIndex == activeInf)
                            {
                                _spatialIndex.Remove(id);
                                if (!_renderer.RemoveFromHotRing(id))
                                {
                                    _renderer.InvalidateWorldRect(0, existing.Bounds);
                                }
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
                            if (!isInfinite || existing.PageIndex == activeInf)
                            {
                                _spatialIndex.Remove(existing.Id);
                                if (!_renderer.RemoveFromHotRing(existing.Id))
                                {
                                    _renderer.InvalidateWorldRect(0, existing.Bounds);
                                }
                            }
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
                        if (!isInfinite || owned.PageIndex == activeInf)
                        {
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
                }
                break;
            }

            case LoadCanvasObjectsCmd loadObj:
                if (loadObj.ReplaceExisting)
                {
                    _canvasObjects.Clear();
                    _canvasObjectsById.Clear();
                }
                foreach (var incoming in loadObj.Objects)
                {
                    if (incoming.IsDeleted) continue;
                    var copy = incoming.Clone();
                    _canvasObjects.Add(copy);
                    _canvasObjectsById[copy.Id] = copy;
                    if (copy.ZOrder >= _nextZOrder) _nextZOrder = copy.ZOrder + 1;
                }
                _renderer.InvalidateAllTiles();
                break;

            case UpsertCanvasObjectsCmd upObj:
            {
                bool isInfinite = _mainCamera.Mode == CanvasMode.InfiniteCanvas;
                int activeInf = GetActiveInfinitePageIndexClamped();
                foreach (var incoming in upObj.Objects)
                {
                    var owned = incoming.Clone(isDeleted: false);
                    if (_canvasObjectsById.TryGetValue(owned.Id, out var existing))
                    {
                        if (!isInfinite || existing.PageIndex == activeInf)
                        {
                            _renderer.InvalidateWorldRect(0, existing.GetBounds());
                        }
                        int idx = _canvasObjects.IndexOf(existing);
                        if (idx >= 0) _canvasObjects[idx] = owned;
                        else _canvasObjects.Add(owned);
                        _canvasObjectsById[owned.Id] = owned;
                    }
                    else
                    {
                        _canvasObjects.Add(owned);
                        _canvasObjectsById[owned.Id] = owned;
                    }
                    if (!isInfinite || owned.PageIndex == activeInf)
                    {
                        _renderer.InvalidateWorldRect(0, owned.GetBounds());
                    }
                }
                break;
            }

            case DeleteCanvasObjectsCmd delObj:
            {
                bool isInfinite = _mainCamera.Mode == CanvasMode.InfiniteCanvas;
                int activeInf = GetActiveInfinitePageIndexClamped();
                foreach (var id in delObj.Ids)
                {
                    if (_canvasObjectsById.TryGetValue(id, out var existing))
                    {
                        existing.IsDeleted = true;
                        if (!isInfinite || existing.PageIndex == activeInf)
                        {
                            _renderer.InvalidateWorldRect(0, existing.GetBounds());
                        }
                        _canvasObjects.Remove(existing);
                        _canvasObjectsById.Remove(id);
                    }
                }
                break;
            }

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
                _wetStrokeBuffer.Clear();
                _activeWetStrokeId = Guid.Empty;
                _wetPreviewDirty = false;
                ClearLassoSelectionInternal();
                _renderer.ClearHotRing();
                _renderer.InvalidateAllTiles();
                break;

            case SetPdfBackgroundCmd pdf:
                _renderer.SetPdfBackground(pdf.Tile);
                break;

            case SetPdfPageTileCmd pdfPage:
            {
                RectD? pageRect = null;
                if (pdfPage.PageIndex >= 0 && pdfPage.PageIndex < _pageLayout.Layouts.Count)
                {
                    pageRect = _pageLayout.Layouts[pdfPage.PageIndex].WorldRect;
                }
                _renderer.SetPdfPageTile(pdfPage.PageIndex, pdfPage.Tile, pageRect);
                _requestedPdfPages.Remove(pdfPage.PageIndex);
                break;
            }

            case ReleaseRequestedPdfPagesCmd releasePdf:
                foreach (int idx in releasePdf.PageIndices)
                {
                    _requestedPdfPages.Remove(idx);
                }
                break;

            case SetHasPdfDocumentCmd hasPdf:
                _hasPdfDocument = hasPdf.HasPdf;
                _pdfPageCount = hasPdf.PdfPageCount;
                _requestedPdfPages.Clear();
                if (!hasPdf.HasPdf)
                {
                    _renderer.ClearPdfPages();
                    _pdfTextSelectionRects = null;
                }
                break;

            case SetPdfTextSelectionCmd pdfSel:
                _pdfTextSelectionRects = pdfSel.WorldRects.Count > 0 ? pdfSel.WorldRects : null;
                break;

            case LassoRecolorCmd recolor:
                if (_lassoSelection != null && !_lassoSelection.IsEmpty)
                {
                    var beforeStrokes = _lassoSelection.Strokes.Select(s => s.Clone()).ToList();
                    var beforeObjects = _lassoSelection.Objects.Select(o => o.Clone()).ToList();
                    var (afterStrokes, afterObjects) = LassoEngine.RecolorSelection(_lassoSelection, recolor.ColorArgb);
                    ApplyInMemorySelectionUpdate(afterStrokes, afterObjects);
                    OnSelectionTransformed?.Invoke(beforeStrokes, afterStrokes, beforeObjects, afterObjects);
                }
                break;

            case LassoDeleteCmd:
                DeleteActiveLassoSelection();
                break;

            case LassoCutCmd:
                if (_lassoSelection != null && !_lassoSelection.IsEmpty)
                {
                    OnSelectionCopied?.Invoke(
                        _lassoSelection.Strokes.Select(s => s.Clone()).ToList(),
                        _lassoSelection.Objects.Select(o => o.Clone()).ToList());
                    DeleteActiveLassoSelection();
                }
                break;

            case LassoCopyCmd:
                if (_lassoSelection != null && !_lassoSelection.IsEmpty)
                {
                    OnSelectionCopied?.Invoke(
                        _lassoSelection.Strokes.Select(s => s.Clone()).ToList(),
                        _lassoSelection.Objects.Select(o => o.Clone()).ToList());
                }
                break;

            case LassoPasteCmd paste:
            {
                bool isInfinite = _mainCamera.Mode == CanvasMode.InfiniteCanvas;
                int activeInf = GetActiveInfinitePageIndexClamped();
                var pastedSel = new LassoSelection();
                foreach (var s in paste.Strokes)
                {
                    var owned = s.Clone(isDeleted: false);
                    _strokes.Add(owned);
                    _strokesById[owned.Id] = owned;
                    if (!isInfinite || owned.PageIndex == activeInf)
                    {
                        _spatialIndex.Insert(owned);
                        if (owned.Tool != StrokeTool.Highlighter) _renderer.PromoteToHotRing(owned);
                        else _renderer.InvalidateWorldRect(0, owned.Bounds);
                        pastedSel.Strokes.Add(owned);
                    }
                }
                foreach (var o in paste.Objects)
                {
                    var owned = o.Clone(isDeleted: false);
                    _canvasObjects.Add(owned);
                    _canvasObjectsById[owned.Id] = owned;
                    if (!isInfinite || owned.PageIndex == activeInf)
                    {
                        _renderer.InvalidateWorldRect(0, owned.GetBounds());
                        pastedSel.Objects.Add(owned);
                    }
                }
                pastedSel.RecomputeBounds();
                _lassoSelection = pastedSel.IsEmpty ? null : pastedSel;
                NotifyLassoSelectionChanged();
                break;
            }

            case ClearLassoSelectionCmd:
                ClearLassoSelectionInternal();
                break;

            case QueryCameraStateCmd q:
            {
                double cx = _mainCamera.WorldX + (_mainCamera.ViewportWidthDip * 0.5) / _mainCamera.Zoom;
                double cy = _mainCamera.WorldY + (_mainCamera.ViewportHeightDip * 0.5) / _mainCamera.Zoom;
                int pIdx = GetCurrentActivePageIndex(cx, cy);
                var pRect = _pageLayout.Layouts.Count > 0 ? _pageLayout.GetPageRect(pIdx) : new RectD(0, 0, 794, 1123);
                q.Completion.TrySetResult(new CameraStateSnapshot(
                    _mainCamera.WorldX, _mainCamera.WorldY, _mainCamera.Zoom,
                    (float)_mainCamera.ViewportWidthDip, (float)_mainCamera.ViewportHeightDip, pIdx, pRect));
                break;
            }

            case SetZoomWindowEnabledCmd z:
                _zoomWindowEnabled = z.Enabled;
                _renderer.SetZoomEnabled(z.Enabled);
                break;

            case AdvanceZoomWindowCmd adv:
                _zoomCamera.WorldX += adv.DeltaWorldX;
                _zoomCamera.WorldY += adv.DeltaWorldY;
                break;

            case SetPenButtonMappingsCmd pbm:
                _arbiter.PenButton1Action = pbm.Button1;
                _arbiter.PenButton2Action = pbm.Button2;
                break;

            case SetStabilizationCmd stab:
            {
                var tmp = new AppSettings { StabilizationStrength = stab.Strength };
                var (minCutoff, beta, enabled) = tmp.GetStabilizerParams();
                _stabilizer.Configure(minCutoff, beta, enabled);
                break;
            }

            case SetSmartInkGesturesCmd sig:
                _enableSmartInkGestures = sig.Enabled;
                break;

            case SetRulerVisibleCmd rv:
                _ruler.IsVisible = rv.Visible;
                _rulerDragMode = RulerDragMode.None;
                _rulerDragPointerId = null;
                if (rv.Visible)
                {
                    var vis = _mainCamera.GetVisibleWorldRect();
                    if (!_ruler.HasBeenPositioned || !vis.Contains(_ruler.CenterX, _ruler.CenterY))
                    {
                        _ruler.CenterX = vis.MinX + vis.Width * 0.5;
                        _ruler.CenterY = vis.MinY + vis.Height * 0.5;
                        _ruler.HasBeenPositioned = true;
                    }
                }
                break;

            case QueryLassoSelectionCmd qls:
            {
                if (_lassoSelection != null && !_lassoSelection.IsEmpty)
                {
                    qls.Completion.TrySetResult((
                        _lassoSelection.Strokes.Select(s => s.Clone()).ToList(),
                        _lassoSelection.Objects.Select(o => o.Clone()).ToList()));
                }
                else
                {
                    qls.Completion.TrySetResult((Array.Empty<Stroke>(), Array.Empty<CanvasObject>()));
                }
                break;
            }

            case SetCameraZoomCmd cz:
            {
                double targetZoom = cz.Zoom;
                if (cz.FitToWidth && _mainCamera.Mode == CanvasMode.FixedPages && _pageLayout.Layouts.Count > 0)
                {
                    double cx = _mainCamera.WorldX + (_mainCamera.ViewportWidthDip * 0.5) / _mainCamera.Zoom;
                    double cy = _mainCamera.WorldY + (_mainCamera.ViewportHeightDip * 0.5) / _mainCamera.Zoom;
                    int pIdx = _pageLayout.WorldToPage(cx, cy);
                    var rect = _pageLayout.GetPageRect(pIdx);
                    targetZoom = Math.Clamp((_mainCamera.ViewportWidthDip - 48.0) / Math.Max(100.0, rect.Width), 0.25, 4.0);
                    _mainCamera.SetZoomDirect(targetZoom);
                    double vw = _mainCamera.ViewportWidthDip / _mainCamera.Zoom;
                    _mainCamera.WorldX = rect.MinX + (rect.Width - vw) * 0.5;
                }
                else
                {
                    _mainCamera.SetZoom(targetZoom, _mainCamera.ViewportWidthDip * 0.5, _mainCamera.ViewportHeightDip * 0.5);
                }
                ClampMainCameraIfFixedPages();
                if (_lassoSelection != null && !_lassoSelection.IsEmpty) NotifyLassoSelectionChanged();
                break;
            }

            case ZoomByFactorCmd zf:
                _mainCamera.SetZoom(_mainCamera.Zoom * zf.Factor, _mainCamera.ViewportWidthDip * 0.5, _mainCamera.ViewportHeightDip * 0.5);
                ClampMainCameraIfFixedPages();
                if (_lassoSelection != null && !_lassoSelection.IsEmpty) NotifyLassoSelectionChanged();
                break;

            case SetCanvasBackdropColorCmd bgCmd:
                _renderer.SetBackdropColor(bgCmd.Argb);
                break;

            case SetCameraWorldPosCmd camPos:
                if (camPos.WorldX.HasValue) _mainCamera.WorldX = camPos.WorldX.Value;
                if (camPos.WorldY.HasValue) _mainCamera.WorldY = camPos.WorldY.Value;
                if (camPos.Generation > _lastCameraPosGen) _lastCameraPosGen = camPos.Generation;
                ClampMainCameraIfFixedPages();
                if (_lassoSelection != null && !_lassoSelection.IsEmpty) NotifyLassoSelectionChanged();
                break;

            case SetAllowWritingOutsidePageBoundsCmd allowCmd:
                _allowWritingOutsidePageBounds = allowCmd.Allow;
                break;

            case SetSingleFingerTouchScrollCmd sfts:
                _arbiter.SingleFingerTouchScroll = sfts.Enabled;
                break;

            case FocusLostCmd:
                _hoveredBinderTabPageIndex = -1;
                _hoveredBinderTabButton = BinderTabButton.None;
                _activeBinderTabPointerId = null;
                var cancelAction = _arbiter.ResetOnFocusLoss();
                ApplyArbitratedAction(in cancelAction);
                break;

            case SimulateDeviceLostCmd sim:
                var sw = Stopwatch.StartNew();
                bool ok = _renderer.RecoverFromDeviceLost();
                if (ok)
                {
                    var simObjects = BuildRenderObjectsForCurrentMode(includeTapePreview: false);
                    _renderer.RenderMainFrame(
                        _mainCamera, _spatialIndex, _wetStrokeBuffer.Count > 0 ? _wetStrokeBuffer : null, _paperTemplate,
                        null, _paperColor, _pageLayout.Layouts, _pages, simObjects,
                        activeInfinitePageIndex: GetActiveInfinitePageIndexClamped());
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
        // Intercept Binder Divider Tab clicks & hover BEFORE _arbiter.Process so clicking a tab never drops stray ink
        bool binderTabsInteractive = !_arbiter.IsReadOnly &&
            _mainCamera.Mode == CanvasMode.FixedPages &&
            _pageLayout.Layouts.Count > 0;

        if (_activeBinderTabPointerId.HasValue && sample.PointerId == _activeBinderTabPointerId.Value)
        {
            if (sample.Action is PointerAction.Released or PointerAction.Canceled or PointerAction.CaptureLost)
            {
                _activeBinderTabPointerId = null;
            }
            return;
        }

        if (binderTabsInteractive &&
            sample.DeviceKind is InputDeviceKind.Mouse or InputDeviceKind.Pen)
        {
            if (sample.Action == PointerAction.Pressed &&
                !sample.IsMiddleButtonPressed && !sample.IsSpacePressed && !_arbiter.IsSpaceHeld)
            {
                if (TryHitTestBinderTabs(sample.ScreenX, sample.ScreenY, out int hitPage, out var hitBtn, out float tabX, out float tabY))
                {
                    _activeBinderTabPointerId = sample.PointerId;
                    _hoveredBinderTabPageIndex = hitPage;
                    _hoveredBinderTabButton = hitBtn;

                    bool actionable = hitBtn switch
                    {
                        BinderTabButton.AddAfter => true,
                        BinderTabButton.Menu => true,
                        BinderTabButton.MoveUp => hitPage > 0,
                        BinderTabButton.MoveDown => hitPage < _pages.Count - 1,
                        _ => false
                    };
                    if (actionable)
                    {
                        var (zy, zh) = BinderTabLayout.GetZoneVerticalBounds(tabY, hitBtn);
                        OnBinderTabHoverChanged?.Invoke(-1, BinderTabButton.None, 0, 0);
                        OnBinderTabAction?.Invoke(hitPage, hitBtn, tabX + BinderTabLayout.TabWidth, zy + zh * 0.5f);
                    }
                    return;
                }
            }
            else if (sample.Action == PointerAction.Moved &&
                     _wetPoints.Count == 0 && !_isErasing &&
                     _lassoDragMode == LassoDragMode.None &&
                     !_isDrawingTape && !_isSelectMovePanning &&
                     _rulerDragMode == RulerDragMode.None)
            {
                int prevPage = _hoveredBinderTabPageIndex;
                var prevBtn = _hoveredBinderTabButton;
                if (TryHitTestBinderTabs(sample.ScreenX, sample.ScreenY, out int hovPage, out var hovBtn, out float hovTabX, out float hovTabY))
                {
                    _hoveredBinderTabPageIndex = hovPage;
                    _hoveredBinderTabButton = hovBtn;
                    if (prevPage != hovPage || prevBtn != hovBtn)
                    {
                        var (zy, zh) = BinderTabLayout.GetZoneVerticalBounds(hovTabY, hovBtn);
                        OnBinderTabHoverChanged?.Invoke(hovPage, hovBtn, hovTabX, zy + zh * 0.5f);
                    }
                }
                else
                {
                    _hoveredBinderTabPageIndex = -1;
                    _hoveredBinderTabButton = BinderTabButton.None;
                    if (prevPage != -1 || prevBtn != BinderTabButton.None)
                    {
                        OnBinderTabHoverChanged?.Invoke(-1, BinderTabButton.None, 0, 0);
                    }
                }
            }
        }
        else if (!binderTabsInteractive && (_hoveredBinderTabPageIndex != -1 || _hoveredBinderTabButton != BinderTabButton.None))
        {
            _hoveredBinderTabPageIndex = -1;
            _hoveredBinderTabButton = BinderTabButton.None;
            OnBinderTabHoverChanged?.Invoke(-1, BinderTabButton.None, 0, 0);
        }

        // Intercept On-Screen Ruler & Protractor manipulation (drag body, rotate handles, wheel over ruler)
        // Only active in Ink / Shapes drawing modes (and not when the Eraser tool is selected),
        // so Lasso, Select/Move, Eraser, Tape, Laser, and TextBox operate cleanly over strokes near the ruler.
        bool rulerInteractive = _ruler.IsVisible && !_arbiter.IsReadOnly &&
            _interactionMode is ActiveInteractionMode.Ink or ActiveInteractionMode.Shapes &&
            !_arbiter.IsPenToolEraser;
        if (!rulerInteractive && _rulerDragMode != RulerDragMode.None)
        {
            _rulerDragMode = RulerDragMode.None;
            _rulerDragPointerId = null;
        }
        if (rulerInteractive && HandleRulerPointer(in sample))
        {
            return;
        }

        // Intercept Read-Only mouse/pen press/move/release for Tape toggle, PDF hyperlink clicks & PDF text selection
        if (_arbiter.IsReadOnly &&
            sample.DeviceKind is InputDeviceKind.Mouse or InputDeviceKind.Pen &&
            sample.Action != PointerAction.WheelChanged &&
            !sample.IsMiddleButtonPressed && !sample.IsSpacePressed && !_arbiter.IsSpaceHeld)
        {
            if (HandleReadOnlyPointer(in sample))
                return;
        }

        var action = _arbiter.Process(in sample);
        ApplyArbitratedAction(in action);
    }

    private bool HandleRulerPointer(in RawInputSample s)
    {
        var (wx, wy) = _mainCamera.ScreenToWorld(s.ScreenX, s.ScreenY);

        if (s.Action == PointerAction.WheelChanged && !s.IsCtrlPressed && _ruler.HitTestBody(wx, wy, margin: 4.0))
        {
            double step = s.WheelDelta > 0 ? 2.5 : -2.5;
            _ruler.AngleDegrees = RulerState.SnapAngle(_ruler.AngleDegrees + step, toleranceDegrees: 1.5);
            return true;
        }

        if (_rulerDragMode != RulerDragMode.None)
        {
            if (_rulerDragPointerId != s.PointerId) return false;
            switch (s.Action)
            {
                case PointerAction.Moved:
                    if (_rulerDragMode == RulerDragMode.Moving)
                    {
                        _ruler.CenterX = _rulerStartCenterX + (wx - _rulerDragStartWorldX);
                        _ruler.CenterY = _rulerStartCenterY + (wy - _rulerDragStartWorldY);
                    }
                    else if (_rulerDragMode == RulerDragMode.Rotating)
                    {
                        double curAngle = Math.Atan2(wy - _ruler.CenterY, wx - _ruler.CenterX);
                        double deltaDeg = (curAngle - _rulerStartPointerAngleRad) * 180.0 / Math.PI;
                        _ruler.AngleDegrees = RulerState.SnapAngle(_rulerStartAngleDeg + deltaDeg);
                    }
                    return true;

                case PointerAction.Released:
                case PointerAction.Canceled:
                case PointerAction.CaptureLost:
                    _rulerDragMode = RulerDragMode.None;
                    _rulerDragPointerId = null;
                    return true;
            }
            return true;
        }

        if (s.Action == PointerAction.Pressed && !s.IsMiddleButtonPressed && !s.IsSpacePressed && !_arbiter.IsSpaceHeld)
        {
            double handleRad = 18.0 / Math.Max(0.5, _mainCamera.Zoom);
            if (_ruler.HitTestRotateHandle(wx, wy, handleRad))
            {
                _rulerDragMode = RulerDragMode.Rotating;
                _rulerDragPointerId = s.PointerId;
                _rulerStartAngleDeg = _ruler.AngleDegrees;
                _rulerStartPointerAngleRad = Math.Atan2(wy - _ruler.CenterY, wx - _ruler.CenterX);
                return true;
            }

            // Drag ruler body to reposition it visually
            if (_ruler.HitTestBody(wx, wy, margin: 0.0))
            {
                _rulerDragMode = RulerDragMode.Moving;
                _rulerDragPointerId = s.PointerId;
                _rulerDragStartWorldX = wx;
                _rulerDragStartWorldY = wy;
                _rulerStartCenterX = _ruler.CenterX;
                _rulerStartCenterY = _ruler.CenterY;
                return true;
            }
        }

        return false;
    }

    private bool HandleReadOnlyPointer(in RawInputSample s)
    {
        switch (s.Action)
        {
            case PointerAction.Pressed:
            {
                _readOnlyPointerId = s.PointerId;
                _readOnlyStartScreenX = s.ScreenX;
                _readOnlyStartScreenY = s.ScreenY;
                var (wx, wy) = _mainCamera.ScreenToWorld(s.ScreenX, s.ScreenY);
                _readOnlyStartWorldX = wx;
                _readOnlyStartWorldY = wy;
                _readOnlyStartPageIndex = GetCurrentActivePageIndex(wx, wy);
                _readOnlyDraggingText = _hasPdfDocument;
                if (!_hasPdfDocument)
                {
                    // Let GestureArbiter also pan when no PDF is open
                    _arbiter.Process(in s);
                }
                return true;
            }
            case PointerAction.Moved:
            {
                if (_readOnlyPointerId != s.PointerId) return false;
                if (_readOnlyDraggingText && _hasPdfDocument)
                {
                    var (wx, wy) = _mainCamera.ScreenToWorld(s.ScreenX, s.ScreenY);
                    int pIdx = _readOnlyStartPageIndex;
                    var pRect = _pageLayout.Layouts.Count > 0 ? _pageLayout.GetPageRect(pIdx) : new RectD(0, 0, 794, 1123);
                    OnReadOnlyTextDrag?.Invoke(_readOnlyStartWorldX, _readOnlyStartWorldY, wx, wy, pIdx, pRect, false);
                    return true;
                }
                var panAction = _arbiter.Process(in s);
                ApplyArbitratedAction(in panAction);
                return true;
            }
            case PointerAction.Released:
            {
                if (_readOnlyPointerId != s.PointerId) return false;
                _readOnlyPointerId = null;
                float dx = s.ScreenX - _readOnlyStartScreenX;
                float dy = s.ScreenY - _readOnlyStartScreenY;
                var (wx, wy) = _mainCamera.ScreenToWorld(s.ScreenX, s.ScreenY);

                if (dx * dx + dy * dy < 36f)
                {
                    int tapPageIdx = GetCurrentActivePageIndex(wx, wy);
                    var tapPageRect = _pageLayout.Layouts.Count > 0 ? _pageLayout.GetPageRect(tapPageIdx) : new RectD(0, 0, 794, 1123);
                    _pdfTextSelectionRects = null;
                    if (!TryToggleTapeAt(wx, wy))
                    {
                        OnReadOnlyTap?.Invoke(wx, wy, tapPageIdx, tapPageRect);
                    }
                }
                else if (_readOnlyDraggingText && _hasPdfDocument)
                {
                    int dragPageIdx = _readOnlyStartPageIndex;
                    var dragPageRect = _pageLayout.Layouts.Count > 0 ? _pageLayout.GetPageRect(dragPageIdx) : new RectD(0, 0, 794, 1123);
                    OnReadOnlyTextDrag?.Invoke(_readOnlyStartWorldX, _readOnlyStartWorldY, wx, wy, dragPageIdx, dragPageRect, true);
                }
                else
                {
                    _arbiter.Process(in s);
                }
                _readOnlyDraggingText = false;
                return true;
            }
            case PointerAction.Canceled or PointerAction.CaptureLost:
                _readOnlyPointerId = null;
                _readOnlyDraggingText = false;
                return false;
            default:
                return false;
        }
    }

    private void ApplyArbitratedAction(in ArbitratedAction action)
    {
        // Route temporary Pen Button 2 overrides (e.g. Lasso while held) & non-Ink tools
        if (action.Kind is ArbiterActionKind.DrawStart or ArbiterActionKind.DrawMove or ArbiterActionKind.DrawEnd or ArbiterActionKind.DrawCancel)
        {
            if (action.PenOverride == PenButtonAction.Lasso)
            {
                HandleLassoAction(in action);
                return;
            }

            _activePenOverrideHighlighter = action.PenOverride == PenButtonAction.Highlighter;

            if (action.PenOverride != PenButtonAction.Highlighter)
            {
                switch (_interactionMode)
                {
                    case ActiveInteractionMode.Lasso:
                        HandleLassoAction(in action);
                        return;
                    case ActiveInteractionMode.SelectMove:
                        HandleSelectMoveAction(in action);
                        return;
                    case ActiveInteractionMode.TextBox:
                        HandleTextBoxAction(in action);
                        return;
                    case ActiveInteractionMode.Tape:
                        HandleTapeAction(in action);
                        return;
                    case ActiveInteractionMode.Laser:
                        HandleLaserAction(in action);
                        return;
                }
            }
        }

        switch (action.Kind)
        {
            case ArbiterActionKind.DrawStart:
            {
                // Double-tap on an existing TextBox opens live editor even while in Ink mode
                if (CheckDoubleTapTextBox(action.ScreenX, action.ScreenY))
                    return;

                _stabilizer.Reset();
                _wetPoints.Clear();
                _wetStrokeBuffer.Clear();
                _activeWetStrokeId = Guid.NewGuid();
                _wetPreviewDirty = false;
                _wetSnapped = false;
                _wetSnappedIsClosed = false;
                _holdAnchorScreenX = action.ScreenX;
                _holdAnchorScreenY = action.ScreenY;
                _holdStartTicks = Stopwatch.GetTimestamp();

                var (wx, wy) = _mainCamera.ScreenToWorld(action.ScreenX, action.ScreenY);

                // Fixed-Page boundary guard when AllowWritingOutsidePageBounds is disabled
                _activeDrawPageBounds = null;
                if (!_allowWritingOutsidePageBounds && _mainCamera.Mode == CanvasMode.FixedPages && _pageLayout.Layouts.Count > 0)
                {
                    if (!TryFindOwningPageRect(wx, wy, out var owningRect))
                        return;
                    _activeDrawPageBounds = owningRect;
                }

                _shapeStartWorldX = wx;
                _shapeStartWorldY = wy;

                if (_interactionMode == ActiveInteractionMode.Shapes && _directShapeTool != DirectShapeTool.AutoSnap)
                {
                    _hasRulerAnchor = false;
                    _wetSnapped = true;
                    _wetSnappedIsClosed = _directShapeTool != DirectShapeTool.Line;
                    PopulateDirectShapeWetPoints(_directShapeTool, wx, wy, wx, wy, action.IsShiftPressed, action.TimestampUs);
                    RebuildWetPreview();
                    break;
                }

                // Global angle-guide ruler: anchor anywhere on the page!
                if (_ruler.IsVisible)
                {
                    _rulerAnchorX = wx;
                    _rulerAnchorY = wy;
                    _hasRulerAnchor = true;
                }
                else
                {
                    _hasRulerAnchor = false;
                }

                var (fx, fy, fp) = _stabilizer.Filter(wx, wy, action.Pressure, action.TimestampUs);
                _wetPoints.Add((fx, fy, fp, action.TiltX, action.TiltY, action.TimestampUs));
                RebuildWetPreview();
                break;
            }
            case ArbiterActionKind.DrawMove:
            {
                if (_wetPoints.Count == 0) return;

                if (_interactionMode == ActiveInteractionMode.Shapes && _directShapeTool != DirectShapeTool.AutoSnap)
                {
                    var (swx, swy) = _mainCamera.ScreenToWorld(action.ScreenX, action.ScreenY);
                    if (_activeDrawPageBounds.HasValue)
                    {
                        var pb = _activeDrawPageBounds.Value;
                        swx = Math.Clamp(swx, pb.MinX, pb.MaxX);
                        swy = Math.Clamp(swy, pb.MinY, pb.MaxY);
                    }
                    _wetSnapped = true;
                    _wetSnappedIsClosed = _directShapeTool != DirectShapeTool.Line;
                    PopulateDirectShapeWetPoints(_directShapeTool, _shapeStartWorldX, _shapeStartWorldY, swx, swy, action.IsShiftPressed, action.TimestampUs);
                    _wetPreviewDirty = true;
                    break;
                }

                float hdx = action.ScreenX - _holdAnchorScreenX;
                float hdy = action.ScreenY - _holdAnchorScreenY;
                if (hdx * hdx + hdy * hdy > 36.0f) // > 6 DIP movement resets hold timer
                {
                    _holdAnchorScreenX = action.ScreenX;
                    _holdAnchorScreenY = action.ScreenY;
                    _holdStartTicks = Stopwatch.GetTimestamp();
                    if (_wetSnapped) return; // keep snapped shape locked until release
                }
                else if (_wetSnapped)
                {
                    return;
                }

                var (wx, wy) = _mainCamera.ScreenToWorld(action.ScreenX, action.ScreenY);
                if (_ruler.IsVisible && _hasRulerAnchor)
                {
                    _ruler.ProjectOntoAngleRay(_rulerAnchorX, _rulerAnchorY, wx, wy, out wx, out wy);
                }
                if (_activeDrawPageBounds.HasValue)
                {
                    var pb = _activeDrawPageBounds.Value;
                    wx = Math.Clamp(wx, pb.MinX, pb.MaxX);
                    wy = Math.Clamp(wy, pb.MinY, pb.MaxY);
                }
                var (fx, fy, fp) = _stabilizer.Filter(wx, wy, action.Pressure, action.TimestampUs);
                _wetPoints.Add((fx, fy, fp, action.TiltX, action.TiltY, action.TimestampUs));
                _wetPreviewDirty = true;
                break;
            }
            case ArbiterActionKind.DrawEnd:
            {
                if (_wetPoints.Count > 0)
                {
                    if (_interactionMode == ActiveInteractionMode.Shapes && _directShapeTool != DirectShapeTool.AutoSnap)
                    {
                        var (swx, swy) = _mainCamera.ScreenToWorld(action.ScreenX, action.ScreenY);
                        if (_activeDrawPageBounds.HasValue)
                        {
                            var pb = _activeDrawPageBounds.Value;
                            swx = Math.Clamp(swx, pb.MinX, pb.MaxX);
                            swy = Math.Clamp(swy, pb.MinY, pb.MaxY);
                        }
                        _wetSnapped = true;
                        _wetSnappedIsClosed = _directShapeTool != DirectShapeTool.Line;
                        PopulateDirectShapeWetPoints(_directShapeTool, _shapeStartWorldX, _shapeStartWorldY, swx, swy, action.IsShiftPressed, action.TimestampUs);
                    }
                    else if (!_wetSnapped)
                    {
                        var (wx, wy) = _mainCamera.ScreenToWorld(action.ScreenX, action.ScreenY);
                        if (_ruler.IsVisible && _hasRulerAnchor)
                        {
                            _ruler.ProjectOntoAngleRay(_rulerAnchorX, _rulerAnchorY, wx, wy, out wx, out wy);
                        }
                        if (_activeDrawPageBounds.HasValue)
                        {
                            var pb = _activeDrawPageBounds.Value;
                            wx = Math.Clamp(wx, pb.MinX, pb.MaxX);
                            wy = Math.Clamp(wy, pb.MinY, pb.MaxY);
                        }
                        var last = _wetPoints[_wetPoints.Count - 1];
                        double dx = wx - last.X;
                        double dy = wy - last.Y;
                        if (dx * dx + dy * dy > 0.01)
                        {
                            float endPressure = action.Pressure > 0.05f ? action.Pressure : Math.Max(0.15f, last.Pressure * 0.65f);
                            _wetPoints.Add((wx, wy, endPressure, action.TiltX, action.TiltY, action.TimestampUs));
                        }

                        // Smart Ink Gesture: Scribble-to-Erase (if enabled and strokes exist beneath scribble)
                        if (_enableSmartInkGestures &&
                            _interactionMode == ActiveInteractionMode.Ink &&
                            InkGestureRecognizer.IsScribbleGesture(CollectionsMarshal.AsSpan(_wetPoints)) &&
                            TryScribbleEraseWetPoints())
                        {
                            _wetPoints.Clear();
                            _wetStrokeBuffer.Clear();
                            _activeWetStrokeId = Guid.Empty;
                            _wetPreviewDirty = false;
                            _wetSnapped = false;
                            _wetSnappedIsClosed = false;
                            _holdStartTicks = 0;
                            break;
                        }

                        // Dedicated Shapes tool (Auto-Snap) snaps automatically on pen-up!
                        if (_interactionMode == ActiveInteractionMode.Shapes)
                        {
                            TrySnapWetPointsToShape(minConfidence: 0.45);
                        }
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

                    // Zoom Window Auto-Advance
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
                _wetStrokeBuffer.Clear();
                _activeWetStrokeId = Guid.Empty;
                _wetPreviewDirty = false;
                _wetSnapped = false;
                _wetSnappedIsClosed = false;
                _holdStartTicks = 0;
                _hasRulerAnchor = false;
                _activeDrawPageBounds = null;
                break;
            }
            case ArbiterActionKind.DrawCancel:
                _wetPoints.Clear();
                _wetStrokeBuffer.Clear();
                _activeWetStrokeId = Guid.Empty;
                _wetPreviewDirty = false;
                _wetSnapped = false;
                _wetSnappedIsClosed = false;
                _holdStartTicks = 0;
                _hasRulerAnchor = false;
                _activeDrawPageBounds = null;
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
                        _interactionMode = ActiveInteractionMode.Ink;
                        OnEraserAutoDeselected?.Invoke();
                    }
                }
                break;
            }

            case ArbiterActionKind.PanDelta:
                _mainCamera.PanByScreenDelta(action.DeltaX, action.DeltaY);
                ClampMainCameraIfFixedPages();
                if (_lassoSelection != null && !_lassoSelection.IsEmpty) NotifyLassoSelectionChanged();
                break;

            case ArbiterActionKind.ZoomAt:
                if (action.DeltaX != 0 || action.DeltaY != 0)
                {
                    _mainCamera.PanByScreenDelta(action.DeltaX, action.DeltaY);
                }
                _mainCamera.SetZoom(_mainCamera.Zoom * action.ZoomFactor, action.ScreenX, action.ScreenY);
                ClampMainCameraIfFixedPages();
                if (_lassoSelection != null && !_lassoSelection.IsEmpty) NotifyLassoSelectionChanged();
                break;
        }
    }

    private bool TryScribbleEraseWetPoints()
    {
        if (_wetPoints.Count < 6) return false;
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        var scribbleXy = new (double X, double Y)[_wetPoints.Count];
        for (int i = 0; i < _wetPoints.Count; i++)
        {
            var p = _wetPoints[i];
            scribbleXy[i] = (p.X, p.Y);
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }
        var scribbleBox = RectD.FromMinMax(minX, minY, maxX, maxY).Inflate(6.0);
        var candidates = new List<RTreeIndex.IndexedStroke>(32);
        _spatialIndex.Query(in scribbleBox, candidates);
        if (candidates.Count == 0) return false;

        // Stage B: require >= 3 distinct true segment-to-segment crossings across underlying strokes
        int totalDistinctCrossings = 0;
        var hitStrokes = new List<Stroke>(8);

        for (int i = 0; i < candidates.Count; i++)
        {
            var s = candidates[i].Stroke;
            if (s.IsDeleted || s.Points.Length < 2) continue;

            var targetXy = new (double X, double Y)[s.Points.Length];
            for (int p = 0; p < s.Points.Length; p++)
            {
                targetXy[p] = (s.OriginX + s.Points[p].X, s.OriginY + s.Points[p].Y);
            }

            double tol = Math.Max(4.0, s.BaseWidth * 0.75 + 2.5);
            int crossings = InkGestureRecognizer.CountDistinctIntersections(scribbleXy, targetXy, tol, clusterRadius: 4.0);
            if (crossings > 0)
            {
                totalDistinctCrossings += crossings;
                hitStrokes.Add(s);
            }
        }

        if (totalDistinctCrossings < 3 || hitStrokes.Count == 0) return false;

        var removed = new List<Stroke>(hitStrokes.Count);
        RectD dirtyRect = RectD.Empty;

        for (int i = 0; i < hitStrokes.Count; i++)
        {
            var s = hitStrokes[i];
            s.IsDeleted = true;
            _spatialIndex.Remove(s.Id);
            if (!_renderer.RemoveFromHotRing(s.Id))
            {
                dirtyRect = dirtyRect.Union(s.Bounds);
            }
            removed.Add(s.Clone(isDeleted: true));
        }

        if (!dirtyRect.IsEmpty)
        {
            _renderer.InvalidateWorldRect(0, dirtyRect);
        }
        OnEraseCommitted?.Invoke(removed, Array.Empty<Stroke>());
        return true;
    }

    private bool TrySnapWetPointsToShape(double minConfidence)
    {
        if (_wetPoints.Count < 4) return false;
        if (!ShapeRecognizer.TryRecognize(CollectionsMarshal.AsSpan(_wetPoints), out var shape, minConfidence))
            return false;

        float avgP = 0f;
        for (int i = 0; i < _wetPoints.Count; i++) avgP += _wetPoints[i].Pressure;
        avgP = Math.Clamp(avgP / _wetPoints.Count, 0.35f, 0.85f);
        long baseTs = _wetPoints[0].TsUs;

        var snappedPts = ShapeRecognizer.BuildStrokePoints(shape, avgP, baseTs);
        _wetPoints.Clear();
        for (int i = 0; i < snappedPts.Length; i++)
        {
            var p = snappedPts[i];
            _wetPoints.Add((p.X, p.Y, p.Pressure, p.TiltX, p.TiltY, p.TimestampUs));
        }

        _wetSnapped = true;
        _wetSnappedIsClosed = shape.IsClosed;
        RebuildWetPreview();
        return true;
    }

    // -------------------------------------------------------------------------
    // Lasso State Machine
    // -------------------------------------------------------------------------

    private void HandleLassoAction(in ArbitratedAction action)
    {
        var (wx, wy) = _mainCamera.ScreenToWorld(action.ScreenX, action.ScreenY);

        switch (action.Kind)
        {
            case ArbiterActionKind.DrawStart:
            {
                if (_lassoSelection != null && !_lassoSelection.IsEmpty)
                {
                    var b = _lassoSelection.Bounds;
                    var tl = _mainCamera.WorldToScreen(b.MinX, b.MinY);
                    var br = _mainCamera.WorldToScreen(b.MaxX, b.MaxY);
                    float w = Math.Max(8, br.X - tl.X);
                    float h = Math.Max(8, br.Y - tl.Y);

                    var rotHandle = new Vector2(tl.X + w * 0.5f, tl.Y - 24f);
                    var corners = new[]
                    {
                        new Vector2(tl.X, tl.Y),
                        new Vector2(tl.X + w, tl.Y),
                        new Vector2(tl.X + w, tl.Y + h),
                        new Vector2(tl.X, tl.Y + h)
                    };
                    var pt = new Vector2(action.ScreenX, action.ScreenY);

                    _lassoPivotX = (b.MinX + b.MaxX) * 0.5;
                    _lassoPivotY = (b.MinY + b.MaxY) * 0.5;
                    _lassoDragStartWorldX = wx;
                    _lassoDragStartWorldY = wy;

                    if (Vector2.Distance(pt, rotHandle) <= 16f)
                    {
                        BeginLassoTransform(LassoDragMode.Rotating, wx, wy);
                        return;
                    }
                    for (int i = 0; i < corners.Length; i++)
                    {
                        if (Vector2.Distance(pt, corners[i]) <= 14f)
                        {
                            BeginLassoTransform(LassoDragMode.Scaling, wx, wy);
                            return;
                        }
                    }
                    if (b.Contains(wx, wy))
                    {
                        BeginLassoTransform(LassoDragMode.Moving, wx, wy);
                        return;
                    }
                }

                // Start a new freehand lasso loop
                ClearLassoSelectionInternal();
                _lassoLoop.Clear();
                _lassoLoop.Add((wx, wy));
                _lassoDragMode = LassoDragMode.DrawingLoop;
                break;
            }

            case ArbiterActionKind.DrawMove:
            {
                if (_lassoDragMode == LassoDragMode.DrawingLoop)
                {
                    _lassoLoop.Add((wx, wy));
                }
                else if (_lassoDragStartSnapshot != null && _lassoDragMode is LassoDragMode.Moving or LassoDragMode.Scaling or LassoDragMode.Rotating)
                {
                    double tx = 0, ty = 0, sx = 1, sy = 1, rotDeg = 0;
                    if (_lassoDragMode == LassoDragMode.Moving)
                    {
                        tx = wx - _lassoDragStartWorldX;
                        ty = wy - _lassoDragStartWorldY;
                    }
                    else if (_lassoDragMode == LassoDragMode.Scaling)
                    {
                        double dist = Math.Sqrt((wx - _lassoPivotX) * (wx - _lassoPivotX) + (wy - _lassoPivotY) * (wy - _lassoPivotY));
                        double factor = _lassoStartDist > 4.0 ? Math.Clamp(dist / _lassoStartDist, 0.25, 4.0) : 1.0;
                        sx = sy = factor;
                    }
                    else if (_lassoDragMode == LassoDragMode.Rotating)
                    {
                        double curAngle = Math.Atan2(wy - _lassoPivotY, wx - _lassoPivotX);
                        rotDeg = (curAngle - _lassoStartAngleRad) * 180.0 / Math.PI;
                    }

                    bool moved = Math.Abs(tx) > 1e-3 || Math.Abs(ty) > 1e-3 ||
                                 Math.Abs(sx - 1.0) > 1e-3 || Math.Abs(sy - 1.0) > 1e-3 ||
                                 Math.Abs(rotDeg) > 1e-3;
                    if (!moved && !_lassoTransformMoved)
                        break;

                    _lassoTransformMoved = true;
                    var (newStrokes, newObjects) = LassoEngine.TransformSelection(
                        _lassoDragStartSnapshot, tx, ty, sx, sy, rotDeg, _lassoPivotX, _lassoPivotY);
                    ApplyInMemorySelectionUpdate(newStrokes, newObjects);
                }
                break;
            }

            case ArbiterActionKind.DrawEnd:
            {
                if (_lassoDragMode == LassoDragMode.DrawingLoop)
                {
                    _lassoLoop.Add((wx, wy));
                    var sel = SelectLassoInCurrentMode(CollectionsMarshal.AsSpan(_lassoLoop));
                    _lassoLoop.Clear();
                    _lassoSelection = sel.IsEmpty ? null : sel;
                    NotifyLassoSelectionChanged();
                }
                else if (_lassoDragStartSnapshot != null && _lassoSelection != null &&
                         _lassoDragMode is LassoDragMode.Moving or LassoDragMode.Scaling or LassoDragMode.Rotating)
                {
                    if (_lassoTransformMoved)
                    {
                        OnSelectionTransformed?.Invoke(
                            _lassoDragStartSnapshot.Strokes.Select(s => s.Clone()).ToList(),
                            _lassoSelection.Strokes.Select(s => s.Clone()).ToList(),
                            _lassoDragStartSnapshot.Objects.Select(o => o.Clone()).ToList(),
                            _lassoSelection.Objects.Select(o => o.Clone()).ToList());
                    }
                    NotifyLassoSelectionChanged();
                }

                _lassoDragMode = LassoDragMode.None;
                _lassoDragStartSnapshot = null;
                _lassoTransformMoved = false;
                break;
            }

            case ArbiterActionKind.DrawCancel:
                if (_lassoDragMode is LassoDragMode.Moving or LassoDragMode.Scaling or LassoDragMode.Rotating &&
                    _lassoDragStartSnapshot != null)
                {
                    var currentBounds = _lassoSelection?.Bounds ?? RectD.Empty;
                    var restoredStrokes = _lassoDragStartSnapshot.Strokes.Select(s => s.Clone()).ToList();
                    var restoredObjects = _lassoDragStartSnapshot.Objects.Select(o => o.Clone()).ToList();
                    ApplyInMemorySelectionUpdate(restoredStrokes, restoredObjects);
                    var restoredBounds = _lassoSelection?.Bounds ?? RectD.Empty;
                    var unionBounds = currentBounds.IsEmpty
                        ? restoredBounds
                        : (restoredBounds.IsEmpty ? currentBounds : currentBounds.Union(restoredBounds));
                    if (!unionBounds.IsEmpty)
                    {
                        _renderer.InvalidateWorldRect(0, unionBounds);
                    }
                }
                _lassoLoop.Clear();
                _lassoDragMode = LassoDragMode.None;
                _lassoDragStartSnapshot = null;
                _lassoTransformMoved = false;
                break;
        }
    }

    private void BeginLassoTransform(LassoDragMode mode, double wx, double wy)
    {
        _lassoDragMode = mode;
        _lassoTransformMoved = false;
        _lassoDragStartSnapshot = new LassoSelection();
        foreach (var s in _lassoSelection!.Strokes) _lassoDragStartSnapshot.Strokes.Add(s.Clone());
        foreach (var o in _lassoSelection.Objects) _lassoDragStartSnapshot.Objects.Add(o.Clone());
        _lassoDragStartSnapshot.RecomputeBounds();
        _lassoStartAngleRad = Math.Atan2(wy - _lassoPivotY, wx - _lassoPivotX);
        _lassoStartDist = Math.Sqrt((wx - _lassoPivotX) * (wx - _lassoPivotX) + (wy - _lassoPivotY) * (wy - _lassoPivotY));
    }

    private void ApplyInMemorySelectionUpdate(List<Stroke> newStrokes, List<CanvasObject> newObjects)
    {
        var updatedSel = new LassoSelection();
        foreach (var ns in newStrokes)
        {
            if (_strokesById.TryGetValue(ns.Id, out var old))
            {
                _spatialIndex.Remove(old.Id);
                if (!_renderer.RemoveFromHotRing(old.Id)) _renderer.InvalidateWorldRect(0, old.Bounds);
                int idx = _strokes.IndexOf(old);
                if (idx >= 0) _strokes[idx] = ns;
                else _strokes.Add(ns);
                _strokesById[ns.Id] = ns;
                _spatialIndex.Insert(ns);
                if (ns.Tool != StrokeTool.Highlighter) _renderer.PromoteToHotRing(ns);
                else _renderer.InvalidateWorldRect(0, ns.Bounds);
            }
            updatedSel.Strokes.Add(ns);
        }

        foreach (var no in newObjects)
        {
            if (_canvasObjectsById.TryGetValue(no.Id, out var old))
            {
                _renderer.InvalidateWorldRect(0, old.GetBounds());
                int idx = _canvasObjects.IndexOf(old);
                if (idx >= 0) _canvasObjects[idx] = no;
                else _canvasObjects.Add(no);
                _canvasObjectsById[no.Id] = no;
                _renderer.InvalidateWorldRect(0, no.GetBounds());
            }
            updatedSel.Objects.Add(no);
        }

        updatedSel.RecomputeBounds();
        _lassoSelection = updatedSel;
        NotifyLassoSelectionChanged();
    }

    private void DeleteActiveLassoSelection()
    {
        if (_lassoSelection == null || _lassoSelection.IsEmpty) return;

        var removedStrokes = _lassoSelection.Strokes.Select(s => s.Clone(isDeleted: true)).ToList();
        var removedObjects = _lassoSelection.Objects.Select(o => o.Clone(isDeleted: true)).ToList();

        foreach (var s in _lassoSelection.Strokes)
        {
            s.IsDeleted = true;
            _spatialIndex.Remove(s.Id);
            if (!_renderer.RemoveFromHotRing(s.Id)) _renderer.InvalidateWorldRect(0, s.Bounds);
        }
        foreach (var o in _lassoSelection.Objects)
        {
            o.IsDeleted = true;
            _renderer.InvalidateWorldRect(0, o.GetBounds());
            _canvasObjects.Remove(o);
            _canvasObjectsById.Remove(o.Id);
        }

        ClearLassoSelectionInternal();
        OnSelectionDeleted?.Invoke(removedStrokes, removedObjects);
    }

    private void ClearLassoSelectionInternal()
    {
        bool had = _lassoSelection != null && !_lassoSelection.IsEmpty;
        _lassoSelection = null;
        _lassoLoop.Clear();
        _lassoDragMode = LassoDragMode.None;
        _lassoDragStartSnapshot = null;
        _lassoTransformMoved = false;
        if (had) NotifyLassoSelectionChanged();
    }

    private void NotifyLassoSelectionChanged()
    {
        if (OnLassoSelectionChanged == null) return;
        if (_lassoSelection == null || _lassoSelection.IsEmpty)
        {
            OnLassoSelectionChanged.Invoke(false, RectD.Empty, null);
            return;
        }
        var b = _lassoSelection.Bounds;
        var tl = _mainCamera.WorldToScreen(b.MinX, b.MinY);
        var br = _mainCamera.WorldToScreen(b.MaxX, b.MaxY);
        var screenBounds = RectD.FromMinMax(tl.X, tl.Y, br.X, br.Y);
        CanvasObject? singleImg = (_lassoSelection.Strokes.Count == 0 &&
                                   _lassoSelection.Objects.Count == 1 &&
                                   _lassoSelection.Objects[0].Kind == CanvasObjectKind.Image)
            ? _lassoSelection.Objects[0].Clone()
            : null;
        OnLassoSelectionChanged.Invoke(true, screenBounds, singleImg);
    }

    // -------------------------------------------------------------------------
    // TextBox & Tape & Laser Actions
    // -------------------------------------------------------------------------

    private void HandleTextBoxAction(in ArbitratedAction action)
    {
        if (action.Kind != ArbiterActionKind.DrawEnd) return;
        var (wx, wy) = _mainCamera.ScreenToWorld(action.ScreenX, action.ScreenY);
        int pageIdx = GetCurrentActivePageIndex(wx, wy);

        CanvasObject? hit = FindTopObjectAt(wx, wy, CanvasObjectKind.TextBox);
        if (hit != null)
        {
            var tl = _mainCamera.WorldToScreen(hit.WorldRect.MinX, hit.WorldRect.MinY);
            OnTextBoxEditRequested?.Invoke(hit.Clone(), hit.WorldRect.MinX, hit.WorldRect.MinY, tl.X, tl.Y, hit.PageIndex);
        }
        else
        {
            OnTextBoxEditRequested?.Invoke(null, wx, wy, action.ScreenX, action.ScreenY, pageIdx);
        }
    }

    private bool CheckDoubleTapTextBox(float screenX, float screenY)
    {
        long now = Stopwatch.GetTimestamp();
        double dtMs = (now - _lastTapTicks) * (1000.0 / Stopwatch.Frequency);
        float dx = screenX - _lastTapScreenX;
        float dy = screenY - _lastTapScreenY;
        _lastTapTicks = now;
        _lastTapScreenX = screenX;
        _lastTapScreenY = screenY;

        if (dtMs < 350.0 && dx * dx + dy * dy < 144f)
        {
            var (wx, wy) = _mainCamera.ScreenToWorld(screenX, screenY);
            var hit = FindTopObjectAt(wx, wy, CanvasObjectKind.TextBox);
            if (hit != null)
            {
                var tl = _mainCamera.WorldToScreen(hit.WorldRect.MinX, hit.WorldRect.MinY);
                OnTextBoxEditRequested?.Invoke(hit.Clone(), hit.WorldRect.MinX, hit.WorldRect.MinY, tl.X, tl.Y, hit.PageIndex);
                return true;
            }
        }
        return false;
    }

    private void HandleTapeAction(in ArbitratedAction action)
    {
        var (wx, wy) = _mainCamera.ScreenToWorld(action.ScreenX, action.ScreenY);
        switch (action.Kind)
        {
            case ArbiterActionKind.DrawStart:
                _activeDrawPageBounds = null;
                if (!_allowWritingOutsidePageBounds && _mainCamera.Mode == CanvasMode.FixedPages && _pageLayout.Layouts.Count > 0)
                {
                    if (!TryFindOwningPageRect(wx, wy, out var owningRect))
                        return;
                    _activeDrawPageBounds = owningRect;
                }
                _isDrawingTape = true;
                _tapeStartWorldX = wx;
                _tapeStartWorldY = wy;
                _tapeStartScreenX = action.ScreenX;
                _tapeStartScreenY = action.ScreenY;
                _tapePreview = null;
                break;

            case ArbiterActionKind.DrawMove:
                if (!_isDrawingTape) return;
                if (_activeDrawPageBounds.HasValue)
                {
                    var pb = _activeDrawPageBounds.Value;
                    wx = Math.Clamp(wx, pb.MinX, pb.MaxX);
                    wy = Math.Clamp(wy, pb.MinY, pb.MaxY);
                }
                var prevBounds = _tapePreview?.GetBounds();
                _tapePreview = BuildTapeObject(_tapeStartWorldX, _tapeStartWorldY, wx, wy);
                if (prevBounds.HasValue && !prevBounds.Value.IsEmpty)
                {
                    _renderer.InvalidateWorldRect(0, prevBounds.Value);
                }
                _renderer.InvalidateWorldRect(0, _tapePreview.GetBounds());
                break;

            case ArbiterActionKind.DrawEnd:
                if (!_isDrawingTape) return;
                if (_activeDrawPageBounds.HasValue)
                {
                    var pb = _activeDrawPageBounds.Value;
                    wx = Math.Clamp(wx, pb.MinX, pb.MaxX);
                    wy = Math.Clamp(wy, pb.MinY, pb.MaxY);
                }
                _isDrawingTape = false;
                _activeDrawPageBounds = null;
                if (_tapePreview != null) _renderer.InvalidateWorldRect(0, _tapePreview.GetBounds());
                _tapePreview = null;

                float sdx = action.ScreenX - _tapeStartScreenX;
                float sdy = action.ScreenY - _tapeStartScreenY;
                if (sdx * sdx + sdy * sdy < 64f)
                {
                    TryToggleTapeAt(wx, wy);
                    return;
                }

                var tape = BuildTapeObject(_tapeStartWorldX, _tapeStartWorldY, wx, wy);
                _canvasObjects.Add(tape);
                _canvasObjectsById[tape.Id] = tape;
                _renderer.InvalidateWorldRect(0, tape.GetBounds());
                OnCanvasObjectAdded?.Invoke(tape.Clone());
                break;

            case ArbiterActionKind.DrawCancel:
                _isDrawingTape = false;
                if (_tapePreview != null)
                {
                    var cancelBounds = _tapePreview.GetBounds();
                    _tapePreview = null;
                    if (!cancelBounds.IsEmpty)
                    {
                        _renderer.InvalidateWorldRect(0, cancelBounds);
                    }
                }
                break;
        }
    }

    private CanvasObject BuildTapeObject(double x0, double y0, double x1, double y1)
    {
        double minX = Math.Min(x0, x1);
        double maxX = Math.Max(x0, x1);
        double minY = Math.Min(y0, y1);
        double maxY = Math.Max(y0, y1);
        if (maxX - minX < 32.0) maxX = minX + 32.0;
        if (maxY - minY < 26.0)
        {
            double midY = (minY + maxY) * 0.5;
            minY = midY - 13.0;
            maxY = midY + 13.0;
        }
        int pageIdx = GetCurrentActivePageIndex(minX, minY);
        Guid? pageId = _pages.FirstOrDefault(p => p.PageIndex == pageIdx)?.PageId;
        return CanvasObject.CreateTape(pageIdx, pageId, RectD.FromMinMax(minX, minY, maxX, maxY), _penColorArgb, _nextZOrder++);
    }

    private bool TryToggleTapeAt(double wx, double wy)
    {
        var hit = FindTopObjectAt(wx, wy, CanvasObjectKind.Tape);
        if (hit == null) return false;
        var before = hit.Clone();
        hit.IsRevealed = !hit.IsRevealed;
        hit.UpdatedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _renderer.InvalidateWorldRect(0, hit.GetBounds());
        OnCanvasObjectUpdated?.Invoke(before, hit.Clone());
        return true;
    }

    private void HandleSelectMoveAction(in ArbitratedAction action)
    {
        var (wx, wy) = _mainCamera.ScreenToWorld(action.ScreenX, action.ScreenY);

        switch (action.Kind)
        {
            case ArbiterActionKind.DrawStart:
            {
                _isSelectMovePanning = false;

                // Double-click on a TextBox opens live editor
                if (CheckDoubleTapTextBox(action.ScreenX, action.ScreenY))
                    return;

                // If we already have a selection, check its rotation/scale handles or interior first
                if (_lassoSelection != null && !_lassoSelection.IsEmpty)
                {
                    var b = _lassoSelection.Bounds;
                    var tl = _mainCamera.WorldToScreen(b.MinX, b.MinY);
                    var br = _mainCamera.WorldToScreen(b.MaxX, b.MaxY);
                    float w = Math.Max(8, br.X - tl.X);
                    float h = Math.Max(8, br.Y - tl.Y);
                    var rotHandle = new Vector2(tl.X + w * 0.5f, tl.Y - 24f);
                    var corners = new[]
                    {
                        new Vector2(tl.X, tl.Y),
                        new Vector2(tl.X + w, tl.Y),
                        new Vector2(tl.X + w, tl.Y + h),
                        new Vector2(tl.X, tl.Y + h)
                    };
                    var pt = new Vector2(action.ScreenX, action.ScreenY);

                    _lassoPivotX = (b.MinX + b.MaxX) * 0.5;
                    _lassoPivotY = (b.MinY + b.MaxY) * 0.5;
                    _lassoDragStartWorldX = wx;
                    _lassoDragStartWorldY = wy;

                    if (Vector2.Distance(pt, rotHandle) <= 16f)
                    {
                        BeginLassoTransform(LassoDragMode.Rotating, wx, wy);
                        return;
                    }
                    for (int i = 0; i < corners.Length; i++)
                    {
                        if (Vector2.Distance(pt, corners[i]) <= 14f)
                        {
                            BeginLassoTransform(LassoDragMode.Scaling, wx, wy);
                            return;
                        }
                    }
                    if (b.Contains(wx, wy))
                    {
                        BeginLassoTransform(LassoDragMode.Moving, wx, wy);
                        return;
                    }
                }

                // Direct hit-test: top CanvasObject first (Image, TextBox, Tape)
                CanvasObject? hitObj = FindAnyTopObjectAt(wx, wy);
                if (hitObj != null)
                {
                    var sel = new LassoSelection();
                    sel.Objects.Add(hitObj);
                    sel.RecomputeBounds();
                    _lassoSelection = sel;
                    _lassoPivotX = (sel.Bounds.MinX + sel.Bounds.MaxX) * 0.5;
                    _lassoPivotY = (sel.Bounds.MinY + sel.Bounds.MaxY) * 0.5;
                    _lassoDragStartWorldX = wx;
                    _lassoDragStartWorldY = wy;
                    NotifyLassoSelectionChanged();
                    BeginLassoTransform(LassoDragMode.Moving, wx, wy);
                    return;
                }

                // Direct hit-test: nearest Stroke within 10 screen DIPs
                Stroke? hitStroke = FindTopStrokeAt(wx, wy, 10.0 / Math.Max(0.5, _mainCamera.Zoom));
                if (hitStroke != null)
                {
                    var sel = new LassoSelection();
                    sel.Strokes.Add(hitStroke);
                    sel.RecomputeBounds();
                    _lassoSelection = sel;
                    _lassoPivotX = (sel.Bounds.MinX + sel.Bounds.MaxX) * 0.5;
                    _lassoPivotY = (sel.Bounds.MinY + sel.Bounds.MaxY) * 0.5;
                    _lassoDragStartWorldX = wx;
                    _lassoDragStartWorldY = wy;
                    NotifyLassoSelectionChanged();
                    BeginLassoTransform(LassoDragMode.Moving, wx, wy);
                    return;
                }

                // Clicked empty canvas: clear selection and smoothly pan!
                ClearLassoSelectionInternal();
                _isSelectMovePanning = true;
                _selectMoveLastScreenX = action.ScreenX;
                _selectMoveLastScreenY = action.ScreenY;
                break;
            }

            case ArbiterActionKind.DrawMove:
                if (_isSelectMovePanning)
                {
                    float dx = action.ScreenX - _selectMoveLastScreenX;
                    float dy = action.ScreenY - _selectMoveLastScreenY;
                    _selectMoveLastScreenX = action.ScreenX;
                    _selectMoveLastScreenY = action.ScreenY;
                    _mainCamera.PanByScreenDelta(dx, dy);
                    ClampMainCameraIfFixedPages();
                }
                else
                {
                    HandleLassoAction(in action);
                }
                break;

            case ArbiterActionKind.DrawEnd:
            case ArbiterActionKind.DrawCancel:
                if (_isSelectMovePanning)
                {
                    _isSelectMovePanning = false;
                }
                else
                {
                    HandleLassoAction(in action);
                }
                break;
        }
    }

    private CanvasObject? FindAnyTopObjectAt(double wx, double wy)
    {
        bool isInfinite = _mainCamera.Mode == CanvasMode.InfiniteCanvas;
        int activeInf = GetActiveInfinitePageIndexClamped();
        for (int i = _canvasObjects.Count - 1; i >= 0; i--)
        {
            var o = _canvasObjects[i];
            if (!o.IsDeleted &&
                (!isInfinite || o.PageIndex == activeInf) &&
                o.Kind != CanvasObjectKind.PdfHighlight &&
                o.GetBounds().Contains(wx, wy))
                return o;
        }
        return null;
    }

    private Stroke? FindTopStrokeAt(double wx, double wy, double hitRadius)
    {
        var queryRect = new RectD(wx - hitRadius, wy - hitRadius, hitRadius * 2.0, hitRadius * 2.0);
        var candidates = new List<RTreeIndex.IndexedStroke>(32);
        _spatialIndex.Query(in queryRect, candidates);

        bool isInfinite = _mainCamera.Mode == CanvasMode.InfiniteCanvas;
        int activeInf = GetActiveInfinitePageIndexClamped();
        Stroke? best = null;
        long bestZ = long.MinValue;
        double r2 = hitRadius * hitRadius;

        for (int i = 0; i < candidates.Count; i++)
        {
            var s = candidates[i].Stroke;
            if (s.IsDeleted || s.ZOrder < bestZ) continue;
            if (isInfinite && s.PageIndex != activeInf) continue;
            double rad = Math.Max(hitRadius, s.BaseWidth * 0.6);
            double tol2 = rad * rad;
            var pts = s.Points;
            for (int p = 0; p < pts.Length; p++)
            {
                double px = s.OriginX + pts[p].X;
                double py = s.OriginY + pts[p].Y;
                double dx = px - wx;
                double dy = py - wy;
                if (dx * dx + dy * dy <= Math.Max(r2, tol2))
                {
                    best = s;
                    bestZ = s.ZOrder;
                    break;
                }
            }
        }
        return best;
    }

    private void HandleLaserAction(in ArbitratedAction action)
    {
        var (wx, wy) = _mainCamera.ScreenToWorld(action.ScreenX, action.ScreenY);
        switch (action.Kind)
        {
            case ArbiterActionKind.DrawStart:
                _laserDotActive = true;
                _laserDotWorld = (wx, wy);
                if (_laserMode == LaserMode.Trail)
                {
                    _laserTrailState.OnPointerDown(wx, wy);
                }
                break;
            case ArbiterActionKind.DrawMove:
                _laserDotActive = true;
                _laserDotWorld = (wx, wy);
                if (_laserMode == LaserMode.Trail)
                {
                    _laserTrailState.OnPointerMove(wx, wy);
                }
                break;
            case ArbiterActionKind.DrawEnd:
                _laserDotActive = false;
                if (_laserMode == LaserMode.Trail)
                {
                    _laserTrailState.OnPointerUp(Environment.TickCount64);
                }
                break;
            case ArbiterActionKind.DrawCancel:
                _laserDotActive = false;
                _laserTrailState.Clear();
                break;
        }
    }

    private CanvasObject? FindTopObjectAt(double wx, double wy, CanvasObjectKind kind)
    {
        bool isInfinite = _mainCamera.Mode == CanvasMode.InfiniteCanvas;
        int activeInf = GetActiveInfinitePageIndexClamped();
        for (int i = _canvasObjects.Count - 1; i >= 0; i--)
        {
            var o = _canvasObjects[i];
            if (!o.IsDeleted &&
                (!isInfinite || o.PageIndex == activeInf) &&
                o.Kind == kind &&
                o.GetBounds().Contains(wx, wy))
                return o;
        }
        return null;
    }

    private void RunEraseStep(double ax, double ay, double bx, double by)
    {
        double radius = 12.0 / Math.Max(0.5, _mainCamera.Zoom);
        int lod = _mainCamera.GetDiscreteLodBucket();
        int targetPageIndex = GetCurrentActivePageIndex(bx, by);
        long t0 = Stopwatch.GetTimestamp();
        _eraseEngine.EraseSegment(
            _spatialIndex,
            targetPageIndex,
            ax, ay, bx, by,
            radius,
            _eraserMode,
            _highlighterOnly,
            _reusableEraseResult,
            lod);
        long t1 = Stopwatch.GetTimestamp();

        _lastEraseMs = (t1 - t0) * (1000.0 / Stopwatch.Frequency);
        if (_reusableEraseResult.AnyChanged)
        {
            _eraseBakedDirtyRects.Clear();
            bool anyRemovedWasHot = false;
            var removedStrokes = _reusableEraseResult.RemovedStrokes;
            for (int i = 0; i < removedStrokes.Count; i++)
            {
                var rem = removedStrokes[i];
                _eraseGestureRemoved.Add(rem);
                if (_renderer.RemoveFromHotRing(rem.Id))
                {
                    anyRemovedWasHot = true;
                }
                else if (!rem.Bounds.IsEmpty)
                {
                    _eraseBakedDirtyRects.Add(rem.Bounds);
                }
            }

            var addedFragments = _reusableEraseResult.AddedFragments;
            for (int i = 0; i < addedFragments.Count; i++)
            {
                var frag = addedFragments[i];
                _strokes.Add(frag);
                _strokesById[frag.Id] = frag;
                _eraseGestureAdded.Add(frag);
                if (anyRemovedWasHot && frag.Tool != StrokeTool.Highlighter)
                {
                    _renderer.PromoteToHotRing(frag);
                }
                else if (anyRemovedWasHot && !frag.Bounds.IsEmpty)
                {
                    _eraseBakedDirtyRects.Add(frag.Bounds);
                }
            }

            _lastDirtyTiles = _reusableEraseResult.DirtyTiles.Count;
            if (_eraseBakedDirtyRects.Count > 0)
            {
                var eraseRenderObjects = BuildRenderObjectsForCurrentMode(includeTapePreview: false);
                _renderer.RepaintOrInvalidateErasedRects(
                    lod,
                    _eraseBakedDirtyRects,
                    _spatialIndex,
                    _paperTemplate,
                    _paperColor,
                    _mainCamera.Mode,
                    _pageLayout.Layouts,
                    _pages,
                    eraseRenderObjects,
                    GetActiveInfinitePageIndexClamped());
            }
        }
    }

    private void RebuildWetPreview()
    {
        _wetPreviewDirty = false;
        if (_wetPoints.Count == 0)
        {
            _wetStrokeBuffer.Clear();
            return;
        }

        if (_activeWetStrokeId == Guid.Empty)
        {
            _activeWetStrokeId = Guid.NewGuid();
        }

        bool isHl = _activePenOverrideHighlighter || (_activeTool == StrokeTool.Highlighter && _interactionMode != ActiveInteractionMode.Shapes);
        var tool = _activePenOverrideHighlighter
            ? StrokeTool.Highlighter
            : (_interactionMode == ActiveInteractionMode.Shapes ? StrokeTool.BallPen : _activeTool);
        uint color = isHl ? _highlighterColorArgb : _penColorArgb;
        float width = isHl ? _highlighterBaseWidth : _penBaseWidth;
        float sharp = tool == StrokeTool.FountainPen ? _penTipSharpness : 0.55f;

        uint fillColor = 0u;
        if (_wetSnapped && _wetSnappedIsClosed && _shapeFillEnabled)
        {
            byte alpha = (byte)Math.Clamp((int)Math.Round(_shapeFillOpacity * 255f), 1, 255);
            fillColor = ((uint)alpha << 24) | (color & 0x00FFFFFFu);
        }

        bool useStraightSnap = isHl && _highlighterSnap && !_wetSnapped && _wetPoints.Count >= 2;
        bool canAppendIncrementally =
            !useStraightSnap &&
            !_wetSnapped &&
            _wetStrokeBuffer.Count > 0 &&
            _wetStrokeBuffer.Id == _activeWetStrokeId &&
            _wetStrokeBuffer.Count <= _wetPoints.Count &&
            _wetStrokeBuffer.Tool == tool &&
            _wetStrokeBuffer.ColorArgb == color &&
            _wetStrokeBuffer.FillColorArgb == fillColor &&
            MathF.Abs(_wetStrokeBuffer.BaseWidth - width) <= 1e-4f &&
            MathF.Abs(_wetStrokeBuffer.TipSharpness - sharp) <= 1e-4f &&
            !_wetStrokeBuffer.IsGeometricShape;

        if (canAppendIncrementally)
        {
            for (int i = _wetStrokeBuffer.Count; i < _wetPoints.Count; i++)
            {
                var wp = _wetPoints[i];
                _wetStrokeBuffer.AppendWorldPoint(wp.X, wp.Y, wp.Pressure, wp.TiltX, wp.TiltY, wp.TsUs);
            }
            return;
        }

        ReadOnlySpan<(double X, double Y, float Pressure, float TiltX, float TiltY, long TsUs)> span;
        List<(double X, double Y, float Pressure, float TiltX, float TiltY, long TimestampUs)>? snapped = null;
        if (useStraightSnap)
        {
            snapped = HighlighterSnap.SnapToStraightLine(CollectionsMarshal.AsSpan(_wetPoints), snapToAxis: true);
            span = CollectionsMarshal.AsSpan(snapped);
        }
        else
        {
            span = CollectionsMarshal.AsSpan(_wetPoints);
        }

        int pageIndex = span.Length > 0 ? GetCurrentActivePageIndex(span[0].X, span[0].Y) : GetActiveInfinitePageIndexClamped();

        _wetStrokeBuffer.Begin(
            _activeWetStrokeId,
            pageIndex,
            tool,
            color,
            width,
            sharp,
            fillColor,
            _wetSnapped,
            span[0].X,
            span[0].Y);
        for (int i = 0; i < span.Length; i++)
        {
            var wp = span[i];
            _wetStrokeBuffer.AppendWorldPoint(wp.X, wp.Y, wp.Pressure, wp.TiltX, wp.TiltY, wp.TsUs);
        }
    }

    private void PopulateDirectShapeWetPoints(DirectShapeTool shape, double x0, double y0, double x1, double y1, bool isShiftPressed, long tsUs)
    {
        DirectShapeGeometry.BuildPoints((DirectShapeKind)shape, x0, y0, x1, y1, isShiftPressed, tsUs, _wetPoints);
    }

    private Stroke BuildStrokeFromWetPoints()
    {
        bool isHl = _activePenOverrideHighlighter || (_activeTool == StrokeTool.Highlighter && _interactionMode != ActiveInteractionMode.Shapes);
        var tool = _activePenOverrideHighlighter
            ? StrokeTool.Highlighter
            : (_interactionMode == ActiveInteractionMode.Shapes ? StrokeTool.BallPen : _activeTool);
        uint color = isHl ? _highlighterColorArgb : _penColorArgb;
        float width = isHl ? _highlighterBaseWidth : _penBaseWidth;
        float sharp = tool == StrokeTool.FountainPen ? _penTipSharpness : 0.55f;

        uint fillColor = 0u;
        if (_wetSnapped && _wetSnappedIsClosed && _shapeFillEnabled)
        {
            byte alpha = (byte)Math.Clamp((int)Math.Round(_shapeFillOpacity * 255f), 1, 255);
            fillColor = ((uint)alpha << 24) | (color & 0x00FFFFFFu);
        }

        ReadOnlySpan<(double X, double Y, float Pressure, float TiltX, float TiltY, long TsUs)> span;
        List<(double X, double Y, float Pressure, float TiltX, float TiltY, long TimestampUs)>? snapped = null;

        if (isHl && _highlighterSnap && !_wetSnapped && _wetPoints.Count >= 2)
        {
            snapped = HighlighterSnap.SnapToStraightLine(CollectionsMarshal.AsSpan(_wetPoints), snapToAxis: true);
            span = CollectionsMarshal.AsSpan(snapped);
        }
        else
        {
            span = CollectionsMarshal.AsSpan(_wetPoints);
        }

        int pageIndex = span.Length > 0 ? GetCurrentActivePageIndex(span[0].X, span[0].Y) : GetActiveInfinitePageIndexClamped();

        return Stroke.CreateFromWorldPoints(pageIndex, tool, color, width, sharp, span, _nextZOrder++, fillColorArgb: fillColor, isGeometricShape: _wetSnapped);
    }

    private void UpdateTelemetrySnapshot()
    {
        var stats = LatencyStats.Compute(_frameTimesMs.AsSpan(0, _frameTimeCount));
        string toolLabel = _arbiter.IsReadOnly
            ? "Read-Only"
            : _interactionMode switch
            {
                ActiveInteractionMode.Eraser => $"Eraser ({_eraserMode}{(_highlighterOnly ? ", HL-only" : "")})",
                ActiveInteractionMode.Shapes => _directShapeTool == DirectShapeTool.AutoSnap
                    ? (_shapeFillEnabled ? "Shapes · Auto (Fill)" : "Shapes · Auto")
                    : (_shapeFillEnabled ? $"Shapes · {_directShapeTool} (Fill)" : $"Shapes · {_directShapeTool}"),
                ActiveInteractionMode.Lasso => "Lasso",
                ActiveInteractionMode.TextBox => "Text Box",
                ActiveInteractionMode.Tape => "Tape",
                ActiveInteractionMode.Laser => $"Laser ({_laserMode})",
                ActiveInteractionMode.SelectMove => "Select / Move",
                _ => _activeTool.ToString()
            };

        int activePage = _mainCamera.Mode == CanvasMode.InfiniteCanvas
            ? GetActiveInfinitePageIndexClamped()
            : 0;
        if (_mainCamera.Mode == CanvasMode.FixedPages && _pageLayout.Layouts.Count > 0)
        {
            double cx = _mainCamera.WorldX + (_mainCamera.ViewportWidthDip * 0.5) / _mainCamera.Zoom;
            double cy = _mainCamera.WorldY + (_mainCamera.ViewportHeightDip * 0.5) / _mainCamera.Zoom;
            activePage = _pageLayout.WorldToPage(cx, cy);
        }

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
            toolLabel,
            Math.Round(_mainCamera.Zoom, 3),
            activePage);

        var anchorRect = _pageLayout.Layouts.Count > 0
            ? _pageLayout.GetPageRect(activePage)
            : new RectD(0, 0, 794, 1123);
        _latestViewport = new CameraViewportSnapshot(
            _mainCamera.WorldX,
            _mainCamera.WorldY,
            _mainCamera.Zoom,
            _mainCamera.ViewportWidthDip,
            _mainCamera.ViewportHeightDip,
            _pageLayout.TotalBounds,
            anchorRect,
            activePage,
            _mainCamera.Mode,
            _lastCameraPosGen);
    }

    private int GetActiveInfinitePageIndexClamped() =>
        _pages.Count > 0 ? Math.Clamp(_activeInfinitePageIndex, 0, _pages.Count - 1) : 0;

    private int GetCurrentActivePageIndex(double worldX, double worldY)
    {
        if (_mainCamera.Mode == CanvasMode.InfiniteCanvas)
        {
            return GetActiveInfinitePageIndexClamped();
        }
        return _pageLayout.Layouts.Count > 0 ? _pageLayout.WorldToPage(worldX, worldY) : 0;
    }

    private Guid? GetActiveInfinitePageId()
    {
        if (_pages.Count == 0) return null;
        int idx = Math.Clamp(_activeInfinitePageIndex, 0, _pages.Count - 1);
        return _pages[idx].PageId;
    }

    private bool HasContentOnPage(int pageIndex)
    {
        for (int i = 0; i < _strokes.Count; i++)
        {
            if (!_strokes[i].IsDeleted && _strokes[i].PageIndex == pageIndex) return true;
        }
        for (int i = 0; i < _canvasObjects.Count; i++)
        {
            if (!_canvasObjects[i].IsDeleted && _canvasObjects[i].PageIndex == pageIndex) return true;
        }
        return false;
    }

    private void SaveCurrentInfinitePageCamera(bool notifyPersist)
    {
        if (_mainCamera.Mode != CanvasMode.InfiniteCanvas || _pages.Count == 0) return;
        int idx = GetActiveInfinitePageIndexClamped();
        var page = _pages[idx];
        double wx = _mainCamera.WorldX;
        double wy = _mainCamera.WorldY;
        float zoom = (float)_mainCamera.Zoom;
        if (!double.IsFinite(wx) || !double.IsFinite(wy) || !float.IsFinite(zoom) || zoom <= 0f) return;

        _infinitePageCameras[page.PageId] = (wx, wy, zoom);
        page.CameraWorldX = wx;
        page.CameraWorldY = wy;
        page.CameraZoom = zoom;
        if (notifyPersist)
        {
            OnPageCameraChanged?.Invoke(page.PageId, wx, wy, zoom);
        }
    }

    private void RestoreInfinitePageCamera(int pageIndex)
    {
        if (_pages.Count == 0)
        {
            _mainCamera.WorldX = 0.0;
            _mainCamera.WorldY = 0.0;
            _mainCamera.SetZoomDirect(1.0);
            return;
        }

        int idx = Math.Clamp(pageIndex, 0, _pages.Count - 1);
        var page = _pages[idx];
        if (_infinitePageCameras.TryGetValue(page.PageId, out var cam))
        {
            _mainCamera.WorldX = cam.WorldX;
            _mainCamera.WorldY = cam.WorldY;
            _mainCamera.SetZoomDirect(cam.Zoom);
        }
        else if (page.HasSavedCamera)
        {
            double wx = page.CameraWorldX!.Value;
            double wy = page.CameraWorldY!.Value;
            float zoom = page.CameraZoom!.Value;
            _infinitePageCameras[page.PageId] = (wx, wy, zoom);
            _mainCamera.WorldX = wx;
            _mainCamera.WorldY = wy;
            _mainCamera.SetZoomDirect(zoom);
        }
        else
        {
            _mainCamera.WorldX = 0.0;
            _mainCamera.WorldY = 0.0;
            _mainCamera.SetZoomDirect(1.0);
        }
    }

    private void RebuildSpatialIndexForCurrentMode()
    {
        _spatialIndex.Clear();
        if (_mainCamera.Mode == CanvasMode.InfiniteCanvas)
        {
            int activeInf = GetActiveInfinitePageIndexClamped();
            _spatialIndex.BulkLoad(_strokes.Where(s => !s.IsDeleted && s.PageIndex == activeInf));
        }
        else
        {
            _spatialIndex.BulkLoad(_strokes.Where(s => !s.IsDeleted));
        }
    }

    private void SwitchActiveInfinitePage(int targetPageIndex, bool saveOutgoingCamera)
    {
        int clamped = _pages.Count > 0 ? Math.Clamp(targetPageIndex, 0, _pages.Count - 1) : 0;
        if (saveOutgoingCamera && clamped != _activeInfinitePageIndex)
        {
            SaveCurrentInfinitePageCamera(notifyPersist: true);
        }

        _wetPoints.Clear();
        _wetStrokeBuffer.Clear();
        _activeWetStrokeId = Guid.Empty;
        _wetPreviewDirty = false;
        _wetSnapped = false;
        _wetSnappedIsClosed = false;
        _holdStartTicks = 0;
        _hasRulerAnchor = false;
        _activeDrawPageBounds = null;
        _isErasing = false;
        _isDrawingTape = false;
        _tapePreview = null;
        _laserDotActive = false;
        _laserTrailState.Clear();
        ClearLassoSelectionInternal();

        _activeInfinitePageIndex = clamped;
        RestoreInfinitePageCamera(clamped);
        RebuildSpatialIndexForCurrentMode();
        _renderer.ClearHotRing();
        _renderer.InvalidateAllTiles();
    }

    private IReadOnlyList<CanvasObject> BuildRenderObjectsForCurrentMode(bool includeTapePreview)
    {
        if (_mainCamera.Mode == CanvasMode.InfiniteCanvas)
        {
            int activeInf = GetActiveInfinitePageIndexClamped();
            _activeInfiniteObjectsScratch.Clear();
            for (int i = 0; i < _canvasObjects.Count; i++)
            {
                var o = _canvasObjects[i];
                if (!o.IsDeleted && o.PageIndex == activeInf)
                {
                    _activeInfiniteObjectsScratch.Add(o);
                }
            }
            if (includeTapePreview && _tapePreview != null)
            {
                _activeInfiniteObjectsScratch.Add(_tapePreview);
            }
            return _activeInfiniteObjectsScratch;
        }

        if (includeTapePreview && _tapePreview != null)
        {
            _renderObjectsWithTape.Clear();
            _renderObjectsWithTape.AddRange(_canvasObjects);
            _renderObjectsWithTape.Add(_tapePreview);
            return _renderObjectsWithTape;
        }
        return _canvasObjects;
    }

    private LassoSelection SelectLassoInCurrentMode(ReadOnlySpan<(double X, double Y)> loop)
    {
        if (_mainCamera.Mode == CanvasMode.InfiniteCanvas)
        {
            int activeInf = GetActiveInfinitePageIndexClamped();
            return LassoEngine.Select(
                loop,
                _strokes.Where(s => !s.IsDeleted && s.PageIndex == activeInf),
                _canvasObjects.Where(o => !o.IsDeleted && o.PageIndex == activeInf),
                _lassoFilter);
        }
        return LassoEngine.Select(loop, _strokes, _canvasObjects, _lassoFilter);
    }

    private void ClampMainCameraIfFixedPages()
    {
        if (_mainCamera.Mode == CanvasMode.FixedPages && !_pageLayout.TotalBounds.IsEmpty)
        {
            _mainCamera.ClampToBounds(_pageLayout.TotalBounds, 80.0, 64.0, 110.0);
        }
    }

    private bool TryFindOwningPageRect(double wx, double wy, out RectD pageRect)
    {
        for (int i = 0; i < _pageLayout.Layouts.Count; i++)
        {
            var r = _pageLayout.Layouts[i].WorldRect;
            if (r.Contains(wx, wy))
            {
                pageRect = r;
                return true;
            }
        }
        pageRect = RectD.Empty;
        return false;
    }

    private bool TryHitTestBinderTabs(
        float screenX,
        float screenY,
        out int pageIndex,
        out BinderTabButton button,
        out float tabX,
        out float tabY)
    {
        for (int i = 0; i < _pageLayout.Layouts.Count; i++)
        {
            var pl = _pageLayout.Layouts[i];
            var bl = _mainCamera.WorldToScreen(pl.WorldRect.MinX, pl.WorldRect.MaxY);
            double dpiScale = Math.Max(0.5, _renderer.MainDpi / 96.0);
            float tx = (float)(Math.Floor(bl.X * dpiScale) / dpiScale) - BinderTabLayout.TabWidth;
            float ty = (float)(Math.Floor(bl.Y * dpiScale) / dpiScale) - BinderTabLayout.TabHeight;

            if (screenX >= tx && screenX <= tx + BinderTabLayout.TabWidth &&
                screenY >= ty && screenY <= ty + BinderTabLayout.TabHeight)
            {
                pageIndex = pl.PageIndex;
                button = BinderTabLayout.HitTestZone(screenY - ty);
                tabX = tx;
                tabY = ty;
                return true;
            }
        }

        pageIndex = -1;
        button = BinderTabButton.None;
        tabX = 0f;
        tabY = 0f;
        return false;
    }

    public void Dispose()
    {
        lock (_suspendLock)
        {
            if (_disposed) return;
            _disposed = true;
            _running = false;
            _suspended = false;
            _cmdChannel.Writer.TryWrite(new ShutdownCmd());
            _resumeEvent.Set();
            _wakeEvent.Set();
        }
        if (_thread.IsAlive)
        {
            _thread.Join(TimeSpan.FromSeconds(3));
        }
        _resumeEvent.Dispose();
        _wakeEvent.Dispose();
    }
}
