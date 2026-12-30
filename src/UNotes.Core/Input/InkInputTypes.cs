namespace UNotes.Core.Input;

public enum InputDeviceKind : byte
{
    Mouse = 0,
    Touch = 1,
    Pen = 2
}

public enum PointerAction : byte
{
    Pressed = 0,
    Moved = 1,
    Released = 2,
    Canceled = 3,
    CaptureLost = 4,
    WheelChanged = 5
}

public readonly struct RawInputSample
{
    public readonly uint PointerId;
    public readonly InputDeviceKind DeviceKind;
    public readonly PointerAction Action;
    public readonly float ScreenX;
    public readonly float ScreenY;
    public readonly float Pressure;
    public readonly float TiltX;
    public readonly float TiltY;
    public readonly bool IsBarrelButtonPressed;
    public readonly bool IsEraserTail;
    public readonly bool IsMiddleButtonPressed;
    public readonly bool IsCtrlPressed;
    public readonly bool IsSpacePressed;
    public readonly int WheelDelta;
    public readonly long TimestampUs;
    public readonly bool IsHorizontalWheel;
    public readonly bool IsShiftPressed;

    public RawInputSample(
        uint pointerId,
        InputDeviceKind deviceKind,
        PointerAction action,
        float screenX,
        float screenY,
        float pressure,
        float tiltX,
        float tiltY,
        bool isBarrelButtonPressed,
        bool isEraserTail,
        bool isMiddleButtonPressed,
        bool isCtrlPressed,
        bool isSpacePressed,
        int wheelDelta,
        long timestampUs,
        bool isHorizontalWheel = false,
        bool isShiftPressed = false)
    {
        PointerId = pointerId;
        DeviceKind = deviceKind;
        Action = action;
        ScreenX = screenX;
        ScreenY = screenY;
        Pressure = pressure;
        TiltX = tiltX;
        TiltY = tiltY;
        IsBarrelButtonPressed = isBarrelButtonPressed;
        IsEraserTail = isEraserTail;
        IsMiddleButtonPressed = isMiddleButtonPressed;
        IsCtrlPressed = isCtrlPressed;
        IsSpacePressed = isSpacePressed;
        WheelDelta = wheelDelta;
        TimestampUs = timestampUs;
        IsHorizontalWheel = isHorizontalWheel;
        IsShiftPressed = isShiftPressed;
    }
}

public interface IInkInputAdapter : IDisposable
{
    string Name { get; }
    bool IsInitialized { get; }
    bool IsRunning { get; }
    void Start();
    void Stop();
}
