using System.Text.Json;
using System.Threading.Channels;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using UNotes.App.Input;
using UNotes.App.Rendering;
using UNotes.Core.Benchmarks;
using UNotes.Core.Model;
using UNotes.Core.Pdf;
using UNotes.Core.Storage;
using Windows.System;
using Windows.UI;

namespace UNotes.App.Views;

public sealed partial class WorkspaceView : UserControl, IDisposable
{
    private enum SidebarTab { Pages, Outlines, Bookmarks }

    private readonly SqliteStore _store;
    private readonly DocumentModel _document;
    private readonly RenderThread _renderThread;
    private readonly PdfService _pdfService = new();
    private readonly UndoRedoManager _undoRedo = new();
    private readonly Channel<Action> _persistChannel = Channel.CreateUnbounded<Action>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Task _persistWorker;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _hudTimer;

    private readonly PenPreset _penPreset = PenPreset.CreateDefaultPen();
    private readonly PenPreset _highlighterPreset = PenPreset.CreateDefaultHighlighter();

    private IInkInputAdapter? _inputAdapter;
    private StrokeTool _selectedPenTool = StrokeTool.FountainPen;
    private bool _isHighlighterActive;
    private int _activePageIndex;
    private SidebarTab _sidebarTab = SidebarTab.Pages;
    private IReadOnlyList<PdfOutlineItem> _pdfOutlines = Array.Empty<PdfOutlineItem>();
    private Color _pendingCustomColor = Color.FromArgb(255, 37, 99, 235);

    private volatile bool _isSpaceHeld;
    private volatile bool _disposed;
    private bool _started;
    private long _mainResizeGen;
    private long _zoomResizeGen;
    private XamlRoot? _trackedXamlRoot;
    private double _lastRasterizationScale = 1.0;

    public Guid DocumentId => _document.Id;
    public string DocumentTitle => _document.Title;

    public WorkspaceView(SqliteStore store, DocumentModel document, bool showHudByDefault = false)
    {
        _store = store;
        _document = document;
        InitializeComponent();

        TelemetryHud.Visibility = showHudByDefault ? Visibility.Visible : Visibility.Collapsed;
        TglTelemetryHud.IsChecked = showHudByDefault;
        TglCanvasMode.IsChecked = _document.CanvasMode == CanvasMode.InfiniteCanvas;
        TglScrollDirection.IsChecked = _document.ScrollDirection == ScrollDirection.Horizontal;
        TglScrollDirection.Content = _document.ScrollDirection == ScrollDirection.Horizontal ? "Horiz" : "Vert";

        _renderThread = new RenderThread(
            attachMainSwapChain: sc => AttachSwapChainToPanel(MainCanvasPanel, sc),
            attachZoomSwapChain: sc => AttachSwapChainToPanel(ZoomCanvasPanel, sc));

        _persistWorker = Task.Run(RunPersistenceLoopAsync);

        _renderThread.OnStrokeCommitted = HandleStrokeCommitted;
        _renderThread.OnEraseCommitted = HandleEraseCommitted;
        _renderThread.OnEraserAutoDeselected = HandleEraserAutoDeselected;

        MainCanvasPanel.Loaded += OnMainCanvasLoaded;
        MainCanvasPanel.Unloaded += OnMainCanvasUnloaded;
        MainCanvasPanel.SizeChanged += OnMainCanvasSizeChanged;
        ZoomCanvasPanel.SizeChanged += OnZoomCanvasSizeChanged;

        _hudTimer = DispatcherQueue.CreateTimer();
        _hudTimer.Interval = TimeSpan.FromMilliseconds(250);
        _hudTimer.Tick += (_, _) => UpdateHudText();

        SyncPresetVisuals();
        RebuildSidebar();
    }

    public void OnWindowFocusLost()
    {
        _isSpaceHeld = false;
        _renderThread.Commands.TryWrite(new FocusLostCmd());
    }

    public void HandleKeyDown(VirtualKey key, bool ctrlDown, bool shiftDown)
    {
        if (key == VirtualKey.Space) _isSpaceHeld = true;
        if (ctrlDown && key == VirtualKey.Z)
        {
            if (shiftDown) PerformRedo();
            else PerformUndo();
        }
        else if (ctrlDown && key == VirtualKey.Y)
        {
            PerformRedo();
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

        if (_started) return;
        _started = true;

        _renderThread.Start();
        AttachInputAdapter(useIndependent: true);
        _hudTimer.Start();

        float w = (float)Math.Max(64, MainCanvasPanel.ActualWidth);
        float h = (float)Math.Max(64, MainCanvasPanel.ActualHeight);
        _lastRasterizationScale = MainCanvasPanel.XamlRoot?.RasterizationScale ?? 1.0;
        float dpi = (float)(96.0 * _lastRasterizationScale);
        _renderThread.Commands.TryWrite(new ResizeCmd(w, h, dpi, Interlocked.Increment(ref _mainResizeGen), IsZoomWindow: false));

        // Push initial document state into RenderThread
        _renderThread.Commands.TryWrite(new SetCanvasModeCmd(_document.CanvasMode));
        _renderThread.Commands.TryWrite(new SetPaperStyleCmd(_document.PaperTemplate, _document.PaperColor));
        _renderThread.Commands.TryWrite(new SetPagesCmd(_document.Pages.ToList(), _document.ScrollDirection));
        if (_document.CanvasMode == CanvasMode.FixedPages)
        {
            _renderThread.Commands.TryWrite(new NavigateToPageCmd(0));
        }
        PushActivePenStyle();

        var existingStrokes = _document.Pages.SelectMany(p => p.Strokes).Where(s => !s.IsDeleted).ToList();
        if (existingStrokes.Count > 0)
        {
            _renderThread.Commands.TryWrite(new LoadStrokesCmd(existingStrokes, ReplaceExisting: true));
        }

        if (!string.IsNullOrWhiteSpace(_document.PdfPath) && File.Exists(_document.PdfPath))
        {
            await LoadPdfAsync(_document.PdfPath);
        }
    }

    public async Task RunAutomatedDiagnosticsAsync(AppLaunchOptions options)
    {
        TelemetryHud.Visibility = Visibility.Visible;
        TglTelemetryHud.IsChecked = true;

        if (options.Stress10k)
        {
            var strokes = StressFixtures.GenerateRealistic10kStrokes(10_000);
            _renderThread.Commands.TryWrite(new LoadStrokesCmd(strokes, ReplaceExisting: true));
        }

        if (!string.IsNullOrWhiteSpace(options.OpenPdfPath) && File.Exists(options.OpenPdfPath))
        {
            await LoadPdfAsync(options.OpenPdfPath);
        }

        // Wait for swap chain attach & warmup frames
        for (int i = 0; i < 40; i++)
        {
            if (_renderThread.LatestTelemetry.SwapChainAttached && _renderThread.LatestTelemetry.FramesRendered >= 3)
                break;
            await Task.Delay(50);
        }

        // Briefly enable Zoom Window to verify secondary camera path
        ZoomWindowHost.Visibility = Visibility.Visible;
        _renderThread.Commands.TryWrite(new SetZoomWindowEnabledCmd(true));
        await Task.Delay(120);

        // Drive steady-state 60-frame continuous wet handwriting pass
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
            TglScrollDirection, TglReadOnly, TglZoomAutoAdvance, TglTelemetryHud
        };
        var automationIds = expectedIds
            .Select(AutomationProperties.GetAutomationId)
            .Where(id => !string.IsNullOrEmpty(id))
            .ToArray();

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

    private async Task RunPersistenceLoopAsync()
    {
        var reader = _persistChannel.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (reader.TryRead(out var work))
            {
                try
                {
                    work();
                }
                catch
                {
                    // Keep background writer resilient even if ephemeral benchmark DB is busy
                }
            }
        }
    }

    private void EnqueuePersist(Action work)
    {
        _persistChannel.Writer.TryWrite(work);
    }

    private void FlushPersistence()
    {
        using var gate = new ManualResetEventSlim(false);
        if (_persistChannel.Writer.TryWrite(() => gate.Set()))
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
            _undoRedo.Record(op);
            UpdateUndoRedoButtons();
            EnqueuePersist(() => _store.UpsertStroke(_document.Id, stroke, resolvedPageId));
        });
    }

    private void HandleEraseCommitted(IReadOnlyList<Stroke> removed, IReadOnlyList<Stroke> addedFragments)
    {
        if (_disposed) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;
            var pageIdsByIndex = new Dictionary<int, Guid>(_document.Pages.Count);
            foreach (var p in _document.Pages)
            {
                pageIdsByIndex[p.PageIndex] = p.PageId;
            }

            Guid? primaryPageId = null;
            if (addedFragments.Count > 0 && pageIdsByIndex.TryGetValue(addedFragments[0].PageIndex, out var fpId))
            {
                primaryPageId = fpId;
            }
            else if (removed.Count > 0 && pageIdsByIndex.TryGetValue(removed[0].PageIndex, out var rpId))
            {
                primaryPageId = rpId;
            }

            var op = new EraseBatchOperation(removed, addedFragments, primaryPageId, pageIdsByIndex);
            _undoRedo.Record(op);
            UpdateUndoRedoButtons();
            EnqueuePersist(() =>
            {
                _store.ExecuteInTransaction(() =>
                {
                    foreach (var s in removed)
                    {
                        _store.SetStrokeDeleted(s.Id, true);
                    }
                    foreach (var f in addedFragments)
                    {
                        Guid? fragPageId = pageIdsByIndex.TryGetValue(f.PageIndex, out var mapped) ? mapped : primaryPageId;
                        _store.UpsertStroke(_document.Id, f, fragPageId);
                    }
                });
            });
        });
    }

    private void HandleEraserAutoDeselected()
    {
        DispatcherQueue.TryEnqueue(SyncPresetVisuals);
    }

    private void PerformUndo()
    {
        if (!_undoRedo.CanUndo) return;
        FlushPersistence();
        var added = new List<Stroke>();
        var deleted = new List<Guid>();
        bool ok = _undoRedo.Undo(_store, _document.Id, s => added.Add(s.Clone(isDeleted: false)), id => deleted.Add(id));
        if (!ok) return;

        if (added.Count > 0 || deleted.Count > 0)
        {
            _renderThread.Commands.TryWrite(new ApplyStrokeMutationCmd(added, deleted));
        }
        else
        {
            ReloadPagesFromStore();
        }
        UpdateUndoRedoButtons();
    }

    private void PerformRedo()
    {
        if (!_undoRedo.CanRedo) return;
        FlushPersistence();
        var added = new List<Stroke>();
        var deleted = new List<Guid>();
        bool ok = _undoRedo.Redo(_store, _document.Id, s => added.Add(s.Clone(isDeleted: false)), id => deleted.Add(id));
        if (!ok) return;

        if (added.Count > 0 || deleted.Count > 0)
        {
            _renderThread.Commands.TryWrite(new ApplyStrokeMutationCmd(added, deleted));
        }
        else
        {
            ReloadPagesFromStore();
        }
        UpdateUndoRedoButtons();
    }

    private void UpdateUndoRedoButtons()
    {
        BtnUndo.IsEnabled = _undoRedo.CanUndo;
        BtnRedo.IsEnabled = _undoRedo.CanRedo;
    }

    private void ReloadPagesFromStore()
    {
        FlushPersistence();
        var freshPages = _store.LoadPages(_document.Id, includeDeleted: false);
        _document.Pages.Clear();
        _document.Pages.AddRange(freshPages);
        if (_document.Pages.Count == 0)
        {
            var p = _store.AddPage(_document.Id, 0);
            _document.Pages.Add(p);
        }
        var freshStrokes = _store.LoadStrokes(_document.Id, includeDeleted: false);
        var byIndex = _document.Pages.ToDictionary(p => p.PageIndex);
        foreach (var s in freshStrokes)
        {
            if (byIndex.TryGetValue(s.PageIndex, out var page))
            {
                page.Strokes.Add(s);
            }
        }
        _activePageIndex = Math.Clamp(_activePageIndex, 0, _document.Pages.Count - 1);
        _renderThread.Commands.TryWrite(new SetPagesCmd(_document.Pages.ToList(), _document.ScrollDirection));
        _renderThread.Commands.TryWrite(new LoadStrokesCmd(freshStrokes, ReplaceExisting: true));
        RebuildSidebar();
    }

    private void OnMainCanvasUnloaded(object sender, RoutedEventArgs e)
    {
        if (_trackedXamlRoot != null)
        {
            _trackedXamlRoot.Changed -= OnXamlRootChanged;
            _trackedXamlRoot = null;
        }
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

        if (useIndependent)
        {
            var indep = new IndependentInputAdapter(MainCanvasPanel, _renderThread.Inputs, () => _isSpaceHeld);
            indep.Start();
            if (indep.IsInitialized)
            {
                _inputAdapter = indep;
                return;
            }
            indep.Dispose();
        }

        var fallback = new UiThreadInputAdapter(MainCanvasPanel, _renderThread.Inputs, () => _isSpaceHeld);
        fallback.Start();
        _inputAdapter = fallback;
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

    private async Task LoadPdfAsync(string pdfPath)
    {
        try
        {
            var info = await _pdfService.OpenAsync(pdfPath);
            _pdfOutlines = info.Outlines;
            if (info.PageCount > 0)
            {
                var tile = await _pdfService.RenderPageBgraAsync(0, 794, 1123);
                _renderThread.Commands.TryWrite(new SetPdfBackgroundCmd(tile));
            }
            RebuildSidebar();
        }
        catch (Exception ex)
        {
            TelemetryText.Text = $"PDF load error: {ex.Message}";
        }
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
        ActivePenLabel.Text = label;
        _renderThread.Commands.TryWrite(new SetToolCmd(tool, IsEraser: false));
        PushActivePenStyle();
        SyncPresetVisuals();
    }

    private void OnToolPenClick(SplitButton sender, SplitButtonClickEventArgs args) =>
        SelectPenTool(_selectedPenTool, ActivePenLabel.Text);

    private void OnSelectFountainPenClick(object sender, RoutedEventArgs e) => SelectPenTool(StrokeTool.FountainPen, "Fountain");
    private void OnSelectBallPenClick(object sender, RoutedEventArgs e) => SelectPenTool(StrokeTool.BallPen, "Ball");
    private void OnSelectBrushPenClick(object sender, RoutedEventArgs e) => SelectPenTool(StrokeTool.BrushPen, "Brush");
    private void OnSelectPencilClick(object sender, RoutedEventArgs e) => SelectPenTool(StrokeTool.Pencil, "Pencil");

    private void OnToolHighlighterClick(SplitButton sender, SplitButtonClickEventArgs args)
    {
        _isHighlighterActive = true;
        _renderThread.Commands.TryWrite(new SetToolCmd(StrokeTool.Highlighter, IsEraser: false));
        PushActivePenStyle();
        SyncPresetVisuals();
    }

    private void OnHighlighterSnapToggled(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new SetHighlighterSnapCmd(TglHighlighterSnap.IsOn));

    private void OnToolStrokeEraserClick(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new SetEraserModeCmd(EraserMode.Stroke));

    private void OnToolPrecisionEraserClick(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new SetEraserModeCmd(EraserMode.Precision));

    private void OnToolStandardEraserClick(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new SetEraserModeCmd(EraserMode.Standard));

    private void OnToggleHighlighterOnlyClick(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new SetHighlighterOnlyCmd(TglHighlighterOnly.IsChecked == true));

    private void OnAutoDeselectEraserToggled(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new SetAutoDeselectEraserCmd(TglAutoDeselectEraser.IsOn));

    private void OnClearPageClick(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new ClearPageCmd(_activePageIndex));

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

    private void OnCustomColorChanged(ColorPicker sender, ColorChangedEventArgs args)
    {
        _pendingCustomColor = args.NewColor;
    }

    private void OnApplyCustomColorClick(object sender, RoutedEventArgs e)
    {
        byte alpha = _isHighlighterActive ? (byte)0x66 : (byte)0xFF;
        uint argb = ((uint)alpha << 24) | ((uint)_pendingCustomColor.R << 16) | ((uint)_pendingCustomColor.G << 8) | _pendingCustomColor.B;
        ActivePreset.ColorPresets[ActivePreset.SelectedColorIndex] = argb;
        PushActivePenStyle();
        SyncPresetVisuals();
    }

    private void SelectThicknessSlot(int slot)
    {
        ActivePreset.SelectedThicknessIndex = slot;
        ThicknessSlider.Value = ActivePreset.ActiveThickness;
        PushActivePenStyle();
        SyncPresetVisuals();
    }

    private void OnThickness0Click(object sender, RoutedEventArgs e) => SelectThicknessSlot(0);
    private void OnThickness1Click(object sender, RoutedEventArgs e) => SelectThicknessSlot(1);
    private void OnThickness2Click(object sender, RoutedEventArgs e) => SelectThicknessSlot(2);

    private void OnThicknessSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (ThicknessSliderLabel == null || _renderThread == null) return;
        float val = (float)e.NewValue;
        ThicknessSliderLabel.Text = $"Thickness: {val:F1} pt";
        ActivePreset.ThicknessPresets[ActivePreset.SelectedThicknessIndex] = val;
        PushActivePenStyle();
    }

    private void PushActivePenStyle()
    {
        if (_renderThread == null) return;
        _renderThread.Commands.TryWrite(new SetPenStyleCmd(
            _penPreset.ActiveColorArgb, _penPreset.ActiveThickness, 0.55f, ForHighlighter: false));
        _renderThread.Commands.TryWrite(new SetPenStyleCmd(
            _highlighterPreset.ActiveColorArgb, _highlighterPreset.ActiveThickness, 0.55f, ForHighlighter: true));
    }

    private void SyncPresetVisuals()
    {
        var p = ActivePreset;
        ColorDot0.Fill = new SolidColorBrush(ArgbToOpaqueColor(p.ColorPresets[0]));
        ColorDot1.Fill = new SolidColorBrush(ArgbToOpaqueColor(p.ColorPresets[1]));
        ColorDot2.Fill = new SolidColorBrush(ArgbToOpaqueColor(p.ColorPresets[2]));

        var selectedBorder = new SolidColorBrush(Color.FromArgb(255, 37, 99, 235));
        var normalBorder = new SolidColorBrush(Colors.Transparent);

        BtnColorPreset0.BorderBrush = p.SelectedColorIndex == 0 ? selectedBorder : normalBorder;
        BtnColorPreset1.BorderBrush = p.SelectedColorIndex == 1 ? selectedBorder : normalBorder;
        BtnColorPreset2.BorderBrush = p.SelectedColorIndex == 2 ? selectedBorder : normalBorder;
        BtnColorPreset0.BorderThickness = new Thickness(p.SelectedColorIndex == 0 ? 2 : 0);
        BtnColorPreset1.BorderThickness = new Thickness(p.SelectedColorIndex == 1 ? 2 : 0);
        BtnColorPreset2.BorderThickness = new Thickness(p.SelectedColorIndex == 2 ? 2 : 0);

        BtnThickness0.BorderBrush = p.SelectedThicknessIndex == 0 ? selectedBorder : normalBorder;
        BtnThickness1.BorderBrush = p.SelectedThicknessIndex == 1 ? selectedBorder : normalBorder;
        BtnThickness2.BorderBrush = p.SelectedThicknessIndex == 2 ? selectedBorder : normalBorder;
        BtnThickness0.BorderThickness = new Thickness(p.SelectedThicknessIndex == 0 ? 2 : 0);
        BtnThickness1.BorderThickness = new Thickness(p.SelectedThicknessIndex == 1 ? 2 : 0);
        BtnThickness2.BorderThickness = new Thickness(p.SelectedThicknessIndex == 2 ? 2 : 0);
    }

    private void OnToggleScrollDirectionClick(object sender, RoutedEventArgs e)
    {
        FlushPersistence();
        bool horiz = TglScrollDirection.IsChecked == true;
        _document.ScrollDirection = horiz ? ScrollDirection.Horizontal : ScrollDirection.Vertical;
        TglScrollDirection.Content = horiz ? "Horiz" : "Vert";
        _store.SetNotebookScrollDirection(_document.Id, _document.ScrollDirection);
        ReloadPagesFromStore();
    }

    private void OnToggleCanvasModeClick(object sender, RoutedEventArgs e)
    {
        var mode = TglCanvasMode.IsChecked == true ? CanvasMode.InfiniteCanvas : CanvasMode.FixedPages;
        _document.CanvasMode = mode;
        _renderThread.Commands.TryWrite(new SetCanvasModeCmd(mode));
    }

    private void OnToggleReadOnlyClick(object sender, RoutedEventArgs e)
    {
        bool readOnly = TglReadOnly.IsChecked == true;
        EditingToolsPanel.Visibility = readOnly ? Visibility.Collapsed : Visibility.Visible;
        _renderThread.Commands.TryWrite(new SetReadOnlyCmd(readOnly));
    }

    private void OnToggleZoomWindowClick(object sender, RoutedEventArgs e)
    {
        bool show = TglZoomWindow.IsChecked == true;
        ZoomWindowHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        _renderThread.Commands.TryWrite(new SetZoomWindowEnabledCmd(show));
    }

    private void OnToggleZoomAutoAdvanceClick(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new SetZoomAutoAdvanceCmd(TglZoomAutoAdvance.IsChecked == true));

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
        _renderThread.Commands.TryWrite(new LoadStrokesCmd(strokes, ReplaceExisting: true));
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
        TelemetryText.Text = $"Exported vector PDF ({exportPages.Count}p): {outPath}";
    }

    private void OnToggleIndependentInputClick(object sender, RoutedEventArgs e) =>
        AttachInputAdapter(TglIndependentInput.IsChecked == true);

    private void OnToggleTelemetryHudClick(object sender, RoutedEventArgs e) =>
        TelemetryHud.Visibility = TglTelemetryHud.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

    // -------------------------------------------------------------------------
    // Collapsible Left Sidebar (Pages / Outlines / Bookmarks)
    // -------------------------------------------------------------------------

    private void OnTogglePageSidebarClick(object sender, RoutedEventArgs e)
    {
        PageSidebar.Visibility = TglPageSidebar.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (PageSidebar.Visibility == Visibility.Visible) RebuildSidebar();
    }

    private void OnSidebarPagesTabClick(object sender, RoutedEventArgs e) { _sidebarTab = SidebarTab.Pages; RebuildSidebar(); }
    private void OnSidebarOutlinesTabClick(object sender, RoutedEventArgs e) { _sidebarTab = SidebarTab.Outlines; RebuildSidebar(); }
    private void OnSidebarBookmarksTabClick(object sender, RoutedEventArgs e) { _sidebarTab = SidebarTab.Bookmarks; RebuildSidebar(); }

    private void AddPageAt(int index)
    {
        FlushPersistence();
        var templateSrc = _document.Pages.ElementAtOrDefault(_activePageIndex);
        var page = templateSrc != null
            ? templateSrc.CloneMetadata(index)
            : new PageModel { NotebookId = _document.Id, PageIndex = index, Template = _document.PaperTemplate, PaperColor = _document.PaperColor };
        page.PageIndex = index;

        var op = new AddPageOperation(page);
        op.Apply(_store, _document.Id);
        _undoRedo.Record(op);
        _activePageIndex = index;
        ReloadPagesFromStore();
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
        ReloadPagesFromStore();
        _renderThread.Commands.TryWrite(new NavigateToPageCmd(_activePageIndex));
    }

    private void OnRotateCurrentPageClick(object sender, RoutedEventArgs e)
    {
        FlushPersistence();
        var cur = _document.Pages.ElementAtOrDefault(_activePageIndex);
        if (cur == null) return;
        var op = new RotatePageOperation(cur.PageId, 90);
        op.Apply(_store, _document.Id);
        _undoRedo.Record(op);
        ReloadPagesFromStore();
        UpdateUndoRedoButtons();
    }

    private void RebuildSidebar()
    {
        SidebarItemsHost.Children.Clear();
        PageActionsBar.Visibility = _sidebarTab == SidebarTab.Pages ? Visibility.Visible : Visibility.Collapsed;

        var activeBg = new SolidColorBrush(Color.FromArgb(255, 219, 234, 254));
        var normalBg = new SolidColorBrush(Colors.Transparent);
        BtnSidebarPages.Background = _sidebarTab == SidebarTab.Pages ? activeBg : normalBg;
        BtnSidebarOutlines.Background = _sidebarTab == SidebarTab.Outlines ? activeBg : normalBg;
        BtnSidebarBookmarks.Background = _sidebarTab == SidebarTab.Bookmarks ? activeBg : normalBg;

        if (_sidebarTab == SidebarTab.Pages)
        {
            foreach (var p in _document.Pages)
            {
                SidebarItemsHost.Children.Add(BuildPageThumbnailCard(p));
            }
        }
        else if (_sidebarTab == SidebarTab.Bookmarks)
        {
            var bookmarked = _document.Pages.Where(p => p.IsBookmarked).ToList();
            if (bookmarked.Count == 0)
            {
                SidebarItemsHost.Children.Add(new TextBlock
                {
                    Text = "No bookmarked pages yet. Click the ★ on any page thumbnail to save it here.",
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 100, 116, 139)),
                    Margin = new Thickness(4, 12, 4, 0)
                });
            }
            else
            {
                foreach (var p in bookmarked)
                {
                    SidebarItemsHost.Children.Add(BuildPageThumbnailCard(p));
                }
            }
        }
        else
        {
            if (_pdfOutlines.Count == 0)
            {
                SidebarItemsHost.Children.Add(new TextBlock
                {
                    Text = "No PDF outline available for this document.",
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 100, 116, 139)),
                    Margin = new Thickness(4, 12, 4, 0)
                });
            }
            else
            {
                AppendOutlineItems(_pdfOutlines, depth: 0);
            }
        }
    }

    private void AppendOutlineItems(IReadOnlyList<PdfOutlineItem> items, int depth)
    {
        foreach (var item in items)
        {
            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(8 + depth * 12, 6, 8, 6),
                CornerRadius = new CornerRadius(6),
                Content = $"{item.Title}  (p.{Math.Max(1, item.PageIndex + 1)})",
                FontSize = 12
            };
            int targetPage = Math.Max(0, item.PageIndex);
            btn.Click += (_, _) =>
            {
                _activePageIndex = Math.Clamp(targetPage, 0, Math.Max(0, _document.Pages.Count - 1));
                _renderThread.Commands.TryWrite(new NavigateToPageCmd(_activePageIndex));
            };
            SidebarItemsHost.Children.Add(btn);
            if (item.Children.Count > 0)
            {
                AppendOutlineItems(item.Children, depth + 1);
            }
        }
    }

    private Border BuildPageThumbnailCard(PageModel page)
    {
        bool isCurrent = page.PageIndex == _activePageIndex;
        var paperBg = page.PaperColor switch
        {
            PaperColor.Cream => Color.FromArgb(255, 253, 248, 236),
            PaperColor.Dark => Color.FromArgb(255, 30, 36, 48),
            _ => Colors.White
        };

        var card = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8),
            Background = new SolidColorBrush(isCurrent ? Color.FromArgb(255, 239, 246, 255) : Colors.White),
            BorderBrush = new SolidColorBrush(isCurrent ? Color.FromArgb(255, 37, 99, 235) : Color.FromArgb(255, 226, 232, 240)),
            BorderThickness = new Thickness(isCurrent ? 2 : 1)
        };

        var stack = new StackPanel { Spacing = 6 };

        // Mini paper thumbnail preview
        var thumb = new Border
        {
            Height = 76,
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(paperBg),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 203, 213, 225)),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = $"{page.Template} · {page.RotationDegrees}°",
                FontSize = 11,
                Foreground = new SolidColorBrush(page.PaperColor == PaperColor.Dark ? Color.FromArgb(255, 148, 163, 184) : Color.FromArgb(255, 100, 116, 139)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        thumb.Tapped += (_, _) =>
        {
            _activePageIndex = page.PageIndex;
            _renderThread.Commands.TryWrite(new NavigateToPageCmd(page.PageIndex));
            RebuildSidebar();
        };
        stack.Children.Add(thumb);

        // Footer row: Page N + Bookmark + Up/Down/Delete
        var row = new Grid();
        row.Children.Add(new TextBlock
        {
            Text = $"Page {page.PageIndex + 1}",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 2 };

        var bmBtn = new Button
        {
            Content = page.IsBookmarked ? "★" : "☆",
            Padding = new Thickness(5, 2, 5, 2),
            FontSize = 11,
            Foreground = new SolidColorBrush(page.IsBookmarked ? Color.FromArgb(255, 234, 179, 8) : Color.FromArgb(255, 100, 116, 139))
        };
        bmBtn.Click += (_, _) =>
        {
            page.IsBookmarked = !page.IsBookmarked;
            _store.SetPageBookmarked(page.PageId, page.IsBookmarked);
            RebuildSidebar();
        };
        actions.Children.Add(bmBtn);

        if (page.PageIndex > 0)
        {
            var upBtn = new Button { Content = "↑", Padding = new Thickness(5, 2, 5, 2), FontSize = 11 };
            upBtn.Click += (_, _) =>
            {
                FlushPersistence();
                var op = new ReorderPageOperation(page.PageId, page.PageIndex, page.PageIndex - 1);
                op.Apply(_store, _document.Id);
                _undoRedo.Record(op);
                ReloadPagesFromStore();
                UpdateUndoRedoButtons();
            };
            actions.Children.Add(upBtn);
        }

        if (page.PageIndex < _document.Pages.Count - 1)
        {
            var dnBtn = new Button { Content = "↓", Padding = new Thickness(5, 2, 5, 2), FontSize = 11 };
            dnBtn.Click += (_, _) =>
            {
                FlushPersistence();
                var op = new ReorderPageOperation(page.PageId, page.PageIndex, page.PageIndex + 1);
                op.Apply(_store, _document.Id);
                _undoRedo.Record(op);
                ReloadPagesFromStore();
                UpdateUndoRedoButtons();
            };
            actions.Children.Add(dnBtn);
        }

        if (_document.Pages.Count > 1)
        {
            var delBtn = new Button { Content = "✕", Padding = new Thickness(5, 2, 5, 2), FontSize = 11, Foreground = new SolidColorBrush(Color.FromArgb(255, 220, 38, 38)) };
            delBtn.Click += (_, _) =>
            {
                FlushPersistence();
                var op = new DeletePageOperation(page.PageId, page.PageIndex);
                op.Apply(_store, _document.Id);
                _undoRedo.Record(op);
                ReloadPagesFromStore();
                UpdateUndoRedoButtons();
            };
            actions.Children.Add(delBtn);
        }

        row.Children.Add(actions);
        stack.Children.Add(row);

        card.Child = stack;
        return card;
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
        _disposed = true;
        _hudTimer.Stop();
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
        _persistChannel.Writer.TryComplete();
        try { _persistWorker.Wait(TimeSpan.FromSeconds(3)); } catch { }
        _pdfService.Dispose();
    }
}
