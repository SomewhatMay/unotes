namespace UNotes.Core.Model;

public sealed class FolderModel
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; set; } = "New Folder";
    public Guid? ParentFolderId { get; set; }
    public long CreatedAtUtcMs { get; init; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long UpdatedAtUtcMs { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long? DeletedAtUtcMs { get; set; }

    public bool IsDeleted => DeletedAtUtcMs.HasValue;
}

public sealed class NotebookModel
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Title { get; set; } = "Untitled Notebook";
    public Guid? FolderId { get; set; }
    public uint CoverColorArgb { get; set; } = 0xFF2563EB;
    public NotebookCoverStyle CoverStyle { get; set; } = NotebookCoverStyle.Minimal;
    public PaperTemplate PaperTemplate { get; set; } = PaperTemplate.Ruled;
    public PaperColor PaperColor { get; set; } = PaperColor.White;
    public PageSize PageSize { get; set; } = PageSize.A4;
    public bool IsLandscape { get; set; }
    public CanvasMode CanvasMode { get; set; } = CanvasMode.FixedPages;
    public ScrollDirection ScrollDirection { get; set; } = ScrollDirection.Vertical;
    public bool IsFavorite { get; set; }
    public string? PdfPath { get; set; }
    public long CreatedAtUtcMs { get; init; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long UpdatedAtUtcMs { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long? DeletedAtUtcMs { get; set; }

    public bool IsDeleted => DeletedAtUtcMs.HasValue;

    public (double Width, double Height) GetDefaultPageDimensions()
        => PageSizeDimensions.GetDipSize(PageSize, IsLandscape);
}

public sealed class PenPreset
{
    public uint[] ColorPresets { get; set; }
    public float[] ThicknessPresets { get; set; }
    public int SelectedColorIndex { get; set; }
    public int SelectedThicknessIndex { get; set; }

    public PenPreset(uint[] colorPresets, float[] thicknessPresets, int selectedColorIndex = 0, int selectedThicknessIndex = 1)
    {
        ColorPresets = colorPresets;
        ThicknessPresets = thicknessPresets;
        SelectedColorIndex = Math.Clamp(selectedColorIndex, 0, Math.Max(0, colorPresets.Length - 1));
        SelectedThicknessIndex = Math.Clamp(selectedThicknessIndex, 0, Math.Max(0, thicknessPresets.Length - 1));
    }

    public uint ActiveColorArgb => ColorPresets.Length > 0
        ? ColorPresets[Math.Clamp(SelectedColorIndex, 0, ColorPresets.Length - 1)]
        : 0xFF1A1A2E;

    public float ActiveThickness => ThicknessPresets.Length > 0
        ? ThicknessPresets[Math.Clamp(SelectedThicknessIndex, 0, ThicknessPresets.Length - 1)]
        : 2.5f;

    public static PenPreset CreateDefaultPen() => new(
        colorPresets: [0xFF1A1A2E, 0xFF2563EB, 0xFFDC2626],
        thicknessPresets: [1.8f, 2.8f, 4.6f],
        selectedColorIndex: 0,
        selectedThicknessIndex: 1);

    public static PenPreset CreateDefaultHighlighter() => new(
        colorPresets: [0x66FFE600, 0x664ADE80, 0x66F472B6],
        thicknessPresets: [12.0f, 18.0f, 26.0f],
        selectedColorIndex: 0,
        selectedThicknessIndex: 1);
}
