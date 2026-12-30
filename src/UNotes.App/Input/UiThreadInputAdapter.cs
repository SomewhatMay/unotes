using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using UNotes.Core.Input;

namespace UNotes.App.Input;

/// <summary>
/// UI-thread pointer input fallback adapter for A/B comparison against IndependentInputAdapter.
/// </summary>
public sealed class UiThreadInputAdapter : IInkInputAdapter
{
    private readonly CanvasSwapChainPanel _panel;
    private readonly ChannelWriter<RawInputSample> _writer;
    private readonly Func<bool> _isSpaceHeld;
    private bool _disposed;

    public string Name => "UiThreadInput (Fallback)";
    public bool IsInitialized { get; private set; }
    public bool IsRunning { get; private set; }

    public UiThreadInputAdapter(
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
        if (IsRunning || _disposed) return;
        _panel.PointerPressed += OnPointerPressed;
        _panel.PointerMoved += OnPointerMoved;
        _panel.PointerReleased += OnPointerReleased;
        _panel.PointerCanceled += OnPointerCanceled;
        _panel.PointerCaptureLost += OnPointerCaptureLost;
        _panel.PointerWheelChanged += OnPointerWheelChanged;
        IsInitialized = true;
        IsRunning = true;
    }

    public void Stop()
    {
        if (!IsRunning) return;
        _panel.PointerPressed -= OnPointerPressed;
        _panel.PointerMoved -= OnPointerMoved;
        _panel.PointerReleased -= OnPointerReleased;
        _panel.PointerCanceled -= OnPointerCanceled;
        _panel.PointerCaptureLost -= OnPointerCaptureLost;
        _panel.PointerWheelChanged -= OnPointerWheelChanged;
        IsRunning = false;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _panel.CapturePointer(e.Pointer);
        EmitPoint(e.GetCurrentPoint(_panel), PointerAction.Pressed, e.KeyModifiers);
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var list = e.GetIntermediatePoints(_panel);
        if (list != null && list.Count > 0)
        {
            for (int i = list.Count - 1; i >= 0; i--)
                EmitPoint(list[i], PointerAction.Moved, e.KeyModifiers);
        }
        else
        {
            EmitPoint(e.GetCurrentPoint(_panel), PointerAction.Moved, e.KeyModifiers);
        }
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _panel.ReleasePointerCapture(e.Pointer);
        var list = e.GetIntermediatePoints(_panel);
        if (list != null && list.Count > 1)
        {
            for (int i = list.Count - 1; i >= 1; i--)
                EmitPoint(list[i], PointerAction.Moved, e.KeyModifiers);
            EmitPoint(list[0], PointerAction.Released, e.KeyModifiers);
        }
        else
        {
            EmitPoint(e.GetCurrentPoint(_panel), PointerAction.Released, e.KeyModifiers);
        }
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        _panel.ReleasePointerCapture(e.Pointer);
        EmitPoint(e.GetCurrentPoint(_panel), PointerAction.Canceled, e.KeyModifiers);
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        EmitPoint(e.GetCurrentPoint(_panel), PointerAction.CaptureLost, e.KeyModifiers);
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        EmitPoint(e.GetCurrentPoint(_panel), PointerAction.WheelChanged, e.KeyModifiers);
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

        long tsUs = pt.Timestamp > 0
            ? (long)pt.Timestamp
            : (long)(Stopwatch.GetTimestamp() * 1_000_000.0 / Stopwatch.Frequency);
        _writer.TryWrite(new RawInputSample(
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
            modifiers.HasFlag(VirtualKeyModifiers.Shift)));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
