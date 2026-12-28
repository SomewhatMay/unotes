namespace UNotes.Core.Model;

public enum CanvasObjectKind : byte
{
    Image = 0,
    TextBox = 1,
    Tape = 2,
    PdfHighlight = 3
}

/// <summary>
/// Non-ink canvas object persisted in the local database (Image with rectangular crop, TextBox,
/// interactive study Tape strip, or native PDF text Multiply highlight).
/// </summary>
public sealed class CanvasObject
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public int PageIndex { get; set; }
    public Guid? PageId { get; set; }
    public CanvasObjectKind Kind { get; init; }
    public RectD WorldRect { get; set; }
    public double RotationDegrees { get; set; }
    public long ZOrder { get; set; }
    public bool IsDeleted { get; set; }
    public long UpdatedAtUtcMs { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    // Image properties
    public string? AssetPath { get; set; }
    public float CropLeft { get; set; }
    public float CropTop { get; set; }
    public float CropRight { get; set; } = 1.0f;
    public float CropBottom { get; set; } = 1.0f;

    // TextBox properties
    public string Text { get; set; } = string.Empty;
    public string FontFamily { get; set; } = "Segoe UI";
    public float FontSize { get; set; } = 16.0f;
    public uint TextColorArgb { get; set; } = 0xFF0F172A;
    public uint BackgroundColorArgb { get; set; } = 0xF2FFFFFF;
    public uint BorderColorArgb { get; set; } = 0xFFCBD5E1;

    // Tape & PdfHighlight shared fill color
    public uint FillColorArgb { get; set; } = 0xFF2563EB;

    // Tape property
    public bool IsRevealed { get; set; }

    // PdfHighlight rects (world-space)
    public List<RectD> HighlightRects { get; set; } = new();

    public RectD GetBounds()
    {
        if (Kind == CanvasObjectKind.PdfHighlight && HighlightRects.Count > 0)
        {
            var r = RectD.Empty;
            for (int i = 0; i < HighlightRects.Count; i++)
            {
                r = r.Union(HighlightRects[i]);
            }
            return r;
        }

        if (Math.Abs(RotationDegrees % 360.0) < 1e-3)
        {
            return WorldRect;
        }

        double cx = (WorldRect.MinX + WorldRect.MaxX) * 0.5;
        double cy = (WorldRect.MinY + WorldRect.MaxY) * 0.5;
        double rad = RotationDegrees * Math.PI / 180.0;
        double cos = Math.Cos(rad);
        double sin = Math.Sin(rad);
        double hw = WorldRect.Width * 0.5;
        double hh = WorldRect.Height * 0.5;
        double rx = Math.Abs(hw * cos) + Math.Abs(hh * sin);
        double ry = Math.Abs(hw * sin) + Math.Abs(hh * cos);
        return RectD.FromMinMax(cx - rx, cy - ry, cx + rx, cy + ry);
    }

    public CanvasObject Clone(bool? isDeleted = null, Guid? newId = null)
    {
        return new CanvasObject
        {
            Id = newId ?? Id,
            PageIndex = PageIndex,
            PageId = PageId,
            Kind = Kind,
            WorldRect = WorldRect,
            RotationDegrees = RotationDegrees,
            ZOrder = ZOrder,
            IsDeleted = isDeleted ?? IsDeleted,
            UpdatedAtUtcMs = UpdatedAtUtcMs,
            AssetPath = AssetPath,
            CropLeft = CropLeft,
            CropTop = CropTop,
            CropRight = CropRight,
            CropBottom = CropBottom,
            Text = Text,
            FontFamily = FontFamily,
            FontSize = FontSize,
            TextColorArgb = TextColorArgb,
            BackgroundColorArgb = BackgroundColorArgb,
            BorderColorArgb = BorderColorArgb,
            FillColorArgb = FillColorArgb,
            IsRevealed = IsRevealed,
            HighlightRects = new List<RectD>(HighlightRects)
        };
    }

    public static CanvasObject CreateImage(
        int pageIndex,
        Guid? pageId,
        RectD worldRect,
        string assetPath,
        long zOrder = 0) => new()
    {
        PageIndex = pageIndex,
        PageId = pageId,
        Kind = CanvasObjectKind.Image,
        WorldRect = worldRect,
        AssetPath = assetPath,
        ZOrder = zOrder
    };

    public static CanvasObject CreateTextBox(
        int pageIndex,
        Guid? pageId,
        RectD worldRect,
        string text,
        uint textColorArgb = 0xFF0F172A,
        float fontSize = 16.0f,
        string fontFamily = "Segoe UI",
        long zOrder = 0) => new()
    {
        PageIndex = pageIndex,
        PageId = pageId,
        Kind = CanvasObjectKind.TextBox,
        WorldRect = worldRect,
        Text = text,
        TextColorArgb = textColorArgb,
        FontSize = fontSize,
        FontFamily = fontFamily,
        ZOrder = zOrder
    };

    public static CanvasObject CreateTape(
        int pageIndex,
        Guid? pageId,
        RectD worldRect,
        uint fillColorArgb = 0xFF2563EB,
        long zOrder = 0) => new()
    {
        PageIndex = pageIndex,
        PageId = pageId,
        Kind = CanvasObjectKind.Tape,
        WorldRect = worldRect,
        FillColorArgb = fillColorArgb,
        IsRevealed = false,
        ZOrder = zOrder
    };

    public static CanvasObject CreatePdfHighlight(
        int pageIndex,
        Guid? pageId,
        IReadOnlyList<RectD> worldRects,
        uint fillColorArgb = 0x66FFE600,
        long zOrder = 0)
    {
        var bounds = RectD.Empty;
        var list = new List<RectD>(worldRects.Count);
        for (int i = 0; i < worldRects.Count; i++)
        {
            list.Add(worldRects[i]);
            bounds = bounds.Union(worldRects[i]);
        }
        return new CanvasObject
        {
            PageIndex = pageIndex,
            PageId = pageId,
            Kind = CanvasObjectKind.PdfHighlight,
            WorldRect = bounds,
            FillColorArgb = fillColorArgb,
            HighlightRects = list,
            ZOrder = zOrder
        };
    }
}
