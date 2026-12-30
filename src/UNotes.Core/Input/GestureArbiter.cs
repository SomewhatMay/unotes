using UNotes.Core.Settings;

namespace UNotes.Core.Input;

public enum ArbiterActionKind : byte
{
    None = 0,
    DrawStart = 1,
    DrawMove = 2,
    DrawEnd = 3,
    DrawCancel = 4,
    EraseStart = 5,
    EraseMove = 6,
    EraseEnd = 7,
    PanDelta = 8,
    ZoomAt = 9
}

public readonly struct ArbitratedAction
{
    public readonly ArbiterActionKind Kind;
    public readonly float ScreenX;
    public readonly float ScreenY;
    public readonly float DeltaX;
    public readonly float DeltaY;
    public readonly float Pressure;
    public readonly float TiltX;
    public readonly float TiltY;
    public readonly float ZoomFactor;
    public readonly long TimestampUs;
    public readonly PenButtonAction PenOverride;
    public readonly bool IsShiftPressed;

    public ArbitratedAction(
        ArbiterActionKind kind,
        float screenX = 0,
        float screenY = 0,
        float deltaX = 0,
        float deltaY = 0,
        float pressure = 0.5f,
        float tiltX = 0,
        float tiltY = 0,
        float zoomFactor = 1.0f,
        long timestampUs = 0,
        PenButtonAction penOverride = PenButtonAction.None,
        bool isShiftPressed = false)
    {
        Kind = kind;
        ScreenX = screenX;
        ScreenY = screenY;
        DeltaX = deltaX;
        DeltaY = deltaY;
        Pressure = pressure;
        TiltX = tiltX;
        TiltY = tiltY;
        ZoomFactor = zoomFactor;
        TimestampUs = timestampUs;
        PenOverride = penOverride;
        IsShiftPressed = isShiftPressed;
    }
}

/// <summary>
/// Arbitrates Pen, Touch (single-finger pan/scroll or draw + 2-finger pan/pinch with palm rejection),
/// and Mouse (draw, Ctrl-wheel zoom, Space/middle-drag pan), with explicit handling of PointerCaptureLost,
/// cancellation, and focus loss.
/// </summary>
public sealed class GestureArbiter
{
    private uint? _activeInkPointerId;
    private bool _activeInkIsEraser;
    private PenButtonAction _activePenOverride;
    private bool _activePenPanning;
    private uint? _activeMousePanPointerId;
    private float _lastPanX;
    private float _lastPanY;

    // Touch tracking for 1-finger pan/draw & 2-finger pan/pinch-zoom (palm rejected when pen active)
    private readonly Dictionary<uint, (float X, float Y)> _activeTouches = new();
    private float _prevTouchMidX;
    private float _prevTouchMidY;
    private float _prevTouchDist;
    private bool _inTwoFingerGesture;
    private long _lastPenActivityMs = long.MinValue / 2;

    public bool IsPenToolEraser { get; set; }
    public bool IsSpaceHeld { get; set; }
    public bool IsReadOnly { get; set; }
    public bool SingleFingerTouchScroll { get; set; } = true;
    public PenButtonAction PenButton1Action { get; set; } = PenButtonAction.Lasso;
    public PenButtonAction PenButton2Action { get; set; } = PenButtonAction.Eraser;

    public ArbitratedAction Process(in RawInputSample s)
    {
        long nowMs = Environment.TickCount64;

        // Wheel zoom / vertical & horizontal scroll
        if (s.Action == PointerAction.WheelChanged)
        {
            if (s.IsCtrlPressed)
            {
                float factor = s.WheelDelta > 0 ? 1.12f : 1.0f / 1.12f;
                return new ArbitratedAction(ArbiterActionKind.ZoomAt, s.ScreenX, s.ScreenY, zoomFactor: factor, timestampUs: s.TimestampUs);
            }
            if (s.IsHorizontalWheel || s.IsShiftPressed)
            {
                return new ArbitratedAction(ArbiterActionKind.PanDelta, deltaX: s.WheelDelta * 0.45f, deltaY: 0, timestampUs: s.TimestampUs);
            }
            return new ArbitratedAction(ArbiterActionKind.PanDelta, deltaX: 0, deltaY: s.WheelDelta * 0.45f, timestampUs: s.TimestampUs);
        }

        // Explicit cancel / capture loss always cleanly ends any active stroke or gesture
        if (s.Action is PointerAction.Canceled or PointerAction.CaptureLost)
        {
            return HandleCancelOrFocusLoss(s.PointerId, s.TimestampUs);
        }

        if (s.DeviceKind == InputDeviceKind.Touch)
        {
            return ProcessTouch(in s, nowMs);
        }

        if (s.DeviceKind == InputDeviceKind.Pen)
        {
            _lastPenActivityMs = nowMs;
            if (IsReadOnly)
            {
                return ProcessReadOnlyDrag(in s);
            }

            if (s.Action == PointerAction.Pressed)
            {
                PenButtonAction overrideAction = s.IsBarrelButtonPressed
                    ? PenButton1Action
                    : (s.IsEraserTail ? PenButton2Action : PenButtonAction.None);

                if (overrideAction == PenButtonAction.Pan)
                {
                    _activePenPanning = true;
                    _activeMousePanPointerId = s.PointerId;
                    _lastPanX = s.ScreenX;
                    _lastPanY = s.ScreenY;
                    return default;
                }

                _activePenPanning = false;
                _activePenOverride = overrideAction;
                bool erase = overrideAction == PenButtonAction.Eraser ||
                             (overrideAction == PenButtonAction.None && IsPenToolEraser);
                return ProcessInkOrErasePointer(in s, erase, overrideAction);
            }

            if (_activePenPanning && _activeMousePanPointerId == s.PointerId)
            {
                if (s.Action == PointerAction.Moved)
                {
                    float dx = s.ScreenX - _lastPanX;
                    float dy = s.ScreenY - _lastPanY;
                    _lastPanX = s.ScreenX;
                    _lastPanY = s.ScreenY;
                    return new ArbitratedAction(ArbiterActionKind.PanDelta, deltaX: dx, deltaY: dy, timestampUs: s.TimestampUs);
                }
                if (s.Action == PointerAction.Released)
                {
                    _activePenPanning = false;
                    _activeMousePanPointerId = null;
                    return default;
                }
            }

            return ProcessInkOrErasePointer(in s, _activeInkIsEraser, _activePenOverride);
        }

        // Mouse
        if (s.DeviceKind == InputDeviceKind.Mouse)
        {
            bool wantsPan = IsReadOnly || s.IsMiddleButtonPressed || s.IsSpacePressed || IsSpaceHeld;
            if (s.Action == PointerAction.Pressed && wantsPan)
            {
                _activeMousePanPointerId = s.PointerId;
                _lastPanX = s.ScreenX;
                _lastPanY = s.ScreenY;
                return default;
            }
            if (_activeMousePanPointerId == s.PointerId)
            {
                if (s.Action == PointerAction.Moved)
                {
                    float dx = s.ScreenX - _lastPanX;
                    float dy = s.ScreenY - _lastPanY;
                    _lastPanX = s.ScreenX;
                    _lastPanY = s.ScreenY;
                    return new ArbitratedAction(ArbiterActionKind.PanDelta, deltaX: dx, deltaY: dy, timestampUs: s.TimestampUs);
                }
                if (s.Action == PointerAction.Released)
                {
                    _activeMousePanPointerId = null;
                    return default;
                }
            }

            if (IsReadOnly) return default;
            return ProcessInkOrErasePointer(in s, IsPenToolEraser);
        }

        return default;
    }

    private ArbitratedAction ProcessReadOnlyDrag(in RawInputSample s)
    {
        if (s.Action == PointerAction.Pressed)
        {
            _activeMousePanPointerId = s.PointerId;
            _lastPanX = s.ScreenX;
            _lastPanY = s.ScreenY;
            return default;
        }
        if (_activeMousePanPointerId == s.PointerId)
        {
            if (s.Action == PointerAction.Moved)
            {
                float dx = s.ScreenX - _lastPanX;
                float dy = s.ScreenY - _lastPanY;
                _lastPanX = s.ScreenX;
                _lastPanY = s.ScreenY;
                return new ArbitratedAction(ArbiterActionKind.PanDelta, deltaX: dx, deltaY: dy, timestampUs: s.TimestampUs);
            }
            if (s.Action == PointerAction.Released)
            {
                _activeMousePanPointerId = null;
                return default;
            }
        }
        return default;
    }

    public ArbitratedAction ResetOnFocusLoss()
    {
        _activeTouches.Clear();
        _inTwoFingerGesture = false;
        _activeMousePanPointerId = null;
        _activePenPanning = false;
        if (_activeInkPointerId.HasValue)
        {
            bool wasErase = _activeInkIsEraser;
            var prevOverride = _activePenOverride;
            _activeInkPointerId = null;
            _activeInkIsEraser = false;
            _activePenOverride = PenButtonAction.None;
            return new ArbitratedAction(wasErase ? ArbiterActionKind.EraseEnd : ArbiterActionKind.DrawCancel, penOverride: prevOverride);
        }
        return default;
    }

    private ArbitratedAction HandleCancelOrFocusLoss(uint pointerId, long timestampUs)
    {
        _activeTouches.Remove(pointerId);
        if (_activeTouches.Count < 2) _inTwoFingerGesture = false;

        if (_activeMousePanPointerId == pointerId)
        {
            _activeMousePanPointerId = null;
            _activePenPanning = false;
        }

        if (_activeInkPointerId == pointerId)
        {
            bool wasErase = _activeInkIsEraser;
            var prevOverride = _activePenOverride;
            _activeInkPointerId = null;
            _activeInkIsEraser = false;
            _activePenOverride = PenButtonAction.None;
            return new ArbitratedAction(wasErase ? ArbiterActionKind.EraseEnd : ArbiterActionKind.DrawCancel, timestampUs: timestampUs, penOverride: prevOverride);
        }

        return default;
    }

    private ArbitratedAction ProcessInkOrErasePointer(in RawInputSample s, bool erase, PenButtonAction penOverride = PenButtonAction.None)
    {
        switch (s.Action)
        {
            case PointerAction.Pressed:
                _activeInkPointerId = s.PointerId;
                _activeInkIsEraser = erase;
                _activePenOverride = penOverride;
                return new ArbitratedAction(
                    erase ? ArbiterActionKind.EraseStart : ArbiterActionKind.DrawStart,
                    s.ScreenX, s.ScreenY, pressure: s.Pressure, tiltX: s.TiltX, tiltY: s.TiltY, timestampUs: s.TimestampUs, penOverride: penOverride, isShiftPressed: s.IsShiftPressed);

            case PointerAction.Moved:
                if (_activeInkPointerId != s.PointerId) return default;
                return new ArbitratedAction(
                    _activeInkIsEraser ? ArbiterActionKind.EraseMove : ArbiterActionKind.DrawMove,
                    s.ScreenX, s.ScreenY, pressure: s.Pressure, tiltX: s.TiltX, tiltY: s.TiltY, timestampUs: s.TimestampUs, penOverride: _activePenOverride, isShiftPressed: s.IsShiftPressed);

            case PointerAction.Released:
                if (_activeInkPointerId != s.PointerId) return default;
                bool wasErase = _activeInkIsEraser;
                var prevOverride = _activePenOverride;
                _activeInkPointerId = null;
                _activeInkIsEraser = false;
                _activePenOverride = PenButtonAction.None;
                return new ArbitratedAction(
                    wasErase ? ArbiterActionKind.EraseEnd : ArbiterActionKind.DrawEnd,
                    s.ScreenX, s.ScreenY, pressure: s.Pressure, tiltX: s.TiltX, tiltY: s.TiltY, timestampUs: s.TimestampUs, penOverride: prevOverride, isShiftPressed: s.IsShiftPressed);

            default:
                return default;
        }
    }

    private ArbitratedAction ProcessTouch(in RawInputSample s, long nowMs)
    {
        // Always process release/cancel before palm rejection so _activeTouches is never poisoned
        if (s.Action is PointerAction.Released or PointerAction.Canceled or PointerAction.CaptureLost)
        {
            _activeTouches.Remove(s.PointerId);
            if (_activeTouches.Count < 2) _inTwoFingerGesture = false;
            if (_activeInkPointerId == s.PointerId)
            {
                return ProcessInkOrErasePointer(in s, _activeInkIsEraser);
            }
            return default;
        }

        // Palm rejection: ignore touch when pen was active within 400ms, or when a non-touch pointer is actively inking
        bool nonTouchInkActive = _activeInkPointerId.HasValue && !_activeTouches.ContainsKey(_activeInkPointerId.Value);
        if (nonTouchInkActive || (nowMs - _lastPenActivityMs) < 400)
        {
            return default;
        }

        bool touchDraws = !IsReadOnly && !SingleFingerTouchScroll;

        if (s.Action == PointerAction.Pressed)
        {
            _activeTouches[s.PointerId] = (s.ScreenX, s.ScreenY);
            if (_activeTouches.Count == 2)
            {
                ComputeTwoFingerState(out _prevTouchMidX, out _prevTouchMidY, out _prevTouchDist);
                _inTwoFingerGesture = true;
                // If single-finger touch drawing had started, cancel it cleanly when a second finger lands for pinch/pan
                if (_activeInkPointerId.HasValue)
                {
                    bool wasErase = _activeInkIsEraser;
                    var prevOverride = _activePenOverride;
                    _activeInkPointerId = null;
                    _activeInkIsEraser = false;
                    _activePenOverride = PenButtonAction.None;
                    return new ArbitratedAction(
                        wasErase ? ArbiterActionKind.EraseEnd : ArbiterActionKind.DrawCancel,
                        timestampUs: s.TimestampUs,
                        penOverride: prevOverride);
                }
                return default;
            }

            if (touchDraws && _activeTouches.Count == 1)
            {
                return ProcessInkOrErasePointer(in s, IsPenToolEraser);
            }
            return default;
        }

        if (s.Action == PointerAction.Moved && _activeTouches.ContainsKey(s.PointerId))
        {
            var prev = _activeTouches[s.PointerId];
            _activeTouches[s.PointerId] = (s.ScreenX, s.ScreenY);
            if (_inTwoFingerGesture && _activeTouches.Count == 2)
            {
                ComputeTwoFingerState(out float midX, out float midY, out float dist);
                float dx = midX - _prevTouchMidX;
                float dy = midY - _prevTouchMidY;
                float zoomFactor = _prevTouchDist > 10f ? Math.Clamp(dist / _prevTouchDist, 0.85f, 1.18f) : 1.0f;

                _prevTouchMidX = midX;
                _prevTouchMidY = midY;
                _prevTouchDist = dist;

                if (MathF.Abs(zoomFactor - 1.0f) > 0.015f)
                {
                    return new ArbitratedAction(ArbiterActionKind.ZoomAt, midX, midY, dx, dy, zoomFactor: zoomFactor, timestampUs: s.TimestampUs);
                }
                return new ArbitratedAction(ArbiterActionKind.PanDelta, midX, midY, dx, dy, timestampUs: s.TimestampUs);
            }

            if (_activeTouches.Count == 1 && !_inTwoFingerGesture)
            {
                if (touchDraws && _activeInkPointerId == s.PointerId)
                {
                    return ProcessInkOrErasePointer(in s, _activeInkIsEraser);
                }
                if (IsReadOnly || SingleFingerTouchScroll)
                {
                    float dx = s.ScreenX - prev.X;
                    float dy = s.ScreenY - prev.Y;
                    return new ArbitratedAction(ArbiterActionKind.PanDelta, s.ScreenX, s.ScreenY, dx, dy, timestampUs: s.TimestampUs);
                }
            }
        }

        return default;
    }

    private void ComputeTwoFingerState(out float midX, out float midY, out float dist)
    {
        using var e = _activeTouches.Values.GetEnumerator();
        e.MoveNext();
        var a = e.Current;
        e.MoveNext();
        var b = e.Current;
        midX = (a.X + b.X) * 0.5f;
        midY = (a.Y + b.Y) * 0.5f;
        float dx = b.X - a.X;
        float dy = b.Y - a.Y;
        dist = MathF.Sqrt(dx * dx + dy * dy);
    }
}
