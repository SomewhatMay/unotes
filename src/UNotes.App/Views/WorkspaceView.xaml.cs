using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using UNotes.App.Input;
using UNotes.App.Rendering;
using UNotes.App.Services;
using UNotes.Core.Benchmarks;
using UNotes.Core.Geometry;
using UNotes.Core.Input;
using UNotes.Core.Model;
using UNotes.Core.Packaging;
using UNotes.Core.Pdf;
using UNotes.Core.Settings;
using UNotes.Core.Storage;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;
using WinRT.Interop;

namespace UNotes.App.Views;

public sealed partial class WorkspaceView : UserControl, IDisposable
{
    private enum SidebarTab { Pages, Outlines, Bookmarks }

    // Process-wide in-app Lasso clipboard (supports Copy/Paste across tabs/notebooks)
    private static List<Stroke> s_clipboardStrokes = new();
    private static List<CanvasObject> s_clipboardObjects = new();
    private static Guid s_clipboardSourceDocumentId;
    private static int s_clipboardSourcePageIndex = -1;

    private readonly record struct PersistItem(Action? Work, ManualResetEventSlim? FlushGate);

    private readonly SqliteStore _store;
    private readonly DocumentModel _document;
    private readonly RenderThread _renderThread;
    private readonly PdfService _pdfService = new();
    private readonly UndoRedoManager _undoRedo = new();
    private readonly Dictionary<Guid, UndoRedoManager> _infinitePageUndoRedo = new();
    private readonly HandwritingOcrService _handwritingOcr;
    private readonly Channel<PersistItem> _persistChannel = Channel.CreateUnbounded<PersistItem>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Task _persistWorker;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _hudTimer;
    private readonly ThemeShadow _floatingPillShadow = new();

    private readonly PenPreset _penPreset = PenPreset.CreateDefaultPen();
    private readonly PenPreset _highlighterPreset = PenPreset.CreateDefaultHighlighter();

    private const int MaxPdfTextCachePages = 24;
    private const int MaxPdfLinkCachePages = 48;
    private readonly ConcurrentDictionary<int, Task<PdfPageText>> _pdfTextCache = new();
    private readonly ConcurrentDictionary<int, Task<IReadOnlyList<PdfLinkItem>>> _pdfLinkCache = new();
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _inactiveTrimTimer;
    private CancellationTokenSource? _pdfRenderCts;
    private int _viewportSyncQueued;

    private IInkInputAdapter? _inputAdapter;
    private ActiveInteractionMode _activeInteractionMode = ActiveInteractionMode.Ink;
    private DirectShapeTool _selectedDirectShape = DirectShapeTool.AutoSnap;
    private StrokeTool _selectedPenTool = StrokeTool.FountainPen;
    private EraserMode _selectedEraserMode = EraserMode.Stroke;
    private LaserMode _selectedLaserMode = LaserMode.Trail;
    private bool _isHighlighterActive;
    private bool _isFullScreen;
    private bool _isSplitViewActive;
    private bool _initialContentReady;
    private int _activePageIndex;
    private int _initialPageIndex;
    private SidebarTab _sidebarTab = SidebarTab.Pages;
    private List<SidebarPageItem> _sidebarPageItems = new();
    private readonly Dictionary<int, SidebarPageItem> _sidebarItemsByPageIndex = new();
    private readonly PageThumbnailRenderer _thumbnailRenderer = new();
    private readonly PageLayoutEngine _sidebarLayoutEngine = new();
    private readonly SolidColorBrush _paperWhiteBrush = new(Colors.White);
    private readonly SolidColorBrush _paperCreamBrush = new(Color.FromArgb(255, 253, 248, 236));
    private readonly SolidColorBrush _paperDarkBrush = new(Color.FromArgb(255, 30, 36, 48));
    private readonly SolidColorBrush _transparentBorderBrush = new(Colors.Transparent);
    private CancellationTokenSource? _thumbnailCts;
    private int _highlightedSidebarPageIndex = -1;
    private IReadOnlyList<PdfOutlineItem> _pdfOutlines = Array.Empty<PdfOutlineItem>();
    private double _pdfDefaultWidthPt = 612.0;
    private double _pdfDefaultHeightPt = 792.0;
    private Color _pendingCustomColor = Color.FromArgb(255, 37, 99, 235);

    // Lazily constructed heavy flyout controls (avoid instantiating on every WorkspaceView open)
    private ColorPicker? _customColorPicker;
    private ElementTheme? _colorPickerFlyoutTheme;
    private Button? _btnShapeAutoSnap;
    private Button? _btnShapeLine;
    private Button? _btnShapeRect;
    private Button? _btnShapeCircle;
    private Button? _btnShapeTriangle;
    private ToggleSwitch? _tglShapeFill;
    private TextBlock? _txtShapeFillOpacity;
    private Slider? _sldShapeFillOpacity;
    private ElementTheme? _shapesFlyoutTheme;
    private bool _shapeFillEnabled;
    private int _shapeFillOpacityPct = 20;
    private CheckBox? _chkLassoHandwriting;
    private CheckBox? _chkLassoImages;
    private CheckBox? _chkLassoTextBoxes;
    private CheckBox? _chkLassoTape;
    private ElementTheme? _lassoFlyoutTheme;
    private bool _lassoIncludeHandwriting = true;
    private bool _lassoIncludeImages = true;
    private bool _lassoIncludeTextBoxes = true;
    private bool _lassoIncludeTape = true;

    // Live TextBox editing state
    private CanvasObject? _editingTextBoxOriginal;
    private double _editingTextWorldX;
    private double _editingTextWorldY;
    private int _editingTextPageIndex;
    private bool _committingTextBox;

    // Lasso contextual state
    private CanvasObject? _selectedSingleImage;

    // PDF Read-Only text selection state
    private string _selectedPdfText = string.Empty;
    private int _selectedPdfPageIndex;
    private List<RectD> _selectedPdfWorldRects = new();

    private volatile bool _isSpaceHeld;
    private volatile bool _disposed;
    private bool _started;
    private bool _isTabActive = true;
    private bool _sidebarDirty = true;
    private bool _suppressTemplateEvent;
    private bool _suppressScrollBarEvent;
    private bool _renderingHooked;
    private long _mainResizeGen;
    private long _zoomResizeGen;
    private long _pendingScrollGen;
    private int _lastDisplayedPageIndex = -1;
    private int _lastDisplayedPageCount = -1;
    private int _lastDisplayedZoomPct = -1;
    private CanvasMode? _lastDisplayedCanvasMode;
    private bool _hasLastScrollSync;
    private bool _lastScrollBarsCollapsed;
    private CanvasMode _lastScrollCanvasMode;
    private double _lastScrollWorldX;
    private double _lastScrollWorldY;
    private double _lastScrollZoom;
    private double _lastScrollViewportW;
    private double _lastScrollViewportH;
    private RectD _lastScrollBounds;
    private bool _lastScrollSyncValues;
    private XamlRoot? _trackedXamlRoot;
    private double _lastRasterizationScale = 1.0;
    private AppSettings _settings;

    public event Action? SettingsRequested;
    public event Action? SplitViewRequested;
    public event Action? FullScreenRequested;
    public event Action<AppSettings>? SettingsChanged;

    public Guid DocumentId => _document.Id;
    public string DocumentTitle => _document.Title;
    public bool IsEditingTextBox => TextBoxEditorHost.Visibility == Visibility.Visible;
    public long RenderLoopIterations => _renderThread.LoopIterations;
    public TelemetrySnapshot LatestTelemetry => _renderThread.LatestTelemetry;

    public Task<long> WaitForFirstPresentedFrameTimestampAsync(int expectedMinStrokes, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnFrame(TelemetrySnapshot snap, long ts)
        {
            if (snap.SwapChainAttached && snap.FramesRendered >= 1 && snap.ActiveStrokeCount >= expectedMinStrokes)
            {
                _renderThread.OnFramePresented -= OnFrame;
                tcs.TrySetResult(ts);
            }
        }

        _renderThread.OnFramePresented += OnFrame;

        var cur = _renderThread.LatestTelemetry;
        if (cur.SwapChainAttached && cur.FramesRendered >= 1 && cur.ActiveStrokeCount >= expectedMinStrokes)
        {
            _renderThread.OnFramePresented -= OnFrame;
            tcs.TrySetResult(System.Diagnostics.Stopwatch.GetTimestamp());
        }

        if (ct.CanBeCanceled)
        {
            ct.Register(() =>
            {
                _renderThread.OnFramePresented -= OnFrame;
                tcs.TrySetCanceled(ct);
            });
        }

        return tcs.Task;
    }

    public async Task RunSteadyFrameBurstAsync(int steps = 30)
    {
        _renderThread.Commands.TryWrite(new ResetFrameStatsCmd());
        long startFrames = _renderThread.LatestTelemetry.FramesRendered;
        long baseTs = System.Diagnostics.Stopwatch.GetTimestamp();

        for (int s = 0; s < steps; s++)
        {
            var action = s == 0
                ? PointerAction.Pressed
                : (s == steps - 1 ? PointerAction.Released : PointerAction.Moved);
            float sx = 180f + s * 6.0f;
            float sy = 220f + MathF.Sin(s * 0.25f) * 24f;
            float pressure = 0.45f + 0.4f * MathF.Sin((s / (float)steps) * MathF.PI);
            long tsUs = (long)((baseTs + s * 4166L) * 1_000_000.0 / System.Diagnostics.Stopwatch.Frequency);

            _renderThread.Inputs.TryWrite(new RawInputSample(
                pointerId: 9101,
                deviceKind: InputDeviceKind.Pen,
                action: action,
                screenX: sx,
                screenY: sy,
                pressure: pressure,
                tiltX: 0.1f,
                tiltY: -0.1f,
                isBarrelButtonPressed: false,
                isEraserTail: false,
                isMiddleButtonPressed: false,
                isCtrlPressed: false,
                isSpacePressed: false,
                wheelDelta: 0,
                timestampUs: tsUs));

            await Task.Delay(4);
        }

        for (int i = 0; i < 25; i++)
        {
            if (_renderThread.LatestTelemetry.FramesRendered >= startFrames + Math.Max(10, steps / 2))
                break;
            await Task.Delay(12);
        }
    }

    public sealed record InkPerfBenchResult(
        double InputToPresentP50Ms,
        double InputToPresentP95Ms,
        double InputToPresentP99Ms,
        double WetFramePrepShortStrokeP99Ms,
        double WetFramePrepLongStrokeP99Ms,
        double DrawEndCommitP95Ms,
        double DrawEndCommitP99Ms,
        double PanZoomFrameP95Ms,
        double PanZoomFrameP99Ms,
        double PanZoomMaxFrameMs,
        double DroppedFrames120HzPct,
        double DroppedFrames60HzPct,
        double EraseFrameP95Ms,
        double EraseFrameP99Ms,
        int ErrorCount,
        int Phase1Strokes,
        int Phase1Samples,
        int Phase2Strokes,
        int Phase2ShortFrames,
        int Phase2LongFrames,
        int Phase3Strokes,
        int Phase3DrawEndSamples,
        int Phase4PanSteps,
        int Phase4ZoomSteps,
        int Phase5StrokeEraseSamples,
        int Phase5PrecisionEraseSamples,
        int StrokesBeforeErase,
        int StrokesAfterErase);

    public Task<InkPerfBenchResult> RunInkPerfBenchAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            double ticksToMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            long fourMsTicks = (long)(4.167 * System.Diagnostics.Stopwatch.Frequency / 1000.0);
            int errorCount = 0;
            uint pointerId = 9200;
            long simTsUs = 1_000_000L;

            static void PreciseWaitUntil(long targetTicks)
            {
                long rem = targetTicks - System.Diagnostics.Stopwatch.GetTimestamp();
                if (rem <= 0) return;
                double ms = rem * (1000.0 / System.Diagnostics.Stopwatch.Frequency);
                if (ms > 18.0)
                {
                    Thread.Sleep((int)(ms - 16.0));
                }
                while (System.Diagnostics.Stopwatch.GetTimestamp() < targetTicks)
                {
                    Thread.SpinWait(32);
                }
            }

            static double Percentile(List<double> values, double p)
            {
                if (values.Count == 0) return 0.0;
                values.Sort();
                int idx = (int)Math.Ceiling(p * values.Count) - 1;
                idx = Math.Clamp(idx, 0, values.Count - 1);
                return values[idx];
            }

            (bool Ok, long PresentTs, double WorkMs) SendCmdAndWaitFrame(RenderCmd cmd)
            {
                using var evt = new ManualResetEventSlim(false);
                long targetCmd = _renderThread.ProcessedCmdCount + 1;
                long presentTs = 0;
                double workMs = 0;

                void Handler(TelemetrySnapshot _, long ts)
                {
                    if (_renderThread.ProcessedCmdCount >= targetCmd)
                    {
                        presentTs = ts;
                        workMs = _renderThread.LastFrameWorkMs;
                        evt.Set();
                    }
                }

                _renderThread.OnFramePresented += Handler;
                try
                {
                    _renderThread.Commands.TryWrite(cmd);
                    bool signaled = evt.Wait(5000, ct);
                    if (!signaled) errorCount++;
                    return (signaled, presentTs, workMs);
                }
                finally
                {
                    _renderThread.OnFramePresented -= Handler;
                }
            }

            (bool Ok, long EnqueueTs, long PresentTs, double WorkMs) SendInputAndWaitFrame(in RawInputSample sample)
            {
                using var evt = new ManualResetEventSlim(false);
                long targetInput = _renderThread.ProcessedInputCount + 1;
                long presentTs = 0;
                double workMs = 0;

                void Handler(TelemetrySnapshot _, long ts)
                {
                    if (_renderThread.ProcessedInputCount >= targetInput)
                    {
                        presentTs = ts;
                        workMs = _renderThread.LastFrameWorkMs;
                        evt.Set();
                    }
                }

                _renderThread.OnFramePresented += Handler;
                try
                {
                    long enqueueTs = System.Diagnostics.Stopwatch.GetTimestamp();
                    _renderThread.Inputs.TryWrite(sample);
                    bool signaled = evt.Wait(5000, ct);
                    if (!signaled) errorCount++;
                    return (signaled, enqueueTs, presentTs, workMs);
                }
                finally
                {
                    _renderThread.OnFramePresented -= Handler;
                }
            }

            (float ScreenX, float ScreenY) WorldToScreen(double wx, double wy)
            {
                var vp = _renderThread.LatestViewport;
                return ((float)((wx - vp.WorldX) * vp.Zoom), (float)((wy - vp.WorldY) * vp.Zoom));
            }

            // Initialize deterministic camera & pen state on Page 0
            SendCmdAndWaitFrame(new SetToolCmd(StrokeTool.FountainPen, IsEraser: false));
            SendCmdAndWaitFrame(new SetCameraZoomCmd(1.0));
            SendCmdAndWaitFrame(new NavigateToPageCmd(0));

            // -----------------------------------------------------------------
            // Phase 1: Idle->Active + Short Strokes (240 Hz)
            // 10 short strokes x 30 pts, 4 ms cadence, 25 ms idle pause between strokes
            // -----------------------------------------------------------------
            const int phase1Strokes = 10;
            const int phase1PtsPerStroke = 30;
            var inputToPresentSamples = new List<double>(phase1Strokes * phase1PtsPerStroke);

            for (int s = 0; s < phase1Strokes; s++)
            {
                Thread.Sleep(25);
                uint pid = pointerId++;
                double startX = 90.0 + (s % 5) * 120.0;
                double startY = 140.0 + (s / 5) * 180.0;

                for (int p = 0; p < phase1PtsPerStroke; p++)
                {
                    double t = p / (double)(phase1PtsPerStroke - 1);
                    double wx = startX + t * 90.0;
                    double wy = startY + Math.Sin(t * Math.Tau) * 18.0;
                    var (sx, sy) = WorldToScreen(wx, wy);
                    var action = p == 0
                        ? PointerAction.Pressed
                        : (p == phase1PtsPerStroke - 1 ? PointerAction.Released : PointerAction.Moved);
                    float pressure = 0.45f + 0.35f * MathF.Sin((float)(t * Math.PI));
                    simTsUs += 4166;

                    var sample = new RawInputSample(
                        pid, InputDeviceKind.Pen, action, sx, sy, pressure,
                        0.1f, -0.1f, false, false, false, false, false, 0, simTsUs);

                    var (ok, enqTs, presTs, _) = SendInputAndWaitFrame(in sample);
                    if (ok && presTs >= enqTs)
                    {
                        inputToPresentSamples.Add((presTs - enqTs) * ticksToMs);
                    }
                    PreciseWaitUntil(enqTs + fourMsTicks);
                }
            }

            // -----------------------------------------------------------------
            // Phase 2: Long 500-pt Strokes (240 Hz)
            // 3 long strokes x 500 pts (realistic sine/spiral handwriting curve, 4 ms cadence)
            // Measure wetFramePrepShortStrokeP99Ms (pts <= 50) vs wetFramePrepLongStrokeP99Ms (pts >= 250)
            // -----------------------------------------------------------------
            const int phase2Strokes = 3;
            const int phase2PtsPerStroke = 500;
            var wetShortSamples = new List<double>(256);
            var wetLongSamples = new List<double>(1024);
            var wetLock = new object();

            void Phase2FrameHandler(TelemetrySnapshot _, long __)
            {
                int wetPts = _renderThread.LastFrameWetPointCount;
                double workMs = _renderThread.LastFrameWorkMs;
                if (wetPts >= 1 && wetPts <= 50)
                {
                    lock (wetLock) wetShortSamples.Add(workMs);
                }
                else if (wetPts >= 250)
                {
                    lock (wetLock) wetLongSamples.Add(workMs);
                }
            }

            _renderThread.OnFramePresented += Phase2FrameHandler;
            try
            {
                for (int s = 0; s < phase2Strokes; s++)
                {
                    uint pid = pointerId++;
                    double centerX = 240.0 + s * 140.0;
                    double centerY = 360.0;

                    for (int p = 0; p < phase2PtsPerStroke; p++)
                    {
                        double t = p / (double)(phase2PtsPerStroke - 1);
                        double theta = t * Math.Tau * 6.0;
                        double radius = 18.0 + t * 110.0;
                        double wx = Math.Clamp(centerX + Math.Cos(theta) * radius, 60.0, 730.0);
                        double wy = Math.Clamp(centerY + Math.Sin(theta) * radius + Math.Sin(t * Math.Tau * 14.0) * 6.0, 80.0, 680.0);
                        var (sx, sy) = WorldToScreen(wx, wy);
                        var action = p == 0
                            ? PointerAction.Pressed
                            : (p == phase2PtsPerStroke - 1 ? PointerAction.Released : PointerAction.Moved);
                        float pressure = 0.40f + 0.45f * MathF.Sin((float)(t * Math.PI));
                        simTsUs += 4166;

                        var sample = new RawInputSample(
                            pid, InputDeviceKind.Pen, action, sx, sy, pressure,
                            0.12f, -0.08f, false, false, false, false, false, 0, simTsUs);

                        if (p == phase2PtsPerStroke - 1)
                        {
                            SendInputAndWaitFrame(in sample);
                        }
                        else
                        {
                            long enqTs = System.Diagnostics.Stopwatch.GetTimestamp();
                            _renderThread.Inputs.TryWrite(sample);
                            PreciseWaitUntil(enqTs + fourMsTicks);
                        }
                    }
                }
            }
            finally
            {
                _renderThread.OnFramePresented -= Phase2FrameHandler;
            }

            // -----------------------------------------------------------------
            // Phase 3: Continuous 100-Stroke Burst (Hot-Ring Flush Test)
            // 100 spread-out short strokes (15 pts each) to trigger FlushOldestHotStrokes(32)
            // Measure drawEndCommitP95Ms & drawEndCommitP99Ms
            // -----------------------------------------------------------------
            const int phase3Strokes = 100;
            const int phase3PtsPerStroke = 15;
            var drawEndCommitSamples = new List<double>(phase3Strokes);

            for (int s = 0; s < phase3Strokes; s++)
            {
                uint pid = pointerId++;
                int col = s % 10;
                int row = s / 10;
                double baseX = 70.0 + col * 62.0;
                double baseY = 90.0 + row * 58.0;

                for (int p = 0; p < phase3PtsPerStroke - 1; p++)
                {
                    double t = p / (double)(phase3PtsPerStroke - 1);
                    double wx = baseX + t * 42.0;
                    double wy = baseY + Math.Sin(t * Math.PI) * 10.0;
                    var (sx, sy) = WorldToScreen(wx, wy);
                    var action = p == 0 ? PointerAction.Pressed : PointerAction.Moved;
                    simTsUs += 4166;

                    var sample = new RawInputSample(
                        pid, InputDeviceKind.Pen, action, sx, sy, 0.55f,
                        0.05f, -0.05f, false, false, false, false, false, 0, simTsUs);

                    if (p == phase3PtsPerStroke - 2)
                    {
                        SendInputAndWaitFrame(in sample);
                    }
                    else
                    {
                        _renderThread.Inputs.TryWrite(sample);
                    }
                }

                // Measure DrawEnd (Released) enqueue -> Present() completion (incl. any hot-ring flush re-bake)
                var (endSx, endSy) = WorldToScreen(baseX + 42.0, baseY);
                simTsUs += 4166;
                var endSample = new RawInputSample(
                    pid, InputDeviceKind.Pen, PointerAction.Released, endSx, endSy, 0.35f,
                    0.05f, -0.05f, false, false, false, false, false, 0, simTsUs);

                var (ok, enqTs, presTs, _) = SendInputAndWaitFrame(in endSample);
                if (ok && presTs >= enqTs)
                {
                    drawEndCommitSamples.Add((presTs - enqTs) * ticksToMs);
                }
            }

            // -----------------------------------------------------------------
            // Phase 4: Rapid Pan & LOD Zoom Burst over 10k Strokes
            // 40 rapid pan steps across 4+ tiles + 40 continuous zoom steps (0.75 -> 1.0 -> 1.5 -> 2.5 -> 1.0)
            // -----------------------------------------------------------------
            const int phase4PanSteps = 40;
            const int phase4ZoomSteps = 40;
            var panZoomFrameSamples = new List<double>(phase4PanSteps + phase4ZoomSteps);
            var baseVp = _renderThread.LatestViewport;
            double baseWorldX = baseVp.WorldX;

            for (int i = 0; i < phase4PanSteps; i++)
            {
                double wy = i * 95.0; // spans 0..3705 (> 7 tiles vertically across 10k strokes)
                double wx = baseWorldX + Math.Sin(i * 0.45) * 80.0;
                var (ok, _, workMs) = SendCmdAndWaitFrame(new SetCameraWorldPosCmd(wx, wy));
                if (ok) panZoomFrameSamples.Add(workMs);
            }

            SendCmdAndWaitFrame(new SetCameraWorldPosCmd(baseWorldX, 600.0));
            for (int i = 0; i < phase4ZoomSteps; i++)
            {
                double zoom;
                if (i < 10)
                    zoom = 0.75 + (1.0 - 0.75) * ((i + 1) / 10.0);
                else if (i < 20)
                    zoom = 1.0 + (1.5 - 1.0) * ((i - 9) / 10.0);
                else if (i < 30)
                    zoom = 1.5 + (2.5 - 1.5) * ((i - 19) / 10.0);
                else
                    zoom = 2.5 + (1.0 - 2.5) * ((i - 29) / 10.0);

                var (ok, _, workMs) = SendCmdAndWaitFrame(new SetCameraZoomCmd(zoom));
                if (ok) panZoomFrameSamples.Add(workMs);
            }

            // -----------------------------------------------------------------
            // Phase 5: Dense Continuous Erase over 10k Strokes
            // Stroke Eraser (30 move samples) + Precision Eraser (30 move samples)
            // -----------------------------------------------------------------
            const int eraseMovesPerMode = 30;
            var eraseFrameSamples = new List<double>(eraseMovesPerMode * 2);

            SendCmdAndWaitFrame(new SetCameraZoomCmd(1.0));
            SendCmdAndWaitFrame(new SetCameraWorldPosCmd(baseWorldX, 120.0));
            int strokesBeforeErase = _renderThread.LatestTelemetry.ActiveStrokeCount;

            void RunEraseSweep(EraserMode mode, double startY)
            {
                SendCmdAndWaitFrame(new SetEraserModeCmd(mode));
                uint pid = pointerId++;
                var (pSx, pSy) = WorldToScreen(70.0, startY);
                simTsUs += 4166;
                SendInputAndWaitFrame(new RawInputSample(
                    pid, InputDeviceKind.Pen, PointerAction.Pressed, pSx, pSy, 0.7f,
                    0f, 0f, false, false, false, false, false, 0, simTsUs));

                for (int m = 0; m < eraseMovesPerMode; m++)
                {
                    double t = (m + 1) / (double)eraseMovesPerMode;
                    double wx = 70.0 + ((m % 2 == 0) ? t * 620.0 : (1.0 - t) * 620.0);
                    double wy = startY + t * 280.0;
                    var (sx, sy) = WorldToScreen(wx, wy);
                    simTsUs += 4166;
                    var sample = new RawInputSample(
                        pid, InputDeviceKind.Pen, PointerAction.Moved, sx, sy, 0.7f,
                        0f, 0f, false, false, false, false, false, 0, simTsUs);

                    var (ok, enqTs, presTs, _) = SendInputAndWaitFrame(in sample);
                    if (ok && presTs >= enqTs)
                    {
                        eraseFrameSamples.Add((presTs - enqTs) * ticksToMs);
                    }
                }

                var (rSx, rSy) = WorldToScreen(690.0, startY + 280.0);
                simTsUs += 4166;
                SendInputAndWaitFrame(new RawInputSample(
                    pid, InputDeviceKind.Pen, PointerAction.Released, rSx, rSy, 0.0f,
                    0f, 0f, false, false, false, false, false, 0, simTsUs));
            }

            RunEraseSweep(EraserMode.Stroke, 160.0);
            SendCmdAndWaitFrame(new SetCameraWorldPosCmd(baseWorldX, 500.0));
            RunEraseSweep(EraserMode.Precision, 560.0);

            int strokesAfterErase = _renderThread.LatestTelemetry.ActiveStrokeCount;

            int dropped120 = panZoomFrameSamples.Count(ms => ms > 8.33);
            int dropped60 = panZoomFrameSamples.Count(ms => ms > 16.67);
            double dropped120Pct = panZoomFrameSamples.Count > 0 ? 100.0 * dropped120 / panZoomFrameSamples.Count : 0.0;
            double dropped60Pct = panZoomFrameSamples.Count > 0 ? 100.0 * dropped60 / panZoomFrameSamples.Count : 0.0;
            double panZoomMax = panZoomFrameSamples.Count > 0 ? panZoomFrameSamples.Max() : 0.0;

            return new InkPerfBenchResult(
                InputToPresentP50Ms: Percentile(new List<double>(inputToPresentSamples), 0.50),
                InputToPresentP95Ms: Percentile(new List<double>(inputToPresentSamples), 0.95),
                InputToPresentP99Ms: Percentile(new List<double>(inputToPresentSamples), 0.99),
                WetFramePrepShortStrokeP99Ms: Percentile(new List<double>(wetShortSamples), 0.99),
                WetFramePrepLongStrokeP99Ms: Percentile(new List<double>(wetLongSamples), 0.99),
                DrawEndCommitP95Ms: Percentile(new List<double>(drawEndCommitSamples), 0.95),
                DrawEndCommitP99Ms: Percentile(new List<double>(drawEndCommitSamples), 0.99),
                PanZoomFrameP95Ms: Percentile(new List<double>(panZoomFrameSamples), 0.95),
                PanZoomFrameP99Ms: Percentile(new List<double>(panZoomFrameSamples), 0.99),
                PanZoomMaxFrameMs: panZoomMax,
                DroppedFrames120HzPct: dropped120Pct,
                DroppedFrames60HzPct: dropped60Pct,
                EraseFrameP95Ms: Percentile(new List<double>(eraseFrameSamples), 0.95),
                EraseFrameP99Ms: Percentile(new List<double>(eraseFrameSamples), 0.99),
                ErrorCount: errorCount,
                Phase1Strokes: phase1Strokes,
                Phase1Samples: inputToPresentSamples.Count,
                Phase2Strokes: phase2Strokes,
                Phase2ShortFrames: wetShortSamples.Count,
                Phase2LongFrames: wetLongSamples.Count,
                Phase3Strokes: phase3Strokes,
                Phase3DrawEndSamples: drawEndCommitSamples.Count,
                Phase4PanSteps: phase4PanSteps,
                Phase4ZoomSteps: phase4ZoomSteps,
                Phase5StrokeEraseSamples: eraseMovesPerMode,
                Phase5PrecisionEraseSamples: eraseMovesPerMode,
                StrokesBeforeErase: strokesBeforeErase,
                StrokesAfterErase: strokesAfterErase);
        }, ct);
    }

    public WorkspaceView(SqliteStore store, DocumentModel document, bool showHudByDefault = false, AppSettings? settings = null, int initialPageIndex = 0)
    {
        _store = store;
        _document = document;
        _initialPageIndex = Math.Clamp(initialPageIndex, 0, Math.Max(0, _document.Pages.Count - 1));
        _activePageIndex = _initialPageIndex;
        _settings = settings ?? new AppSettings();
        _settings.NormalizeFavoritePenSlots();
        _handwritingOcr = new HandwritingOcrService(_store);
        InitializeComponent();
        Motion.AnimateVisibility(SecondaryToolShelf, new Vector2(0, -12));
        Motion.AnimateVisibility(ZoomWindowHost, new Vector2(0, 24));
        Motion.AnimateVisibility(EditingToolsPanel);
        Motion.AnimateVisibility(SecondaryEditingToolsPanel);
        Motion.AnimateVisibility(LassoActionBar);
        Motion.AnimateVisibility(PdfSelectionBar);
        Motion.AnimateVisibility(BinderTabTooltip);

        bool hasHeavyContent = _document.Pages.Count > 1 ||
                               !string.IsNullOrWhiteSpace(_document.PdfPath) ||
                               _document.Pages.Any(p => p.Strokes.Count > 0);
        if (hasHeavyContent)
        {
            SetWorkspaceLoadingOverlay(true, "Opening notebook...");
        }

        bool showHud = showHudByDefault || _settings.ShowTelemetryHudByDefault;
        TelemetryHud.Visibility = showHud ? Visibility.Visible : Visibility.Collapsed;
        TglTelemetryHud.IsChecked = showHud;
        TglZoomAutoAdvance.IsChecked = _settings.DefaultZoomAutoAdvance;
        TglCanvasMode.IsChecked = _document.CanvasMode == CanvasMode.InfiniteCanvas;
        TglScrollDirection.IsChecked = _document.ScrollDirection == ScrollDirection.Horizontal;
        TxtScrollDirectionLabel.Text = _document.ScrollDirection == ScrollDirection.Horizontal ? "Scroll: Horizontal" : "Scroll: Vertical";

        TxtDocTitle.Text = _document.Title;
        var allTemplates = Enum.GetValues<PaperTemplate>();
        var allPaperColors = Enum.GetValues<PaperColor>();
        _suppressTemplateEvent = true;
        CmbPageTemplate.ItemsSource = allTemplates.Select(t => t.GetDisplayName()).ToArray();
        CmbPaperColor.ItemsSource = allPaperColors.Select(c => c.ToString()).ToArray();
        _suppressTemplateEvent = false;
        SyncActivePagePaperControls(_activePageIndex);

        _renderThread = new RenderThread(
            attachMainSwapChain: sc => AttachSwapChainToPanel(MainCanvasPanel, sc),
            attachZoomSwapChain: sc => AttachSwapChainToPanel(ZoomCanvasPanel, sc));

        _persistWorker = Task.Run(RunPersistenceLoopAsync);

        _renderThread.OnStrokeCommitted = HandleStrokeCommitted;
        _renderThread.OnEraseCommitted = HandleEraseCommitted;
        _renderThread.OnEraserAutoDeselected = HandleEraserAutoDeselected;
        _renderThread.OnCanvasObjectAdded = HandleCanvasObjectAdded;
        _renderThread.OnCanvasObjectUpdated = HandleCanvasObjectUpdated;
        _renderThread.OnSelectionTransformed = HandleSelectionTransformed;
        _renderThread.OnSelectionDeleted = HandleSelectionDeleted;
        _renderThread.OnSelectionCopied = HandleSelectionCopied;
        _renderThread.OnLassoSelectionChanged = HandleLassoSelectionChanged;
        _renderThread.OnTextBoxEditRequested = HandleTextBoxEditRequested;
        _renderThread.OnPdfPagesNeeded = HandlePdfPagesNeeded;
        _renderThread.OnReadOnlyTap = HandleReadOnlyTap;
        _renderThread.OnReadOnlyTextDrag = HandleReadOnlyTextDrag;
        _renderThread.OnBinderTabAction = HandleBinderTabAction;
        _renderThread.OnBinderTabHoverChanged = HandleBinderTabHoverChanged;
        _renderThread.OnPageCameraChanged = HandlePageCameraChanged;

        MainCanvasPanel.Loaded += OnMainCanvasLoaded;
        MainCanvasPanel.Unloaded += OnMainCanvasUnloaded;
        MainCanvasPanel.SizeChanged += OnMainCanvasSizeChanged;
        CanvasHostGrid.SizeChanged += (_, e) => FitToolbarToWidth(e.NewSize.Width);
        ZoomCanvasPanel.SizeChanged += OnZoomCanvasSizeChanged;
        ActualThemeChanged += OnWorkspaceActualThemeChanged;

        _hudTimer = DispatcherQueue.CreateTimer();
        _hudTimer.Interval = TimeSpan.FromMilliseconds(200);
        _hudTimer.Tick += (_, _) =>
        {
            UpdateHudText();
            UpdateHeaderAndFooterIndicators(syncFromTelemetry: true);
        };

        _inactiveTrimTimer = DispatcherQueue.CreateTimer();
        _inactiveTrimTimer.IsRepeating = false;
        _inactiveTrimTimer.Interval = TimeSpan.FromSeconds(5);
        _inactiveTrimTimer.Tick += (_, _) =>
        {
            if (_disposed || _isTabActive) return;
            _pdfTextCache.Clear();
            _pdfLinkCache.Clear();
            _renderThread.RequestTrimInactiveCaches();
        };

        SyncPresetVisuals();
        UpdatePenButtonIcon();
        UpdateEraserButtonIcon();
        UpdateShapesButtonIcon();
        UpdateLaserButtonIcon();
        UpdateActiveToolHighlight();
        UpdateShapeFlyoutHighlights();
        RebuildFavoritePenChips();
        UpdateHeaderAndFooterIndicators();

        bool initialSidebarOpen = _settings.SidebarOpenBehavior switch
        {
            SidebarOpenBehavior.AlwaysOpen => true,
            SidebarOpenBehavior.AlwaysClosed => false,
            _ => _settings.LastSidebarOpen
        };
        TglPageSidebar.IsChecked = initialSidebarOpen;
        PageSidebar.Visibility = initialSidebarOpen ? Visibility.Visible : Visibility.Collapsed;
        if (initialSidebarOpen)
        {
            RebuildSidebar();
        }
    }

    public void SetTabActive(bool isActive)
    {
        if (_disposed) return;
        if (_isTabActive == isActive) return;
        if (!isActive)
        {
            PersistCurrentInfiniteCamera(synchronous: false);
        }
        _isTabActive = isActive;
        _renderThread.SetSuspended(!isActive);
        SyncHudTimerState();
        if (isActive)
        {
            _inactiveTrimTimer.Stop();
            UpdateHeaderAndFooterIndicators();
        }
        else
        {
            _inactiveTrimTimer.Stop();
            _inactiveTrimTimer.Start();
        }
    }

    public void NavigateToPage(int pageIndex)
    {
        if (_disposed) return;
        int clamped = Math.Clamp(pageIndex, 0, Math.Max(0, _document.Pages.Count - 1));
        _activePageIndex = clamped;
        _initialPageIndex = clamped;
        if (_started)
        {
            _renderThread.Commands.TryWrite(new NavigateToPageCmd(clamped));
        }
        UpdateHeaderAndFooterIndicators();
        UpdateUndoRedoButtons();
    }

    private void SyncHudTimerState()
    {
        if (_disposed || !_started)
        {
            if (_hudTimer.IsRunning) _hudTimer.Stop();
            return;
        }

        if (_isTabActive && TelemetryHud.Visibility == Visibility.Visible)
        {
            if (!_hudTimer.IsRunning) _hudTimer.Start();
        }
        else
        {
            if (_hudTimer.IsRunning) _hudTimer.Stop();
        }
    }

    public void UpdateTitle(string newTitle)
    {
        _document.Title = newTitle;
        TxtDocTitle.Text = newTitle;
    }

    public void ApplySettings(AppSettings settings)
    {
        _settings = settings;
        _settings.NormalizeFavoritePenSlots();
        _renderThread.Commands.TryWrite(new SetPenButtonMappingsCmd(settings.PenButton1Action, settings.PenButton2Action));
        _renderThread.Commands.TryWrite(new SetStabilizationCmd(settings.StabilizationStrength));
        _renderThread.Commands.TryWrite(new SetSmartInkGesturesCmd(settings.EnableSmartInkGestures));
        _renderThread.Commands.TryWrite(new SetAllowWritingOutsidePageBoundsCmd(settings.AllowWritingOutsidePageBounds));
        _renderThread.Commands.TryWrite(new SetSingleFingerTouchScrollCmd(settings.SingleFingerTouchScroll));
        _renderThread.Commands.TryWrite(new SetCanvasBackdropColorCmd(ThemeHelper.GetCanvasBackdropArgb(this, AppThemeMode.System)));
        TglZoomAutoAdvance.IsChecked = settings.DefaultZoomAutoAdvance;
        _renderThread.Commands.TryWrite(new SetZoomAutoAdvanceCmd(settings.DefaultZoomAutoAdvance));
        RebuildFavoritePenChips();
        SyncPresetVisuals();
    }

    public void ApplyCanvasBackdropColor(uint argb)
    {
        _renderThread.Commands.TryWrite(new SetCanvasBackdropColorCmd(argb));
    }

    public void SetFullScreenMode(bool isFullScreen) => SetFullScreenState(isFullScreen);

    public void SetFullScreenState(bool isFullScreen)
    {
        _isFullScreen = isFullScreen;

        UnifiedWorkspaceBar.Background = ThemeHelper.GetBrush(this, "AppSurfaceElevatedBrush");
        UnifiedWorkspaceBar.Shadow = isFullScreen ? _floatingPillShadow : null;
        UnifiedWorkspaceBar.Translation = isFullScreen ? new Vector3(0, 0, 24) : Vector3.Zero;

        BtnSplitView.Visibility = isFullScreen ? Visibility.Collapsed : Visibility.Visible;
        BtnExitFullScreen.Visibility = isFullScreen ? Visibility.Visible : Visibility.Collapsed;
        TglPageSidebar.Visibility = Visibility.Visible;
        FitToolbarToWidth(CanvasHostGrid.ActualWidth);
    }

    /// <summary>
    /// Drops the least important toolbar items as the canvas narrows (Split View, open sidebar), so the
    /// drawing tools always keep room. Everything hidden here is also in a menu or has a shortcut.
    /// </summary>
    private void FitToolbarToWidth(double width)
    {
        static Visibility When(bool show) => show ? Visibility.Visible : Visibility.Collapsed;
        TxtDocTitle.Visibility = When(!_isFullScreen && width >= 1080);
        PageIndicatorBadge.Visibility = When(width >= 840);
        BtnZoomPercent.Visibility = When(width >= 760);
        BtnAddPageSplit.Visibility = When(width >= 700);
        BtnFullScreen.Visibility = When(!_isFullScreen && width >= 560);
        ZoomWindowHost.Width = Math.Clamp(width - 32, 280, 448);
    }

    public void SetSplitViewActive(bool isOpen)
    {
        _isSplitViewActive = isOpen;
        UpdateSplitViewButtonVisual();
    }

    private void UpdateSplitViewButtonVisual()
    {
        if (BtnSplitView == null || SplitViewIcon == null) return;
        if (_isSplitViewActive)
        {
            BtnSplitView.Background = ThemeHelper.GetBrush(this, "AppAccentBrush");
            SplitViewIcon.Foreground = new SolidColorBrush(Colors.White);
            ToolTipService.SetToolTip(BtnSplitView, "Close Split View");
        }
        else
        {
            BtnSplitView.Background = ThemeHelper.GetClearBrush(this, "AppAccentBrush");
            SplitViewIcon.Foreground = ThemeHelper.GetBrush(this, "AppTextSecondaryBrush");
            ToolTipService.SetToolTip(BtnSplitView, "Open Split View");
        }
    }

    private void SetWorkspaceLoadingOverlay(bool visible, string? message = null)
    {
        if (!string.IsNullOrEmpty(message))
        {
            WorkspaceLoadingText.Text = message;
        }
        WorkspaceLoadingRing.IsActive = visible;
        WorkspaceLoadingOverlay.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnWorkspaceActualThemeChanged(FrameworkElement sender, object args)
    {
        if (_disposed) return;
        _renderThread.Commands.TryWrite(new SetCanvasBackdropColorCmd(ThemeHelper.GetCanvasBackdropArgb(this, AppThemeMode.System)));
        UnifiedWorkspaceBar.Background = ThemeHelper.GetBrush(this, "AppSurfaceElevatedBrush");
        SyncPresetVisuals();
        UpdateActiveToolHighlight();
        UpdateSplitViewButtonVisual();
        UpdateShapeFlyoutHighlights();
        UpdateEraserButtonIcon();
        RebuildFavoritePenChips();
        RebuildSidebar();
        UpdateHeaderAndFooterIndicators();
    }

    public void TriggerExportPdf() => OnExportPdfClick(this, new RoutedEventArgs());

    public void OnWindowFocusLost()
    {
        _isSpaceHeld = false;
        _renderThread.Commands.TryWrite(new FocusLostCmd());
    }

    public void HandleKeyDown(VirtualKey key, bool ctrlDown, bool shiftDown)
    {
        if (TextBoxEditorHost.Visibility == Visibility.Visible)
        {
            if (key == VirtualKey.Escape)
            {
                CommitLiveTextBoxEdit();
            }
            return;
        }

        if (key == VirtualKey.Space) _isSpaceHeld = true;

        // Zoom shortcuts work in both Read-Only and Edit modes
        if (ctrlDown && key is VirtualKey.Number0 or VirtualKey.NumberPad0)
        {
            _renderThread.Commands.TryWrite(new SetCameraZoomCmd(1.0));
            return;
        }
        if (ctrlDown && (key == VirtualKey.Add || (int)key == 187))
        {
            _renderThread.Commands.TryWrite(new ZoomByFactorCmd(1.25));
            return;
        }
        if (ctrlDown && (key == VirtualKey.Subtract || (int)key == 189))
        {
            _renderThread.Commands.TryWrite(new ZoomByFactorCmd(1.0 / 1.25));
            return;
        }
        if (key == VirtualKey.Escape)
        {
            _renderThread.Commands.TryWrite(new ClearLassoSelectionCmd());
            _renderThread.Commands.TryWrite(new SetPdfTextSelectionCmd(Array.Empty<RectD>()));
            LassoActionBar.Visibility = Visibility.Collapsed;
            PdfSelectionBar.Visibility = Visibility.Collapsed;
            return;
        }

        bool isReadOnly = TglReadOnly.IsChecked == true;
        if (isReadOnly) return;

        if (ctrlDown && key == VirtualKey.Z)
        {
            if (shiftDown) PerformRedo();
            else PerformUndo();
        }
        else if (ctrlDown && key == VirtualKey.Y)
        {
            PerformRedo();
        }
        else if (ctrlDown && key == VirtualKey.C)
        {
            _renderThread.Commands.TryWrite(new LassoCopyCmd());
        }
        else if (ctrlDown && key == VirtualKey.X)
        {
            _renderThread.Commands.TryWrite(new LassoCutCmd());
        }
        else if (ctrlDown && key == VirtualKey.V)
        {
            PasteLassoClipboard();
        }
        else if (key == VirtualKey.Delete)
        {
            _renderThread.Commands.TryWrite(new LassoDeleteCmd());
        }
    }

    public void HandleKeyUp(VirtualKey key)
    {
        if (key == VirtualKey.Space) _isSpaceHeld = false;
    }

    private async void OnMainCanvasLoaded(object sender, RoutedEventArgs e)
    {
        if (_disposed) return;
        if (MainCanvasPanel.XamlRoot != null && _trackedXamlRoot != MainCanvasPanel.XamlRoot)
        {
            if (_trackedXamlRoot != null) _trackedXamlRoot.Changed -= OnXamlRootChanged;
            _trackedXamlRoot = MainCanvasPanel.XamlRoot;
            _trackedXamlRoot.Changed += OnXamlRootChanged;
            _lastRasterizationScale = _trackedXamlRoot.RasterizationScale;
        }

        if (!_renderingHooked)
        {
            _renderThread.OnFramePresented += OnRenderFramePresented;
            _renderingHooked = true;
        }

        if (_started) return;
        _started = true;

        float w = (float)Math.Max(64, MainCanvasPanel.ActualWidth);
        float h = (float)Math.Max(64, MainCanvasPanel.ActualHeight);
        _lastRasterizationScale = MainCanvasPanel.XamlRoot?.RasterizationScale ?? 1.0;
        float dpi = (float)(96.0 * _lastRasterizationScale);

        _renderThread.Start(w, h, dpi);
        AttachInputAdapter(useIndependent: true);
        SyncHudTimerState();

        // Push initial document state & settings into RenderThread
        _renderThread.Commands.TryWrite(new SetPenButtonMappingsCmd(_settings.PenButton1Action, _settings.PenButton2Action));
        _renderThread.Commands.TryWrite(new SetStabilizationCmd(_settings.StabilizationStrength));
        _renderThread.Commands.TryWrite(new SetSmartInkGesturesCmd(_settings.EnableSmartInkGestures));
        _renderThread.Commands.TryWrite(new SetAllowWritingOutsidePageBoundsCmd(_settings.AllowWritingOutsidePageBounds));
        _renderThread.Commands.TryWrite(new SetSingleFingerTouchScrollCmd(_settings.SingleFingerTouchScroll));
        _renderThread.Commands.TryWrite(new SetCanvasBackdropColorCmd(ThemeHelper.GetCanvasBackdropArgb(this, AppThemeMode.System)));
        _renderThread.Commands.TryWrite(new SetZoomAutoAdvanceCmd(_settings.DefaultZoomAutoAdvance));
        _renderThread.Commands.TryWrite(new SetCanvasModeCmd(_document.CanvasMode));
        _renderThread.Commands.TryWrite(new SetPaperStyleCmd(_document.PaperTemplate, _document.PaperColor));
        _renderThread.Commands.TryWrite(new SetPagesCmd(_document.Pages.ToList(), _document.ScrollDirection));
        _renderThread.Commands.TryWrite(new NavigateToPageCmd(_initialPageIndex));
        PushActivePenStyle();

        int totalStrokes = 0;
        for (int i = 0; i < _document.Pages.Count; i++) totalStrokes += _document.Pages[i].Strokes.Count;
        if (totalStrokes > 0)
        {
            var existingStrokes = new List<Stroke>(totalStrokes);
            for (int i = 0; i < _document.Pages.Count; i++)
            {
                var pageStrokes = _document.Pages[i].Strokes;
                for (int j = 0; j < pageStrokes.Count; j++)
                {
                    var s = pageStrokes[j];
                    if (!s.IsDeleted) existingStrokes.Add(s);
                }
                // RenderThread takes ownership of loaded strokes; drop duplicate roots from _document.Pages.
                pageStrokes.Clear();
            }
            if (existingStrokes.Count > 0)
            {
                _renderThread.Commands.TryWrite(new LoadStrokesCmd(existingStrokes, ReplaceExisting: true, TakeOwnership: true));
            }
        }

        var docId = _document.Id;
        _ = Task.Run(() =>
        {
            if (_disposed) return;
            try
            {
                var existingObjects = _store.LoadCanvasObjects(docId, includeDeleted: false);
                if (!_disposed && existingObjects.Count > 0)
                {
                    _renderThread.Commands.TryWrite(new LoadCanvasObjectsCmd(existingObjects, ReplaceExisting: true));
                }
            }
            catch
            {
                // Ignore if store or workspace is already closing
            }
        });

        string? pdfToLoad = !string.IsNullOrWhiteSpace(_document.PdfPath) && File.Exists(_document.PdfPath)
            ? _document.PdfPath
            : _document.Pages.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.PdfSourcePath) && File.Exists(p.PdfSourcePath))?.PdfSourcePath;
        if (!string.IsNullOrWhiteSpace(pdfToLoad))
        {
            await LoadPdfAsync(pdfToLoad);
        }

        _initialContentReady = true;
        if (_renderThread.LatestTelemetry.FramesRendered > 0)
        {
            SetWorkspaceLoadingOverlay(false);
        }
    }

    public string[] CollectPresentAutomationIds()
    {
        var expectedIds = new FrameworkElement[]
        {
            // All 14 original Phase 1 AutomationIds
            BtnPen, BtnHighlighter, BtnStrokeEraser, BtnPrecisionEraser, TglHighlighterOnly,
            TglCanvasMode, BtnOpenPdf, BtnLoad10k, BtnClearPage, BtnExportPdf,
            TglIndependentInput, TglZoomWindow, ZoomWindowHost, TelemetryHud,
            // Phase 2A Workspace AutomationIds
            TglPageSidebar, PageSidebar, BtnUndo, BtnRedo, TglHighlighterSnap,
            BtnColorPreset0, BtnColorPreset1, BtnColorPreset2, BtnColorPicker,
            BtnThickness0, BtnThickness1, BtnThickness2,
            TglScrollDirection, TglReadOnly, TglZoomAutoAdvance, TglTelemetryHud,
            // Phase 2B Shapes, Lasso, Media & More AutomationIds
            BtnShapes, BtnLasso, BtnInsertImage, BtnTextBox, BtnTape, BtnLaser, BtnMoreMenu,
            // Phase 2C UX Polish, Select/Move, Split Add Page, Page Footer & Zoom Pill AutomationIds
            BtnSelectMove, BtnAddPageSplit, PageFooterBar, BtnZoomPercent, BtnWorkspaceSettings,
            // Phase 3 Pro Features AutomationIds
            TglRuler, BtnElements, BtnSaveElement, BtnSplitView, BtnFavoritePenSlot0,
            // Phase 4 UI Overhaul AutomationIds
            TglExpandTools, BtnExportUnotes
        };
        return expectedIds
            .Select(AutomationProperties.GetAutomationId)
            .Where(id => !string.IsNullOrEmpty(id))
            .ToArray();
    }

    public async Task RunAutomatedDiagnosticsAsync(AppLaunchOptions options)
    {
        TelemetryHud.Visibility = Visibility.Visible;
        TglTelemetryHud.IsChecked = true;
        SyncHudTimerState();

        if (options.Stress10k)
        {
            var strokes = StressFixtures.GenerateRealistic10kStrokes(10_000);
            _renderThread.Commands.TryWrite(new LoadStrokesCmd(strokes, ReplaceExisting: true, TakeOwnership: true));
        }

        if (!string.IsNullOrWhiteSpace(options.OpenPdfPath) && File.Exists(options.OpenPdfPath))
        {
            await LoadPdfAsync(options.OpenPdfPath);
        }

        for (int i = 0; i < 40; i++)
        {
            if (_renderThread.LatestTelemetry.SwapChainAttached && _renderThread.LatestTelemetry.FramesRendered >= 3)
                break;
            await Task.Delay(50);
        }

        ZoomWindowHost.Visibility = Visibility.Visible;
        _renderThread.Commands.TryWrite(new SetZoomWindowEnabledCmd(true));
        await Task.Delay(120);

        _renderThread.Commands.TryWrite(new ResetFrameStatsCmd());
        long startFrames = _renderThread.LatestTelemetry.FramesRendered;
        long baseTs = System.Diagnostics.Stopwatch.GetTimestamp();
        const int strokeSteps = 60;
        for (int s = 0; s < strokeSteps; s++)
        {
            var action = s == 0
                ? PointerAction.Pressed
                : (s == strokeSteps - 1 ? PointerAction.Released : PointerAction.Moved);
            float sx = 180f + s * 6.5f;
            float sy = 220f + MathF.Sin(s * 0.25f) * 28f;
            float pressure = 0.45f + 0.4f * MathF.Sin((s / (float)strokeSteps) * MathF.PI);
            long tsUs = (long)((baseTs + s * 4166L) * 1_000_000.0 / System.Diagnostics.Stopwatch.Frequency);

            _renderThread.Inputs.TryWrite(new RawInputSample(
                pointerId: 9001,
                deviceKind: InputDeviceKind.Pen,
                action: action,
                screenX: sx,
                screenY: sy,
                pressure: pressure,
                tiltX: 0.1f,
                tiltY: -0.1f,
                isBarrelButtonPressed: false,
                isEraserTail: false,
                isMiddleButtonPressed: false,
                isCtrlPressed: false,
                isSpacePressed: false,
                wheelDelta: 0,
                timestampUs: tsUs));

            await Task.Delay(5);
        }

        for (int i = 0; i < 20; i++)
        {
            if (_renderThread.LatestTelemetry.FramesRendered >= startFrames + 30)
                break;
            await Task.Delay(15);
        }

        var steadySnap = _renderThread.LatestTelemetry;

        var fixture10k = StressFixtures.GenerateRealistic10kStrokes(10_000);
        var strokeErase = await Task.Run(() => GestureReplayer.RunEraseReplay(fixture10k, EraserMode.Stroke, false, 240));
        var precisionErase = await Task.Run(() => GestureReplayer.RunEraseReplay(fixture10k, EraserMode.Precision, false, 240));

        bool deviceLostOk = true;
        double deviceLostMs = 0.0;
        if (options.SimulateDeviceLost)
        {
            var tcs = new TaskCompletionSource<(bool Succeeded, double ElapsedMs)>(TaskCreationOptions.RunContinuationsAsynchronously);
            _renderThread.Commands.TryWrite(new SimulateDeviceLostCmd(tcs));
            (deviceLostOk, deviceLostMs) = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        var automationIds = CollectPresentAutomationIds();

        // Measure real WinUI 3 sidebar open time on a 150-page notebook (virtualized ListView vs legacy StackPanel)
        var sidebarPerf = MeasureSidebarOpen150Pages();

        if (_inputAdapter is IndependentInputAdapter indepAdapter && !indepAdapter.IsInitialized)
        {
            try
            {
                await indepAdapter.InitializationTask.WaitAsync(TimeSpan.FromMilliseconds(500));
            }
            catch (TimeoutException)
            {
                // Proceed with current initialization state
            }
        }

        var snap = _renderThread.LatestTelemetry;
        var report = new
        {
            swapChainAttached = snap.SwapChainAttached,
            independentInputInitialized = _inputAdapter is IndependentInputAdapter { IsInitialized: true },
            inputAdapterName = _inputAdapter?.Name ?? "None",
            framesRendered = snap.FramesRendered,
            activeStrokeCount = snap.ActiveStrokeCount,
            residentTileCount = snap.ResidentTileCount,
            residentVramMb = snap.ResidentVramMb,
            framePrepP50Ms = steadySnap.FrameP50Ms,
            framePrepP95Ms = steadySnap.FrameP95Ms,
            framePrepP99Ms = steadySnap.FrameP99Ms,
            strokeEraseP50Ms = Math.Round(strokeErase.ComputeLatency.P50Ms, 4),
            strokeEraseP95Ms = Math.Round(strokeErase.ComputeLatency.P95Ms, 4),
            strokeEraseMedianDirtyTiles = strokeErase.MedianDirtyTiles,
            precisionEraseP50Ms = Math.Round(precisionErase.ComputeLatency.P50Ms, 4),
            precisionEraseP95Ms = Math.Round(precisionErase.ComputeLatency.P95Ms, 4),
            precisionEraseFragments = precisionErase.TotalAddedFragments,
            deviceLostSimulated = options.SimulateDeviceLost,
            deviceLostRecoverySucceeded = deviceLostOk,
            deviceLostRecoveryMs = Math.Round(deviceLostMs, 2),
            sidebar150PagesPopulateMs = Math.Round(sidebarPerf.PopulateMs, 2),
            sidebar150PagesWarmOpenMs = Math.Round(sidebarPerf.WarmOpenMs, 2),
            sidebar150PagesColdOpenMs = Math.Round(sidebarPerf.ColdOpenMs, 2),
            sidebar150PagesRealizedContainers = sidebarPerf.RealizedContainers,
            sidebar150PagesLegacyStackPanelMs = Math.Round(sidebarPerf.LegacyStackPanelMs, 2),
            automationIdsPresent = automationIds
        };

        if (!string.IsNullOrWhiteSpace(options.DiagnosticsOutPath))
        {
            var dir = Path.GetDirectoryName(options.DiagnosticsOutPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(options.DiagnosticsOutPath, json);
        }
    }

    private (double PopulateMs, double WarmOpenMs, double ColdOpenMs, int RealizedContainers, double LegacyStackPanelMs) MeasureSidebarOpen150Pages()
    {
        const int pageCount = 150;
        var originalPages = _document.Pages.ToList();
        var originalVisibility = PageSidebar.Visibility;
        var originalChecked = TglPageSidebar.IsChecked;

        try
        {
            // 1. Measure legacy non-virtualized StackPanel card instantiation (150 full WinUI card trees)
            var legacyHost = new StackPanel { Spacing = 8 };
            var swLegacy = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < pageCount; i++)
            {
                var card = new Border { CornerRadius = new CornerRadius(12), Padding = new Thickness(8), BorderThickness = new Thickness(2) };
                var stack = new StackPanel { Spacing = 8 };
                stack.Children.Add(new Border { Height = 76, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Child = new TextBlock { Text = $"Ruled · 0°", FontSize = 11 } });
                var row = new Grid();
                row.Children.Add(new TextBlock { Text = $"Page {i + 1}", FontSize = 12 });
                var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 2 };
                actions.Children.Add(new Button { Content = "☆", Width = 24, Height = 24 });
                actions.Children.Add(new Button { Content = "↑", Width = 24, Height = 24 });
                actions.Children.Add(new Button { Content = "↓", Width = 24, Height = 24 });
                actions.Children.Add(new Button { Content = "✕", Width = 24, Height = 24 });
                row.Children.Add(actions);
                stack.Children.Add(row);
                card.Child = stack;
                legacyHost.Children.Add(card);
            }
            legacyHost.Measure(new Windows.Foundation.Size(228, double.PositiveInfinity));
            swLegacy.Stop();
            double legacyMs = swLegacy.Elapsed.TotalMilliseconds;

            // 2. Measure new virtualized ListView sidebar open + layout on 150 pages
            _document.Pages.Clear();
            for (int i = 0; i < pageCount; i++)
            {
                _document.Pages.Add(new PageModel
                {
                    NotebookId = _document.Id,
                    PageIndex = i,
                    Template = PaperTemplate.Ruled,
                    PaperColor = PaperColor.White
                });
            }

            PageSidebar.Visibility = Visibility.Collapsed;
            _sidebarPageItems = new List<SidebarPageItem>();
            SidebarPagesList.ItemsSource = null;
            _sidebarDirty = true;

            var swCold = System.Diagnostics.Stopwatch.StartNew();
            PageSidebar.Visibility = Visibility.Visible;
            var swPop = System.Diagnostics.Stopwatch.StartNew();
            RebuildSidebar();
            swPop.Stop();
            PageSidebar.UpdateLayout();
            swCold.Stop();

            int realized = 0;
            for (int i = 0; i < pageCount; i++)
            {
                if (SidebarPagesList.ContainerFromIndex(i) != null) realized++;
            }

            // 3. Measure warm reopen (close + reopen with 150 pages)
            PageSidebar.Visibility = Visibility.Collapsed;
            PageSidebar.UpdateLayout();
            _sidebarDirty = true;

            var swWarm = System.Diagnostics.Stopwatch.StartNew();
            PageSidebar.Visibility = Visibility.Visible;
            RebuildSidebar();
            PageSidebar.UpdateLayout();
            swWarm.Stop();

            return (swPop.Elapsed.TotalMilliseconds, swWarm.Elapsed.TotalMilliseconds, swCold.Elapsed.TotalMilliseconds, realized, legacyMs);
        }
        finally
        {
            _document.Pages.Clear();
            _document.Pages.AddRange(originalPages);
            PageSidebar.Visibility = originalVisibility;
            TglPageSidebar.IsChecked = originalChecked;
            _sidebarPageItems = new List<SidebarPageItem>();
            SidebarPagesList.ItemsSource = null;
            _sidebarDirty = true;
        }
    }

    // -------------------------------------------------------------------------
    // Persistence & Undo/Redo
    // -------------------------------------------------------------------------

    private async Task RunPersistenceLoopAsync()
    {
        var reader = _persistChannel.Reader;
        var workBatch = new List<Action>(16);
        var flushGates = new List<ManualResetEventSlim>(4);
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            workBatch.Clear();
            flushGates.Clear();
            while (reader.TryRead(out var item))
            {
                if (item.Work != null) workBatch.Add(item.Work);
                if (item.FlushGate != null) flushGates.Add(item.FlushGate);
            }

            if (workBatch.Count == 1)
            {
                try { workBatch[0](); } catch { }
            }
            else if (workBatch.Count > 1)
            {
                try
                {
                    _store.ExecuteInTransaction(() =>
                    {
                        for (int i = 0; i < workBatch.Count; i++)
                        {
                            try { workBatch[i](); } catch { }
                        }
                    });
                }
                catch { }
            }

            for (int i = 0; i < flushGates.Count; i++)
            {
                try { flushGates[i].Set(); } catch { }
            }
        }
    }

    private void EnqueuePersist(Action work) => _persistChannel.Writer.TryWrite(new PersistItem(work, null));

    private void FlushPersistence()
    {
        using var gate = new ManualResetEventSlim(false);
        if (_persistChannel.Writer.TryWrite(new PersistItem(null, gate)))
        {
            gate.Wait(TimeSpan.FromSeconds(3));
        }
    }

    private void HandleStrokeCommitted(Stroke stroke, Guid? pageId)
    {
        if (_disposed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            Guid? resolvedPageId = pageId ?? _document.Pages.FirstOrDefault(p => p.PageIndex == stroke.PageIndex)?.PageId;
            var op = new AddStrokeOperation(stroke, resolvedPageId);
            RecordPageUndoOperation(op, resolvedPageId);
            UpdateUndoRedoButtons();
            EnqueuePersist(() =>
            {
                _store.UpsertStroke(_document.Id, stroke, resolvedPageId);
                if (resolvedPageId.HasValue && stroke.Tool != StrokeTool.Highlighter)
                {
                    _handwritingOcr.SchedulePageRecognition(_document.Id, resolvedPageId.Value, stroke.PageIndex);
                }
                if (!_disposed)
                {
                    int targetPage = stroke.PageIndex;
                    DispatcherQueue.TryEnqueue(() => InvalidatePageThumbnail(targetPage));
                }
            });
        });
    }

    private void HandleEraseCommitted(IReadOnlyList<Stroke> removed, IReadOnlyList<Stroke> addedFragments)
    {
        if (_disposed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            var pageIdsByIndex = new Dictionary<int, Guid>(_document.Pages.Count);
            foreach (var p in _document.Pages) pageIdsByIndex[p.PageIndex] = p.PageId;

            Guid? primaryPageId = null;
            if (addedFragments.Count > 0 && pageIdsByIndex.TryGetValue(addedFragments[0].PageIndex, out var fpId)) primaryPageId = fpId;
            else if (removed.Count > 0 && pageIdsByIndex.TryGetValue(removed[0].PageIndex, out var rpId)) primaryPageId = rpId;

            var op = new EraseBatchOperation(removed, addedFragments, primaryPageId, pageIdsByIndex);
            RecordPageUndoOperation(op, primaryPageId);
            UpdateUndoRedoButtons();
            EnqueuePersist(() =>
            {
                _store.ExecuteInTransaction(() =>
                {
                    foreach (var s in removed) _store.SetStrokeDeleted(s.Id, true);
                    foreach (var f in addedFragments)
                    {
                        Guid? fragPageId = pageIdsByIndex.TryGetValue(f.PageIndex, out var mapped) ? mapped : primaryPageId;
                        _store.UpsertStroke(_document.Id, f, fragPageId);
                    }
                });
                if (primaryPageId.HasValue)
                {
                    int targetIdx = removed.Count > 0 ? removed[0].PageIndex : (addedFragments.Count > 0 ? addedFragments[0].PageIndex : _activePageIndex);
                    _handwritingOcr.SchedulePageRecognition(_document.Id, primaryPageId.Value, targetIdx);
                }
                if (!_disposed)
                {
                    var affectedPages = removed.Select(s => s.PageIndex)
                        .Concat(addedFragments.Select(s => s.PageIndex))
                        .Distinct()
                        .ToArray();
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        foreach (int pi in affectedPages) InvalidatePageThumbnail(pi);
                    });
                }
            });
        });
    }

    private void HandleCanvasObjectAdded(CanvasObject obj)
    {
        if (_disposed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            var op = new AddCanvasObjectOperation(
                obj,
                onAdded: o => UpsertCanvasObjectsForUndoRedo([o]),
                onDeleted: id => _renderThread.Commands.TryWrite(new DeleteCanvasObjectsCmd([id])));
            RecordPageUndoOperation(op, ResolvePageId(obj.PageId, obj.PageIndex));
            UpdateUndoRedoButtons();
            EnqueuePersist(() =>
            {
                _store.UpsertCanvasObject(_document.Id, obj);
                if (!_disposed)
                {
                    int targetPage = obj.PageIndex;
                    DispatcherQueue.TryEnqueue(() => InvalidatePageThumbnail(targetPage));
                }
            });
        });
    }

    private void HandleCanvasObjectUpdated(CanvasObject before, CanvasObject after)
    {
        if (_disposed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            var op = new UpdateCanvasObjectOperation(
                before,
                after,
                onUpdated: o => UpsertCanvasObjectsForUndoRedo([o]));
            RecordPageUndoOperation(op, ResolvePageId(after.PageId, after.PageIndex));
            UpdateUndoRedoButtons();
            EnqueuePersist(() =>
            {
                _store.UpsertCanvasObject(_document.Id, after);
                if (!_disposed)
                {
                    int targetPage = after.PageIndex;
                    DispatcherQueue.TryEnqueue(() => InvalidatePageThumbnail(targetPage));
                }
            });
        });
    }

    private void HandleSelectionTransformed(
        IReadOnlyList<Stroke> beforeStrokes,
        IReadOnlyList<Stroke> afterStrokes,
        IReadOnlyList<CanvasObject> beforeObjects,
        IReadOnlyList<CanvasObject> afterObjects)
    {
        if (_disposed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            var op = new TransformSelectionOperation(
                beforeStrokes,
                afterStrokes,
                beforeObjects,
                afterObjects,
                onObjectsUpdated: UpsertCanvasObjectsForUndoRedo);
            RecordPageUndoOperation(op, ResolveSelectionPageId(afterStrokes, afterObjects));
            UpdateUndoRedoButtons();
            EnqueuePersist(() =>
            {
                _store.ExecuteInTransaction(() =>
                {
                    foreach (var s in afterStrokes) _store.UpsertStroke(_document.Id, s);
                    foreach (var o in afterObjects) _store.UpsertCanvasObject(_document.Id, o);
                });
            });
        });
    }

    private void HandleSelectionDeleted(IReadOnlyList<Stroke> strokes, IReadOnlyList<CanvasObject> objects)
    {
        if (_disposed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            var op = new SelectionBatchOperation(
                strokes,
                objects,
                isDelete: true,
                onObjectsMutated: (added, deleted) =>
                {
                    if (added.Count > 0) UpsertCanvasObjectsForUndoRedo(added);
                    if (deleted.Count > 0) _renderThread.Commands.TryWrite(new DeleteCanvasObjectsCmd(deleted));
                });
            RecordPageUndoOperation(op, ResolveSelectionPageId(strokes, objects));
            UpdateUndoRedoButtons();
            EnqueuePersist(() =>
            {
                _store.ExecuteInTransaction(() =>
                {
                    foreach (var s in strokes) _store.SetStrokeDeleted(s.Id, true);
                    foreach (var o in objects) _store.SetCanvasObjectDeleted(o.Id, true);
                });
            });
        });
    }

    private void HandleSelectionCopied(IReadOnlyList<Stroke> strokes, IReadOnlyList<CanvasObject> objects)
    {
        s_clipboardStrokes = strokes.Select(s => s.Clone()).ToList();
        s_clipboardObjects = objects.Select(o => o.Clone()).ToList();
        s_clipboardSourceDocumentId = _document.Id;
        s_clipboardSourcePageIndex = strokes.Count > 0
            ? strokes[0].PageIndex
            : (objects.Count > 0 ? objects[0].PageIndex : _activePageIndex);
    }

    private void HandleLassoSelectionChanged(bool hasSelection, RectD screenBounds, CanvasObject? singleImage)
    {
        if (_disposed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            _selectedSingleImage = singleImage;
            if (!hasSelection)
            {
                LassoActionBar.Visibility = Visibility.Collapsed;
                BtnLassoCrop.Visibility = Visibility.Collapsed;
                return;
            }
            BtnLassoCrop.Visibility = singleImage != null ? Visibility.Visible : Visibility.Collapsed;
            double x = Math.Clamp(screenBounds.MinX, 16, Math.Max(16, MainCanvasPanel.ActualWidth - 320));
            double y = Math.Clamp(screenBounds.MinY - 58, 72, Math.Max(72, MainCanvasPanel.ActualHeight - 56));
            Canvas.SetLeft(LassoActionBar, x);
            Canvas.SetTop(LassoActionBar, y);
            LassoActionBar.Visibility = Visibility.Visible;
        });
    }

    private void HandleEraserAutoDeselected() => DispatcherQueue.TryEnqueue(() =>
    {
        _activeInteractionMode = ActiveInteractionMode.Ink;
        SyncPresetVisuals();
        UpdateActiveToolHighlight();
    });

    private Guid? GetActivePageId()
        => _document.Pages.ElementAtOrDefault(_activePageIndex)?.PageId;

    private Guid? ResolvePageId(Guid? explicitPageId, int pageIndex)
        => explicitPageId ?? _document.Pages.FirstOrDefault(p => p.PageIndex == pageIndex)?.PageId ?? GetActivePageId();

    private Guid? ResolveSelectionPageId(IReadOnlyList<Stroke> strokes, IReadOnlyList<CanvasObject> objects)
    {
        if (objects.Count > 0) return ResolvePageId(objects[0].PageId, objects[0].PageIndex);
        if (strokes.Count > 0) return ResolvePageId(null, strokes[0].PageIndex);
        return GetActivePageId();
    }

    private UndoRedoManager? TryGetActiveUndoRedoManager()
    {
        if (_document.CanvasMode != CanvasMode.InfiniteCanvas)
            return _undoRedo;

        Guid? pageId = GetActivePageId();
        return pageId.HasValue && _infinitePageUndoRedo.TryGetValue(pageId.Value, out var mgr)
            ? mgr
            : null;
    }

    private void RecordPageUndoOperation(IUndoableOperation op, Guid? targetPageId = null)
    {
        if (_document.CanvasMode != CanvasMode.InfiniteCanvas)
        {
            _undoRedo.Record(op);
            return;
        }

        Guid? pageId = targetPageId ?? GetActivePageId();
        if (!pageId.HasValue) return;

        if (!_infinitePageUndoRedo.TryGetValue(pageId.Value, out var mgr))
        {
            mgr = new UndoRedoManager();
            _infinitePageUndoRedo[pageId.Value] = mgr;
        }
        mgr.Record(op);
    }

    private void UpsertCanvasObjectsForUndoRedo(IReadOnlyList<CanvasObject> objects)
    {
        if (objects.Count == 0) return;
        if (_document.CanvasMode == CanvasMode.InfiniteCanvas)
        {
            var normalized = new List<CanvasObject>(objects.Count);
            foreach (var obj in objects)
            {
                var copy = obj.Clone(isDeleted: false);
                if (copy.PageId.HasValue)
                {
                    int idx = _document.Pages.FindIndex(p => p.PageId == copy.PageId.Value);
                    if (idx >= 0) copy.PageIndex = idx;
                }
                else
                {
                    copy.PageIndex = _activePageIndex;
                }
                normalized.Add(copy);
            }
            _renderThread.Commands.TryWrite(new UpsertCanvasObjectsCmd(normalized));
        }
        else
        {
            _renderThread.Commands.TryWrite(new UpsertCanvasObjectsCmd(objects));
        }
    }

    private void PerformUndo()
    {
        var mgr = TryGetActiveUndoRedoManager();
        if (TglReadOnly.IsChecked == true || mgr == null || !mgr.CanUndo) return;
        FlushPersistence();
        var added = new List<Stroke>();
        var deleted = new List<Guid>();
        bool isInfinite = _document.CanvasMode == CanvasMode.InfiniteCanvas;
        bool ok = mgr.Undo(
            _store,
            _document.Id,
            s => added.Add(s.Clone(isDeleted: false, pageIndex: isInfinite ? _activePageIndex : null)),
            id => deleted.Add(id));
        if (!ok) return;

        _renderThread.Commands.TryWrite(new ClearLassoSelectionCmd());
        LassoActionBar.Visibility = Visibility.Collapsed;
        BtnLassoCrop.Visibility = Visibility.Collapsed;
        _selectedSingleImage = null;

        if (added.Count > 0 || deleted.Count > 0)
        {
            _renderThread.Commands.TryWrite(new ApplyStrokeMutationCmd(added, deleted));
        }
        else if (mgr.RedoCount > 0)
        {
            // Page operations trigger reload; CanvasObject operations already dispatched via callbacks
            if (IsPageOperationReloadNeeded()) ReloadPagesFromStore();
        }
        UpdateUndoRedoButtons();
    }

    private void PerformRedo()
    {
        var mgr = TryGetActiveUndoRedoManager();
        if (TglReadOnly.IsChecked == true || mgr == null || !mgr.CanRedo) return;
        FlushPersistence();
        var added = new List<Stroke>();
        var deleted = new List<Guid>();
        bool isInfinite = _document.CanvasMode == CanvasMode.InfiniteCanvas;
        bool ok = mgr.Redo(
            _store,
            _document.Id,
            s => added.Add(s.Clone(isDeleted: false, pageIndex: isInfinite ? _activePageIndex : null)),
            id => deleted.Add(id));
        if (!ok) return;

        _renderThread.Commands.TryWrite(new ClearLassoSelectionCmd());
        LassoActionBar.Visibility = Visibility.Collapsed;
        BtnLassoCrop.Visibility = Visibility.Collapsed;
        _selectedSingleImage = null;

        if (added.Count > 0 || deleted.Count > 0)
        {
            _renderThread.Commands.TryWrite(new ApplyStrokeMutationCmd(added, deleted));
        }
        else if (IsPageOperationReloadNeeded())
        {
            ReloadPagesFromStore();
        }
        UpdateUndoRedoButtons();
    }

    private bool IsPageOperationReloadNeeded()
    {
        var dbPages = _store.LoadPages(_document.Id, includeDeleted: false);
        if (dbPages.Count != _document.Pages.Count) return true;
        for (int i = 0; i < dbPages.Count; i++)
        {
            if (dbPages[i].PageId != _document.Pages[i].PageId ||
                dbPages[i].RotationDegrees != _document.Pages[i].RotationDegrees ||
                dbPages[i].Template != _document.Pages[i].Template ||
                dbPages[i].PaperColor != _document.Pages[i].PaperColor)
                return true;
        }
        return false;
    }

    private void UpdateUndoRedoButtons()
    {
        bool readOnly = TglReadOnly.IsChecked == true;
        var mgr = TryGetActiveUndoRedoManager();
        BtnUndo.IsEnabled = !readOnly && mgr != null && mgr.CanUndo;
        BtnRedo.IsEnabled = !readOnly && mgr != null && mgr.CanRedo;
    }

    private void ReloadPagesFromStore(bool preserveActivePageById = true)
    {
        FlushPersistence();
        Guid? prevActivePageId = preserveActivePageById
            ? _document.Pages.ElementAtOrDefault(_activePageIndex)?.PageId
            : null;
        var freshPages = _store.LoadPages(_document.Id, includeDeleted: false);
        _document.Pages.Clear();
        _document.Pages.AddRange(freshPages);
        if (_document.Pages.Count == 0)
        {
            var p = _store.AddPage(_document.Id, 0);
            _document.Pages.Add(p);
        }
        var freshStrokes = _store.LoadStrokes(_document.Id, includeDeleted: false);
        var freshObjects = _store.LoadCanvasObjects(_document.Id, includeDeleted: false);
        if (prevActivePageId.HasValue)
        {
            int trackedIdx = _document.Pages.FindIndex(p => p.PageId == prevActivePageId.Value);
            _activePageIndex = trackedIdx >= 0
                ? trackedIdx
                : Math.Clamp(_activePageIndex, 0, _document.Pages.Count - 1);
        }
        else
        {
            _activePageIndex = Math.Clamp(_activePageIndex, 0, _document.Pages.Count - 1);
        }

        var latestTemplate = _store.GetNotebookPaperTemplate(_document.Id);
        if (latestTemplate.HasValue)
        {
            _document.PaperTemplate = latestTemplate.Value;
        }
        var latestColor = _store.GetNotebookPaperColor(_document.Id);
        if (latestColor.HasValue)
        {
            _document.PaperColor = latestColor.Value;
        }
        SyncActivePagePaperControls(_activePageIndex);

        _renderThread.Commands.TryWrite(new SetPagesCmd(_document.Pages.Select(p => p.CloneMetadata(p.PageIndex, p.PageId)).ToList(), _document.ScrollDirection));
        _renderThread.Commands.TryWrite(new LoadStrokesCmd(freshStrokes, ReplaceExisting: true, TakeOwnership: true));
        _renderThread.Commands.TryWrite(new LoadCanvasObjectsCmd(freshObjects, ReplaceExisting: true));
        _thumbnailRenderer.InvalidateAll();
        RebuildSidebar();
        UpdateHeaderAndFooterIndicators();
        UpdateUndoRedoButtons();
    }

    // -------------------------------------------------------------------------
    // Multi-Page PDF Streaming, Text Selection & Hyperlinks
    // -------------------------------------------------------------------------

    private async Task LoadPdfAsync(string pdfPath)
    {
        try
        {
            var info = await _pdfService.OpenAsync(pdfPath);
            _pdfOutlines = info.Outlines;
            _pdfDefaultWidthPt = info.DefaultPageWidthPt;
            _pdfDefaultHeightPt = info.DefaultPageHeightPt;
            _pdfTextCache.Clear();
            _pdfLinkCache.Clear();

            // Ensure document has PageModel entries for every PDF page so multi-page scrolling & outlines work
            double dipW = info.DefaultPageWidthPt * (96.0 / 72.0);
            double dipH = info.DefaultPageHeightPt * (96.0 / 72.0);
            if (_document.Pages.Count < info.PageCount)
            {
                if (_document.Pages.Count > 0)
                {
                    _document.Pages[0].Width = dipW;
                    _document.Pages[0].Height = dipH;
                    _document.Pages[0].PdfSourcePath = pdfPath;
                    _document.Pages[0].PdfPageIndex = 0;
                }
                for (int i = _document.Pages.Count; i < info.PageCount; i++)
                {
                    _document.Pages.Add(new PageModel
                    {
                        NotebookId = _document.Id,
                        PageIndex = i,
                        Width = dipW,
                        Height = dipH,
                        Template = PaperTemplate.Blank,
                        PaperColor = PaperColor.White,
                        PdfSourcePath = pdfPath,
                        PdfPageIndex = i
                    });
                }
            }

            _renderThread.Commands.TryWrite(new SetPagesCmd(_document.Pages.ToList(), _document.ScrollDirection));
            _renderThread.Commands.TryWrite(new SetHasPdfDocumentCmd(true, info.PageCount));

            if (info.PageCount > 0)
            {
                int rw = Math.Clamp((int)Math.Round(dipW), 512, 1024);
                int rh = Math.Clamp((int)Math.Round(dipH), 512, 1440);
                var tile = await _pdfService.RenderPageBgraAsync(0, rw, rh);
                if (tile != null)
                {
                    _renderThread.Commands.TryWrite(new SetPdfPageTileCmd(0, tile));
                }
            }
            _thumbnailRenderer.InvalidateAll();
            RebuildSidebar();
        }
        catch (Exception ex)
        {
            TelemetryText.Text = $"PDF load error: {ex.Message}";
        }
    }

    private void HandlePdfPagesNeeded(IReadOnlyList<int> pageIndices)
    {
        if (_disposed || !_pdfService.IsOpen) return;
        long gen = _pdfService.AdvanceViewportGeneration();
        var nextCts = new CancellationTokenSource();
        var prevCts = Interlocked.Exchange(ref _pdfRenderCts, nextCts);
        try { prevCts?.Cancel(); } catch { }
        try { prevCts?.Dispose(); } catch { }
        var ct = nextCts.Token;

        _ = Task.Run(async () =>
        {
            int rw = Math.Clamp((int)Math.Round(_pdfDefaultWidthPt * (96.0 / 72.0)), 512, 1024);
            int rh = Math.Clamp((int)Math.Round(_pdfDefaultHeightPt * (96.0 / 72.0)), 512, 1440);
            List<int>? unfulfilled = null;
            for (int i = 0; i < pageIndices.Count; i++)
            {
                int pIdx = pageIndices[i];
                if (_disposed || !_pdfService.IsOpen || ct.IsCancellationRequested)
                {
                    unfulfilled ??= new List<int>();
                    for (int j = i; j < pageIndices.Count; j++) unfulfilled.Add(pageIndices[j]);
                    break;
                }
                try
                {
                    var tile = await _pdfService.RenderPageBgraAsync(pIdx, rw, rh, viewportGeneration: gen, ct: ct);
                    if (tile != null && !_disposed && !ct.IsCancellationRequested)
                    {
                        _renderThread.Commands.TryWrite(new SetPdfPageTileCmd(pIdx, tile));
                    }
                    else
                    {
                        unfulfilled ??= new List<int>();
                        unfulfilled.Add(pIdx);
                    }
                }
                catch (OperationCanceledException)
                {
                    unfulfilled ??= new List<int>();
                    for (int j = i; j < pageIndices.Count; j++) unfulfilled.Add(pageIndices[j]);
                    break;
                }
                catch
                {
                    unfulfilled ??= new List<int>();
                    unfulfilled.Add(pIdx);
                }
            }
            if (unfulfilled is { Count: > 0 } && !_disposed)
            {
                _renderThread.Commands.TryWrite(new ReleaseRequestedPdfPagesCmd(unfulfilled));
            }
        });
    }

    private async void HandleReadOnlyTap(double worldX, double worldY, int pageIndex, RectD pageRect)
    {
        if (_disposed || !_pdfService.IsOpen || pageIndex < 0 || pageIndex >= _pdfService.PageCount)
        {
            DispatcherQueue.TryEnqueue(() => PdfSelectionBar.Visibility = Visibility.Collapsed);
            return;
        }

        DispatcherQueue.TryEnqueue(() => PdfSelectionBar.Visibility = Visibility.Collapsed);

        try
        {
            if (_pdfLinkCache.Count >= MaxPdfLinkCachePages && !_pdfLinkCache.ContainsKey(pageIndex))
            {
                _pdfLinkCache.Clear();
            }
            var linkTask = _pdfLinkCache.GetOrAdd(pageIndex, idx => _pdfService.GetPageLinksAsync(idx));
            IReadOnlyList<PdfLinkItem> links;
            try
            {
                links = await linkTask;
            }
            catch
            {
                _pdfLinkCache.TryRemove(new KeyValuePair<int, Task<IReadOnlyList<PdfLinkItem>>>(pageIndex, linkTask));
                return;
            }

            if (links.Count == 0) return;
            var (ptX, ptY) = WorldToPdfPoint(worldX, worldY, pageRect, _pdfDefaultWidthPt, _pdfDefaultHeightPt);

            foreach (var link in links)
            {
                if (link.BoundsPt.Inflate(4.0).Contains(ptX, ptY))
                {
                    if (link.DestPageIndex.HasValue)
                    {
                        int dest = Math.Clamp(link.DestPageIndex.Value, 0, Math.Max(0, _document.Pages.Count - 1));
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            NavigateToPage(dest);
                            RebuildSidebar();
                        });
                    }
                    else if (!string.IsNullOrWhiteSpace(link.Uri) &&
                             Uri.TryCreate(link.Uri, UriKind.Absolute, out var uri) &&
                             (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                              uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
                              uri.Scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase)))
                    {
                        _ = Launcher.LaunchUriAsync(uri);
                    }
                    break;
                }
            }
        }
        catch { }
    }

    private async void HandleReadOnlyTextDrag(
        double startWx, double startWy, double curWx, double curWy,
        int pageIndex, RectD pageRect, bool isEnd)
    {
        if (_disposed || !_pdfService.IsOpen || pageIndex < 0 || pageIndex >= _pdfService.PageCount)
            return;

        try
        {
            if (_pdfTextCache.Count >= MaxPdfTextCachePages && !_pdfTextCache.ContainsKey(pageIndex))
            {
                _pdfTextCache.Clear();
            }
            var textTask = _pdfTextCache.GetOrAdd(pageIndex, idx => _pdfService.ExtractPageTextAsync(idx));
            PdfPageText pageText;
            try
            {
                pageText = await textTask;
            }
            catch
            {
                _pdfTextCache.TryRemove(new KeyValuePair<int, Task<PdfPageText>>(pageIndex, textTask));
                return;
            }

            var dragWorldRect = RectD.FromMinMax(
                Math.Min(startWx, curWx), Math.Min(startWy, curWy),
                Math.Max(startWx, curWx), Math.Max(startWy, curWy));

            var sb = new StringBuilder();
            var matchedWorldRects = new List<RectD>();

            for (int i = 0; i < pageText.CharBoxes.Count; i++)
            {
                var cb = pageText.CharBoxes[i];
                var worldBox = PdfRectToWorld(cb.BoundsPt, pageRect, _pdfDefaultWidthPt, _pdfDefaultHeightPt);
                if (worldBox.Intersects(dragWorldRect))
                {
                    sb.Append(cb.Character);
                    matchedWorldRects.Add(worldBox);
                }
            }

            var merged = MergeLineRects(matchedWorldRects);
            _renderThread.Commands.TryWrite(new SetPdfTextSelectionCmd(merged));

            if (isEnd)
            {
                string selectedStr = sb.ToString().Trim();
                DispatcherQueue.TryEnqueue(() =>
                {
                    _selectedPdfText = selectedStr;
                    _selectedPdfPageIndex = pageIndex;
                    _selectedPdfWorldRects = merged;
                    if (merged.Count > 0 && !string.IsNullOrEmpty(selectedStr))
                    {
                        Canvas.SetLeft(PdfSelectionBar, Math.Clamp(MainCanvasPanel.ActualWidth * 0.5 - 85, 16, Math.Max(16, MainCanvasPanel.ActualWidth - 200)));
                        Canvas.SetTop(PdfSelectionBar, 72);
                        PdfSelectionBar.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        PdfSelectionBar.Visibility = Visibility.Collapsed;
                    }
                });
            }
        }
        catch { }
    }

    private static (double PtX, double PtY) WorldToPdfPoint(double wx, double wy, RectD pageRect, double pdfW, double pdfH)
    {
        double nx = (wx - pageRect.MinX) / Math.Max(1.0, pageRect.Width);
        double ny = (wy - pageRect.MinY) / Math.Max(1.0, pageRect.Height);
        return (nx * pdfW, (1.0 - ny) * pdfH);
    }

    private static RectD PdfRectToWorld(RectD pdfRect, RectD pageRect, double pdfW, double pdfH)
    {
        double x0 = pageRect.MinX + (pdfRect.MinX / Math.Max(1.0, pdfW)) * pageRect.Width;
        double x1 = pageRect.MinX + (pdfRect.MaxX / Math.Max(1.0, pdfW)) * pageRect.Width;
        double y0 = pageRect.MinY + (1.0 - pdfRect.MaxY / Math.Max(1.0, pdfH)) * pageRect.Height;
        double y1 = pageRect.MinY + (1.0 - pdfRect.MinY / Math.Max(1.0, pdfH)) * pageRect.Height;
        return RectD.FromMinMax(x0, y0, x1, y1);
    }

    private static List<RectD> MergeLineRects(List<RectD> rects)
    {
        if (rects.Count <= 1) return rects;
        var merged = new List<RectD>(16);
        var current = rects[0];
        for (int i = 1; i < rects.Count; i++)
        {
            var r = rects[i];
            if (Math.Abs(r.MinY - current.MinY) < 6.0 && r.MinX <= current.MaxX + 14.0)
            {
                current = current.Union(r);
            }
            else
            {
                merged.Add(current);
                current = r;
            }
        }
        merged.Add(current);
        return merged;
    }

    private void OnPdfCopyTextClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_selectedPdfText))
        {
            var pkg = new DataPackage();
            pkg.SetText(_selectedPdfText);
            Clipboard.SetContent(pkg);
        }
        PdfSelectionBar.Visibility = Visibility.Collapsed;
        _renderThread.Commands.TryWrite(new SetPdfTextSelectionCmd(Array.Empty<RectD>()));
    }

    private void OnPdfHighlightTextClick(object sender, RoutedEventArgs e)
    {
        if (_selectedPdfWorldRects.Count > 0)
        {
            Guid? pageId = _document.Pages.FirstOrDefault(p => p.PageIndex == _selectedPdfPageIndex)?.PageId;
            var hl = CanvasObject.CreatePdfHighlight(
                _selectedPdfPageIndex, pageId, _selectedPdfWorldRects, _highlighterPreset.ActiveColorArgb);
            _renderThread.Commands.TryWrite(new UpsertCanvasObjectsCmd([hl]));
            HandleCanvasObjectAdded(hl);
        }
        PdfSelectionBar.Visibility = Visibility.Collapsed;
        _renderThread.Commands.TryWrite(new SetPdfTextSelectionCmd(Array.Empty<RectD>()));
    }

    // -------------------------------------------------------------------------
    // Live TextBox Editing Overlay (zero idle XAML bloat)
    // -------------------------------------------------------------------------

    private void HandleTextBoxEditRequested(
        CanvasObject? existing,
        double worldX, double worldY,
        float screenX, float screenY,
        int pageIndex)
    {
        if (_disposed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            _editingTextBoxOriginal = existing;
            _editingTextWorldX = worldX;
            _editingTextWorldY = worldY;
            _editingTextPageIndex = pageIndex;

            LiveTextBoxEditor.Text = existing?.Text ?? string.Empty;
            LiveTextBoxEditor.FontSize = existing?.FontSize ?? 16.0;
            LiveTextBoxEditor.Foreground = new SolidColorBrush(ArgbToOpaqueColor(existing?.TextColorArgb ?? _penPreset.ActiveColorArgb));
            LiveTextBoxEditor.Width = existing != null ? Math.Max(180, existing.WorldRect.Width) : 220;

            double left = Math.Clamp(screenX, 16, Math.Max(16, MainCanvasPanel.ActualWidth - 240));
            double top = Math.Clamp(screenY, 72, Math.Max(72, MainCanvasPanel.ActualHeight - 100));
            Canvas.SetLeft(TextBoxEditorHost, left);
            Canvas.SetTop(TextBoxEditorHost, top);
            TextBoxEditorHost.Visibility = Visibility.Visible;
            LiveTextBoxEditor.Focus(FocusState.Programmatic);
            LiveTextBoxEditor.SelectionStart = LiveTextBoxEditor.Text.Length;
        });
    }

    private void OnLiveTextBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            CommitLiveTextBoxEdit();
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Enter)
        {
            var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
            if ((ctrl & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down)
            {
                CommitLiveTextBoxEdit();
                e.Handled = true;
            }
        }
    }

    private void OnLiveTextBoxLostFocus(object sender, RoutedEventArgs e) => CommitLiveTextBoxEdit();

    private void CommitLiveTextBoxEdit()
    {
        if (_committingTextBox || TextBoxEditorHost.Visibility != Visibility.Visible) return;
        _committingTextBox = true;
        try
        {
            string text = LiveTextBoxEditor.Text.Trim();
            TextBoxEditorHost.Visibility = Visibility.Collapsed;

            if (_editingTextBoxOriginal != null)
            {
                if (string.IsNullOrEmpty(text))
                {
                    var orig = _editingTextBoxOriginal;
                    _renderThread.Commands.TryWrite(new DeleteCanvasObjectsCmd([orig.Id]));
                    var op = new DeleteCanvasObjectOperation(
                        orig,
                        onAdded: o => UpsertCanvasObjectsForUndoRedo([o]),
                        onDeleted: id => _renderThread.Commands.TryWrite(new DeleteCanvasObjectsCmd([id])));
                    RecordPageUndoOperation(op, ResolvePageId(orig.PageId, orig.PageIndex));
                    UpdateUndoRedoButtons();
                    EnqueuePersist(() => _store.SetCanvasObjectDeleted(orig.Id, true));
                }
                else
                {
                    var updated = _editingTextBoxOriginal.Clone();
                    updated.Text = text;
                    double estHeight = Math.Max(updated.WorldRect.Height, 26 + text.Split('\n').Length * (updated.FontSize * 1.45));
                    updated.WorldRect = new RectD(updated.WorldRect.MinX, updated.WorldRect.MinY, updated.WorldRect.Width, estHeight);
                    _renderThread.Commands.TryWrite(new UpsertCanvasObjectsCmd([updated]));
                    HandleCanvasObjectUpdated(_editingTextBoxOriginal, updated);
                }
            }
            else if (!string.IsNullOrEmpty(text))
            {
                Guid? pageId = _document.Pages.FirstOrDefault(p => p.PageIndex == _editingTextPageIndex)?.PageId;
                double estHeight = Math.Max(48, 26 + text.Split('\n').Length * 24.0);
                var obj = CanvasObject.CreateTextBox(
                    _editingTextPageIndex,
                    pageId,
                    new RectD(_editingTextWorldX, _editingTextWorldY, 220, estHeight),
                    text,
                    _penPreset.ActiveColorArgb,
                    16.0f,
                    "Segoe UI");
                _renderThread.Commands.TryWrite(new UpsertCanvasObjectsCmd([obj]));
                HandleCanvasObjectAdded(obj);
            }
            _editingTextBoxOriginal = null;
        }
        finally
        {
            _committingTextBox = false;
        }
    }

    // -------------------------------------------------------------------------
    // Image Insert & Crop
    // -------------------------------------------------------------------------

    private async void OnInsertImageClick(object sender, RoutedEventArgs e)
    {
        if (TglReadOnly.IsChecked == true) return;
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".bmp");
            picker.FileTypeFilter.Add(".webp");

            if (App.MainWindowInstance == null) return;
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance);
            InitializeWithWindow.Initialize(picker, hwnd);

            var file = await picker.PickSingleFileAsync();
            if (file == null) return;

            string assetsDir = Path.Combine(
                Path.GetDirectoryName(_store.DatabasePath) ?? Path.GetTempPath(),
                "assets");
            string storedPath = await Task.Run(() => SqliteStore.StoreImageAsset(file.Path, assetsDir));

            var tcs = new TaskCompletionSource<CameraStateSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            _renderThread.Commands.TryWrite(new QueryCameraStateCmd(tcs));
            var cam = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(2));

            double cx = cam.WorldX + (cam.ViewportWidthDip * 0.5) / cam.Zoom;
            double cy = cam.WorldY + (cam.ViewportHeightDip * 0.5) / cam.Zoom;
            var rect = new RectD(cx - 140, cy - 105, 280, 210);
            Guid? pageId = _document.Pages.FirstOrDefault(p => p.PageIndex == cam.ActivePageIndex)?.PageId;

            var img = CanvasObject.CreateImage(cam.ActivePageIndex, pageId, rect, storedPath);
            _renderThread.Commands.TryWrite(new UpsertCanvasObjectsCmd([img]));
            HandleCanvasObjectAdded(img);
        }
        catch { }
    }

    private async void OnLassoCropImageClick(object sender, RoutedEventArgs e)
    {
        if (_selectedSingleImage == null || XamlRoot == null) return;
        var before = _selectedSingleImage.Clone();

        var sLeft = new Slider { Header = "Crop Left (%)", Minimum = 0, Maximum = 45, Value = before.CropLeft * 100 };
        var sTop = new Slider { Header = "Crop Top (%)", Minimum = 0, Maximum = 45, Value = before.CropTop * 100 };
        var sRight = new Slider { Header = "Crop Right (%)", Minimum = 0, Maximum = 45, Value = (1.0 - before.CropRight) * 100 };
        var sBottom = new Slider { Header = "Crop Bottom (%)", Minimum = 0, Maximum = 45, Value = (1.0 - before.CropBottom) * 100 };

        var panel = new StackPanel { Spacing = 8, Width = 280 };
        panel.Children.Add(sLeft);
        panel.Children.Add(sTop);
        panel.Children.Add(sRight);
        panel.Children.Add(sBottom);

        var dlg = new ContentDialog
        {
            Title = "Crop Image",
            Content = panel,
            PrimaryButtonText = "Apply Crop",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary
        };
        ThemeHelper.StyleDialog(dlg, this);

        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            var after = before.Clone();
            after.CropLeft = (float)(sLeft.Value / 100.0);
            after.CropTop = (float)(sTop.Value / 100.0);
            after.CropRight = (float)(1.0 - sRight.Value / 100.0);
            after.CropBottom = (float)(1.0 - sBottom.Value / 100.0);
            _selectedSingleImage = after;
            _renderThread.Commands.TryWrite(new UpsertCanvasObjectsCmd([after]));
            HandleCanvasObjectUpdated(before, after);
        }
    }

    // -------------------------------------------------------------------------
    // Resize, Input, HUD
    // -------------------------------------------------------------------------

    private void OnMainCanvasUnloaded(object sender, RoutedEventArgs e)
    {
        if (_renderingHooked)
        {
            _renderThread.OnFramePresented -= OnRenderFramePresented;
            _renderingHooked = false;
        }
        if (_trackedXamlRoot != null)
        {
            _trackedXamlRoot.Changed -= OnXamlRootChanged;
            _trackedXamlRoot = null;
        }
    }

    private void OnRenderFramePresented(TelemetrySnapshot _, long __)
    {
        if (_disposed || !_started || !_isTabActive) return;
        if (Interlocked.Exchange(ref _viewportSyncQueued, 1) != 0) return;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            Interlocked.Exchange(ref _viewportSyncQueued, 0);
            if (_disposed || !_started || !_isTabActive) return;
            if (_initialContentReady && WorkspaceLoadingOverlay.Visibility == Visibility.Visible)
            {
                SetWorkspaceLoadingOverlay(false);
            }
            var vp = _renderThread.LatestViewport;
            SyncCanvasScrollBars(vp);
            SyncHeaderIndicatorsIfChanged(vp);
        });
    }

    private void SyncHeaderIndicatorsIfChanged(CameraViewportSnapshot vp)
    {
        int totalPages = Math.Max(1, _document.Pages.Count);
        int currentPage = _document.CanvasMode == CanvasMode.InfiniteCanvas
            ? Math.Clamp(_activePageIndex, 0, totalPages - 1)
            : Math.Clamp(vp.ActivePageIndex, 0, totalPages - 1);
        int zoomPct = (int)Math.Round(Math.Clamp(vp.Zoom, 0.25, 8.0) * 100.0);

        if (currentPage == _lastDisplayedPageIndex &&
            totalPages == _lastDisplayedPageCount &&
            zoomPct == _lastDisplayedZoomPct &&
            _document.CanvasMode == _lastDisplayedCanvasMode)
        {
            return;
        }

        _lastDisplayedPageIndex = currentPage;
        _lastDisplayedPageCount = totalPages;
        _lastDisplayedZoomPct = zoomPct;
        _lastDisplayedCanvasMode = _document.CanvasMode;
        _activePageIndex = currentPage;
        UpdateSidebarSelectionHighlight(currentPage);
        SyncActivePagePaperControls(currentPage);

        TxtPageIndicator.Text = _document.CanvasMode == CanvasMode.InfiniteCanvas
            ? $"Infinite · {currentPage + 1} / {totalPages}"
            : $"{currentPage + 1} / {totalPages}";
        TxtZoomPercent.Text = $"{zoomPct}%";
    }

    private void SyncCanvasScrollBars(CameraViewportSnapshot vp)
    {
        bool shouldCollapse = vp.CanvasMode != CanvasMode.FixedPages || vp.TotalWorldBounds.IsEmpty || vp.Zoom <= 0.01;
        bool syncValues = vp.LastCameraPosGeneration >= _pendingScrollGen;

        if (_hasLastScrollSync &&
            _lastScrollBarsCollapsed == shouldCollapse &&
            (shouldCollapse ||
             (_lastScrollCanvasMode == vp.CanvasMode &&
              _lastScrollWorldX == vp.WorldX &&
              _lastScrollWorldY == vp.WorldY &&
              _lastScrollZoom == vp.Zoom &&
              _lastScrollViewportW == vp.ViewportWidthDip &&
              _lastScrollViewportH == vp.ViewportHeightDip &&
              _lastScrollBounds.MinX == vp.TotalWorldBounds.MinX &&
              _lastScrollBounds.MinY == vp.TotalWorldBounds.MinY &&
              _lastScrollBounds.MaxX == vp.TotalWorldBounds.MaxX &&
              _lastScrollBounds.MaxY == vp.TotalWorldBounds.MaxY &&
              _lastScrollSyncValues == syncValues)))
        {
            return;
        }

        _hasLastScrollSync = true;
        _lastScrollBarsCollapsed = shouldCollapse;
        _lastScrollCanvasMode = vp.CanvasMode;
        _lastScrollWorldX = vp.WorldX;
        _lastScrollWorldY = vp.WorldY;
        _lastScrollZoom = vp.Zoom;
        _lastScrollViewportW = vp.ViewportWidthDip;
        _lastScrollViewportH = vp.ViewportHeightDip;
        _lastScrollBounds = vp.TotalWorldBounds;
        _lastScrollSyncValues = syncValues;

        if (shouldCollapse)
        {
            if (VerticalCanvasScrollBar.Visibility != Visibility.Collapsed)
                VerticalCanvasScrollBar.Visibility = Visibility.Collapsed;
            if (HorizontalCanvasScrollBar.Visibility != Visibility.Collapsed)
                HorizontalCanvasScrollBar.Visibility = Visibility.Collapsed;
            return;
        }

        double viewW = vp.ViewportWidthDip / vp.Zoom;
        double viewH = vp.ViewportHeightDip / vp.Zoom;
        double minX = vp.TotalWorldBounds.MinX - 80.0;
        double maxX = vp.TotalWorldBounds.MaxX + 80.0 - viewW;
        double minY = vp.TotalWorldBounds.MinY - 64.0;
        double maxY = vp.TotalWorldBounds.MaxY + 110.0 - viewH;

        _suppressScrollBarEvent = true;
        try
        {
            if (maxY > minY + 1.0)
            {
                VerticalCanvasScrollBar.Visibility = Visibility.Visible;
                VerticalCanvasScrollBar.Minimum = minY;
                VerticalCanvasScrollBar.Maximum = maxY;
                VerticalCanvasScrollBar.ViewportSize = viewH;
                if (syncValues)
                {
                    double clampedY = Math.Clamp(vp.WorldY, minY, maxY);
                    if (Math.Abs(VerticalCanvasScrollBar.Value - clampedY) > 0.5)
                        VerticalCanvasScrollBar.Value = clampedY;
                }
            }
            else
            {
                VerticalCanvasScrollBar.Visibility = Visibility.Collapsed;
            }

            if (maxX > minX + 1.0)
            {
                HorizontalCanvasScrollBar.Visibility = Visibility.Visible;
                HorizontalCanvasScrollBar.Minimum = minX;
                HorizontalCanvasScrollBar.Maximum = maxX;
                HorizontalCanvasScrollBar.ViewportSize = viewW;
                if (syncValues)
                {
                    double clampedX = Math.Clamp(vp.WorldX, minX, maxX);
                    if (Math.Abs(HorizontalCanvasScrollBar.Value - clampedX) > 0.5)
                        HorizontalCanvasScrollBar.Value = clampedX;
                }
            }
            else
            {
                HorizontalCanvasScrollBar.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            _suppressScrollBarEvent = false;
        }
    }

    private void OnCrackAddPageClick(object sender, RoutedEventArgs e)
    {
        AddPageAt(_activePageIndex + 1);
    }

    private void HandleBinderTabHoverChanged(int pageIndex, BinderTabButton button, double tabScreenX, double btnCenterY)
    {
        if (_disposed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            if (pageIndex < 0 || button == BinderTabButton.None || TglReadOnly.IsChecked == true)
            {
                BinderTabTooltip.Visibility = Visibility.Collapsed;
                return;
            }

            string tip = button switch
            {
                BinderTabButton.AddAfter => "Add page below",
                BinderTabButton.Menu => "Add page with style / Page options",
                BinderTabButton.MoveUp => pageIndex > 0 ? "Move page up" : "Already first page",
                BinderTabButton.MoveDown => pageIndex < _document.Pages.Count - 1 ? "Move page down" : "Already last page",
                _ => string.Empty
            };
            if (string.IsNullOrEmpty(tip))
            {
                BinderTabTooltip.Visibility = Visibility.Collapsed;
                return;
            }

            BinderTabTooltipText.Text = tip;
            BinderTabTooltip.Visibility = Visibility.Visible;
            BinderTabTooltip.Measure(new Windows.Foundation.Size(260, 40));
            double tipW = BinderTabTooltip.DesiredSize.Width;
            double tipH = BinderTabTooltip.DesiredSize.Height;

            // Place cleanly to the left of the vertical tab if room, otherwise to the right
            double left = tabScreenX - tipW - 8.0;
            if (left < 8.0) left = tabScreenX + BinderTabLayout.TabWidth + 8.0;
            double top = Math.Clamp(btnCenterY - tipH * 0.5, 48.0, Math.Max(48.0, MainCanvasPanel.ActualHeight - tipH - 8.0));

            Canvas.SetLeft(BinderTabTooltip, Math.Round(left));
            Canvas.SetTop(BinderTabTooltip, Math.Round(top));
        });
    }

    private void HandleBinderTabAction(int pageIndex, BinderTabButton action, double screenX, double screenY)
    {
        if (_disposed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed || TglReadOnly.IsChecked == true) return;
            if (pageIndex < 0 || pageIndex >= _document.Pages.Count) return;

            var page = _document.Pages[pageIndex];
            switch (action)
            {
                case BinderTabButton.AddAfter:
                    AddPageAt(pageIndex + 1, sourcePageIndex: pageIndex);
                    break;

                case BinderTabButton.MoveUp:
                    if (pageIndex > 0)
                    {
                        FlushPersistence();
                        var op = new ReorderPageOperation(page.PageId, pageIndex, pageIndex - 1);
                        op.Apply(_store, _document.Id);
                        _undoRedo.Record(op);
                        _activePageIndex = pageIndex - 1;
                        ReloadPagesFromStore();
                        UpdateUndoRedoButtons();
                        UpdateHeaderAndFooterIndicators();
                    }
                    break;

                case BinderTabButton.MoveDown:
                    if (pageIndex < _document.Pages.Count - 1)
                    {
                        FlushPersistence();
                        var op = new ReorderPageOperation(page.PageId, pageIndex, pageIndex + 1);
                        op.Apply(_store, _document.Id);
                        _undoRedo.Record(op);
                        _activePageIndex = pageIndex + 1;
                        ReloadPagesFromStore();
                        UpdateUndoRedoButtons();
                        UpdateHeaderAndFooterIndicators();
                    }
                    break;

                case BinderTabButton.Menu:
                    ShowBinderTabMenu(pageIndex, screenX, screenY);
                    break;
            }
        });
    }

    private void ShowBinderTabMenu(int pageIndex, double screenX, double screenY)
    {
        if (pageIndex < 0 || pageIndex >= _document.Pages.Count) return;
        var page = _document.Pages[pageIndex];
        var allTemplates = Enum.GetValues<PaperTemplate>();

        var flyout = new MenuFlyout();
        if (ThemeHelper.GetStyle("UnifiedMenuFlyoutPresenterStyle") is { } style)
        {
            flyout.MenuFlyoutPresenterStyle = style;
        }

        // 1. Add Page Below (choose style)
        var addBelowSub = new MenuFlyoutSubItem
        {
            Text = "Add Page Below (choose style)",
            Icon = new FontIcon { Glyph = "\uE710" }
        };
        foreach (var tpl in allTemplates)
        {
            var capturedTpl = tpl;
            var item = new MenuFlyoutItem { Text = capturedTpl.GetDisplayName() };
            item.Click += (_, _) => AddPageAt(pageIndex + 1, sourcePageIndex: pageIndex, templateOverride: capturedTpl);
            addBelowSub.Items.Add(item);
        }
        flyout.Items.Add(addBelowSub);

        // 2. Change This Page's Style
        var changeThisSub = new MenuFlyoutSubItem
        {
            Text = "Change This Page's Style",
            Icon = new FontIcon { Glyph = "\uE8A5" }
        };
        foreach (var tpl in allTemplates)
        {
            var capturedTpl = tpl;
            var item = new ToggleMenuFlyoutItem
            {
                Text = capturedTpl.GetDisplayName(),
                IsChecked = page.Template == capturedTpl
            };
            item.Click += (_, _) => ApplySinglePageTemplate(pageIndex, capturedTpl);
            changeThisSub.Items.Add(item);
        }
        flyout.Items.Add(changeThisSub);

        // 3. Apply Style to All Pages
        var applyAllSub = new MenuFlyoutSubItem
        {
            Text = "Apply Style to All Pages",
            Icon = new FontIcon { Glyph = "\uE8F1" }
        };
        foreach (var tpl in allTemplates)
        {
            var capturedTpl = tpl;
            var item = new MenuFlyoutItem { Text = capturedTpl.GetDisplayName() };
            item.Click += (_, _) => ApplyTemplateToAllPages(capturedTpl);
            applyAllSub.Items.Add(item);
        }
        flyout.Items.Add(applyAllSub);

        flyout.Items.Add(new MenuFlyoutSeparator());

        // 4. Duplicate Page
        var dupItem = new MenuFlyoutItem
        {
            Text = "Duplicate Page",
            Icon = new FontIcon { Glyph = "\uE8C8" }
        };
        dupItem.Click += (_, _) => DuplicatePageAt(pageIndex);
        flyout.Items.Add(dupItem);

        // 5. Rotate 90°
        var rotItem = new MenuFlyoutItem
        {
            Text = "Rotate 90°",
            Icon = new FontIcon { Glyph = "\uE7AD" }
        };
        rotItem.Click += (_, _) => RotatePageAt(pageIndex);
        flyout.Items.Add(rotItem);

        // 6. Bookmark Page
        var bmItem = new ToggleMenuFlyoutItem
        {
            Text = "Bookmark Page",
            IsChecked = page.IsBookmarked
        };
        bmItem.Click += (_, _) => ToggleBookmarkPageAt(pageIndex);
        flyout.Items.Add(bmItem);

        // 7. Delete Page
        var delItem = new MenuFlyoutItem
        {
            Text = "Delete Page",
            Icon = new FontIcon { Glyph = "\uE74D" },
            Foreground = ThemeHelper.GetBrush(this, "AppDangerBrush"),
            IsEnabled = _document.Pages.Count > 1
        };
        delItem.Click += (_, _) => DeletePageAt(pageIndex);
        flyout.Items.Add(delItem);

        double clampedX = Math.Clamp(screenX, 8, Math.Max(8, MainCanvasPanel.ActualWidth - 16));
        double clampedY = Math.Clamp(screenY, 8, Math.Max(8, MainCanvasPanel.ActualHeight - 16));
        flyout.ShowAt(MainCanvasPanel, new FlyoutShowOptions
        {
            Position = new Windows.Foundation.Point(clampedX, clampedY),
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft
        });
    }

    private void ApplySinglePageTemplate(int pageIndex, PaperTemplate newTemplate)
    {
        if (TglReadOnly.IsChecked == true || pageIndex < 0 || pageIndex >= _document.Pages.Count) return;
        var page = _document.Pages[pageIndex];
        if (page.Template == newTemplate) return;

        FlushPersistence();
        var op = ChangePageTemplatesOperation.ForSinglePage(page.PageId, page.Template, newTemplate);
        op.Apply(_store, _document.Id);
        RecordPageUndoOperation(op, page.PageId);
        ReloadPagesFromStore();
        UpdateUndoRedoButtons();
    }

    private void ApplySinglePagePaperColor(int pageIndex, PaperColor newColor)
    {
        if (TglReadOnly.IsChecked == true || pageIndex < 0 || pageIndex >= _document.Pages.Count) return;
        var page = _document.Pages[pageIndex];
        if (page.PaperColor == newColor) return;

        FlushPersistence();
        var op = ChangePagePaperColorsOperation.ForSinglePage(page.PageId, page.PaperColor, newColor);
        op.Apply(_store, _document.Id);
        RecordPageUndoOperation(op, page.PageId);
        ReloadPagesFromStore();
        UpdateUndoRedoButtons();
    }

    private void ApplyPaperColorToAllPages(PaperColor newColor)
    {
        if (TglReadOnly.IsChecked == true) return;
        FlushPersistence();

        var beforeMap = new Dictionary<Guid, PaperColor>(_document.Pages.Count);
        bool anyChange = _document.PaperColor != newColor;
        foreach (var p in _document.Pages)
        {
            beforeMap[p.PageId] = p.PaperColor;
            if (p.PaperColor != newColor) anyChange = true;
        }
        if (!anyChange) return;

        var op = ChangePagePaperColorsOperation.ForAllPages(beforeMap, _document.PaperColor, newColor);
        op.Apply(_store, _document.Id);
        _undoRedo.Record(op);
        ReloadPagesFromStore();
        UpdateUndoRedoButtons();
    }

    private void SyncActivePagePaperControls(int pageIndex)
    {
        if (CmbPageTemplate == null || CmbPaperColor == null) return;
        var allTemplates = Enum.GetValues<PaperTemplate>();
        var allColors = Enum.GetValues<PaperColor>();

        PaperTemplate targetTemplate = _document.PaperTemplate;
        PaperColor targetColor = _document.PaperColor;
        if (_document.CanvasMode == CanvasMode.InfiniteCanvas &&
            pageIndex >= 0 && pageIndex < _document.Pages.Count)
        {
            targetTemplate = _document.Pages[pageIndex].Template;
            targetColor = _document.Pages[pageIndex].PaperColor;
        }

        int tplIdx = Math.Max(0, Array.IndexOf(allTemplates, targetTemplate));
        int colIdx = Math.Max(0, Array.IndexOf(allColors, targetColor));

        _suppressTemplateEvent = true;
        if (CmbPageTemplate.SelectedIndex != tplIdx)
            CmbPageTemplate.SelectedIndex = tplIdx;
        if (CmbPaperColor.SelectedIndex != colIdx)
            CmbPaperColor.SelectedIndex = colIdx;
        _suppressTemplateEvent = false;
    }

    private void HandlePageCameraChanged(Guid pageId, double worldX, double worldY, float zoom)
    {
        if (_disposed) return;
        EnqueuePersist(() => _store.SavePageCamera(pageId, worldX, worldY, zoom));
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            var page = _document.Pages.FirstOrDefault(p => p.PageId == pageId);
            if (page != null)
            {
                page.CameraWorldX = worldX;
                page.CameraWorldY = worldY;
                page.CameraZoom = zoom;
            }
        });
    }

    private void PersistCurrentInfiniteCamera(bool synchronous)
    {
        if (!_started || _document.CanvasMode != CanvasMode.InfiniteCanvas || _document.Pages.Count == 0)
            return;
        var vp = _renderThread.LatestViewport;
        if (vp.CanvasMode != CanvasMode.InfiniteCanvas || vp.Zoom <= 0.01)
            return;
        int idx = Math.Clamp(vp.ActivePageIndex, 0, _document.Pages.Count - 1);
        var page = _document.Pages[idx];
        page.CameraWorldX = vp.WorldX;
        page.CameraWorldY = vp.WorldY;
        page.CameraZoom = (float)vp.Zoom;

        if (synchronous)
        {
            try { _store.SavePageCamera(page.PageId, vp.WorldX, vp.WorldY, (float)vp.Zoom); } catch { }
        }
        else
        {
            EnqueuePersist(() => _store.SavePageCamera(page.PageId, vp.WorldX, vp.WorldY, (float)vp.Zoom));
        }
    }

    private void ApplyTemplateToAllPages(PaperTemplate newTemplate)
    {
        if (TglReadOnly.IsChecked == true) return;
        FlushPersistence();

        var beforeMap = new Dictionary<Guid, PaperTemplate>(_document.Pages.Count);
        bool anyChange = _document.PaperTemplate != newTemplate;
        foreach (var p in _document.Pages)
        {
            beforeMap[p.PageId] = p.Template;
            if (p.Template != newTemplate) anyChange = true;
        }
        if (!anyChange) return;

        var op = ChangePageTemplatesOperation.ForAllPages(beforeMap, _document.PaperTemplate, newTemplate);
        op.Apply(_store, _document.Id);
        _undoRedo.Record(op);
        ReloadPagesFromStore();
        UpdateUndoRedoButtons();
    }

    private void DuplicatePageAt(int pageIndex)
    {
        if (TglReadOnly.IsChecked == true || pageIndex < 0 || pageIndex >= _document.Pages.Count) return;
        FlushPersistence();
        var target = _document.Pages[pageIndex];
        var dup = _store.DuplicatePage(_document.Id, target.PageId);
        _activePageIndex = dup.PageIndex;
        ReloadPagesFromStore(preserveActivePageById: false);
        _renderThread.Commands.TryWrite(new NavigateToPageCmd(_activePageIndex));
        UpdateHeaderAndFooterIndicators();
        UpdateUndoRedoButtons();
    }

    private void RotatePageAt(int pageIndex)
    {
        if (TglReadOnly.IsChecked == true || pageIndex < 0 || pageIndex >= _document.Pages.Count) return;
        FlushPersistence();
        var target = _document.Pages[pageIndex];
        var op = new RotatePageOperation(target.PageId, 90);
        op.Apply(_store, _document.Id);
        RecordPageUndoOperation(op, target.PageId);
        ReloadPagesFromStore();
        UpdateUndoRedoButtons();
    }

    private void ToggleBookmarkPageAt(int pageIndex)
    {
        if (pageIndex < 0 || pageIndex >= _document.Pages.Count) return;
        var target = _document.Pages[pageIndex];
        target.IsBookmarked = !target.IsBookmarked;
        _store.SetPageBookmarked(target.PageId, target.IsBookmarked);
        UpdateHeaderAndFooterIndicators();
        RebuildSidebar();
    }

    private void DeletePageAt(int pageIndex)
    {
        if (TglReadOnly.IsChecked == true || _document.Pages.Count <= 1 || pageIndex < 0 || pageIndex >= _document.Pages.Count) return;
        FlushPersistence();
        var target = _document.Pages[pageIndex];
        var op = new DeletePageOperation(target.PageId, target.PageIndex);
        op.Apply(_store, _document.Id);
        if (_document.CanvasMode == CanvasMode.InfiniteCanvas)
            _infinitePageUndoRedo.Remove(target.PageId);
        else
            _undoRedo.Record(op);
        ReloadPagesFromStore();
        UpdateUndoRedoButtons();
        UpdateHeaderAndFooterIndicators();
    }

    private void OnVerticalScrollBarValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressScrollBarEvent || _disposed) return;
        long gen = ++_pendingScrollGen;
        _renderThread.Commands.TryWrite(new SetCameraWorldPosCmd(null, e.NewValue, gen));
    }

    private void OnHorizontalScrollBarValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressScrollBarEvent || _disposed) return;
        long gen = ++_pendingScrollGen;
        _renderThread.Commands.TryWrite(new SetCameraWorldPosCmd(e.NewValue, null, gen));
    }

    private void OnToggleExpandToolsClick(object sender, RoutedEventArgs e)
    {
        bool expanded = TglExpandTools.IsChecked == true;
        SecondaryToolShelf.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        ExpandToolsChevron.Glyph = expanded ? "\uE70E" : "\uE70D";
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (_disposed) return;
        double scale = sender.RasterizationScale;
        if (Math.Abs(scale - _lastRasterizationScale) < 1e-4) return;
        _lastRasterizationScale = scale;
        float dpi = (float)(96.0 * scale);

        if (MainCanvasPanel.ActualWidth > 0 && MainCanvasPanel.ActualHeight > 0)
        {
            _renderThread.Commands.TryWrite(new ResizeCmd(
                (float)MainCanvasPanel.ActualWidth,
                (float)MainCanvasPanel.ActualHeight,
                dpi,
                Interlocked.Increment(ref _mainResizeGen),
                IsZoomWindow: false));
        }

        if (ZoomCanvasPanel.ActualWidth > 0 && ZoomCanvasPanel.ActualHeight > 0)
        {
            _renderThread.Commands.TryWrite(new ResizeCmd(
                (float)ZoomCanvasPanel.ActualWidth,
                (float)ZoomCanvasPanel.ActualHeight,
                dpi,
                Interlocked.Increment(ref _zoomResizeGen),
                IsZoomWindow: true));
        }
    }

    private void OnMainCanvasSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 0 || e.NewSize.Height <= 0) return;
        float dpi = (float)(96.0 * (MainCanvasPanel.XamlRoot?.RasterizationScale ?? 1.0));
        _renderThread.Commands.TryWrite(new ResizeCmd(
            (float)e.NewSize.Width,
            (float)e.NewSize.Height,
            dpi,
            Interlocked.Increment(ref _mainResizeGen),
            IsZoomWindow: false));
    }

    private void OnZoomCanvasSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 0 || e.NewSize.Height <= 0) return;
        float dpi = (float)(96.0 * (ZoomCanvasPanel.XamlRoot?.RasterizationScale ?? 1.0));
        _renderThread.Commands.TryWrite(new ResizeCmd(
            (float)e.NewSize.Width,
            (float)e.NewSize.Height,
            dpi,
            Interlocked.Increment(ref _zoomResizeGen),
            IsZoomWindow: true));
    }

    private void AttachInputAdapter(bool useIndependent)
    {
        _inputAdapter?.Dispose();
        _inputAdapter = null;

        if (useIndependent)
        {
            var indep = new IndependentInputAdapter(MainCanvasPanel, _renderThread.Inputs, () => _isSpaceHeld);
            _inputAdapter = indep;
            indep.InitializationCompleted += succeeded =>
            {
                if (succeeded || _disposed) return;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_disposed || !ReferenceEquals(_inputAdapter, indep)) return;
                    indep.Dispose();
                    var fallback = new UiThreadInputAdapter(MainCanvasPanel, _renderThread.Inputs, () => _isSpaceHeld);
                    fallback.Start();
                    _inputAdapter = fallback;
                });
            };
            indep.Start();
            return;
        }

        var uiFallback = new UiThreadInputAdapter(MainCanvasPanel, _renderThread.Inputs, () => _isSpaceHeld);
        uiFallback.Start();
        _inputAdapter = uiFallback;
    }

    private void UpdateHudText()
    {
        if (_disposed || TelemetryHud.Visibility != Visibility.Visible) return;
        var t = _renderThread.LatestTelemetry;
        TelemetryText.Text =
            $"Tool: {t.ActiveToolLabel} | Mode: {t.CanvasMode} | Input: {_inputAdapter?.Name ?? "None"} ({t.InputHz:F0} Hz)\n" +
            $"Frame ms p50={t.FrameP50Ms:F2}  p95={t.FrameP95Ms:F2}  p99={t.FrameP99Ms:F2} | Erase={t.LastEraseMs:F3} ms | DirtyTiles={t.LastDirtyTiles}\n" +
            $"Strokes={t.ActiveStrokeCount} | Tiles={t.ResidentTileCount} | VRAM={t.ResidentVramMb:F1} MB | Pages={_document.Pages.Count} | Frames={t.FramesRendered}";
    }

    // -------------------------------------------------------------------------
    // Toolbar Actions
    // -------------------------------------------------------------------------

    private void OnUndoClick(object sender, RoutedEventArgs e) => PerformUndo();
    private void OnRedoClick(object sender, RoutedEventArgs e) => PerformRedo();

    private void SelectPenTool(StrokeTool tool, string label)
    {
        _selectedPenTool = tool;
        _isHighlighterActive = false;
        _activeInteractionMode = ActiveInteractionMode.Ink;
        ToolTipService.SetToolTip(BtnPen, $"{label} Pen (Hold ~450ms to snap shapes)");
        _renderThread.Commands.TryWrite(new SetToolCmd(tool, IsEraser: false));
        PushActivePenStyle();
        SyncPresetVisuals();
        UpdatePenButtonIcon();
        UpdateActiveToolHighlight();
    }

    private void UpdatePenButtonIcon()
    {
        if (PenBtnIcon == null) return;
        PenBtnIcon.Glyph = _selectedPenTool switch
        {
            StrokeTool.BallPen => "\uE7AC",
            StrokeTool.BrushPen => "\uED63",
            StrokeTool.Pencil => "\uE70F",
            _ => "\uEE56"
        };
    }

    private void OnToolPenClick(SplitButton sender, SplitButtonClickEventArgs args)
    {
        string label = _selectedPenTool switch
        {
            StrokeTool.BallPen => "Ball",
            StrokeTool.BrushPen => "Brush",
            StrokeTool.Pencil => "Pencil",
            _ => "Fountain"
        };
        SelectPenTool(_selectedPenTool, label);
    }

    private void OnSelectFountainPenClick(object sender, RoutedEventArgs e) => SelectPenTool(StrokeTool.FountainPen, "Fountain");
    private void OnSelectBallPenClick(object sender, RoutedEventArgs e) => SelectPenTool(StrokeTool.BallPen, "Ball");
    private void OnSelectBrushPenClick(object sender, RoutedEventArgs e) => SelectPenTool(StrokeTool.BrushPen, "Brush");
    private void OnSelectPencilClick(object sender, RoutedEventArgs e) => SelectPenTool(StrokeTool.Pencil, "Pencil");

    private void OnToolHighlighterClick(SplitButton sender, SplitButtonClickEventArgs args)
    {
        _isHighlighterActive = true;
        _activeInteractionMode = ActiveInteractionMode.Ink;
        _renderThread.Commands.TryWrite(new SetToolCmd(StrokeTool.Highlighter, IsEraser: false));
        PushActivePenStyle();
        SyncPresetVisuals();
        UpdateActiveToolHighlight();
    }

    private void OnHighlighterSnapToggled(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new SetHighlighterSnapCmd(TglHighlighterSnap.IsOn));

    private void ActivateEraserMode(EraserMode mode, bool hideFlyout = false)
    {
        _selectedEraserMode = mode;
        _activeInteractionMode = ActiveInteractionMode.Eraser;
        _renderThread.Commands.TryWrite(new SetEraserModeCmd(mode));
        if (hideFlyout) BtnStrokeEraser.Flyout?.Hide();
        UpdateEraserButtonIcon();
        UpdateActiveToolHighlight();
    }

    private void UpdateEraserButtonIcon()
    {
        if (EraserBtnIcon != null)
        {
            EraserBtnIcon.Glyph = _selectedEraserMode switch
            {
                EraserMode.Precision => "\uED60",
                EraserMode.Standard => "\uED61",
                _ => "\uE75C"
            };
        }

        if (BtnModeStrokeEraser == null) return;
        var accentSoftBg = ThemeHelper.GetBrush(this, "AppAccentSoftBgBrush");
        var accentText = ThemeHelper.GetBrush(this, "AppAccentTextBrush");
        var transparent = ThemeHelper.GetClearBrush(this, "AppAccentSoftBgBrush");
        var defaultFg = ThemeHelper.GetBrush(this, "AppTextPrimaryBrush");

        void Style(Button btn, EraserMode mode)
        {
            bool active = _selectedEraserMode == mode;
            btn.Background = active ? accentSoftBg : transparent;
            btn.Foreground = active ? accentText : defaultFg;
        }

        Style(BtnModeStrokeEraser, EraserMode.Stroke);
        Style(BtnPrecisionEraser, EraserMode.Precision);
        Style(BtnModeStandardEraser, EraserMode.Standard);
    }

    private void OnToolStrokeEraserSplitClick(SplitButton sender, SplitButtonClickEventArgs args) =>
        ActivateEraserMode(_selectedEraserMode);

    private void OnToolStrokeEraserClick(object sender, RoutedEventArgs e) =>
        ActivateEraserMode(EraserMode.Stroke, hideFlyout: true);

    private void OnToolPrecisionEraserClick(object sender, RoutedEventArgs e) =>
        ActivateEraserMode(EraserMode.Precision, hideFlyout: true);

    private void OnToolStandardEraserClick(object sender, RoutedEventArgs e) =>
        ActivateEraserMode(EraserMode.Standard, hideFlyout: true);

    private void OnToggleHighlighterOnlyClick(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new SetHighlighterOnlyCmd(TglHighlighterOnly.IsChecked == true));

    private void OnAutoDeselectEraserToggled(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new SetAutoDeselectEraserCmd(TglAutoDeselectEraser.IsOn));

    private void OnClearPageClick(object sender, RoutedEventArgs e)
    {
        if (TglReadOnly.IsChecked == true) return;
        _renderThread.Commands.TryWrite(new ClearPageCmd(_activePageIndex));
    }

    private void SelectDirectShape(DirectShapeTool shape, bool hideFlyout)
    {
        _selectedDirectShape = shape;
        _isHighlighterActive = false;
        _activeInteractionMode = ActiveInteractionMode.Shapes;
        _renderThread.Commands.TryWrite(new SetDirectShapeToolCmd(shape));
        _renderThread.Commands.TryWrite(new SetInteractionModeCmd(ActiveInteractionMode.Shapes));
        if (hideFlyout) BtnShapes.Flyout?.Hide();
        UpdateShapesButtonIcon();
        UpdateShapeFlyoutHighlights();
        UpdateActiveToolHighlight();
    }

    private void UpdateShapesButtonIcon()
    {
        if (ShapesBtnIcon == null) return;
        string pathData = _selectedDirectShape switch
        {
            DirectShapeTool.Line => "M 1.5,11.4 L 11.4,1.5 L 12.5,2.6 L 2.6,12.5 Z",
            DirectShapeTool.Rectangle => "F0 M 1.5,2.5 L 12.5,2.5 L 12.5,11.5 L 1.5,11.5 Z M 2.9,3.9 L 11.1,3.9 L 11.1,10.1 L 2.9,10.1 Z",
            DirectShapeTool.Circle => "F0 M 7,1.5 A 5.5,5.5 0 1 1 7,12.5 A 5.5,5.5 0 1 1 7,1.5 Z M 7,2.9 A 4.1,4.1 0 1 1 7,11.1 A 4.1,4.1 0 1 1 7,2.9 Z",
            DirectShapeTool.Triangle => "F0 M 7,1.5 L 12.5,12 L 1.5,12 Z M 7,4.3 L 3.8,10.6 L 10.2,10.6 Z",
            _ => "F0 M 1,7.2 L 6.8,7.2 L 6.8,13 L 1,13 Z M 2.2,8.4 L 5.6,8.4 L 5.6,11.8 L 2.2,11.8 Z M 10,1 A 3,3 0 1 1 10,7 A 3,3 0 1 1 10,1 Z M 10,2.2 A 1.8,1.8 0 1 1 10,5.8 A 1.8,1.8 0 1 1 10,2.2 Z"
        };
        ShapesBtnIcon.Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), pathData);
    }

    private void OnToolShapesClick(SplitButton sender, SplitButtonClickEventArgs args) =>
        SelectDirectShape(_selectedDirectShape, hideFlyout: false);

    private void OnSelectShapeAutoSnapClick(object sender, RoutedEventArgs e) =>
        SelectDirectShape(DirectShapeTool.AutoSnap, hideFlyout: true);

    private void OnSelectShapeLineClick(object sender, RoutedEventArgs e) =>
        SelectDirectShape(DirectShapeTool.Line, hideFlyout: true);

    private void OnSelectShapeRectClick(object sender, RoutedEventArgs e) =>
        SelectDirectShape(DirectShapeTool.Rectangle, hideFlyout: true);

    private void OnSelectShapeCircleClick(object sender, RoutedEventArgs e) =>
        SelectDirectShape(DirectShapeTool.Circle, hideFlyout: true);

    private void OnSelectShapeTriangleClick(object sender, RoutedEventArgs e) =>
        SelectDirectShape(DirectShapeTool.Triangle, hideFlyout: true);

    private void OnShapesFlyoutOpening(object sender, object e)
    {
        if (ShapesFlyout.Content == null || _shapesFlyoutTheme != ActualTheme)
        {
            var panel = new StackPanel { Spacing = 8, Width = 228 };
            panel.Children.Add(new TextBlock
            {
                Text = "Shape Mode",
                FontWeight = FontWeights.SemiBold,
                FontSize = 13,
                Foreground = ThemeHelper.GetBrush(this, "AppTextPrimaryBrush")
            });

            Button MakeShapeBtn(string label, string pathData, RoutedEventHandler click)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                row.Children.Add(new PathIcon
                {
                    Width = 14,
                    Height = 14,
                    Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), pathData)
                });
                row.Children.Add(new TextBlock { Text = label });
                var btn = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    CornerRadius = new CornerRadius(8),
                    Content = row
                };
                btn.Click += click;
                return btn;
            }

            _btnShapeAutoSnap = MakeShapeBtn("Auto-Snap (Freehand)",
                "F0 M 1,7.2 L 6.8,7.2 L 6.8,13 L 1,13 Z M 2.2,8.4 L 5.6,8.4 L 5.6,11.8 L 2.2,11.8 Z M 10,1 A 3,3 0 1 1 10,7 A 3,3 0 1 1 10,1 Z M 10,2.2 A 1.8,1.8 0 1 1 10,5.8 A 1.8,1.8 0 1 1 10,2.2 Z",
                OnSelectShapeAutoSnapClick);
            _btnShapeLine = MakeShapeBtn("Line",
                "M 1.5,11.4 L 11.4,1.5 L 12.5,2.6 L 2.6,12.5 Z",
                OnSelectShapeLineClick);
            _btnShapeRect = MakeShapeBtn("Rectangle / Square",
                "F0 M 1.5,2.5 L 12.5,2.5 L 12.5,11.5 L 1.5,11.5 Z M 2.9,3.9 L 11.1,3.9 L 11.1,10.1 L 2.9,10.1 Z",
                OnSelectShapeRectClick);
            _btnShapeCircle = MakeShapeBtn("Circle / Ellipse",
                "F0 M 7,1.5 A 5.5,5.5 0 1 1 7,12.5 A 5.5,5.5 0 1 1 7,1.5 Z M 7,2.9 A 4.1,4.1 0 1 1 7,11.1 A 4.1,4.1 0 1 1 7,2.9 Z",
                OnSelectShapeCircleClick);
            _btnShapeTriangle = MakeShapeBtn("Triangle",
                "F0 M 7,1.5 L 12.5,12 L 1.5,12 Z M 7,4.3 L 3.8,10.6 L 10.2,10.6 Z",
                OnSelectShapeTriangleClick);

            panel.Children.Add(_btnShapeAutoSnap);
            panel.Children.Add(_btnShapeLine);
            panel.Children.Add(_btnShapeRect);
            panel.Children.Add(_btnShapeCircle);
            panel.Children.Add(_btnShapeTriangle);
            panel.Children.Add(new Border
            {
                Height = 1,
                Background = ThemeHelper.GetBrush(this, "AppBorderHairlineBrush"),
                Margin = new Thickness(0, 4, 0, 4)
            });

            var fillHeader = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            fillHeader.Children.Add(new FontIcon { Glyph = "\uE790", FontSize = 12, Foreground = ThemeHelper.GetBrush(this, "AppTextSecondaryBrush") });
            fillHeader.Children.Add(new TextBlock { Text = "Fill Closed Shapes", FontSize = 13 });
            _tglShapeFill = new ToggleSwitch
            {
                Header = fillHeader,
                IsOn = _shapeFillEnabled,
                OnContent = $"{_shapeFillOpacityPct}% Fill On",
                OffContent = "Outline Only"
            };
            _tglShapeFill.Toggled += OnShapeFillToggled;
            panel.Children.Add(_tglShapeFill);

            var opacityStack = new StackPanel { Spacing = 2, Margin = new Thickness(0, 2, 0, 0) };
            var opacityHeader = new Grid();
            var opacityLabel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            opacityLabel.Children.Add(new FontIcon { Glyph = "\uE793", FontSize = 12, Foreground = ThemeHelper.GetBrush(this, "AppTextSecondaryBrush") });
            opacityLabel.Children.Add(new TextBlock { Text = "Fill Opacity", FontSize = 12, Foreground = ThemeHelper.GetBrush(this, "AppTextSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
            _txtShapeFillOpacity = new TextBlock
            {
                Text = $"{_shapeFillOpacityPct}%",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = ThemeHelper.GetBrush(this, "AppAccentTextBrush"),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            opacityHeader.Children.Add(opacityLabel);
            opacityHeader.Children.Add(_txtShapeFillOpacity);
            opacityStack.Children.Add(opacityHeader);

            _sldShapeFillOpacity = new Slider
            {
                Minimum = 5,
                Maximum = 100,
                Value = _shapeFillOpacityPct,
                StepFrequency = 5
            };
            AutomationProperties.SetAutomationId(_sldShapeFillOpacity, "SldShapeFillOpacity");
            _sldShapeFillOpacity.ValueChanged += OnShapeFillOpacityChanged;
            opacityStack.Children.Add(_sldShapeFillOpacity);
            panel.Children.Add(opacityStack);

            ShapesFlyout.Content = panel;
            _shapesFlyoutTheme = ActualTheme;
        }

        UpdateShapeFlyoutHighlights();
    }

    private void OnShapeFillToggled(object sender, RoutedEventArgs e)
    {
        if (_tglShapeFill == null) return;
        _shapeFillEnabled = _tglShapeFill.IsOn;
        _renderThread.Commands.TryWrite(new SetShapeFillCmd(_shapeFillEnabled));
        SelectDirectShape(_selectedDirectShape, hideFlyout: false);
    }

    private void OnShapeFillOpacityChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        int pct = (int)Math.Round(e.NewValue);
        _shapeFillOpacityPct = pct;
        if (_txtShapeFillOpacity != null)
        {
            _txtShapeFillOpacity.Text = $"{pct}%";
        }
        if (_tglShapeFill != null)
        {
            _tglShapeFill.OnContent = $"{pct}% Fill On";
        }
        _renderThread?.Commands.TryWrite(new SetShapeFillOpacityCmd((float)(pct / 100.0)));
    }

    private void UpdateShapeFlyoutHighlights()
    {
        if (_btnShapeAutoSnap == null) return;

        var accentSoftBg = ThemeHelper.GetBrush(this, "AppAccentSoftBgBrush");
        var accentText = ThemeHelper.GetBrush(this, "AppAccentTextBrush");
        var transparent = ThemeHelper.GetClearBrush(this, "AppAccentSoftBgBrush");
        var defaultFg = ThemeHelper.GetBrush(this, "AppTextPrimaryBrush");

        void Style(Button? btn, DirectShapeTool shape)
        {
            if (btn == null) return;
            bool active = _selectedDirectShape == shape;
            btn.Background = active ? accentSoftBg : transparent;
            btn.Foreground = active ? accentText : defaultFg;
        }

        Style(_btnShapeAutoSnap, DirectShapeTool.AutoSnap);
        Style(_btnShapeLine, DirectShapeTool.Line);
        Style(_btnShapeRect, DirectShapeTool.Rectangle);
        Style(_btnShapeCircle, DirectShapeTool.Circle);
        Style(_btnShapeTriangle, DirectShapeTool.Triangle);
    }

    private void OnToolLassoClick(SplitButton sender, SplitButtonClickEventArgs args)
    {
        _activeInteractionMode = ActiveInteractionMode.Lasso;
        _renderThread.Commands.TryWrite(new SetInteractionModeCmd(ActiveInteractionMode.Lasso));
        UpdateActiveToolHighlight();
    }

    private void OnToolSelectMoveClick(object sender, RoutedEventArgs e)
    {
        _activeInteractionMode = ActiveInteractionMode.SelectMove;
        _renderThread.Commands.TryWrite(new SetInteractionModeCmd(ActiveInteractionMode.SelectMove));
        UpdateActiveToolHighlight();
    }

    private void OnFullScreenClick(object sender, RoutedEventArgs e) =>
        FullScreenRequested?.Invoke();

    private void OnExitFullScreenClick(object sender, RoutedEventArgs e) =>
        FullScreenRequested?.Invoke();

    private void UpdateActiveToolHighlight()
    {
        var accentBg = ThemeHelper.GetBrush(this, "AppAccentBrush");
        var whiteFg = new SolidColorBrush(Colors.White);
        var transparent = ThemeHelper.GetClearBrush(this, "AppAccentBrush");
        var defaultFg = ThemeHelper.GetBrush(this, "AppTextPrimaryBrush");

        void ApplyToolStyle(Control control, bool isActive)
        {
            control.Background = isActive ? accentBg : transparent;
            control.BorderBrush = transparent;
            control.BorderThickness = new Thickness(0);
            control.Foreground = isActive ? whiteFg : defaultFg;
        }

        ApplyToolStyle(BtnPen, _activeInteractionMode == ActiveInteractionMode.Ink && !_isHighlighterActive);
        ApplyToolStyle(BtnHighlighter, _activeInteractionMode == ActiveInteractionMode.Ink && _isHighlighterActive);
        ApplyToolStyle(BtnStrokeEraser, _activeInteractionMode == ActiveInteractionMode.Eraser);
        ApplyToolStyle(BtnLasso, _activeInteractionMode == ActiveInteractionMode.Lasso);
        ApplyToolStyle(BtnSelectMove, _activeInteractionMode == ActiveInteractionMode.SelectMove);
        ApplyToolStyle(BtnShapes, _activeInteractionMode == ActiveInteractionMode.Shapes);
        ApplyToolStyle(BtnTextBox, _activeInteractionMode == ActiveInteractionMode.TextBox);
        ApplyToolStyle(BtnTape, _activeInteractionMode == ActiveInteractionMode.Tape);
        ApplyToolStyle(BtnLaser, _activeInteractionMode == ActiveInteractionMode.Laser);

        bool isSecondaryToolActive = _activeInteractionMode is
            ActiveInteractionMode.Shapes or
            ActiveInteractionMode.TextBox or
            ActiveInteractionMode.Tape or
            ActiveInteractionMode.Laser;
        ApplyToolStyle(TglExpandTools, isSecondaryToolActive);
    }

    private void OnZoomPercentPillClick(SplitButton sender, SplitButtonClickEventArgs args) =>
        _renderThread.Commands.TryWrite(new SetCameraZoomCmd(1.0));

    private void OnResetZoom100Click(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new SetCameraZoomCmd(1.0));

    private void OnFitWidthClick(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new SetCameraZoomCmd(1.0, FitToWidth: true));

    private void OnZoomInClick(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new ZoomByFactorCmd(1.25));

    private void OnZoomOutClick(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new ZoomByFactorCmd(1.0 / 1.25));

    private void OnAddPageSplitClick(SplitButton sender, SplitButtonClickEventArgs args) =>
        AddPageAt(_document.Pages.Count);

    private void OnWorkspaceSettingsClick(object sender, RoutedEventArgs e) =>
        SettingsRequested?.Invoke();

    private void OnSplitViewClick(object sender, RoutedEventArgs e) =>
        SplitViewRequested?.Invoke();

    private void OnToggleRulerClick(object sender, RoutedEventArgs e)
    {
        if (TglReadOnly.IsChecked == true)
        {
            TglRuler.IsChecked = false;
            return;
        }
        _renderThread.Commands.TryWrite(new SetRulerVisibleCmd(TglRuler.IsChecked == true));
    }

    // -------------------------------------------------------------------------
    // Phase 3: Favorite Pen Slots (1-Tap Presets)
    // -------------------------------------------------------------------------

    private void RebuildFavoritePenChips()
    {
        _settings.NormalizeFavoritePenSlots();
        var slots = _settings.FavoritePenSlots;

        if (slots.Count > 0)
        {
            var s0 = slots[0];
            FavDot0.Fill = new SolidColorBrush(ArgbToOpaqueColor(s0.ColorArgb));
            FavLabel0.Text = GetToolAbbrev(s0.Tool);
            ToolTipService.SetToolTip(BtnFavoritePenSlot0, $"{s0.Name} (right-click to replace/remove)");
            BtnFavoritePenSlot0.ContextFlyout = BuildFavoriteSlotContextMenu(0);
        }

        FavoritePenExtraSlotsHost.Children.Clear();
        for (int i = 1; i < slots.Count; i++)
        {
            int slotIndex = i;
            var slot = slots[i];
            var dot = new Microsoft.UI.Xaml.Shapes.Ellipse
            {
                Width = 10,
                Height = 10,
                Fill = new SolidColorBrush(ArgbToOpaqueColor(slot.ColorArgb)),
                Stroke = ThemeHelper.GetBrush(this, "AppBorderStrongBrush"),
                StrokeThickness = 1
            };
            var lbl = new TextBlock
            {
                Text = GetToolAbbrev(slot.Tool),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = ThemeHelper.GetBrush(this, "AppTextPrimaryBrush")
            };
            var content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center
            };
            content.Children.Add(dot);
            content.Children.Add(lbl);

            var btn = new Button
            {
                Height = 28,
                MinWidth = 28,
                Padding = new Thickness(8, 0, 8, 0),
                CornerRadius = new CornerRadius(14),
                Background = ThemeHelper.GetBrush(this, "AppSurfaceSubtleBrush"),
                BorderBrush = ThemeHelper.GetBrush(this, "AppBorderHairlineBrush"),
                BorderThickness = new Thickness(1),
                Content = content,
                ContextFlyout = BuildFavoriteSlotContextMenu(slotIndex)
            };
            AutomationProperties.SetAutomationId(btn, $"FavoritePenSlot{slotIndex}");
            ToolTipService.SetToolTip(btn, $"{slot.Name} (right-click to replace/remove)");
            btn.Click += (_, _) => ApplyFavoritePenSlot(slotIndex);
            FavoritePenExtraSlotsHost.Children.Add(btn);
        }

        BtnPinFavoritePen.IsEnabled = slots.Count < AppSettings.MaxFavoritePenSlots && TglReadOnly.IsChecked != true;
    }

    private MenuFlyout BuildFavoriteSlotContextMenu(int slotIndex)
    {
        var menu = new MenuFlyout { MenuFlyoutPresenterStyle = ThemeHelper.GetStyle("UnifiedMenuFlyoutPresenterStyle") };
        var replaceItem = new MenuFlyoutItem { Text = "Replace with Current Pen" };
        replaceItem.Click += (_, _) =>
        {
            if (slotIndex >= 0 && slotIndex < _settings.FavoritePenSlots.Count)
            {
                _settings.FavoritePenSlots[slotIndex] = CaptureCurrentFavoriteSlot();
                SettingsChanged?.Invoke(_settings.Clone());
                RebuildFavoritePenChips();
            }
        };
        menu.Items.Add(replaceItem);

        var removeItem = new MenuFlyoutItem { Text = "Remove Favorite" };
        removeItem.IsEnabled = _settings.FavoritePenSlots.Count > 1;
        removeItem.Click += (_, _) =>
        {
            if (_settings.FavoritePenSlots.Count > 1 && slotIndex >= 0 && slotIndex < _settings.FavoritePenSlots.Count)
            {
                _settings.FavoritePenSlots.RemoveAt(slotIndex);
                SettingsChanged?.Invoke(_settings.Clone());
                RebuildFavoritePenChips();
            }
        };
        menu.Items.Add(removeItem);
        return menu;
    }

    private FavoritePenSlot CaptureCurrentFavoriteSlot()
    {
        var tool = _isHighlighterActive ? StrokeTool.Highlighter : _selectedPenTool;
        uint color = ActivePreset.ActiveColorArgb;
        float width = ActivePreset.ActiveThickness;
        bool hlSnap = _isHighlighterActive && TglHighlighterSnap.IsOn;
        return new FavoritePenSlot
        {
            Name = $"{tool} {width:F1}",
            Tool = tool,
            ColorArgb = color,
            Width = width,
            HighlighterSnap = hlSnap
        };
    }

    private void OnFavoritePenSlot0Click(object sender, RoutedEventArgs e) => ApplyFavoritePenSlot(0);

    private void ApplyFavoritePenSlot(int slotIndex)
    {
        if (TglReadOnly.IsChecked == true) return;
        if (slotIndex < 0 || slotIndex >= _settings.FavoritePenSlots.Count) return;

        var slot = _settings.FavoritePenSlots[slotIndex];
        if (slot.Tool == StrokeTool.Highlighter)
        {
            _isHighlighterActive = true;
            _highlighterPreset.ColorPresets[_highlighterPreset.SelectedColorIndex] = slot.ColorArgb;
            _highlighterPreset.ThicknessPresets[_highlighterPreset.SelectedThicknessIndex] = slot.Width;
            TglHighlighterSnap.IsOn = slot.HighlighterSnap;
            _renderThread.Commands.TryWrite(new SetHighlighterSnapCmd(slot.HighlighterSnap));
            _renderThread.Commands.TryWrite(new SetToolCmd(StrokeTool.Highlighter, IsEraser: false));
        }
        else
        {
            _isHighlighterActive = false;
            _selectedPenTool = slot.Tool;
            _penPreset.ColorPresets[_penPreset.SelectedColorIndex] = slot.ColorArgb;
            _penPreset.ThicknessPresets[_penPreset.SelectedThicknessIndex] = slot.Width;
            _renderThread.Commands.TryWrite(new SetToolCmd(slot.Tool, IsEraser: false));
        }

        _activeInteractionMode = ActiveInteractionMode.Ink;
        ThicknessSlider.Value = ActivePreset.ActiveThickness;
        PushActivePenStyle();
        SyncPresetVisuals();
        UpdatePenButtonIcon();
        UpdateActiveToolHighlight();
    }

    private void OnPinFavoritePenClick(object sender, RoutedEventArgs e)
    {
        if (TglReadOnly.IsChecked == true) return;
        if (_settings.FavoritePenSlots.Count >= AppSettings.MaxFavoritePenSlots) return;
        _settings.FavoritePenSlots.Add(CaptureCurrentFavoriteSlot());
        SettingsChanged?.Invoke(_settings.Clone());
        RebuildFavoritePenChips();
    }

    private static string GetToolAbbrev(StrokeTool tool) => tool switch
    {
        StrokeTool.FountainPen => "F",
        StrokeTool.BallPen => "B",
        StrokeTool.BrushPen => "Br",
        StrokeTool.Pencil => "P",
        StrokeTool.Highlighter => "H",
        _ => "P"
    };

    // -------------------------------------------------------------------------
    // Phase 3: Elements / Reusable Stickers & Diagrams Tray
    // -------------------------------------------------------------------------

    private async void OnSaveElementClick(object sender, RoutedEventArgs e)
    {
        if (TglReadOnly.IsChecked == true || XamlRoot == null) return;

        var tcs = new TaskCompletionSource<(IReadOnlyList<Stroke> Strokes, IReadOnlyList<CanvasObject> Objects)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _renderThread.Commands.TryWrite(new QueryLassoSelectionCmd(tcs));
        var (strokes, objects) = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        if (strokes.Count == 0 && objects.Count == 0) return;

        var titleBox = new TextBox { Header = "Element Name", Text = $"Element {DateTime.Now:HH:mm}" };
        var collectionBox = new TextBox { Header = "Collection", Text = "General" };
        var panel = new StackPanel { Spacing = 12, MinWidth = 280 };
        panel.Children.Add(titleBox);
        panel.Children.Add(collectionBox);

        var dlg = new ContentDialog
        {
            Title = "Save to Elements Tray",
            Content = panel,
            PrimaryButtonText = "Save Element",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary
        };
        ThemeHelper.StyleDialog(dlg, this);

        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            string title = string.IsNullOrWhiteSpace(titleBox.Text) ? "Saved Element" : titleBox.Text.Trim();
            string collection = string.IsNullOrWhiteSpace(collectionBox.Text) ? "General" : collectionBox.Text.Trim();
            var element = SqliteStore.NormalizeAndCreateElement(collection, title, strokes, objects);
            _store.SaveElement(element);
        }
    }

    private void OnElementsTrayOpening(object sender, object e)
    {
        RebuildElementsTray();
    }

    private void RebuildElementsTray()
    {
        ElementsTrayHost.Children.Clear();
        var elements = _store.ListElements();

        if (elements.Count == 0)
        {
            ElementsTrayHost.Children.Add(new TextBlock
            {
                Text = "No saved elements yet.\nUse Lasso to select strokes or diagrams, then click \"Save Element\".",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = ThemeHelper.GetBrush(this, "AppTextMutedBrush")
            });
            return;
        }

        foreach (var group in elements.GroupBy(e => e.CollectionName))
        {
            ElementsTrayHost.Children.Add(new TextBlock
            {
                Text = group.Key,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = ThemeHelper.GetBrush(this, "AppAccentTextBrush"),
                Margin = new Thickness(0, 4, 0, 0)
            });

            foreach (var elem in group)
            {
                var captured = elem;
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var stampBtn = new Button
                {
                    Content = $"{captured.Title} ({captured.Width:F0}×{captured.Height:F0})",
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Padding = new Thickness(8, 4, 8, 4),
                    CornerRadius = new CornerRadius(8),
                    FontSize = 12
                };
                stampBtn.Click += async (_, _) =>
                {
                    ElementsTrayFlyout.Hide();
                    await StampElementAsync(captured);
                };
                Grid.SetColumn(stampBtn, 0);
                row.Children.Add(stampBtn);

                var delBtn = new Button
                {
                    Content = "✕",
                    Padding = new Thickness(8, 4, 8, 4),
                    Margin = new Thickness(4, 0, 0, 0),
                    CornerRadius = new CornerRadius(8),
                    FontSize = 11,
                    Foreground = ThemeHelper.GetBrush(this, "AppDangerBrush")
                };
                ToolTipService.SetToolTip(delBtn, "Delete Element");
                delBtn.Click += (_, _) =>
                {
                    _store.DeleteElement(captured.Id);
                    RebuildElementsTray();
                };
                Grid.SetColumn(delBtn, 1);
                row.Children.Add(delBtn);

                ElementsTrayHost.Children.Add(row);
            }
        }
    }

    private async Task StampElementAsync(ElementModel element)
    {
        if (TglReadOnly.IsChecked == true) return;

        var tcs = new TaskCompletionSource<CameraStateSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        _renderThread.Commands.TryWrite(new QueryCameraStateCmd(tcs));
        var cam = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(2));

        double cx = cam.WorldX + (cam.ViewportWidthDip * 0.5) / cam.Zoom;
        double cy = cam.WorldY + (cam.ViewportHeightDip * 0.5) / cam.Zoom;
        Guid? pageId = _document.Pages.FirstOrDefault(p => p.PageIndex == cam.ActivePageIndex)?.PageId;

        var (strokes, objects) = SqliteStore.InstantiateElement(element, cx, cy, cam.ActivePageIndex, pageId);
        if (strokes.Count == 0 && objects.Count == 0) return;

        _activeInteractionMode = ActiveInteractionMode.Lasso;
        _renderThread.Commands.TryWrite(new SetInteractionModeCmd(ActiveInteractionMode.Lasso));
        _renderThread.Commands.TryWrite(new LassoPasteCmd(strokes, objects));
        UpdateActiveToolHighlight();

        var op = new SelectionBatchOperation(
            strokes,
            objects,
            isDelete: false,
            onObjectsMutated: (added, deleted) =>
            {
                if (added.Count > 0) UpsertCanvasObjectsForUndoRedo(added);
                if (deleted.Count > 0) _renderThread.Commands.TryWrite(new DeleteCanvasObjectsCmd(deleted));
            });
        RecordPageUndoOperation(op, pageId);
        UpdateUndoRedoButtons();

        EnqueuePersist(() =>
        {
            _store.ExecuteInTransaction(() =>
            {
                foreach (var s in strokes) _store.UpsertStroke(_document.Id, s, pageId);
                foreach (var o in objects) _store.UpsertCanvasObject(_document.Id, o);
            });
        });
    }

    private void OnPageTemplateSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TglReadOnly.IsChecked == true) return;
        if (_suppressTemplateEvent || CmbPageTemplate.SelectedIndex < 0) return;
        var allTemplates = Enum.GetValues<PaperTemplate>();
        var newTemplate = allTemplates[Math.Clamp(CmbPageTemplate.SelectedIndex, 0, allTemplates.Length - 1)];
        if (_document.CanvasMode == CanvasMode.InfiniteCanvas)
        {
            ApplySinglePageTemplate(_activePageIndex, newTemplate);
        }
        else
        {
            ApplyTemplateToAllPages(newTemplate);
        }
    }

    private void OnPaperColorSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TglReadOnly.IsChecked == true) return;
        if (_suppressTemplateEvent || CmbPaperColor.SelectedIndex < 0) return;
        var allColors = Enum.GetValues<PaperColor>();
        var newColor = allColors[Math.Clamp(CmbPaperColor.SelectedIndex, 0, allColors.Length - 1)];
        if (_document.CanvasMode == CanvasMode.InfiniteCanvas)
        {
            ApplySinglePagePaperColor(_activePageIndex, newColor);
        }
        else
        {
            ApplyPaperColorToAllPages(newColor);
        }
    }

    private void OnLassoFlyoutOpening(object sender, object e)
    {
        if (LassoFlyout.Content != null && _lassoFlyoutTheme == ActualTheme) return;

        var panel = new StackPanel { Spacing = 8, Width = 216 };
        panel.Children.Add(new TextBlock
        {
            Text = "Lasso Selection Filter",
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            Foreground = ThemeHelper.GetBrush(this, "AppTextPrimaryBrush")
        });

        CheckBox MakeFilterCheck(string glyph, string label, bool isChecked)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(new FontIcon { Glyph = glyph, FontSize = 12, Foreground = ThemeHelper.GetBrush(this, "AppTextSecondaryBrush") });
            row.Children.Add(new TextBlock { Text = label });
            var cb = new CheckBox { IsChecked = isChecked, Content = row };
            cb.Click += OnLassoFilterChanged;
            return cb;
        }

        _chkLassoHandwriting = MakeFilterCheck("\uEE56", "Handwriting", _lassoIncludeHandwriting);
        _chkLassoImages = MakeFilterCheck("\uEB9F", "Images", _lassoIncludeImages);
        _chkLassoTextBoxes = MakeFilterCheck("\uE8D2", "Text Boxes", _lassoIncludeTextBoxes);
        _chkLassoTape = MakeFilterCheck("\uE8A1", "Tape", _lassoIncludeTape);

        panel.Children.Add(_chkLassoHandwriting);
        panel.Children.Add(_chkLassoImages);
        panel.Children.Add(_chkLassoTextBoxes);
        panel.Children.Add(_chkLassoTape);

        var pasteRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        pasteRow.Children.Add(new FontIcon { Glyph = "\uE77F", FontSize = 13 });
        pasteRow.Children.Add(new TextBlock { Text = "Paste Clipboard" });
        var pasteBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(8),
            Margin = new Thickness(0, 4, 0, 0),
            Content = pasteRow
        };
        pasteBtn.Click += OnLassoPasteClick;
        panel.Children.Add(pasteBtn);

        LassoFlyout.Content = panel;
        _lassoFlyoutTheme = ActualTheme;
    }

    private void OnLassoFilterChanged(object sender, RoutedEventArgs e)
    {
        _lassoIncludeHandwriting = _chkLassoHandwriting?.IsChecked == true;
        _lassoIncludeImages = _chkLassoImages?.IsChecked == true;
        _lassoIncludeTextBoxes = _chkLassoTextBoxes?.IsChecked == true;
        _lassoIncludeTape = _chkLassoTape?.IsChecked == true;

        var filter = LassoFilter.None;
        if (_lassoIncludeHandwriting) filter |= LassoFilter.Handwriting;
        if (_lassoIncludeImages) filter |= LassoFilter.Images;
        if (_lassoIncludeTextBoxes) filter |= LassoFilter.TextBoxes;
        if (_lassoIncludeTape) filter |= LassoFilter.Tape;
        _renderThread.Commands.TryWrite(new SetLassoFilterCmd(filter));
    }

    private void OnLassoRecolorClick(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new LassoRecolorCmd(_penPreset.ActiveColorArgb));

    private void OnLassoCutClick(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new LassoCutCmd());

    private void OnLassoCopyClick(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new LassoCopyCmd());

    private void OnLassoDeleteClick(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new LassoDeleteCmd());

    private void OnLassoPasteClick(object sender, RoutedEventArgs e) => PasteLassoClipboard();

    private void PasteLassoClipboard()
    {
        if (TglReadOnly.IsChecked == true) return;
        if (s_clipboardStrokes.Count == 0 && s_clipboardObjects.Count == 0) return;
        var tempSel = new LassoSelection();
        tempSel.Strokes.AddRange(s_clipboardStrokes);
        tempSel.Objects.AddRange(s_clipboardObjects);
        tempSel.RecomputeBounds();

        Guid? pageId = _document.Pages.FirstOrDefault(p => p.PageIndex == _activePageIndex)?.PageId;
        double offsetX = 24.0;
        double offsetY = 24.0;
        bool samePage = s_clipboardSourceDocumentId == _document.Id && s_clipboardSourcePageIndex == _activePageIndex;
        if (!samePage && !tempSel.Bounds.IsEmpty && _document.Pages.Count > 0)
        {
            double srcCenterX = (tempSel.Bounds.MinX + tempSel.Bounds.MaxX) * 0.5;
            double srcCenterY = (tempSel.Bounds.MinY + tempSel.Bounds.MaxY) * 0.5;
            double dstCenterX;
            double dstCenterY;
            if (_document.CanvasMode == CanvasMode.InfiniteCanvas)
            {
                var vp = _renderThread.LatestViewport;
                double zoom = Math.Max(0.1, vp.Zoom);
                dstCenterX = vp.WorldX + (vp.ViewportWidthDip * 0.5) / zoom;
                dstCenterY = vp.WorldY + (vp.ViewportHeightDip * 0.5) / zoom;
            }
            else
            {
                var layout = new PageLayoutEngine();
                layout.UpdateLayout(_document.Pages, _document.ScrollDirection);
                int targetIdx = Math.Clamp(_activePageIndex, 0, Math.Max(0, layout.Layouts.Count - 1));
                var targetRect = layout.GetPageRect(targetIdx);
                dstCenterX = (targetRect.MinX + targetRect.MaxX) * 0.5;
                dstCenterY = (targetRect.MinY + targetRect.MaxY) * 0.5;
            }
            offsetX = dstCenterX - srcCenterX;
            offsetY = dstCenterY - srcCenterY;
        }

        var (clonedStrokes, clonedObjects) = LassoEngine.CloneSelection(tempSel, offsetX, offsetY, _activePageIndex, pageId);

        _renderThread.Commands.TryWrite(new LassoPasteCmd(clonedStrokes, clonedObjects));
        var op = new SelectionBatchOperation(
            clonedStrokes,
            clonedObjects,
            isDelete: false,
            onObjectsMutated: (added, deleted) =>
            {
                if (added.Count > 0) UpsertCanvasObjectsForUndoRedo(added);
                if (deleted.Count > 0) _renderThread.Commands.TryWrite(new DeleteCanvasObjectsCmd(deleted));
            });
        RecordPageUndoOperation(op, pageId);
        UpdateUndoRedoButtons();
        EnqueuePersist(() =>
        {
            _store.ExecuteInTransaction(() =>
            {
                foreach (var s in clonedStrokes) _store.UpsertStroke(_document.Id, s, pageId);
                foreach (var o in clonedObjects) _store.UpsertCanvasObject(_document.Id, o);
            });
        });
    }

    private void OnToolTextBoxClick(object sender, RoutedEventArgs e)
    {
        if (TglReadOnly.IsChecked == true) return;
        _activeInteractionMode = ActiveInteractionMode.TextBox;
        _renderThread.Commands.TryWrite(new SetInteractionModeCmd(ActiveInteractionMode.TextBox));
        UpdateActiveToolHighlight();
    }

    private void OnToolTapeClick(object sender, RoutedEventArgs e)
    {
        _activeInteractionMode = ActiveInteractionMode.Tape;
        _renderThread.Commands.TryWrite(new SetInteractionModeCmd(ActiveInteractionMode.Tape));
        UpdateActiveToolHighlight();
    }

    private void OnToolLaserClick(SplitButton sender, SplitButtonClickEventArgs args)
    {
        _activeInteractionMode = ActiveInteractionMode.Laser;
        _renderThread.Commands.TryWrite(new SetLaserModeCmd(_selectedLaserMode));
        _renderThread.Commands.TryWrite(new SetInteractionModeCmd(ActiveInteractionMode.Laser));
        UpdateLaserButtonIcon();
        UpdateActiveToolHighlight();
    }

    private void OnSelectLaserDotClick(object sender, RoutedEventArgs e)
    {
        _selectedLaserMode = LaserMode.Dot;
        _activeInteractionMode = ActiveInteractionMode.Laser;
        _renderThread.Commands.TryWrite(new SetLaserModeCmd(LaserMode.Dot));
        _renderThread.Commands.TryWrite(new SetInteractionModeCmd(ActiveInteractionMode.Laser));
        UpdateLaserButtonIcon();
        UpdateActiveToolHighlight();
    }

    private void OnSelectLaserTrailClick(object sender, RoutedEventArgs e)
    {
        _selectedLaserMode = LaserMode.Trail;
        _activeInteractionMode = ActiveInteractionMode.Laser;
        _renderThread.Commands.TryWrite(new SetLaserModeCmd(LaserMode.Trail));
        _renderThread.Commands.TryWrite(new SetInteractionModeCmd(ActiveInteractionMode.Laser));
        UpdateLaserButtonIcon();
        UpdateActiveToolHighlight();
    }

    private void UpdateLaserButtonIcon()
    {
        if (LaserBtnIcon == null) return;
        LaserBtnIcon.Glyph = _selectedLaserMode == LaserMode.Dot ? "\uEA3B" : "\uE7C8";
    }

    private PenPreset ActivePreset => _isHighlighterActive ? _highlighterPreset : _penPreset;

    private void SelectColorSlot(int slot)
    {
        ActivePreset.SelectedColorIndex = slot;
        PushActivePenStyle();
        SyncPresetVisuals();
    }

    private void OnColorPreset0Click(object sender, RoutedEventArgs e) => SelectColorSlot(0);
    private void OnColorPreset1Click(object sender, RoutedEventArgs e) => SelectColorSlot(1);
    private void OnColorPreset2Click(object sender, RoutedEventArgs e) => SelectColorSlot(2);

    private void OnColorPickerFlyoutOpening(object sender, object e)
    {
        if (ColorPickerFlyout.Content == null || _colorPickerFlyoutTheme != ActualTheme)
        {
            _customColorPicker = new ColorPicker
            {
                IsColorSliderVisible = true,
                IsColorChannelTextInputVisible = false,
                IsHexInputVisible = true,
                IsAlphaEnabled = false,
                Color = _pendingCustomColor
            };
            _customColorPicker.ColorChanged += OnCustomColorChanged;

            var applyBtn = new Button
            {
                Content = "Apply to Active Slot",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Background = ThemeHelper.GetBrush(this, "AppAccentBrush"),
                Foreground = new SolidColorBrush(Colors.White),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(8)
            };
            applyBtn.Click += OnApplyCustomColorClick;

            var panel = new StackPanel { Spacing = 12 };
            panel.Children.Add(_customColorPicker);
            panel.Children.Add(applyBtn);
            ColorPickerFlyout.Content = panel;
            _colorPickerFlyoutTheme = ActualTheme;
        }
    }

    private void OnCustomColorChanged(ColorPicker sender, ColorChangedEventArgs args) =>
        _pendingCustomColor = args.NewColor;

    private void OnApplyCustomColorClick(object sender, RoutedEventArgs e)
    {
        byte alpha = _isHighlighterActive ? (byte)0x66 : (byte)0xFF;
        uint argb = ((uint)alpha << 24) | ((uint)_pendingCustomColor.R << 16) | ((uint)_pendingCustomColor.G << 8) | _pendingCustomColor.B;
        ActivePreset.ColorPresets[ActivePreset.SelectedColorIndex] = argb;
        PushActivePenStyle();
        SyncPresetVisuals();
    }

    private void OnThicknessFlyoutOpened(object sender, object e)
    {
        ThicknessSlider.Value = ActivePreset.ActiveThickness;
        UpdateThicknessButtonHighlights();
    }

    private void SelectThicknessSlot(int slot)
    {
        ActivePreset.SelectedThicknessIndex = slot;
        ThicknessSlider.Value = ActivePreset.ActiveThickness;
        PushActivePenStyle();
        UpdateThicknessButtonHighlights();
        UpdateActiveThicknessDot();
        ThicknessFlyout.Hide();
    }

    private void OnThickness0Click(object sender, RoutedEventArgs e) => SelectThicknessSlot(0);
    private void OnThickness1Click(object sender, RoutedEventArgs e) => SelectThicknessSlot(1);
    private void OnThickness2Click(object sender, RoutedEventArgs e) => SelectThicknessSlot(2);

    private void OnThicknessSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (ThicknessSliderLabel == null || _renderThread == null) return;
        float val = (float)e.NewValue;
        ThicknessSliderLabel.Text = $"{val:F1} px";
        ActivePreset.ThicknessPresets[ActivePreset.SelectedThicknessIndex] = val;
        UpdateActiveThicknessDot();
        PushActivePenStyle();
    }

    private void UpdateActiveThicknessDot()
    {
        if (ActiveThicknessDot == null) return;
        float val = ActivePreset.ActiveThickness;
        double dia = Math.Clamp(3.5 + Math.Sqrt(Math.Max(0.1, val)) * 2.0, 4.0, 14.0);
        ActiveThicknessDot.Width = dia;
        ActiveThicknessDot.Height = dia;
        if (ThicknessSliderLabel != null)
        {
            ThicknessSliderLabel.Text = $"{val:F1} px";
        }
    }

    private void PushActivePenStyle()
    {
        if (_renderThread == null) return;
        _renderThread.Commands.TryWrite(new SetPenStyleCmd(
            _penPreset.ActiveColorArgb, _penPreset.ActiveThickness, 0.55f, ForHighlighter: false));
        _renderThread.Commands.TryWrite(new SetPenStyleCmd(
            _highlighterPreset.ActiveColorArgb, _highlighterPreset.ActiveThickness, 0.55f, ForHighlighter: true));
    }

    private void UpdateThicknessButtonHighlights()
    {
        var p = ActivePreset;
        var selectedBorder = ThemeHelper.GetBrush(this, "AppAccentBrush");
        var selectedBg = ThemeHelper.GetBrush(this, "AppAccentSoftBgBrush");
        var transparent = new SolidColorBrush(Colors.Transparent);

        ThicknessRing0.BorderBrush = p.SelectedThicknessIndex == 0 ? selectedBorder : transparent;
        ThicknessRing1.BorderBrush = p.SelectedThicknessIndex == 1 ? selectedBorder : transparent;
        ThicknessRing2.BorderBrush = p.SelectedThicknessIndex == 2 ? selectedBorder : transparent;
        ThicknessRing0.Background = p.SelectedThicknessIndex == 0 ? selectedBg : transparent;
        ThicknessRing1.Background = p.SelectedThicknessIndex == 1 ? selectedBg : transparent;
        ThicknessRing2.Background = p.SelectedThicknessIndex == 2 ? selectedBg : transparent;

        BtnThickness0.BorderBrush = p.SelectedThicknessIndex == 0 ? selectedBorder : transparent;
        BtnThickness1.BorderBrush = p.SelectedThicknessIndex == 1 ? selectedBorder : transparent;
        BtnThickness2.BorderBrush = p.SelectedThicknessIndex == 2 ? selectedBorder : transparent;
    }

    private void SyncPresetVisuals()
    {
        var p = ActivePreset;
        ColorDot0.Fill = new SolidColorBrush(ArgbToOpaqueColor(p.ColorPresets[0]));
        ColorDot1.Fill = new SolidColorBrush(ArgbToOpaqueColor(p.ColorPresets[1]));
        ColorDot2.Fill = new SolidColorBrush(ArgbToOpaqueColor(p.ColorPresets[2]));

        var selectedBorder = ThemeHelper.GetBrush(this, "AppAccentBrush");
        var normalBorder = new SolidColorBrush(Colors.Transparent);

        ColorRing0.BorderBrush = p.SelectedColorIndex == 0 ? selectedBorder : normalBorder;
        ColorRing1.BorderBrush = p.SelectedColorIndex == 1 ? selectedBorder : normalBorder;
        ColorRing2.BorderBrush = p.SelectedColorIndex == 2 ? selectedBorder : normalBorder;

        UpdateThicknessButtonHighlights();
        UpdateActiveThicknessDot();
    }

    private void UpdateHeaderAndFooterIndicators(bool syncFromTelemetry = false)
    {
        if (_disposed) return;
        var t = _renderThread.LatestTelemetry;
        int totalPages = Math.Max(1, _document.Pages.Count);
        int currentPage = syncFromTelemetry && _document.CanvasMode == CanvasMode.FixedPages
            ? Math.Clamp(t.ActivePageIndex, 0, totalPages - 1)
            : Math.Clamp(_activePageIndex, 0, totalPages - 1);
        _activePageIndex = currentPage;
        UpdateSidebarSelectionHighlight(currentPage);

        TxtPageIndicator.Text = _document.CanvasMode == CanvasMode.InfiniteCanvas
            ? $"Infinite · {currentPage + 1} / {totalPages}"
            : $"{currentPage + 1} / {totalPages}";
        SyncActivePagePaperControls(currentPage);

        int zoomPct = (int)Math.Round(Math.Clamp(t.Zoom, 0.25, 8.0) * 100.0);
        TxtZoomPercent.Text = $"{zoomPct}%";

        _lastDisplayedPageIndex = currentPage;
        _lastDisplayedPageCount = totalPages;
        _lastDisplayedZoomPct = zoomPct;
        _lastDisplayedCanvasMode = _document.CanvasMode;

        bool editable = TglReadOnly.IsChecked != true;
        CtxDeletePage.IsEnabled = editable && _document.Pages.Count > 1;
    }

    private void OnCtxBookmarkPageClick(object sender, RoutedEventArgs e)
    {
        var cur = _document.Pages.ElementAtOrDefault(_activePageIndex);
        if (cur == null) return;
        cur.IsBookmarked = !cur.IsBookmarked;
        _store.SetPageBookmarked(cur.PageId, cur.IsBookmarked);
        UpdateHeaderAndFooterIndicators();
        RebuildSidebar();
    }

    private void OnCtxDeletePageClick(object sender, RoutedEventArgs e)
    {
        if (TglReadOnly.IsChecked == true || _document.Pages.Count <= 1) return;
        var cur = _document.Pages.ElementAtOrDefault(_activePageIndex);
        if (cur == null) return;
        FlushPersistence();
        var op = new DeletePageOperation(cur.PageId, cur.PageIndex);
        op.Apply(_store, _document.Id);
        if (_document.CanvasMode == CanvasMode.InfiniteCanvas)
            _infinitePageUndoRedo.Remove(cur.PageId);
        else
            _undoRedo.Record(op);
        ReloadPagesFromStore();
        UpdateUndoRedoButtons();
        UpdateHeaderAndFooterIndicators();
    }

    private void OnToggleScrollDirectionClick(object sender, RoutedEventArgs e)
    {
        FlushPersistence();
        bool horiz = TglScrollDirection.IsChecked == true;
        _document.ScrollDirection = horiz ? ScrollDirection.Horizontal : ScrollDirection.Vertical;
        TxtScrollDirectionLabel.Text = horiz ? "Scroll: Horizontal" : "Scroll: Vertical";
        _store.SetNotebookScrollDirection(_document.Id, _document.ScrollDirection);
        ReloadPagesFromStore();
    }

    private void OnToggleCanvasModeClick(object sender, RoutedEventArgs e)
    {
        var mode = TglCanvasMode.IsChecked == true ? CanvasMode.InfiniteCanvas : CanvasMode.FixedPages;
        if (_document.CanvasMode == mode) return;
        FlushPersistence();
        if (_document.CanvasMode == CanvasMode.FixedPages && _document.Pages.Count > 0)
        {
            _activePageIndex = Math.Clamp(_renderThread.LatestViewport.ActivePageIndex, 0, _document.Pages.Count - 1);
        }
        _document.CanvasMode = mode;
        _store.UpdateNotebookCanvasMode(_document.Id, mode);
        _undoRedo.Clear();
        _infinitePageUndoRedo.Clear();
        _renderThread.Commands.TryWrite(new SetCanvasModeCmd(mode));
        _thumbnailRenderer.InvalidateAll();
        RebuildSidebar();
        SyncActivePagePaperControls(_activePageIndex);
        UpdateHeaderAndFooterIndicators();
        UpdateUndoRedoButtons();
    }

    private void OnMoreReadOnlyClick(object sender, RoutedEventArgs e)
    {
        TglReadOnly.IsChecked = TglMoreReadOnly.IsChecked;
        OnToggleReadOnlyClick(sender, e);
    }

    private void OnToggleReadOnlyClick(object sender, RoutedEventArgs e)
    {
        bool readOnly = TglReadOnly.IsChecked == true;
        if (TglMoreReadOnly != null && TglMoreReadOnly.IsChecked != readOnly)
        {
            TglMoreReadOnly.IsChecked = readOnly;
        }
        bool editable = !readOnly;
        EditingToolsPanel.Visibility = readOnly ? Visibility.Collapsed : Visibility.Visible;
        SecondaryEditingToolsPanel.Visibility = readOnly ? Visibility.Collapsed : Visibility.Visible;
        BtnAddPageSplit.IsEnabled = editable;
        BtnSaveElement.IsEnabled = editable;
        TglRuler.IsEnabled = editable;
        BtnElements.IsEnabled = editable;
        BtnPinFavoritePen.IsEnabled = editable && _settings.FavoritePenSlots.Count < AppSettings.MaxFavoritePenSlots;
        CmbPageTemplate.IsEnabled = editable;
        CmbPaperColor.IsEnabled = editable;
        BtnMoreClearPage.IsEnabled = editable;
        CtxPaste.IsEnabled = editable;
        CtxInsertImage.IsEnabled = editable;
        CtxAddTextBox.IsEnabled = editable;
        CtxAddPageEnd.IsEnabled = editable;
        CtxDuplicatePage.IsEnabled = editable;
        CtxRotatePage.IsEnabled = editable;
        CtxDeletePage.IsEnabled = editable && _document.Pages.Count > 1;
        CtxClearPage.IsEnabled = editable;
        if (readOnly)
        {
            CommitLiveTextBoxEdit();
            LassoActionBar.Visibility = Visibility.Collapsed;
            TglRuler.IsChecked = false;
            _renderThread.Commands.TryWrite(new SetRulerVisibleCmd(false));
        }
        else
        {
            PdfSelectionBar.Visibility = Visibility.Collapsed;
        }
        _renderThread.Commands.TryWrite(new SetReadOnlyCmd(readOnly));
        UpdateUndoRedoButtons();
        UpdateHeaderAndFooterIndicators();
    }

    private void OnToggleZoomWindowClick(object sender, RoutedEventArgs e)
    {
        bool show = TglZoomWindow.IsChecked == true;
        ZoomWindowHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        _renderThread.Commands.TryWrite(new SetZoomWindowEnabledCmd(show));
    }

    private void OnToggleZoomAutoAdvanceClick(object sender, RoutedEventArgs e)
    {
        bool enabled = TglZoomAutoAdvance.IsChecked == true;
        _renderThread.Commands.TryWrite(new SetZoomAutoAdvanceCmd(enabled));
    }

    private void OnZoomAdvanceClick(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new AdvanceZoomWindowCmd(120, 0));

    private void OnZoomCloseClick(object sender, RoutedEventArgs e)
    {
        TglZoomWindow.IsChecked = false;
        ZoomWindowHost.Visibility = Visibility.Collapsed;
        _renderThread.Commands.TryWrite(new SetZoomWindowEnabledCmd(false));
    }

    private async void OnOpenPdfClick(object sender, RoutedEventArgs e)
    {
        string path = Path.Combine(Path.GetTempPath(), "unotes-spike-300p.pdf");
        if (!File.Exists(path))
        {
            await Task.Run(() => PdfFixtureGenerator.GenerateMultiPagePdf(path, 300, 30));
        }
        await LoadPdfAsync(path);
    }

    private void OnLoad10kClick(object sender, RoutedEventArgs e)
    {
        var strokes = StressFixtures.GenerateRealistic10kStrokes(10_000);
        _renderThread.Commands.TryWrite(new LoadStrokesCmd(strokes, ReplaceExisting: true, TakeOwnership: true));
    }

    private async void OnExportPdfClick(object sender, RoutedEventArgs e)
    {
        var tcs = new TaskCompletionSource<IReadOnlyList<Stroke>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _renderThread.Commands.TryWrite(new SnapshotDocumentCmd(tcs));
        var strokes = await tcs.Task;

        var exportPages = new List<PageModel>();
        foreach (var p in _document.Pages)
        {
            var copy = p.CloneMetadata(p.PageIndex, p.PageId);
            copy.Strokes.AddRange(strokes.Where(s => s.PageIndex == p.PageIndex));
            exportPages.Add(copy);
        }

        Dictionary<int, string>? texts = null;
        if (_pdfService.IsOpen && _pdfService.PageCount > 0)
        {
            var pt = await _pdfService.ExtractPageTextAsync(0);
            texts = new Dictionary<int, string> { [0] = pt.Text };
        }

        string outPath = Path.Combine(Path.GetTempPath(), $"unotes-export-{DateTime.Now:HHmmss}.pdf");
        await Task.Run(() => PdfVectorExporter.ExportAnnotatedPdf(outPath, exportPages, texts));
        TelemetryHud.Visibility = Visibility.Visible;
        TglTelemetryHud.IsChecked = true;
        SyncHudTimerState();
        TelemetryText.Text = $"Exported vector PDF ({exportPages.Count}p): {outPath}";
    }

    private async void OnExportUnotesClick(object sender, RoutedEventArgs e)
    {
        if (App.MainWindowInstance == null) return;

        // Ensure all pending ink/object writes are committed to SQLite before packaging.
        FlushPersistence();

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string((_document.Title ?? "Notebook")
            .Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c)
            .ToArray()).Trim();

        var picker = new Windows.Storage.Pickers.FileSavePicker
        {
            SuggestedFileName = string.IsNullOrWhiteSpace(cleaned) ? "Notebook" : cleaned
        };
        picker.FileTypeChoices.Add("uNotes Notebook", new List<string> { ".unotes" });
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

        var file = await picker.PickSaveFileAsync();
        if (file == null) return;

        try
        {
            var result = await Task.Run(() => UnotesPackageService.ExportNotebook(_store, _document.Id, file.Path));
            double kb = result.FileSizeBytes / 1024.0;
            string sizeLabel = kb >= 1024.0 ? $"{kb / 1024.0:F2} MB" : $"{kb:F1} KB";
            TelemetryText.Text = $"Exported .unotes ({result.PageCount}p, {sizeLabel}): {result.OutputPath}";
            if (XamlRoot != null)
            {
                var dlg = new ContentDialog
                {
                    Title = "Export Complete",
                    Content = new TextBlock
                    {
                        Text = $"Exported \"{_document.Title}\" ({result.PageCount} page{(result.PageCount == 1 ? "" : "s")}, {sizeLabel}) to:\n{result.OutputPath}",
                        TextWrapping = TextWrapping.Wrap
                    },
                    CloseButtonText = "OK"
                };
                ThemeHelper.StyleDialog(dlg, this);
                await dlg.ShowAsync();
            }
        }
        catch (Exception ex)
        {
            if (XamlRoot != null)
            {
                var dlg = new ContentDialog
                {
                    Title = "Unable to Export .unotes File",
                    Content = new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap },
                    CloseButtonText = "OK"
                };
                ThemeHelper.StyleDialog(dlg, this);
                await dlg.ShowAsync();
            }
        }
    }

    private void OnToggleIndependentInputClick(object sender, RoutedEventArgs e) =>
        AttachInputAdapter(TglIndependentInput.IsChecked == true);

    private void OnToggleTelemetryHudClick(object sender, RoutedEventArgs e)
    {
        TelemetryHud.Visibility = TglTelemetryHud.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SyncHudTimerState();
        if (TelemetryHud.Visibility == Visibility.Visible)
        {
            UpdateHudText();
        }
    }

    // -------------------------------------------------------------------------
    // Collapsible Left Sidebar (Pages / Outlines / Bookmarks)
    // -------------------------------------------------------------------------

    private void OnTogglePageSidebarClick(object sender, RoutedEventArgs e)
    {
        bool isOpen = TglPageSidebar.IsChecked == true;
        PageSidebar.Visibility = isOpen ? Visibility.Visible : Visibility.Collapsed;

        if (_settings.LastSidebarOpen != isOpen)
        {
            _settings.LastSidebarOpen = isOpen;
            SettingsChanged?.Invoke(_settings.Clone());
        }

        if (isOpen && (_sidebarDirty || (_sidebarTab != SidebarTab.Outlines && _sidebarPageItems.Count == 0 && _document.Pages.Count > 0)))
        {
            RebuildSidebar();
        }
    }

    private void OnSidebarPagesTabClick(object sender, RoutedEventArgs e) { _sidebarTab = SidebarTab.Pages; RebuildSidebar(); }
    private void OnSidebarOutlinesTabClick(object sender, RoutedEventArgs e) { _sidebarTab = SidebarTab.Outlines; RebuildSidebar(); }
    private void OnSidebarBookmarksTabClick(object sender, RoutedEventArgs e) { _sidebarTab = SidebarTab.Bookmarks; RebuildSidebar(); }

    private void AddPageAt(int index, int? sourcePageIndex = null, PaperTemplate? templateOverride = null)
    {
        if (TglReadOnly.IsChecked == true) return;
        FlushPersistence();
        int srcIdx = sourcePageIndex ?? _activePageIndex;
        var templateSrc = _document.Pages.ElementAtOrDefault(srcIdx);
        var page = templateSrc != null
            ? templateSrc.CloneMetadata(index)
            : new PageModel { NotebookId = _document.Id, PageIndex = index, Template = _document.PaperTemplate, PaperColor = _document.PaperColor };
        page.PageIndex = index;
        if (templateOverride.HasValue)
        {
            page.Template = templateOverride.Value;
        }

        var op = new AddPageOperation(page);
        op.Apply(_store, _document.Id);
        if (_document.CanvasMode != CanvasMode.InfiniteCanvas)
            _undoRedo.Record(op);
        _activePageIndex = index;
        ReloadPagesFromStore(preserveActivePageById: false);
        _renderThread.Commands.TryWrite(new NavigateToPageCmd(_activePageIndex));
        UpdateUndoRedoButtons();
    }

    private void OnAddPageBeforeClick(object sender, RoutedEventArgs e) => AddPageAt(_activePageIndex);
    private void OnAddPageAfterClick(object sender, RoutedEventArgs e) => AddPageAt(_activePageIndex + 1);
    private void OnAddPageEndClick(object sender, RoutedEventArgs e) => AddPageAt(_document.Pages.Count);

    private void OnDuplicateCurrentPageClick(object sender, RoutedEventArgs e)
    {
        FlushPersistence();
        var cur = _document.Pages.ElementAtOrDefault(_activePageIndex);
        if (cur == null) return;
        var dup = _store.DuplicatePage(_document.Id, cur.PageId);
        _activePageIndex = dup.PageIndex;
        ReloadPagesFromStore(preserveActivePageById: false);
        _renderThread.Commands.TryWrite(new NavigateToPageCmd(_activePageIndex));
        UpdateHeaderAndFooterIndicators();
        UpdateUndoRedoButtons();
    }

    private void OnRotateCurrentPageClick(object sender, RoutedEventArgs e)
    {
        FlushPersistence();
        var cur = _document.Pages.ElementAtOrDefault(_activePageIndex);
        if (cur == null) return;
        var op = new RotatePageOperation(cur.PageId, 90);
        op.Apply(_store, _document.Id);
        RecordPageUndoOperation(op, cur.PageId);
        ReloadPagesFromStore();
        UpdateUndoRedoButtons();
    }

    private CancellationToken ResetThumbnailBatchToken()
    {
        var next = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _thumbnailCts, next);
        try { prev?.Cancel(); } catch { }
        try { prev?.Dispose(); } catch { }
        return next.Token;
    }

    private void RebuildSidebar()
    {
        if (PageSidebar.Visibility != Visibility.Visible)
        {
            _sidebarDirty = true;
            return;
        }

        _sidebarDirty = false;
        ResetThumbnailBatchToken();
        _sidebarItemsByPageIndex.Clear();
        SidebarOutlineHost.Children.Clear();
        _highlightedSidebarPageIndex = -1;
        PageActionsBar.Visibility = _sidebarTab == SidebarTab.Pages ? Visibility.Visible : Visibility.Collapsed;

        var activeBg = ThemeHelper.GetBrush(this, "AppAccentSoftBgBrush");
        var activeFg = ThemeHelper.GetBrush(this, "AppAccentTextBrush");
        var normalBg = ThemeHelper.GetClearBrush(this, "AppAccentSoftBgBrush");
        var normalFg = ThemeHelper.GetBrush(this, "AppTextSecondaryBrush");
        BtnSidebarPages.Background = _sidebarTab == SidebarTab.Pages ? activeBg : normalBg;
        BtnSidebarPages.Foreground = _sidebarTab == SidebarTab.Pages ? activeFg : normalFg;
        BtnSidebarOutlines.Background = _sidebarTab == SidebarTab.Outlines ? activeBg : normalBg;
        BtnSidebarOutlines.Foreground = _sidebarTab == SidebarTab.Outlines ? activeFg : normalFg;
        BtnSidebarBookmarks.Background = _sidebarTab == SidebarTab.Bookmarks ? activeBg : normalBg;
        BtnSidebarBookmarks.Foreground = _sidebarTab == SidebarTab.Bookmarks ? activeFg : normalFg;

        if (_sidebarTab == SidebarTab.Pages || _sidebarTab == SidebarTab.Bookmarks)
        {
            SidebarOutlineScrollViewer.Visibility = Visibility.Collapsed;
            _sidebarLayoutEngine.UpdateLayout(_document.Pages, _document.ScrollDirection);

            var cardSelectedBg = ThemeHelper.GetBrush(this, "AppAccentSoftBgBrush");
            var cardNormalBg = ThemeHelper.GetBrush(this, "AppSurfaceElevatedBrush");
            var borderSelected = ThemeHelper.GetBrush(this, "AppAccentBrush");
            var starActive = ThemeHelper.GetBrush(this, "AppStarActiveBrush");
            var starInactive = ThemeHelper.GetBrush(this, "AppTextMutedBrush");

            int totalPages = _document.Pages.Count;
            var newItems = new List<SidebarPageItem>(totalPages);
            for (int i = 0; i < totalPages; i++)
            {
                var p = _document.Pages[i];
                if (_sidebarTab == SidebarTab.Bookmarks && !p.IsBookmarked) continue;

                bool isCurrent = p.PageIndex == _activePageIndex;
                var paperBrush = p.PaperColor switch
                {
                    PaperColor.Cream => _paperCreamBrush,
                    PaperColor.Dark => _paperDarkBrush,
                    _ => _paperWhiteBrush
                };
                var item = new SidebarPageItem(
                    p,
                    totalPages,
                    isCurrent,
                    paperBrush,
                    isCurrent ? cardSelectedBg : cardNormalBg,
                    isCurrent ? borderSelected : _transparentBorderBrush,
                    p.IsBookmarked ? starActive : starInactive);

                int ver = _thumbnailRenderer.GetPageVersion(p.PageId);
                if (_thumbnailRenderer.TryGetCached(p.PageId, ver, out var cached) && cached != null)
                {
                    item.Thumbnail = cached;
                    item.RenderedThumbnailVersion = ver;
                }

                _sidebarItemsByPageIndex[p.PageIndex] = item;
                newItems.Add(item);
            }

            _sidebarPageItems = newItems;
            SidebarPagesList.ItemsSource = newItems;
            _highlightedSidebarPageIndex = _activePageIndex;

            if (newItems.Count == 0 && _sidebarTab == SidebarTab.Bookmarks)
            {
                SidebarPagesList.Visibility = Visibility.Collapsed;
                SidebarEmptyText.Text = "No bookmarked pages yet. Click the ★ on any page thumbnail to save it here.";
                SidebarEmptyText.Visibility = Visibility.Visible;
            }
            else
            {
                SidebarEmptyText.Visibility = Visibility.Collapsed;
                SidebarPagesList.Visibility = Visibility.Visible;
            }
        }
        else
        {
            _sidebarPageItems = new List<SidebarPageItem>();
            SidebarPagesList.ItemsSource = null;
            SidebarPagesList.Visibility = Visibility.Collapsed;
            if (_pdfOutlines.Count == 0)
            {
                SidebarOutlineScrollViewer.Visibility = Visibility.Collapsed;
                SidebarEmptyText.Text = "No PDF table of contents in this document.";
                SidebarEmptyText.Visibility = Visibility.Visible;
            }
            else
            {
                SidebarEmptyText.Visibility = Visibility.Collapsed;
                SidebarOutlineScrollViewer.Visibility = Visibility.Visible;
                AppendOutlineItems(_pdfOutlines, depth: 0);
            }
        }
    }

    private void OnSidebarListContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || _disposed || PageSidebar.Visibility != Visibility.Visible) return;
        if (args.Item is SidebarPageItem item)
        {
            RequestPageThumbnail(item);
        }
    }

    private void RequestPageThumbnail(SidebarPageItem item)
    {
        if (_disposed || PageSidebar.Visibility != Visibility.Visible) return;

        int expectedVersion = _thumbnailRenderer.GetPageVersion(item.PageId);
        if (item.Thumbnail != null && item.RenderedThumbnailVersion == expectedVersion)
        {
            return;
        }

        if (_thumbnailRenderer.TryGetCached(item.PageId, expectedVersion, out var cached) && cached != null)
        {
            item.Thumbnail = cached;
            item.RenderedThumbnailVersion = expectedVersion;
            return;
        }

        var page = _document.Pages.ElementAtOrDefault(item.PageIndex);
        if (page == null || page.PageId != item.PageId) return;

        var pageSnapshot = page.CloneMetadata(page.PageIndex, page.PageId);
        var pageRect = _sidebarLayoutEngine.GetPageRect(pageSnapshot.PageIndex);
        var ct = _thumbnailCts?.Token ?? CancellationToken.None;
        var docId = _document.Id;

        var canvasMode = _document.CanvasMode;
        _ = Task.Run(async () =>
        {
            var rendered = await _thumbnailRenderer.RenderBgraAsync(
                _store,
                _pdfService,
                docId,
                pageSnapshot,
                pageRect,
                ct,
                canvasMode).ConfigureAwait(false);

            if (rendered == null || ct.IsCancellationRequested || _disposed) return;

            var (w, h, bgra) = rendered.Value;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_disposed || ct.IsCancellationRequested) return;
                if (_thumbnailRenderer.GetPageVersion(item.PageId) != expectedVersion) return;

                var bmp = PageThumbnailRenderer.CreateBitmapFromBgra(w, h, bgra);
                _thumbnailRenderer.PutCache(item.PageId, expectedVersion, bmp);
                item.Thumbnail = bmp;
                item.RenderedThumbnailVersion = expectedVersion;
            });
        }, ct);
    }

    private void InvalidatePageThumbnail(int pageIndex)
    {
        if (_disposed) return;
        var page = _document.Pages.ElementAtOrDefault(pageIndex);
        if (page == null) return;

        _thumbnailRenderer.InvalidatePage(page.PageId);
        if (PageSidebar.Visibility == Visibility.Visible &&
            _sidebarItemsByPageIndex.TryGetValue(pageIndex, out var item) &&
            item.PageId == page.PageId)
        {
            item.RenderedThumbnailVersion = -1;
            RequestPageThumbnail(item);
        }
    }

    private void UpdateSidebarSelectionHighlight(int newPageIndex)
    {
        if (PageSidebar.Visibility != Visibility.Visible || _sidebarItemsByPageIndex.Count == 0) return;
        if (_highlightedSidebarPageIndex == newPageIndex) return;

        var selectedBg = ThemeHelper.GetBrush(this, "AppAccentSoftBgBrush");
        var normalBg = ThemeHelper.GetBrush(this, "AppSurfaceElevatedBrush");
        var selectedBorder = ThemeHelper.GetBrush(this, "AppAccentBrush");

        if (_sidebarItemsByPageIndex.TryGetValue(_highlightedSidebarPageIndex, out var prevItem))
        {
            prevItem.IsCurrent = false;
            prevItem.CardBackground = normalBg;
            prevItem.CardBorderBrush = _transparentBorderBrush;
        }
        if (_sidebarItemsByPageIndex.TryGetValue(newPageIndex, out var nextItem))
        {
            nextItem.IsCurrent = true;
            nextItem.CardBackground = selectedBg;
            nextItem.CardBorderBrush = selectedBorder;
        }
        _highlightedSidebarPageIndex = newPageIndex;
    }

    private void AppendOutlineItems(IReadOnlyList<PdfOutlineItem> items, int depth)
    {
        foreach (var item in items)
        {
            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(8 + depth * 12, 8, 8, 8),
                CornerRadius = new CornerRadius(8),
                Content = $"{item.Title}  (p.{Math.Max(1, item.PageIndex + 1)})",
                FontSize = 12
            };
            int targetPage = Math.Max(0, item.PageIndex);
            btn.Click += (_, _) => NavigateToPage(targetPage);
            SidebarOutlineHost.Children.Add(btn);
            if (item.Children.Count > 0)
            {
                AppendOutlineItems(item.Children, depth + 1);
            }
        }
    }

    private void OnSidebarPagePreviewClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not int targetPage) return;
        NavigateToPage(targetPage);
    }

    private void OnSidebarBookmarkPageClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not Guid pageId) return;
        var page = _document.Pages.FirstOrDefault(p => p.PageId == pageId);
        if (page == null) return;

        page.IsBookmarked = !page.IsBookmarked;
        _store.SetPageBookmarked(page.PageId, page.IsBookmarked);
        UpdateHeaderAndFooterIndicators();

        if (_sidebarTab == SidebarTab.Bookmarks)
        {
            RebuildSidebar();
        }
        else if (_sidebarItemsByPageIndex.TryGetValue(page.PageIndex, out var item))
        {
            item.IsBookmarked = page.IsBookmarked;
            item.BookmarkForeground = ThemeHelper.GetBrush(this, page.IsBookmarked ? "AppStarActiveBrush" : "AppTextMutedBrush");
        }
    }

    private void OnSidebarMovePageUpClick(object sender, RoutedEventArgs e)
    {
        if (TglReadOnly.IsChecked == true || sender is not FrameworkElement fe || fe.Tag is not Guid pageId) return;
        var page = _document.Pages.FirstOrDefault(p => p.PageId == pageId);
        if (page == null || page.PageIndex <= 0) return;

        FlushPersistence();
        var op = new ReorderPageOperation(page.PageId, page.PageIndex, page.PageIndex - 1);
        op.Apply(_store, _document.Id);
        if (_document.CanvasMode != CanvasMode.InfiniteCanvas)
            _undoRedo.Record(op);
        ReloadPagesFromStore();
        UpdateUndoRedoButtons();
    }

    private void OnSidebarMovePageDownClick(object sender, RoutedEventArgs e)
    {
        if (TglReadOnly.IsChecked == true || sender is not FrameworkElement fe || fe.Tag is not Guid pageId) return;
        var page = _document.Pages.FirstOrDefault(p => p.PageId == pageId);
        if (page == null || page.PageIndex >= _document.Pages.Count - 1) return;

        FlushPersistence();
        var op = new ReorderPageOperation(page.PageId, page.PageIndex, page.PageIndex + 1);
        op.Apply(_store, _document.Id);
        if (_document.CanvasMode != CanvasMode.InfiniteCanvas)
            _undoRedo.Record(op);
        ReloadPagesFromStore();
        UpdateUndoRedoButtons();
    }

    private void OnSidebarDeletePageClick(object sender, RoutedEventArgs e)
    {
        if (TglReadOnly.IsChecked == true || _document.Pages.Count <= 1 || sender is not FrameworkElement fe || fe.Tag is not Guid pageId) return;
        var page = _document.Pages.FirstOrDefault(p => p.PageId == pageId);
        if (page == null) return;

        FlushPersistence();
        var op = new DeletePageOperation(page.PageId, page.PageIndex);
        op.Apply(_store, _document.Id);
        if (_document.CanvasMode == CanvasMode.InfiniteCanvas)
            _infinitePageUndoRedo.Remove(page.PageId);
        else
            _undoRedo.Record(op);
        ReloadPagesFromStore();
        UpdateUndoRedoButtons();
    }

    private void AttachSwapChainToPanel(
        Microsoft.Graphics.Canvas.UI.Xaml.CanvasSwapChainPanel panel,
        Microsoft.Graphics.Canvas.CanvasSwapChain? sc)
    {
        if (_disposed) return;

        if (DispatcherQueue.HasThreadAccess)
        {
            panel.SwapChain = sc;
            return;
        }

        if (sc == null)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool enqueued = DispatcherQueue.TryEnqueue(() =>
            {
                try { panel.SwapChain = null; } catch { }
                finally { tcs.TrySetResult(); }
            });
            if (enqueued) tcs.Task.Wait(TimeSpan.FromMilliseconds(500));
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            try { panel.SwapChain = sc; } catch { }
        });
    }

    private static Color ArgbToOpaqueColor(uint argb) => Color.FromArgb(
        255,
        (byte)((argb >> 16) & 0xFF),
        (byte)((argb >> 8) & 0xFF),
        (byte)(argb & 0xFF));

    public void Dispose()
    {
        if (_disposed) return;
        PersistCurrentInfiniteCamera(synchronous: true);
        _disposed = true;
        _hudTimer.Stop();
        _inactiveTrimTimer.Stop();
        if (_renderingHooked)
        {
            _renderThread.OnFramePresented -= OnRenderFramePresented;
            _renderingHooked = false;
        }
        var pdfCts = Interlocked.Exchange(ref _pdfRenderCts, null);
        try { pdfCts?.Cancel(); } catch { }
        try { pdfCts?.Dispose(); } catch { }
        var thumbCts = Interlocked.Exchange(ref _thumbnailCts, null);
        try { thumbCts?.Cancel(); } catch { }
        try { thumbCts?.Dispose(); } catch { }
        _thumbnailRenderer.Dispose();
        ActualThemeChanged -= OnWorkspaceActualThemeChanged;
        if (_trackedXamlRoot != null)
        {
            _trackedXamlRoot.Changed -= OnXamlRootChanged;
            _trackedXamlRoot = null;
        }
        _inputAdapter?.Dispose();
        try
        {
            MainCanvasPanel.SwapChain = null;
            ZoomCanvasPanel.SwapChain = null;
        }
        catch { }
        _renderThread.Dispose();
        _handwritingOcr.Dispose();
        _persistChannel.Writer.TryComplete();
        try { _persistWorker.Wait(TimeSpan.FromSeconds(3)); } catch { }
        _pdfService.Dispose();
    }
}
