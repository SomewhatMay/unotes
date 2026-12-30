namespace UNotes.Core.Model;

public sealed class PageModel
{
    public Guid PageId { get; init; } = Guid.NewGuid();
    public Guid NotebookId { get; set; }
    public int PageIndex { get; set; }
    public double Width { get; set; } = 794.0;   // A4 @ 96 DPI
    public double Height { get; set; } = 1123.0; // A4 @ 96 DPI
    public PaperTemplate Template { get; set; } = PaperTemplate.Ruled;
    public PaperColor PaperColor { get; set; } = PaperColor.White;
    public int RotationDegrees { get; set; }     // 0, 90, 180, 270
    public bool IsBookmarked { get; set; }
    public string? PdfSourcePath { get; set; }
    public int? PdfPageIndex { get; set; }
    public double? CameraWorldX { get; set; }
    public double? CameraWorldY { get; set; }
    public float? CameraZoom { get; set; }
    public long? DeletedAtUtcMs { get; set; }
    public List<Stroke> Strokes { get; } = new();

    public bool IsDeleted => DeletedAtUtcMs.HasValue;
    public bool HasSavedCamera => CameraWorldX.HasValue && CameraWorldY.HasValue && CameraZoom.HasValue;

    public double EffectiveWidth => (RotationDegrees % 180 == 0) ? Width : Height;
    public double EffectiveHeight => (RotationDegrees % 180 == 0) ? Height : Width;

    public PageModel CloneMetadata(int newPageIndex, Guid? newPageId = null, bool preserveCamera = false)
    {
        bool keepCam = preserveCamera || newPageId.HasValue;
        return new PageModel
        {
            PageId = newPageId ?? Guid.NewGuid(),
            NotebookId = NotebookId,
            PageIndex = newPageIndex,
            Width = Width,
            Height = Height,
            Template = Template,
            PaperColor = PaperColor,
            RotationDegrees = RotationDegrees,
            IsBookmarked = false,
            PdfSourcePath = PdfSourcePath,
            PdfPageIndex = PdfPageIndex,
            CameraWorldX = keepCam ? CameraWorldX : null,
            CameraWorldY = keepCam ? CameraWorldY : null,
            CameraZoom = keepCam ? CameraZoom : null
        };
    }
}

public sealed class DocumentModel
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Title { get; set; } = "Untitled Note";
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
    public List<PageModel> Pages { get; } = new();

    public NotebookModel ToNotebookModel() => new()
    {
        Id = Id,
        Title = Title,
        FolderId = FolderId,
        CoverColorArgb = CoverColorArgb,
        CoverStyle = CoverStyle,
        PaperTemplate = PaperTemplate,
        PaperColor = PaperColor,
        PageSize = PageSize,
        IsLandscape = IsLandscape,
        CanvasMode = CanvasMode,
        ScrollDirection = ScrollDirection,
        IsFavorite = IsFavorite,
        PdfPath = PdfPath,
        CreatedAtUtcMs = CreatedAtUtcMs,
        UpdatedAtUtcMs = UpdatedAtUtcMs,
        DeletedAtUtcMs = DeletedAtUtcMs
    };

    public static DocumentModel FromNotebookModel(NotebookModel nb) => new()
    {
        Id = nb.Id,
        Title = nb.Title,
        FolderId = nb.FolderId,
        CoverColorArgb = nb.CoverColorArgb,
        CoverStyle = nb.CoverStyle,
        PaperTemplate = nb.PaperTemplate,
        PaperColor = nb.PaperColor,
        PageSize = nb.PageSize,
        IsLandscape = nb.IsLandscape,
        CanvasMode = nb.CanvasMode,
        ScrollDirection = nb.ScrollDirection,
        IsFavorite = nb.IsFavorite,
        PdfPath = nb.PdfPath,
        CreatedAtUtcMs = nb.CreatedAtUtcMs,
        UpdatedAtUtcMs = nb.UpdatedAtUtcMs,
        DeletedAtUtcMs = nb.DeletedAtUtcMs
    };

    public static DocumentModel CreateDefault(string title = "Phase 1 Spike Note", CanvasMode mode = CanvasMode.FixedPages)
    {
        var doc = new DocumentModel
        {
            Title = title,
            CanvasMode = mode,
            PaperTemplate = mode == CanvasMode.InfiniteCanvas ? PaperTemplate.Grid : PaperTemplate.Ruled
        };
        var (w, h) = PageSizeDimensions.GetDipSize(doc.PageSize, doc.IsLandscape);
        doc.Pages.Add(new PageModel
        {
            NotebookId = doc.Id,
            PageIndex = 0,
            Width = w,
            Height = h,
            Template = doc.PaperTemplate,
            PaperColor = doc.PaperColor
        });
        return doc;
    }
}
