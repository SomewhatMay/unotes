namespace UNotes.Core.Model;

public sealed class PageModel
{
    public int PageIndex { get; init; }
    public double Width { get; set; } = 794.0;   // A4 @ 96 DPI
    public double Height { get; set; } = 1123.0; // A4 @ 96 DPI
    public PaperTemplate Template { get; set; } = PaperTemplate.Ruled;
    public int? PdfPageIndex { get; set; }
    public List<Stroke> Strokes { get; } = new();
}

public sealed class DocumentModel
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Title { get; set; } = "Untitled Note";
    public CanvasMode CanvasMode { get; set; } = CanvasMode.FixedPages;
    public string? PdfPath { get; set; }
    public List<PageModel> Pages { get; } = new();

    public static DocumentModel CreateDefault(string title = "Phase 1 Spike Note", CanvasMode mode = CanvasMode.FixedPages)
    {
        var doc = new DocumentModel
        {
            Title = title,
            CanvasMode = mode
        };
        doc.Pages.Add(new PageModel { PageIndex = 0 });
        return doc;
    }
}
