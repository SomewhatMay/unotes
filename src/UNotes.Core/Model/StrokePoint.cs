using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace UNotes.Core.Model;

/// <summary>
/// Compact immutable raw/stabilized ink sample (28 bytes serialized).
/// X and Y are stored relative to <see cref="Stroke.OriginX"/> and <see cref="Stroke.OriginY"/>
/// so strokes at arbitrarily large double-precision infinite-canvas coordinates retain sub-pixel precision.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly struct StrokePoint
{
    public const int SerializedByteSize = 28;

    public readonly float X;
    public readonly float Y;
    public readonly float Pressure;
    public readonly float TiltX;
    public readonly float TiltY;
    public readonly long TimestampUs;

    public StrokePoint(float x, float y, float pressure, float tiltX, float tiltY, long timestampUs)
    {
        X = x;
        Y = y;
        Pressure = Math.Clamp(pressure, 0.0f, 1.0f);
        TiltX = tiltX;
        TiltY = tiltY;
        TimestampUs = timestampUs;
    }

    public void WriteTo(Span<byte> dest)
    {
        BinaryPrimitives.WriteSingleLittleEndian(dest[0..4], X);
        BinaryPrimitives.WriteSingleLittleEndian(dest[4..8], Y);
        BinaryPrimitives.WriteSingleLittleEndian(dest[8..12], Pressure);
        BinaryPrimitives.WriteSingleLittleEndian(dest[12..16], TiltX);
        BinaryPrimitives.WriteSingleLittleEndian(dest[16..20], TiltY);
        BinaryPrimitives.WriteInt64LittleEndian(dest[20..28], TimestampUs);
    }

    public static StrokePoint ReadFrom(ReadOnlySpan<byte> src)
    {
        return new StrokePoint(
            BinaryPrimitives.ReadSingleLittleEndian(src[0..4]),
            BinaryPrimitives.ReadSingleLittleEndian(src[4..8]),
            BinaryPrimitives.ReadSingleLittleEndian(src[8..12]),
            BinaryPrimitives.ReadSingleLittleEndian(src[12..16]),
            BinaryPrimitives.ReadSingleLittleEndian(src[16..20]),
            BinaryPrimitives.ReadInt64LittleEndian(src[20..28]));
    }
}
