namespace UNotes.Core.Model;

public readonly record struct RectD(double X, double Y, double Width, double Height)
{
    public static readonly RectD Empty = new(double.PositiveInfinity, double.PositiveInfinity, -1, -1);

    public double MinX => X;
    public double MinY => Y;
    public double MaxX => X + Width;
    public double MaxY => Y + Height;
    public bool IsEmpty => Width < 0 || Height < 0 || double.IsInfinity(X) || double.IsInfinity(Y);
    public double Area => IsEmpty ? 0.0 : Width * Height;

    public static RectD FromMinMax(double minX, double minY, double maxX, double maxY)
    {
        if (maxX < minX || maxY < minY) return Empty;
        return new RectD(minX, minY, maxX - minX, maxY - minY);
    }

    public bool Intersects(in RectD other)
    {
        if (IsEmpty || other.IsEmpty) return false;
        return MinX <= other.MaxX && MaxX >= other.MinX &&
               MinY <= other.MaxY && MaxY >= other.MinY;
    }

    public bool Contains(double px, double py)
    {
        if (IsEmpty) return false;
        return px >= MinX && px <= MaxX && py >= MinY && py <= MaxY;
    }

    public RectD Inflate(double margin)
    {
        if (IsEmpty) return Empty;
        return new RectD(X - margin, Y - margin, Width + margin * 2.0, Height + margin * 2.0);
    }

    public RectD Union(in RectD other)
    {
        if (IsEmpty) return other;
        if (other.IsEmpty) return this;
        double minX = Math.Min(MinX, other.MinX);
        double minY = Math.Min(MinY, other.MinY);
        double maxX = Math.Max(MaxX, other.MaxX);
        double maxY = Math.Max(MaxY, other.MaxY);
        return FromMinMax(minX, minY, maxX, maxY);
    }
}
