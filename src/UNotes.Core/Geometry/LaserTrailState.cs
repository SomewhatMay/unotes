namespace UNotes.Core.Geometry;

/// <summary>
/// GoodNotes-style Laser Pointer Trail state: while the pointer is held down, the entire trail
/// renders at 100% solid opacity with zero premature fading; smooth fade-out begins only upon
/// pointer release and clears automatically once alpha reaches zero.
/// </summary>
public sealed class LaserTrailState
{
    private readonly List<(double X, double Y)> _points = new(128);

    public double FadeDurationMs { get; }
    public bool IsPointerDown { get; private set; }
    public long ReleaseTimeMs { get; private set; }
    public IReadOnlyList<(double X, double Y)> Points => _points;
    public bool IsActive => _points.Count > 0;

    public LaserTrailState(double fadeDurationMs = 900.0)
    {
        FadeDurationMs = Math.Max(100.0, fadeDurationMs);
    }

    public void OnPointerDown(double x, double y)
    {
        IsPointerDown = true;
        ReleaseTimeMs = 0;
        _points.Clear();
        _points.Add((x, y));
    }

    public void OnPointerMove(double x, double y)
    {
        if (!IsPointerDown) return;
        _points.Add((x, y));
    }

    public void OnPointerUp(long nowMs)
    {
        if (!IsPointerDown) return;
        IsPointerDown = false;
        ReleaseTimeMs = nowMs;
    }

    public void Clear()
    {
        IsPointerDown = false;
        ReleaseTimeMs = 0;
        _points.Clear();
    }

    public float ComputeAlpha(long nowMs)
    {
        if (_points.Count == 0) return 0f;
        if (IsPointerDown) return 1.0f;

        double elapsed = Math.Max(0.0, nowMs - ReleaseTimeMs);
        return (float)Math.Clamp(1.0 - elapsed / FadeDurationMs, 0.0, 1.0);
    }

    /// <summary>
    /// Advances fade-out after release. Clears the trail once fully faded and returns whether
    /// any trail remains visible.
    /// </summary>
    public bool Tick(long nowMs)
    {
        if (_points.Count == 0) return false;
        if (IsPointerDown) return true;

        if (ComputeAlpha(nowMs) <= 0.001f)
        {
            _points.Clear();
            return false;
        }
        return true;
    }
}
