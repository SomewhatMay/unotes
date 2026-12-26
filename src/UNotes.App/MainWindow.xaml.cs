using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using UNotes.App.Input;
using UNotes.App.Rendering;
using UNotes.Core.Benchmarks;
using UNotes.Core.Model;
using UNotes.Core.Pdf;
using Windows.System;

namespace UNotes.App;

public sealed partial class MainWindow : Window
{
    private readonly AppLaunchOptions _options;
    private readonly RenderThread _renderThread;
    private readonly PdfService _pdfService = new();
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _hudTimer;

    private IInkInputAdapter? _inputAdapter;
    private bool _useIndependentInput = true;
    private volatile bool _isSpaceHeld;
    private volatile bool _windowClosing;
    private long _mainResizeGen;
    private long _zoomResizeGen;
    private string? _activePdfPath;

    public MainWindow(AppLaunchOptions options)
    {
        _options = options;
        InitializeComponent();

        _renderThread = new RenderThread(
            attachMainSwapChain: sc => AttachSwapChainToPanel(MainCanvasPanel, sc),
            attachZoomSwapChain: sc => AttachSwapChainToPanel(ZoomCanvasPanel, sc));

        MainCanvasPanel.Loaded += OnMainCanvasLoaded;
        MainCanvasPanel.SizeChanged += OnMainCanvasSizeChanged;
        ZoomCanvasPanel.SizeChanged += OnZoomCanvasSizeChanged;
        Activated += OnWindowActivated;
        Closed += OnWindowClosed;

        Content.KeyDown += OnKeyDown;
        Content.KeyUp += OnKeyUp;

        _hudTimer = DispatcherQueue.CreateTimer();
        _hudTimer.Interval = TimeSpan.FromMilliseconds(250);
        _hudTimer.Tick += (_, _) => UpdateHudText();
    }

    private async void OnMainCanvasLoaded(object sender, RoutedEventArgs e)
    {
        _renderThread.Start();
        AttachInputAdapter(useIndependent: true);
        _hudTimer.Start();

        float w = (float)Math.Max(64, MainCanvasPanel.ActualWidth);
        float h = (float)Math.Max(64, MainCanvasPanel.ActualHeight);
        float dpi = (float)(96.0 * (MainCanvasPanel.XamlRoot?.RasterizationScale ?? 1.0));
        _renderThread.Commands.TryWrite(new ResizeCmd(w, h, dpi, Interlocked.Increment(ref _mainResizeGen), IsZoomWindow: false));

        if (_options.Stress10k)
        {
            var strokes = StressFixtures.GenerateRealistic10kStrokes(10_000);
            _renderThread.Commands.TryWrite(new LoadStrokesCmd(strokes, ReplaceExisting: true));
        }

        if (!string.IsNullOrWhiteSpace(_options.OpenPdfPath) && File.Exists(_options.OpenPdfPath))
        {
            await LoadPdfAsync(_options.OpenPdfPath);
        }

        if (_options.Benchmark || !string.IsNullOrWhiteSpace(_options.DiagnosticsOutPath) || _options.ExitAfterDiagnostics)
        {
            await RunAutomatedDiagnosticsAsync();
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

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            _isSpaceHeld = false;
            _renderThread.Commands.TryWrite(new FocusLostCmd());
        }
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Space) _isSpaceHeld = true;
    }

    private void OnKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Space) _isSpaceHeld = false;
    }

    private void AttachInputAdapter(bool useIndependent)
    {
        _inputAdapter?.Dispose();
        _useIndependentInput = useIndependent;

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
        var t = _renderThread.LatestTelemetry;
        TelemetryText.Text =
            $"Tool: {t.ActiveToolLabel} | Mode: {t.CanvasMode} | Input: {_inputAdapter?.Name ?? "None"} ({t.InputHz:F0} Hz)\n" +
            $"Frame ms p50={t.FrameP50Ms:F2}  p95={t.FrameP95Ms:F2}  p99={t.FrameP99Ms:F2} | Erase={t.LastEraseMs:F3} ms | DirtyTiles={t.LastDirtyTiles}\n" +
            $"Strokes={t.ActiveStrokeCount} | Tiles={t.ResidentTileCount} | VRAM={t.ResidentVramMb:F1} MB | Frames={t.FramesRendered}";
    }

    private async Task LoadPdfAsync(string pdfPath)
    {
        try
        {
            var info = await _pdfService.OpenAsync(pdfPath);
            _activePdfPath = pdfPath;
            if (info.PageCount > 0)
            {
                var tile = await _pdfService.RenderPageBgraAsync(0, 794, 1123);
                _renderThread.Commands.TryWrite(new SetPdfBackgroundCmd(tile));
            }
        }
        catch (Exception ex)
        {
            TelemetryText.Text = $"PDF load error: {ex.Message}";
        }
    }

    private async Task RunAutomatedDiagnosticsAsync()
    {
        // Let swap chain attach and warm up initial viewport tiles (including 10k strokes if enabled)
        for (int i = 0; i < 30; i++)
        {
            if (_renderThread.LatestTelemetry.SwapChainAttached && _renderThread.LatestTelemetry.FramesRendered >= 3)
                break;
            await Task.Delay(50);
        }

        // Turn zoom window on briefly to verify secondary camera path
        ZoomWindowHost.Visibility = Visibility.Visible;
        _renderThread.Commands.TryWrite(new SetZoomWindowEnabledCmd(true));
        await Task.Delay(120);

        // Reset steady-state frame stats and drive a real 60-frame continuous wet-stroke handwriting pass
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

        // Wait briefly for final frames to settle
        for (int i = 0; i < 20; i++)
        {
            if (_renderThread.LatestTelemetry.FramesRendered >= startFrames + 30)
                break;
            await Task.Delay(15);
        }

        // Capture steady-state handwriting frame stats before device-lost simulation
        var steadySnap = _renderThread.LatestTelemetry;

        // Run deterministic 10k-stroke Stroke & Precision erase benchmarks
        var fixture10k = StressFixtures.GenerateRealistic10kStrokes(10_000);
        var strokeErase = await Task.Run(() => GestureReplayer.RunEraseReplay(fixture10k, EraserMode.Stroke, false, 240));
        var precisionErase = await Task.Run(() => GestureReplayer.RunEraseReplay(fixture10k, EraserMode.Precision, false, 240));

        bool deviceLostOk = true;
        double deviceLostMs = 0.0;
        if (_options.SimulateDeviceLost)
        {
            var tcs = new TaskCompletionSource<(bool Succeeded, double ElapsedMs)>(TaskCreationOptions.RunContinuationsAsynchronously);
            _renderThread.Commands.TryWrite(new SimulateDeviceLostCmd(tcs));
            (deviceLostOk, deviceLostMs) = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        // Verify all toolbar AutomationIds exist in visual tree
        var expectedIds = new FrameworkElement[]
        {
            BtnPen, BtnHighlighter, BtnStrokeEraser, BtnPrecisionEraser, TglHighlighterOnly,
            TglCanvasMode, BtnOpenPdf, BtnLoad10k, BtnClearPage, BtnExportPdf,
            TglIndependentInput, TglZoomWindow, ZoomWindowHost, TelemetryHud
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
            deviceLostSimulated = _options.SimulateDeviceLost,
            deviceLostRecoverySucceeded = deviceLostOk,
            deviceLostRecoveryMs = Math.Round(deviceLostMs, 2),
            automationIdsPresent = automationIds
        };

        if (!string.IsNullOrWhiteSpace(_options.DiagnosticsOutPath))
        {
            var dir = Path.GetDirectoryName(_options.DiagnosticsOutPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(_options.DiagnosticsOutPath, json);
        }

        if (_options.ExitAfterDiagnostics)
        {
            Close();
        }
    }

    // Toolbar handlers
    private void OnToolPenClick(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new SetToolCmd(StrokeTool.FountainPen, IsEraser: false));

    private void OnToolHighlighterClick(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new SetToolCmd(StrokeTool.Highlighter, IsEraser: false));

    private void OnToolStrokeEraserClick(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new SetEraserModeCmd(EraserMode.Stroke));

    private void OnToolPrecisionEraserClick(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new SetEraserModeCmd(EraserMode.Precision));

    private void OnToggleHighlighterOnlyClick(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new SetHighlighterOnlyCmd(TglHighlighterOnly.IsChecked == true));

    private void OnToggleCanvasModeClick(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new SetCanvasModeCmd(
            TglCanvasMode.IsChecked == true ? CanvasMode.InfiniteCanvas : CanvasMode.FixedPages));

    private async void OnOpenPdfClick(object sender, RoutedEventArgs e)
    {
        // Generate & open a local 300-page fixture if no PDF is selected, for instant spike testing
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

    private void OnClearPageClick(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new ClearPageCmd());

    private async void OnExportPdfClick(object sender, RoutedEventArgs e)
    {
        var tcs = new TaskCompletionSource<IReadOnlyList<Stroke>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _renderThread.Commands.TryWrite(new SnapshotDocumentCmd(tcs));
        var strokes = await tcs.Task;

        var page = new PageModel { PageIndex = 0, Width = 794, Height = 1123 };
        page.Strokes.AddRange(strokes);

        Dictionary<int, string>? texts = null;
        if (_pdfService.IsOpen && _pdfService.PageCount > 0)
        {
            var pt = await _pdfService.ExtractPageTextAsync(0);
            texts = new Dictionary<int, string> { [0] = pt.Text };
        }

        string outPath = Path.Combine(Path.GetTempPath(), $"unotes-export-{DateTime.Now:HHmmss}.pdf");
        await Task.Run(() => PdfVectorExporter.ExportAnnotatedPdf(outPath, [page], texts));
        TelemetryText.Text = $"Exported vector PDF: {outPath}";
    }

    private void OnToggleIndependentInputClick(object sender, RoutedEventArgs e) =>
        AttachInputAdapter(TglIndependentInput.IsChecked == true);

    private void OnToggleZoomWindowClick(object sender, RoutedEventArgs e)
    {
        bool show = TglZoomWindow.IsChecked == true;
        ZoomWindowHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        _renderThread.Commands.TryWrite(new SetZoomWindowEnabledCmd(show));
    }

    private void OnZoomAdvanceClick(object sender, RoutedEventArgs e) =>
        _renderThread.Commands.TryWrite(new AdvanceZoomWindowCmd(120, 0));

    private void OnZoomCloseClick(object sender, RoutedEventArgs e)
    {
        TglZoomWindow.IsChecked = false;
        ZoomWindowHost.Visibility = Visibility.Collapsed;
        _renderThread.Commands.TryWrite(new SetZoomWindowEnabledCmd(false));
    }

    private void AttachSwapChainToPanel(
        Microsoft.Graphics.Canvas.UI.Xaml.CanvasSwapChainPanel panel,
        Microsoft.Graphics.Canvas.CanvasSwapChain? sc)
    {
        if (_windowClosing) return;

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
                try
                {
                    panel.SwapChain = null;
                }
                catch
                {
                    // Ignore if panel is already tearing down
                }
                finally
                {
                    tcs.TrySetResult();
                }
            });
            if (enqueued)
            {
                tcs.Task.Wait(TimeSpan.FromMilliseconds(500));
            }
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_windowClosing) return;
            try
            {
                panel.SwapChain = sc;
            }
            catch
            {
                // Ignore if window is closing
            }
        });
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _windowClosing = true;
        _hudTimer.Stop();
        _inputAdapter?.Dispose();
        MainCanvasPanel.SwapChain = null;
        ZoomCanvasPanel.SwapChain = null;
        _renderThread.Dispose();
        _pdfService.Dispose();
    }
}
