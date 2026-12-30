using System.Text.Json;
using System.Text.Json.Serialization;
using UNotes.Core.Model;

namespace UNotes.Core.Packaging;

public static class UnotesPackageConstants
{
    public const int CurrentFormatVersion = 1;
    public const int SupportedFormatVersion = 1;
    public const string MimeTypeEntryName = "mimetype";
    public const string MimeTypeValue = "application/vnd.unotes.notebook";
    public const string ManifestEntryName = "manifest.json";
    public const string CoordinateSpacePageLocal = "page-local";
    public const string CoordinateSpaceWorld = "world";
}

public sealed class UnotesManifest
{
    public int FormatVersion { get; set; } = UnotesPackageConstants.CurrentFormatVersion;
    public int MinReaderVersion { get; set; } = UnotesPackageConstants.CurrentFormatVersion;
    public string AppVersion { get; set; } = "1.0.0";
    public long ExportedAtUtcMs { get; set; }
    public UnotesNotebookDto Notebook { get; set; } = new();
    public List<UnotesPageRefDto> Pages { get; set; } = new();
    public Dictionary<string, UnotesAssetEntry> Assets { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class UnotesNotebookDto
{
    public string Title { get; set; } = "Untitled Notebook";
    public uint CoverColorArgb { get; set; } = 0xFF2563EB;
    public string CoverStyle { get; set; } = nameof(NotebookCoverStyle.Minimal);
    public string PaperTemplate { get; set; } = nameof(Model.PaperTemplate.Ruled);
    public string PaperColor { get; set; } = nameof(Model.PaperColor.White);
    public string PageSize { get; set; } = nameof(Model.PageSize.A4);
    public bool IsLandscape { get; set; }
    public string CanvasMode { get; set; } = nameof(Model.CanvasMode.FixedPages);
    public string ScrollDirection { get; set; } = nameof(Model.ScrollDirection.Vertical);
    public bool IsFavorite { get; set; }
    public string? PdfAssetId { get; set; }
    public long CreatedAtUtcMs { get; set; }
    public long UpdatedAtUtcMs { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class UnotesPageRefDto
{
    public string PageId { get; set; } = string.Empty;
    public int PageIndex { get; set; }
    public string JsonPath { get; set; } = string.Empty;
    public string? InkPath { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class UnotesAssetEntry
{
    public string Path { get; set; } = string.Empty;
    public string Extension { get; set; } = string.Empty;
    public string MimeType { get; set; } = "application/octet-stream";
    public long ByteLength { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class UnotesPageDto
{
    public string PageId { get; set; } = string.Empty;
    public int PageIndex { get; set; }
    public double Width { get; set; } = 794.0;
    public double Height { get; set; } = 1123.0;
    public string PaperTemplate { get; set; } = nameof(Model.PaperTemplate.Ruled);
    public string PaperColor { get; set; } = nameof(Model.PaperColor.White);
    public int RotationDegrees { get; set; }
    public bool IsBookmarked { get; set; }
    public string? PdfAssetId { get; set; }
    public int? PdfPageIndex { get; set; }
    public string CoordinateSpace { get; set; } = UnotesPackageConstants.CoordinateSpacePageLocal;
    public List<UnotesStrokeHeaderDto> Strokes { get; set; } = new();
    public List<UnotesCanvasObjectDto> Objects { get; set; } = new();

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class UnotesStrokeHeaderDto
{
    public string Id { get; set; } = string.Empty;
    public string Tool { get; set; } = nameof(StrokeTool.FountainPen);
    public uint ColorArgb { get; set; } = 0xFF1A1A2E;
    public uint FillColorArgb { get; set; }
    public float BaseWidth { get; set; } = 2.5f;
    public float TipSharpness { get; set; } = 0.55f;
    public double OriginX { get; set; }
    public double OriginY { get; set; }
    public long ZOrder { get; set; }
    public bool IsGeometricShape { get; set; }
    public long UpdatedAtUtcMs { get; set; }
    public int PointCount { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class UnotesCanvasObjectDto
{
    public string Id { get; set; } = string.Empty;
    public string Kind { get; set; } = nameof(CanvasObjectKind.TextBox);
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double RotationDegrees { get; set; }
    public long ZOrder { get; set; }
    public long UpdatedAtUtcMs { get; set; }

    // Image properties
    public string? AssetId { get; set; }
    public float CropLeft { get; set; }
    public float CropTop { get; set; }
    public float CropRight { get; set; } = 1.0f;
    public float CropBottom { get; set; } = 1.0f;

    // TextBox properties
    public string? Text { get; set; }
    public string? FontFamily { get; set; }
    public float FontSize { get; set; } = 16.0f;
    public uint TextColorArgb { get; set; } = 0xFF0F172A;
    public uint BackgroundColorArgb { get; set; } = 0xF2FFFFFF;
    public uint BorderColorArgb { get; set; } = 0xFFCBD5E1;

    // Tape & PdfHighlight shared fill color
    public uint FillColorArgb { get; set; } = 0xFF2563EB;
    public bool IsRevealed { get; set; }

    // PdfHighlight rects ([minX, minY, maxX, maxY] in page-local or world coordinates)
    public List<double[]>? HighlightRects { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

internal static class UnotesEnumParsing
{
    public static TEnum ParseOrDefault<TEnum>(string? value, TEnum fallback) where TEnum : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        // Reject raw numeric strings so only symbolic names are accepted.
        char first = value.TrimStart()[0];
        if (char.IsDigit(first) || first == '-' || first == '+') return fallback;

        if (Enum.TryParse<TEnum>(value.Trim(), ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
        {
            return parsed;
        }

        return fallback;
    }
}
