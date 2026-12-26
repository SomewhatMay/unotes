namespace UNotes.Core.Model;

public enum StrokeTool : byte
{
    FountainPen = 0,
    BallPen = 1,
    Highlighter = 2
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
    Grid = 2
}
