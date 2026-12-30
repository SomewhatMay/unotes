using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Windows.System;
using UNotes.Core.Input;

namespace UNotes.App.Input;

/// <summary>
/// High-frequency off-UI-thread input collector using CanvasSwapChainPanel.CreateCoreIndependentInputSource
/// on a dedicated DispatcherQueueController thread. Collects GetIntermediatePoints() and writes into a
/// lock-free Channel&lt;RawInputSample&gt; without blocking on UI thread or SwapChain.Present().
/// </summary>
public sealed class IndependentInputAdapter : IInkInputAdapter
{
    private readonly CanvasSwapChainPanel _panel;
    private readonly ChannelWriter<RawInputSample> _writer;
    private readonly Func<bool> _isSpaceHeld;
    private Microsoft.UI.Dispatching.DispatcherQueueController? _dqController;
    private InputPointerSource? _inputSource;
    private TaskCompletionSource<bool>? _initTcs;
    private volatile bool _isInitialized;
    private volatile bool _isRunning;
    private volatile bool _disposed;

    public string Name => "IndependentInput (Off-UI Thread)";
    public bool IsInitialized => _isInitialized;
    public bool IsRunning => _isRunning;
    public string? LastError { get; private set; }
    public Task<bool> InitializationTask => _initTcs?.Task ?? Task.FromResult(_isInitialized);
    public event Action<bool>? InitializationCompleted;

    public IndependentInputAdapter(
        CanvasSwapChainPanel panel,
        ChannelWriter<RawInputSample> writer,
        Func<bool> isSpaceHeld)
    {
        _panel = panel;
        _writer = writer;
        _isSpaceHeld = isSpaceHeld;
    }

    public void Start()
    {
        if (_isRunning || _dqController != null || _disposed) return;

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _initTcs = tcs;

        var ctrl = Microsoft.UI.Dispatching.DispatcherQueueController.CreateOnDedicatedThread();
        _dqController = ctrl;
        bool enqueued = ctrl.DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed || !ReferenceEquals(_dqController, ctrl))
            {
                tcs.TrySetResult(false);
                return;
            }

            bool ok = false;
            try
            {
                _inputSource = _panel.CreateCoreIndependentInputSource(
                    InputPointerSourceDeviceKinds.Pen |
                    InputPointerSourceDeviceKinds.Touch |
                    InputPointerSourceDeviceKinds.Mouse);

                _inputSource.PointerPressed += OnPointerPressed;
                _inputSource.PointerMoved += OnPointerMoved;
                _inputSource.PointerReleased += OnPointerReleased;
                _inputSource.PointerCaptureLost += OnPointerCaptureLost;
                _inputSource.PointerWheelChanged += OnPointerWheelChanged;

                _isInitialized = true;
                _isRunning = true;
                ok = true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _isInitialized = false;
                _isRunning = false;
            }
            finally
            {
                tcs.TrySetResult(ok);
                InitializationCompleted?.Invoke(ok);
            }
        });

        if (!enqueued)
        {
            LastError = "Failed to enqueue independent input initialization.";
            tcs.TrySetResult(false);
            InitializationCompleted?.Invoke(false);
        }
    }

    public void Stop()
    {
        if (!_isRunning && _dqController == null && _inputSource == null) return;
        _isRunning = false;
        _isInitialized = false;
        _initTcs?.TrySetResult(false);

        var ctrl = _dqController;
        _dqController = null;
        if (ctrl != null)
        {
            var done = new ManualResetEventSlim(false);
            bool enqueued = ctrl.DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    var src = _inputSource;
                    _inputSource = null;
                    if (src != null)
                    {
                        src.PointerPressed -= OnPointerPressed;
                        src.PointerMoved -= OnPointerMoved;
                        src.PointerReleased -= OnPointerReleased;
                        src.PointerCaptureLost -= OnPointerCaptureLost;
                        src.PointerWheelChanged -= OnPointerWheelChanged;
                        // InputPointerSource is not IDisposable in WinAppSDK; re-calling with None
                        // disassociates the previous independent source and releases pointer routing
                        // back to the UI thread (UiThreadInputAdapter).
                        _panel.CreateCoreIndependentInputSource(InputPointerSourceDeviceKinds.None);
                    }
                }
                catch
                {
                    // Ignore teardown errors if the panel is already closing
                }
                finally
                {
                    done.Set();
                }
            });
            if (enqueued) done.Wait(TimeSpan.FromSeconds(2));
            done.Dispose();
            _ = ctrl.ShutdownQueueAsync();
        }
    }

    private void OnPointerPressed(InputPointerSource sender, PointerEventArgs args)
    {
        EmitPoint(args.CurrentPoint, PointerAction.Pressed, args.KeyModifiers);
    }

    private void OnPointerMoved(InputPointerSource sender, PointerEventArgs args)
    {
        var intermediates = args.GetIntermediatePoints();
        if (intermediates != null && intermediates.Count > 0)
        {
            // GetIntermediatePoints returns newest-first; emit oldest-first for chronological order
            for (int i = intermediates.Count - 1; i >= 0; i--)
            {
                EmitPoint(intermediates[i], PointerAction.Moved, args.KeyModifiers);
            }
        }
        else
        {
            EmitPoint(args.CurrentPoint, PointerAction.Moved, args.KeyModifiers);
        }
    }

    private void OnPointerReleased(InputPointerSource sender, PointerEventArgs args)
    {
        var intermediates = args.GetIntermediatePoints();
        if (intermediates != null && intermediates.Count > 1)
        {
            // Drain any remaining high-speed coalesced points bundled with lift-off (oldest-first)
            for (int i = intermediates.Count - 1; i >= 1; i--)
            {
                EmitPoint(intermediates[i], PointerAction.Moved, args.KeyModifiers);
            }
            EmitPoint(intermediates[0], PointerAction.Released, args.KeyModifiers);
        }
        else
        {
            EmitPoint(args.CurrentPoint, PointerAction.Released, args.KeyModifiers);
        }
    }

    private void OnPointerCaptureLost(InputPointerSource sender, PointerEventArgs args)
    {
        EmitPoint(args.CurrentPoint, PointerAction.CaptureLost, args.KeyModifiers);
    }

    private void OnPointerWheelChanged(InputPointerSource sender, PointerEventArgs args)
    {
        args.Handled = true;
        EmitPoint(args.CurrentPoint, PointerAction.WheelChanged, args.KeyModifiers);
    }

    private void EmitPoint(PointerPoint pt, PointerAction action, VirtualKeyModifiers modifiers)
    {
        var props = pt.Properties;
        var kind = pt.PointerDeviceType switch
        {
            PointerDeviceType.Pen => InputDeviceKind.Pen,
            PointerDeviceType.Touch => InputDeviceKind.Touch,
            _ => InputDeviceKind.Mouse
        };

        // Use the hardware digitizer microsecond timestamp so coalesced 240Hz packets have real dt
        long tsUs = pt.Timestamp > 0
            ? (long)pt.Timestamp
            : (long)(Stopwatch.GetTimestamp() * 1_000_000.0 / Stopwatch.Frequency);
        var sample = new RawInputSample(
            pt.PointerId,
            kind,
            action,
            (float)pt.Position.X,
            (float)pt.Position.Y,
            kind == InputDeviceKind.Pen ? props.Pressure : 0.65f,
            props.XTilt,
            props.YTilt,
            props.IsBarrelButtonPressed,
            props.IsEraser,
            props.IsMiddleButtonPressed,
            modifiers.HasFlag(VirtualKeyModifiers.Control),
            _isSpaceHeld(),
            props.MouseWheelDelta,
            tsUs,
            props.IsHorizontalMouseWheel,
            modifiers.HasFlag(VirtualKeyModifiers.Shift));

        _writer.TryWrite(sample);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
