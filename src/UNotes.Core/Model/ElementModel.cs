namespace UNotes.Core.Model;

/// <summary>
/// A reusable sticker/diagram element (normalized strokes and/or canvas objects)
/// persisted in the local database and grouped by CollectionName for the Elements tray.
/// </summary>
public sealed class ElementModel
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string CollectionName { get; set; } = "General";
    public string Title { get; set; } = "Untitled Element";
    public string StrokesJson { get; set; } = "[]";
    public string ObjectsJson { get; set; } = "[]";
    public double Width { get; set; }
    public double Height { get; set; }
    public long CreatedAtMs { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
