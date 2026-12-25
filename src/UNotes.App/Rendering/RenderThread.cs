using System.Diagnostics;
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
/// Owns TiledInkRenderer, RTreeIndex, EraseEngine, ViewportCamera, and ZoomCamera.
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
    private readonly List<Stroke> _strokes = new();

    private readonly ViewportCamera _mainCamera = new();
    private readonly ViewportCamera _zoomCamera = new() { ViewportWidthDip = 420, ViewportHeightDip = 200 };

    private StrokeTool _activeTool = StrokeTool.FountainPen;
    private EraserMode _eraserMode = EraserMode.Stroke;
    private bool _highlighterOnly;
    private bool _zoomWindowEnabled;
    private PaperTemplate _paperTemplate = PaperTemplate.Ruled;
    private long _nextZOrder = 1;
    private long _latestMainResizeGen;
    private long _latestZoomResizeGen;

    // Wet active stroke state
    private readonly List<(double X, double Y, float Pressure, float TiltX, float TiltY, long TsUs)> _wetPoints = new(256);
    private Stroke? _wetStrokePreview;
    private bool _isErasing;
    private double _lastEraseWorldX;
    private double _lastEraseWorldY;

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

    public RenderThread(
        Action<CanvasSwapChain?> attachMainSwapChain,
        Action<CanvasSwapChain?> attachZoomSwapChain)
    {
        _renderer = new TiledInkRenderer(attachMainSwapChain, attachZoomSwapChain);
        _zoomCamera.SetZoomDirect(2.5);
        _zoomCamera.WorldX = 60;
        _zoomCamera.WorldY = 60;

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

                // Drain control commands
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

                // Drain raw input samples
                while (_inputChannel.Reader.TryRead(out var sample))
                {
                    processedAny = true;
                    _inputSamplesInWindow++;
                    HandleInputSample(in sample);
                    dirty = true;
                }

                // Update input Hz every 250ms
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
                    _renderer.RenderMainFrame(_mainCamera, _spatialIndex, _wetStrokePreview, _paperTemplate, zoomBox);
                    if (_zoomWindowEnabled)
                    {
                        _renderer.RenderZoomFrame(_zoomCamera, _spatialIndex, _wetStrokePreview, _paperTemplate);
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
                _arbiter.IsPenToolEraser = t.IsEraser;
                break;

            case SetEraserModeCmd em:
                _eraserMode = em.Mode;
                _arbiter.IsPenToolEraser = true;
                break;

            case SetHighlighterOnlyCmd hl:
                _highlighterOnly = hl.HighlighterOnly;
                break;

            case SetCanvasModeCmd cm:
                _mainCamera.Mode = cm.Mode;
                _zoomCamera.Mode = cm.Mode;
                _paperTemplate = cm.Mode == CanvasMode.InfiniteCanvas ? PaperTemplate.Grid : PaperTemplate.Ruled;
                _renderer.InvalidateAllTiles();
                break;

            case LoadStrokesCmd load:
                if (load.ReplaceExisting)
                {
                    _strokes.Clear();
                    _spatialIndex.Clear();
                }
                _strokes.AddRange(load.Strokes);
                _spatialIndex.BulkLoad(_strokes);
                _nextZOrder = Math.Max(_nextZOrder, _strokes.Count + 10);
                _renderer.InvalidateAllTiles();
                break;

            case ClearPageCmd:
                _strokes.Clear();
                _spatialIndex.Clear();
                _wetPoints.Clear();
                _wetStrokePreview = null;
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
                    _renderer.RenderMainFrame(_mainCamera, _spatialIndex, _wetStrokePreview, _paperTemplate);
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
                    // Append the exact unfiltered lift-off point so fast strokes (e.g. closing an 'O')
                    // never stop short of where the pen actually left the glass.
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
                    _spatialIndex.Insert(committed);
                    _renderer.InvalidateWorldRect(0, committed.Bounds);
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
                _isErasing = false;
                break;

            case ArbiterActionKind.PanDelta:
                _mainCamera.PanByScreenDelta(action.DeltaX, action.DeltaY);
                break;

            case ArbiterActionKind.ZoomAt:
                _mainCamera.SetZoom(_mainCamera.Zoom * action.ZoomFactor, action.ScreenX, action.ScreenY);
                break;
        }
    }

    private void RunEraseStep(double ax, double ay, double bx, double by)
    {
        double radius = 12.0 / Math.Max(0.5, _mainCamera.Zoom);
        int lod = _mainCamera.GetDiscreteLodBucket();
        long t0 = Stopwatch.GetTimestamp();
        var res = _eraseEngine.EraseSegment(_spatialIndex, 0, ax, ay, bx, by, radius, _eraserMode, _highlighterOnly, lod);
        long t1 = Stopwatch.GetTimestamp();

        _lastEraseMs = (t1 - t0) * (1000.0 / Stopwatch.Frequency);
        if (res.AnyChanged)
        {
            foreach (var frag in res.AddedFragments)
            {
                _strokes.Add(frag);
            }
            _lastDirtyTiles = res.DirtyTiles.Count;
            _renderer.InvalidateWorldRect(0, res.DirtyWorldRect);
        }
    }

    private void RebuildWetPreview()
    {
        _wetStrokePreview = BuildStrokeFromWetPoints();
    }

    private Stroke BuildStrokeFromWetPoints()
    {
        uint color = _activeTool switch
        {
            StrokeTool.Highlighter => 0x66FFE600,
            StrokeTool.BallPen => 0xFF1D4ED8,
            _ => 0xFF1A1A2E
        };
        float width = _activeTool == StrokeTool.Highlighter ? 16.0f : 2.6f;

        var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_wetPoints);
        return Stroke.CreateFromWorldPoints(0, _activeTool, color, width, 0.55f, span, _nextZOrder++);
    }

    private void UpdateTelemetrySnapshot()
    {
        var stats = LatencyStats.Compute(_frameTimesMs.AsSpan(0, _frameTimeCount));
        string toolLabel = _arbiter.IsPenToolEraser
            ? $"Eraser ({_eraserMode}{(_highlighterOnly ? ", HL-only" : "")})"
            : _activeTool.ToString();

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
