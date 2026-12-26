using UNotes.Core.Model;

namespace UNotes.Core.Geometry;

/// <summary>
/// Causal One-Euro filter for low-latency stylus stabilization without adding visible lag
/// during fast strokes while eliminating micro-jitter during slow careful writing.
/// </summary>
public sealed class StrokeStabilizer
{
    private double _minCutoff;
    private double _beta;
    private readonly double _dCutoff;
    private bool _enabled = true;

    private bool _hasPrev;
    private double _prevX;
    private double _prevY;
    private double _prevDx;
    private double _prevDy;
    private float _prevPressure;
    private long _prevTimestampUs;

    public StrokeStabilizer(double minCutoff = 18.0, double beta = 0.08, double dCutoff = 1.0)
    {
        _minCutoff = minCutoff;
        _beta = beta;
        _dCutoff = dCutoff;
    }

    public void Configure(double minCutoff, double beta, bool enabled = true)
    {
        _minCutoff = Math.Max(0.5, minCutoff);
        _beta = Math.Max(0.0, beta);
        _enabled = enabled;
    }

    public void Reset()
    {
        _hasPrev = false;
        _prevDx = 0;
        _prevDy = 0;
    }

    public (double X, double Y, float Pressure) Filter(double x, double y, float pressure, long timestampUs)
    {
        if (!_enabled)
        {
            return (x, y, Math.Clamp(pressure, 0f, 1f));
        }

        if (!_hasPrev)
        {
            _hasPrev = true;
            _prevX = x;
            _prevY = y;
            _prevPressure = pressure;
            _prevTimestampUs = timestampUs;
            return (x, y, pressure);
        }

        double dt = Math.Max((timestampUs - _prevTimestampUs) / 1_000_000.0, 1.0 / 1000.0);
        double rate = 1.0 / dt;

        double dx = (x - _prevX) * rate;
        double dy = (y - _prevY) * rate;

        double alphaD = Alpha(_dCutoff, dt);
        double edx = LowPass(dx, _prevDx, alphaD);
        double edy = LowPass(dy, _prevDy, alphaD);

        double speed = Math.Sqrt(edx * edx + edy * edy);
        double cutoff = _minCutoff + _beta * speed;
        double alpha = Alpha(cutoff, dt);

        double fx = LowPass(x, _prevX, alpha);
        double fy = LowPass(y, _prevY, alpha);
        float fp = (float)LowPass(pressure, _prevPressure, Math.Min(1.0, alpha * 1.25));

        _prevX = fx;
        _prevY = fy;
        _prevDx = edx;
        _prevDy = edy;
        _prevPressure = fp;
        _prevTimestampUs = timestampUs;

        return (fx, fy, Math.Clamp(fp, 0f, 1f));
    }

    private static double Alpha(double cutoff, double dt)
    {
        double tau = 1.0 / (2.0 * Math.PI * cutoff);
        return 1.0 / (1.0 + tau / dt);
    }

    private static double LowPass(double value, double prev, double alpha)
        => prev + alpha * (value - prev);
}
