using System.Buffers.Binary;
using UNotes.Core.Model;

namespace UNotes.Core.Packaging;

/// <summary>
/// Versioned binary codec (<c>UINK</c> v1) for stroke point streams inside <c>.unotes</c> packages.
/// Uses columnar Structure-of-Arrays (SoA) quantization + Delta-of-Delta + ZigZag + LEB128 Varint
/// encoding, designed to be compressed with standard DEFLATE inside the ZIP container.
/// </summary>
public static class UnotesInkCodec
{
    public const byte CurrentVersion = 1;
    public const uint MaxPointsPerStroke = 1_000_000;
    public const uint MaxStrokesPerPage = 500_000;

    public const double DefaultSpatialScale = 100.0;       // 0.01 DIP
    public const double HighPrecisionSpatialScale = 1000.0; // 0.001 DIP
    public const double PressureTiltScale = 1000.0;        // 1/1000

    private static ReadOnlySpan<byte> Magic => "UINK"u8;

    [Flags]
    public enum ChannelMask : byte
    {
        None = 0,
        X = 1 << 0,
        Y = 1 << 1,
        Pressure = 1 << 2,
        TiltXY = 1 << 3,
        TimestampUs = 1 << 4,
        /// <summary>
        /// When set, X and Y use <see cref="HighPrecisionSpatialScale"/> (1000x = 0.001 DIP)
        /// instead of <see cref="DefaultSpatialScale"/> (100x = 0.01 DIP).
        /// Used for geometric shapes and ultra-fine strokes to guarantee sub-0.1px outline fidelity
        /// even at 800% zoom @ 200% DPI.
        /// </summary>
        HighPrecisionSpatial = 1 << 5
    }

    public readonly record struct InkEncodeOptions(
        bool ForceDefaultSpatialScale = false,
        bool UseHighPrecisionSpatial = true);

    public readonly record struct DecodedPageInk(
        StrokePoint[]?[] Strokes,
        IReadOnlyList<string> Warnings);

    /// <summary>
    /// Encodes all strokes for a single page into a <c>UINK</c> v1 binary buffer.
    /// </summary>
    public static byte[] EncodePageStrokes(IReadOnlyList<Stroke> strokes, InkEncodeOptions? options = null)
    {
        var opts = options ?? new InkEncodeOptions();
        using var ms = new MemoryStream(Math.Max(64, strokes.Count * 48));
        Span<byte> hdr = stackalloc byte[10];
        Magic.CopyTo(hdr[0..4]);
        hdr[4] = CurrentVersion;
        hdr[5] = 0; // reserved flags
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[6..10], (uint)strokes.Count);
        ms.Write(hdr);

        using var strokeBuf = new MemoryStream(256);
        Span<byte> strokeHdr = stackalloc byte[9];

        for (int s = 0; s < strokes.Count; s++)
        {
            var stroke = strokes[s];
            var pts = stroke.Points;
            int n = pts.Length;

            bool hasTilt = false;
            bool hasTimestamp = false;
            for (int i = 0; i < n; i++)
            {
                if (pts[i].TiltX != 0f || pts[i].TiltY != 0f) hasTilt = true;
                if (pts[i].TimestampUs != 0L) hasTimestamp = true;
                if (hasTilt && hasTimestamp) break;
            }

            bool useHighPrecision = !opts.ForceDefaultSpatialScale && opts.UseHighPrecisionSpatial;

            var mask = ChannelMask.X | ChannelMask.Y | ChannelMask.Pressure;
            if (hasTilt) mask |= ChannelMask.TiltXY;
            if (hasTimestamp) mask |= ChannelMask.TimestampUs;
            if (useHighPrecision) mask |= ChannelMask.HighPrecisionSpatial;

            double spatialScale = useHighPrecision ? HighPrecisionSpatialScale : DefaultSpatialScale;

            strokeBuf.SetLength(0);
            if (n > 0)
            {
                WriteQuantizedDeltaOfDelta(strokeBuf, pts, n, static (in StrokePoint p) => p.X, spatialScale);
                WriteQuantizedDeltaOfDelta(strokeBuf, pts, n, static (in StrokePoint p) => p.Y, spatialScale);
                WriteQuantizedDeltaOfDelta(strokeBuf, pts, n, static (in StrokePoint p) => p.Pressure, PressureTiltScale);
                if (hasTilt)
                {
                    WriteQuantizedDeltaOfDelta(strokeBuf, pts, n, static (in StrokePoint p) => p.TiltX, PressureTiltScale);
                    WriteQuantizedDeltaOfDelta(strokeBuf, pts, n, static (in StrokePoint p) => p.TiltY, PressureTiltScale);
                }
                if (hasTimestamp)
                {
                    WriteInt64DeltaOfDelta(strokeBuf, pts, n);
                }
            }

            strokeHdr[0] = (byte)mask;
            BinaryPrimitives.WriteUInt32LittleEndian(strokeHdr[1..5], (uint)strokeBuf.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(strokeHdr[5..9], (uint)n);
            ms.Write(strokeHdr);
            if (strokeBuf.Length > 0)
            {
                ms.Write(strokeBuf.GetBuffer(), 0, (int)strokeBuf.Length);
            }
        }

        return ms.ToArray();
    }

    /// <summary>
    /// Decodes a <c>UINK</c> v1 binary buffer into per-stroke <see cref="StrokePoint"/> arrays.
    /// Per-stroke errors are isolated: a malformed stroke is skipped with a warning and its slot
    /// is left <c>null</c> without failing the rest of the page.
    /// </summary>
    public static DecodedPageInk DecodePageStrokes(ReadOnlySpan<byte> data)
    {
        var warnings = new List<string>();
        if (data.Length < 10)
        {
            warnings.Add("UINK stream truncated before header.");
            return new DecodedPageInk(Array.Empty<StrokePoint[]?>(), warnings);
        }

        if (!data[0..4].SequenceEqual(Magic))
        {
            warnings.Add("Invalid UINK magic header.");
            return new DecodedPageInk(Array.Empty<StrokePoint[]?>(), warnings);
        }

        byte version = data[4];
        if (version != CurrentVersion)
        {
            warnings.Add($"Unsupported UINK stream version {version}.");
            return new DecodedPageInk(Array.Empty<StrokePoint[]?>(), warnings);
        }

        uint strokeCount = BinaryPrimitives.ReadUInt32LittleEndian(data[6..10]);
        if (strokeCount > MaxStrokesPerPage)
        {
            warnings.Add($"UINK stroke count {strokeCount} exceeds safety limit {MaxStrokesPerPage}.");
            return new DecodedPageInk(Array.Empty<StrokePoint[]?>(), warnings);
        }

        int maxPossibleStrokes = (data.Length - 10) / 9;
        if (strokeCount > (uint)maxPossibleStrokes)
        {
            warnings.Add($"UINK stroke count {strokeCount} exceeds maximum possible strokes ({maxPossibleStrokes}) for stream length {data.Length}.");
            return new DecodedPageInk(Array.Empty<StrokePoint[]?>(), warnings);
        }

        var result = new StrokePoint[]?[strokeCount];
        int offset = 10;

        for (int s = 0; s < strokeCount; s++)
        {
            if (offset + 9 > data.Length)
            {
                warnings.Add($"UINK stroke {s} header truncated at byte {offset}.");
                break;
            }

            var mask = (ChannelMask)data[offset];
            uint byteLength = BinaryPrimitives.ReadUInt32LittleEndian(data[(offset + 1)..(offset + 5)]);
            uint pointCount = BinaryPrimitives.ReadUInt32LittleEndian(data[(offset + 5)..(offset + 9)]);
            offset += 9;

            if (byteLength > (uint)(data.Length - offset))
            {
                warnings.Add($"UINK stroke {s} payload length {byteLength} exceeds remaining bytes {data.Length - offset}.");
                break;
            }

            int payloadStart = offset;
            int payloadEnd = offset + (int)byteLength;
            offset = payloadEnd; // Always advance past this stroke cleanly, even on error or unknown trailing channels.

            if (pointCount > MaxPointsPerStroke)
            {
                warnings.Add($"UINK stroke {s} point count {pointCount} exceeds safety limit {MaxPointsPerStroke}; skipped.");
                continue;
            }

            if (pointCount == 0)
            {
                result[s] = Array.Empty<StrokePoint>();
                continue;
            }

            try
            {
                var payload = data[payloadStart..payloadEnd];
                result[s] = DecodeSingleStroke(payload, mask, (int)pointCount);
            }
            catch (Exception ex)
            {
                warnings.Add($"UINK stroke {s} malformed ({ex.Message}); skipped.");
            }
        }

        return new DecodedPageInk(result, warnings);
    }

    private static StrokePoint[] DecodeSingleStroke(ReadOnlySpan<byte> payload, ChannelMask mask, int n)
    {
        int activeChannels =
            ((mask & ChannelMask.X) != 0 ? 1 : 0) +
            ((mask & ChannelMask.Y) != 0 ? 1 : 0) +
            ((mask & ChannelMask.Pressure) != 0 ? 1 : 0) +
            ((mask & ChannelMask.TiltXY) != 0 ? 2 : 0) +
            ((mask & ChannelMask.TimestampUs) != 0 ? 1 : 0);

        if (activeChannels == 0 || (long)n * activeChannels > payload.Length)
            throw new InvalidDataException($"UINK stroke payload ({payload.Length} bytes) is too small for {n} points across {activeChannels} channel(s).");

        int pos = 0;
        double spatialScale = (mask & ChannelMask.HighPrecisionSpatial) != 0
            ? HighPrecisionSpatialScale
            : DefaultSpatialScale;

        long[]? qx = (mask & ChannelMask.X) != 0 ? ReadDeltaOfDelta(payload, ref pos, n) : null;
        long[]? qy = (mask & ChannelMask.Y) != 0 ? ReadDeltaOfDelta(payload, ref pos, n) : null;
        long[]? qp = (mask & ChannelMask.Pressure) != 0 ? ReadDeltaOfDelta(payload, ref pos, n) : null;
        long[]? qtx = null;
        long[]? qty = null;
        if ((mask & ChannelMask.TiltXY) != 0)
        {
            qtx = ReadDeltaOfDelta(payload, ref pos, n);
            qty = ReadDeltaOfDelta(payload, ref pos, n);
        }
        long[]? ts = (mask & ChannelMask.TimestampUs) != 0 ? ReadDeltaOfDelta(payload, ref pos, n) : null;

        double invSpatial = 1.0 / spatialScale;
        const double invPT = 1.0 / PressureTiltScale;

        var pts = new StrokePoint[n];
        for (int i = 0; i < n; i++)
        {
            float x = qx != null ? (float)(qx[i] * invSpatial) : 0f;
            float y = qy != null ? (float)(qy[i] * invSpatial) : 0f;
            float p = qp != null ? (float)(qp[i] * invPT) : 0.5f;
            float tx = qtx != null ? (float)(qtx[i] * invPT) : 0f;
            float ty = qty != null ? (float)(qty[i] * invPT) : 0f;
            long t = ts != null ? ts[i] : 0L;
            pts[i] = new StrokePoint(x, y, p, tx, ty, t);
        }

        return pts;
    }

    private delegate float FloatSelector(in StrokePoint pt);

    private static void WriteQuantizedDeltaOfDelta(
        MemoryStream dest,
        StrokePoint[] pts,
        int n,
        FloatSelector selector,
        double scale)
    {
        long prev = 0;
        long prevDelta = 0;
        for (int i = 0; i < n; i++)
        {
            double raw = selector(in pts[i]);
            if (!double.IsFinite(raw)) raw = 0.0;
            long q = (long)Math.Round(raw * scale, MidpointRounding.AwayFromZero);

            long toEncode;
            if (i == 0)
            {
                toEncode = q;
            }
            else if (i == 1)
            {
                long d = unchecked(q - prev);
                toEncode = d;
                prevDelta = d;
            }
            else
            {
                long d = unchecked(q - prev);
                toEncode = unchecked(d - prevDelta);
                prevDelta = d;
            }

            prev = q;
            WriteVarint(dest, ZigZagEncode(toEncode));
        }
    }

    private static void WriteInt64DeltaOfDelta(MemoryStream dest, StrokePoint[] pts, int n)
    {
        long prev = 0;
        long prevDelta = 0;
        for (int i = 0; i < n; i++)
        {
            long v = pts[i].TimestampUs;
            long toEncode;
            if (i == 0)
            {
                toEncode = v;
            }
            else if (i == 1)
            {
                long d = unchecked(v - prev);
                toEncode = d;
                prevDelta = d;
            }
            else
            {
                long d = unchecked(v - prev);
                toEncode = unchecked(d - prevDelta);
                prevDelta = d;
            }

            prev = v;
            WriteVarint(dest, ZigZagEncode(toEncode));
        }
    }

    private static long[] ReadDeltaOfDelta(ReadOnlySpan<byte> src, ref int pos, int n)
    {
        var values = new long[n];
        long prev = 0;
        long prevDelta = 0;

        for (int i = 0; i < n; i++)
        {
            long decoded = ZigZagDecode(ReadVarint(src, ref pos));
            long v;
            if (i == 0)
            {
                v = decoded;
            }
            else if (i == 1)
            {
                prevDelta = decoded;
                v = unchecked(prev + prevDelta);
            }
            else
            {
                prevDelta = unchecked(prevDelta + decoded);
                v = unchecked(prev + prevDelta);
            }

            values[i] = v;
            prev = v;
        }

        return values;
    }

    private static ulong ZigZagEncode(long value) => (ulong)((value << 1) ^ (value >> 63));

    private static long ZigZagDecode(ulong encoded) => (long)((encoded >> 1) ^ (ulong)-(long)(encoded & 1UL));

    private static void WriteVarint(MemoryStream dest, ulong value)
    {
        while (value >= 0x80UL)
        {
            dest.WriteByte((byte)((value & 0x7FUL) | 0x80UL));
            value >>= 7;
        }
        dest.WriteByte((byte)value);
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> src, ref int pos)
    {
        ulong result = 0;
        int shift = 0;
        while (true)
        {
            if (pos >= src.Length)
                throw new InvalidDataException("Unexpected end of UINK varint stream.");
            if (shift >= 64)
                throw new InvalidDataException("UINK varint exceeds 64 bits.");

            byte b = src[pos++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return result;
            shift += 7;
        }
    }
}
