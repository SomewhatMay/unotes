namespace UNotes.Core.Model;

public enum StrokeTool : byte
{
    FountainPen = 0,
    BallPen = 1,
    Highlighter = 2,
    BrushPen = 3,
    Pencil = 4
}

public enum EraserMode : byte
{
    Stroke = 0,
    Precision = 1,
    Standard = 2
}

public enum CanvasMode : byte
{
    FixedPages = 0,
    InfiniteCanvas = 1
}

public enum PaperTemplate : byte
{
    Blank = 0,
    Ruled = 1,
    Grid = 2,
    Dotted = 3,
    Cornell = 4,
    NarrowRuled = 5,
    WideRuled = 6,
    IsometricGrid = 7,
    MusicStaff = 8,
    Checklist = 9,
    DailyPlanner = 10,
    TwoColumn = 11
}

public static class PaperTemplateExtensions
{
    public static string GetDisplayName(this PaperTemplate template) => template switch
    {
        PaperTemplate.Blank => "Blank",
        PaperTemplate.Ruled => "Ruled",
        PaperTemplate.Grid => "Grid",
        PaperTemplate.Dotted => "Dotted",
        PaperTemplate.Cornell => "Cornell Notes",
        PaperTemplate.NarrowRuled => "Narrow Ruled",
        PaperTemplate.WideRuled => "Wide Ruled",
        PaperTemplate.IsometricGrid => "Isometric Grid",
        PaperTemplate.MusicStaff => "Music Staff",
        PaperTemplate.Checklist => "Checklist",
        PaperTemplate.DailyPlanner => "Daily Planner",
        PaperTemplate.TwoColumn => "Two-Column Notes",
        _ => template.ToString()
    };
}

public enum PaperColor : byte
{
    White = 0,
    Cream = 1,
    Dark = 2
}

public enum PageSize : byte
{
    A4 = 0,
    Letter = 1
}

public enum ScrollDirection : byte
{
    Vertical = 0,
    Horizontal = 1
}

public enum NotebookCoverStyle : byte
{
    Solid = 0,
    Minimal = 1,
    Striped = 2,
    Academic = 3
}

public static class PageSizeDimensions
{
    public static (double Width, double Height) GetDipSize(PageSize size, bool isLandscape)
    {
        (double w, double h) = size switch
        {
            PageSize.Letter => (816.0, 1056.0), // 8.5 x 11 in @ 96 DPI
            _ => (794.0, 1123.0)                // A4 @ 96 DPI
        };
        return isLandscape ? (h, w) : (w, h);
    }
}
