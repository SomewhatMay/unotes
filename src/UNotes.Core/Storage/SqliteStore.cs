using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using UNotes.Core.Geometry;
using UNotes.Core.Model;

namespace UNotes.Core.Storage;

public sealed record SearchHit(Guid DocumentId, string Title, int? PageIndex, string Snippet);

public interface IUndoableOperation
{
    void Apply(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null);
    void Revert(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null);
}

public sealed class AddStrokeOperation : IUndoableOperation
{
    public Stroke Stroke { get; }
    public Guid? PageId { get; }

    public AddStrokeOperation(Stroke stroke, Guid? pageId = null)
    {
        Stroke = stroke;
        PageId = pageId;
    }

    public void Apply(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        Stroke.IsDeleted = false;
        store.UpsertStroke(documentId, Stroke, PageId);
        onStrokeAdded?.Invoke(Stroke);
    }

    public void Revert(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        Stroke.IsDeleted = true;
        store.SetStrokeDeleted(Stroke.Id, true);
        onStrokeDeleted?.Invoke(Stroke.Id);
    }
}

public sealed class EraseBatchOperation : IUndoableOperation
{
    public IReadOnlyList<Stroke> RemovedStrokes { get; }
    public IReadOnlyList<Stroke> AddedFragments { get; }
    public Guid? PageId { get; }
    private readonly IReadOnlyDictionary<int, Guid>? _pageIdsByIndex;

    public EraseBatchOperation(
        IReadOnlyList<Stroke> removedStrokes,
        IReadOnlyList<Stroke> addedFragments,
        Guid? pageId = null,
        IReadOnlyDictionary<int, Guid>? pageIdsByIndex = null)
    {
        RemovedStrokes = removedStrokes;
        AddedFragments = addedFragments;
        PageId = pageId;
        _pageIdsByIndex = pageIdsByIndex;
    }

    public void Apply(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        store.ExecuteInTransaction(() =>
        {
            foreach (var s in RemovedStrokes)
            {
                s.IsDeleted = true;
                store.SetStrokeDeleted(s.Id, true);
                onStrokeDeleted?.Invoke(s.Id);
            }
            foreach (var f in AddedFragments)
            {
                f.IsDeleted = false;
                Guid? fragPageId = PageId;
                if (_pageIdsByIndex != null && _pageIdsByIndex.TryGetValue(f.PageIndex, out var mappedId))
                {
                    fragPageId = mappedId;
                }
                store.UpsertStroke(documentId, f, fragPageId);
                onStrokeAdded?.Invoke(f);
            }
        });
    }

    public void Revert(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        store.ExecuteInTransaction(() =>
        {
            foreach (var f in AddedFragments)
            {
                f.IsDeleted = true;
                store.SetStrokeDeleted(f.Id, true);
                onStrokeDeleted?.Invoke(f.Id);
            }
            foreach (var s in RemovedStrokes)
            {
                s.IsDeleted = false;
                store.SetStrokeDeleted(s.Id, false);
                onStrokeAdded?.Invoke(s);
            }
        });
    }
}

public sealed class AddPageOperation : IUndoableOperation
{
    public PageModel Page { get; }
    private readonly Action? _onPagesChanged;

    public AddPageOperation(PageModel page, Action? onPagesChanged = null)
    {
        Page = page;
        _onPagesChanged = onPagesChanged;
    }

    public void Apply(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        if (store.PageExists(Page.PageId))
        {
            store.RestorePage(documentId, Page.PageId, Page.PageIndex);
        }
        else
        {
            store.InsertPageExact(documentId, Page);
        }
        _onPagesChanged?.Invoke();
    }

    public void Revert(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        store.SoftDeletePage(documentId, Page.PageId);
        _onPagesChanged?.Invoke();
    }
}

public sealed class DeletePageOperation : IUndoableOperation
{
    public Guid PageId { get; }
    public int OriginalIndex { get; }
    private readonly Action? _onPagesChanged;

    public DeletePageOperation(Guid pageId, int originalIndex, Action? onPagesChanged = null)
    {
        PageId = pageId;
        OriginalIndex = originalIndex;
        _onPagesChanged = onPagesChanged;
    }

    public void Apply(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        store.SoftDeletePage(documentId, PageId);
        _onPagesChanged?.Invoke();
    }

    public void Revert(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        store.RestorePage(documentId, PageId, OriginalIndex);
        _onPagesChanged?.Invoke();
    }
}

public sealed class RotatePageOperation : IUndoableOperation
{
    public Guid PageId { get; }
    public int DeltaDegrees { get; }
    private readonly Action? _onPagesChanged;

    public RotatePageOperation(Guid pageId, int deltaDegrees = 90, Action? onPagesChanged = null)
    {
        PageId = pageId;
        DeltaDegrees = deltaDegrees;
        _onPagesChanged = onPagesChanged;
    }

    public void Apply(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        store.RotatePage(documentId, PageId, DeltaDegrees);
        _onPagesChanged?.Invoke();
    }

    public void Revert(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        store.RotatePage(documentId, PageId, -DeltaDegrees);
        _onPagesChanged?.Invoke();
    }
}

public sealed class ReorderPageOperation : IUndoableOperation
{
    public Guid PageId { get; }
    public int OldIndex { get; }
    public int NewIndex { get; }
    private readonly Action? _onPagesChanged;

    public ReorderPageOperation(Guid pageId, int oldIndex, int newIndex, Action? onPagesChanged = null)
    {
        PageId = pageId;
        OldIndex = oldIndex;
        NewIndex = newIndex;
        _onPagesChanged = onPagesChanged;
    }

    public void Apply(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        store.ReorderPage(documentId, PageId, NewIndex);
        _onPagesChanged?.Invoke();
    }

    public void Revert(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        store.ReorderPage(documentId, PageId, OldIndex);
        _onPagesChanged?.Invoke();
    }
}

public sealed class ChangePageTemplatesOperation : IUndoableOperation
{
    public IReadOnlyDictionary<Guid, PaperTemplate> BeforeTemplates { get; }
    public IReadOnlyDictionary<Guid, PaperTemplate> AfterTemplates { get; }
    public PaperTemplate? BeforeNotebookTemplate { get; }
    public PaperTemplate? AfterNotebookTemplate { get; }
    private readonly Action? _onPagesChanged;

    public ChangePageTemplatesOperation(
        IReadOnlyDictionary<Guid, PaperTemplate> beforeTemplates,
        IReadOnlyDictionary<Guid, PaperTemplate> afterTemplates,
        PaperTemplate? beforeNotebookTemplate = null,
        PaperTemplate? afterNotebookTemplate = null,
        Action? onPagesChanged = null)
    {
        BeforeTemplates = new Dictionary<Guid, PaperTemplate>(beforeTemplates);
        AfterTemplates = new Dictionary<Guid, PaperTemplate>(afterTemplates);
        BeforeNotebookTemplate = beforeNotebookTemplate;
        AfterNotebookTemplate = afterNotebookTemplate;
        _onPagesChanged = onPagesChanged;
    }

    public static ChangePageTemplatesOperation ForSinglePage(
        Guid pageId,
        PaperTemplate beforeTemplate,
        PaperTemplate afterTemplate,
        Action? onPagesChanged = null) =>
        new(
            new Dictionary<Guid, PaperTemplate> { [pageId] = beforeTemplate },
            new Dictionary<Guid, PaperTemplate> { [pageId] = afterTemplate },
            onPagesChanged: onPagesChanged);

    public static ChangePageTemplatesOperation ForAllPages(
        IReadOnlyDictionary<Guid, PaperTemplate> beforePageTemplates,
        PaperTemplate beforeNotebookTemplate,
        PaperTemplate afterTemplate,
        Action? onPagesChanged = null)
    {
        var afterMap = new Dictionary<Guid, PaperTemplate>(beforePageTemplates.Count);
        foreach (var pageId in beforePageTemplates.Keys)
        {
            afterMap[pageId] = afterTemplate;
        }
        return new ChangePageTemplatesOperation(
            beforePageTemplates,
            afterMap,
            beforeNotebookTemplate,
            afterTemplate,
            onPagesChanged);
    }

    public void Apply(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        store.ExecuteInTransaction(() =>
        {
            foreach (var (pageId, tpl) in AfterTemplates)
            {
                store.SetSinglePagePaperTemplate(pageId, tpl);
            }
            if (AfterNotebookTemplate.HasValue)
            {
                store.SetNotebookDefaultPaperTemplate(documentId, AfterNotebookTemplate.Value);
            }
        });
        _onPagesChanged?.Invoke();
    }

    public void Revert(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        store.ExecuteInTransaction(() =>
        {
            foreach (var (pageId, tpl) in BeforeTemplates)
            {
                store.SetSinglePagePaperTemplate(pageId, tpl);
            }
            if (BeforeNotebookTemplate.HasValue)
            {
                store.SetNotebookDefaultPaperTemplate(documentId, BeforeNotebookTemplate.Value);
            }
        });
        _onPagesChanged?.Invoke();
    }
}

public sealed class ChangePagePaperColorsOperation : IUndoableOperation
{
    public IReadOnlyDictionary<Guid, PaperColor> BeforeColors { get; }
    public IReadOnlyDictionary<Guid, PaperColor> AfterColors { get; }
    public PaperColor? BeforeNotebookColor { get; }
    public PaperColor? AfterNotebookColor { get; }
    private readonly Action? _onPagesChanged;

    public ChangePagePaperColorsOperation(
        IReadOnlyDictionary<Guid, PaperColor> beforeColors,
        IReadOnlyDictionary<Guid, PaperColor> afterColors,
        PaperColor? beforeNotebookColor = null,
        PaperColor? afterNotebookColor = null,
        Action? onPagesChanged = null)
    {
        BeforeColors = new Dictionary<Guid, PaperColor>(beforeColors);
        AfterColors = new Dictionary<Guid, PaperColor>(afterColors);
        BeforeNotebookColor = beforeNotebookColor;
        AfterNotebookColor = afterNotebookColor;
        _onPagesChanged = onPagesChanged;
    }

    public static ChangePagePaperColorsOperation ForSinglePage(
        Guid pageId,
        PaperColor beforeColor,
        PaperColor afterColor,
        Action? onPagesChanged = null) =>
        new(
            new Dictionary<Guid, PaperColor> { [pageId] = beforeColor },
            new Dictionary<Guid, PaperColor> { [pageId] = afterColor },
            onPagesChanged: onPagesChanged);

    public static ChangePagePaperColorsOperation ForAllPages(
        IReadOnlyDictionary<Guid, PaperColor> beforePageColors,
        PaperColor beforeNotebookColor,
        PaperColor afterColor,
        Action? onPagesChanged = null)
    {
        var afterMap = new Dictionary<Guid, PaperColor>(beforePageColors.Count);
        foreach (var pageId in beforePageColors.Keys)
        {
            afterMap[pageId] = afterColor;
        }
        return new ChangePagePaperColorsOperation(
            beforePageColors,
            afterMap,
            beforeNotebookColor,
            afterColor,
            onPagesChanged);
    }

    public void Apply(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        store.ExecuteInTransaction(() =>
        {
            foreach (var (pageId, col) in AfterColors)
            {
                store.SetSinglePagePaperColor(pageId, col);
            }
            if (AfterNotebookColor.HasValue)
            {
                store.SetNotebookDefaultPaperColor(documentId, AfterNotebookColor.Value);
            }
        });
        _onPagesChanged?.Invoke();
    }

    public void Revert(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        store.ExecuteInTransaction(() =>
        {
            foreach (var (pageId, col) in BeforeColors)
            {
                store.SetSinglePagePaperColor(pageId, col);
            }
            if (BeforeNotebookColor.HasValue)
            {
                store.SetNotebookDefaultPaperColor(documentId, BeforeNotebookColor.Value);
            }
        });
        _onPagesChanged?.Invoke();
    }
}

public sealed class AddCanvasObjectOperation : IUndoableOperation
{
    public CanvasObject CanvasObject { get; }
    private readonly Action<CanvasObject>? _onAdded;
    private readonly Action<Guid>? _onDeleted;

    public AddCanvasObjectOperation(
        CanvasObject canvasObject,
        Action<CanvasObject>? onAdded = null,
        Action<Guid>? onDeleted = null)
    {
        CanvasObject = canvasObject.Clone(isDeleted: false);
        _onAdded = onAdded;
        _onDeleted = onDeleted;
    }

    public void Apply(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        CanvasObject.IsDeleted = false;
        store.UpsertCanvasObject(documentId, CanvasObject);
        _onAdded?.Invoke(CanvasObject.Clone(isDeleted: false));
    }

    public void Revert(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        CanvasObject.IsDeleted = true;
        store.SetCanvasObjectDeleted(CanvasObject.Id, true);
        _onDeleted?.Invoke(CanvasObject.Id);
    }
}

public sealed class UpdateCanvasObjectOperation : IUndoableOperation
{
    public CanvasObject Before { get; }
    public CanvasObject After { get; }
    private readonly Action<CanvasObject>? _onUpdated;

    public UpdateCanvasObjectOperation(
        CanvasObject before,
        CanvasObject after,
        Action<CanvasObject>? onUpdated = null)
    {
        Before = before.Clone();
        After = after.Clone();
        _onUpdated = onUpdated;
    }

    public void Apply(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        store.UpsertCanvasObject(documentId, After);
        _onUpdated?.Invoke(After.Clone());
    }

    public void Revert(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        store.UpsertCanvasObject(documentId, Before);
        _onUpdated?.Invoke(Before.Clone());
    }
}

public sealed class DeleteCanvasObjectOperation : IUndoableOperation
{
    public CanvasObject CanvasObject { get; }
    private readonly Action<CanvasObject>? _onAdded;
    private readonly Action<Guid>? _onDeleted;

    public DeleteCanvasObjectOperation(
        CanvasObject canvasObject,
        Action<CanvasObject>? onAdded = null,
        Action<Guid>? onDeleted = null)
    {
        CanvasObject = canvasObject.Clone();
        _onAdded = onAdded;
        _onDeleted = onDeleted;
    }

    public void Apply(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        CanvasObject.IsDeleted = true;
        store.SetCanvasObjectDeleted(CanvasObject.Id, true);
        _onDeleted?.Invoke(CanvasObject.Id);
    }

    public void Revert(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        CanvasObject.IsDeleted = false;
        store.UpsertCanvasObject(documentId, CanvasObject);
        _onAdded?.Invoke(CanvasObject.Clone(isDeleted: false));
    }
}

public sealed class TransformSelectionOperation : IUndoableOperation
{
    public IReadOnlyList<Stroke> BeforeStrokes { get; }
    public IReadOnlyList<Stroke> AfterStrokes { get; }
    public IReadOnlyList<CanvasObject> BeforeObjects { get; }
    public IReadOnlyList<CanvasObject> AfterObjects { get; }
    private readonly Action<IReadOnlyList<CanvasObject>>? _onObjectsUpdated;

    public TransformSelectionOperation(
        IReadOnlyList<Stroke> beforeStrokes,
        IReadOnlyList<Stroke> afterStrokes,
        IReadOnlyList<CanvasObject> beforeObjects,
        IReadOnlyList<CanvasObject> afterObjects,
        Action<IReadOnlyList<CanvasObject>>? onObjectsUpdated = null)
    {
        BeforeStrokes = beforeStrokes.Select(s => s.Clone(isDeleted: false)).ToArray();
        AfterStrokes = afterStrokes.Select(s => s.Clone(isDeleted: false)).ToArray();
        BeforeObjects = beforeObjects.Select(o => o.Clone(isDeleted: false)).ToArray();
        AfterObjects = afterObjects.Select(o => o.Clone(isDeleted: false)).ToArray();
        _onObjectsUpdated = onObjectsUpdated;
    }

    public void Apply(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        store.ExecuteInTransaction(() =>
        {
            foreach (var s in AfterStrokes)
            {
                store.UpsertStroke(documentId, s);
                onStrokeAdded?.Invoke(s.Clone(isDeleted: false));
            }
            foreach (var o in AfterObjects)
            {
                store.UpsertCanvasObject(documentId, o);
            }
        });
        if (AfterObjects.Count > 0) _onObjectsUpdated?.Invoke(AfterObjects.Select(o => o.Clone()).ToArray());
    }

    public void Revert(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        store.ExecuteInTransaction(() =>
        {
            foreach (var s in BeforeStrokes)
            {
                store.UpsertStroke(documentId, s);
                onStrokeAdded?.Invoke(s.Clone(isDeleted: false));
            }
            foreach (var o in BeforeObjects)
            {
                store.UpsertCanvasObject(documentId, o);
            }
        });
        if (BeforeObjects.Count > 0) _onObjectsUpdated?.Invoke(BeforeObjects.Select(o => o.Clone()).ToArray());
    }
}

public sealed class SelectionBatchOperation : IUndoableOperation
{
    public IReadOnlyList<Stroke> Strokes { get; }
    public IReadOnlyList<CanvasObject> Objects { get; }
    public bool IsDelete { get; }
    private readonly Action<IReadOnlyList<CanvasObject>, IReadOnlyList<Guid>>? _onObjectsMutated;

    public SelectionBatchOperation(
        IReadOnlyList<Stroke> strokes,
        IReadOnlyList<CanvasObject> objects,
        bool isDelete,
        Action<IReadOnlyList<CanvasObject>, IReadOnlyList<Guid>>? onObjectsMutated = null)
    {
        Strokes = strokes.Select(s => s.Clone()).ToArray();
        Objects = objects.Select(o => o.Clone()).ToArray();
        IsDelete = isDelete;
        _onObjectsMutated = onObjectsMutated;
    }

    public void Apply(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        if (IsDelete) DeleteAll(store, onStrokeDeleted);
        else RestoreAll(store, documentId, onStrokeAdded);
    }

    public void Revert(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        if (IsDelete) RestoreAll(store, documentId, onStrokeAdded);
        else DeleteAll(store, onStrokeDeleted);
    }

    private void DeleteAll(SqliteStore store, Action<Guid>? onStrokeDeleted)
    {
        store.ExecuteInTransaction(() =>
        {
            foreach (var s in Strokes)
            {
                store.SetStrokeDeleted(s.Id, true);
                onStrokeDeleted?.Invoke(s.Id);
            }
            foreach (var o in Objects)
            {
                store.SetCanvasObjectDeleted(o.Id, true);
            }
        });
        if (Objects.Count > 0) _onObjectsMutated?.Invoke(Array.Empty<CanvasObject>(), Objects.Select(o => o.Id).ToArray());
    }

    private void RestoreAll(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded)
    {
        store.ExecuteInTransaction(() =>
        {
            foreach (var s in Strokes)
            {
                var copy = s.Clone(isDeleted: false);
                store.UpsertStroke(documentId, copy);
                onStrokeAdded?.Invoke(copy);
            }
            foreach (var o in Objects)
            {
                var copy = o.Clone(isDeleted: false);
                store.UpsertCanvasObject(documentId, copy);
            }
        });
        if (Objects.Count > 0) _onObjectsMutated?.Invoke(Objects.Select(o => o.Clone(isDeleted: false)).ToArray(), Array.Empty<Guid>());
    }
}

public sealed class UndoRedoManager
{
    public const int DefaultMaxHistory = 150;

    private readonly int _maxHistory;
    private readonly LinkedList<IUndoableOperation> _undo = new();
    private readonly Stack<IUndoableOperation> _redo = new();

    public UndoRedoManager(int maxHistory = DefaultMaxHistory)
    {
        _maxHistory = Math.Max(1, maxHistory);
    }

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public int UndoCount => _undo.Count;
    public int RedoCount => _redo.Count;

    public void Record(IUndoableOperation op)
    {
        _undo.AddLast(op);
        while (_undo.Count > _maxHistory)
        {
            _undo.RemoveFirst();
        }
        _redo.Clear();
    }

    public bool Undo(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        if (_undo.Last == null) return false;
        var op = _undo.Last.Value;
        _undo.RemoveLast();
        op.Revert(store, documentId, onStrokeAdded, onStrokeDeleted);
        _redo.Push(op);
        return true;
    }

    public bool Redo(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        if (_redo.Count == 0) return false;
        var op = _redo.Pop();
        op.Apply(store, documentId, onStrokeAdded, onStrokeDeleted);
        _undo.AddLast(op);
        while (_undo.Count > _maxHistory)
        {
            _undo.RemoveFirst();
        }
        return true;
    }

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
    }
}

/// <summary>
/// Crash-safe write-ahead-log persistence with full Library schema (folders, notebooks, pages,
/// strokes with page_id, full-text fts_documents), soft-delete Trash, Favorites, Bookmarks,
/// multi-page operations, and automatic startup migration from Phase 1 schema.
/// </summary>
public sealed class SqliteStore : IDisposable
{
    private const int CurrentSchemaVersion = 2;

    private readonly SqliteConnection _conn;
    private readonly object _sync = new();
    private SqliteTransaction? _activeTx;
    private long _libraryVersion;

    public string DatabasePath { get; }
    public string AssetsDirectory => Path.Combine(Path.GetDirectoryName(DatabasePath) ?? ".", "assets");
    public long LibraryVersion => Volatile.Read(ref _libraryVersion);

    private void BumpLibraryVersion() => Interlocked.Increment(ref _libraryVersion);

    public SqliteStore(string databasePath, bool synchronousFull = true)
    {
        DatabasePath = databasePath;
        var dir = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();

        _conn = new SqliteConnection(cs);
        _conn.Open();

        ExecuteNonQuery("PRAGMA journal_mode = WAL;");
        ExecuteNonQuery(synchronousFull ? "PRAGMA synchronous = FULL;" : "PRAGMA synchronous = NORMAL;");
        ExecuteNonQuery("PRAGMA foreign_keys = ON;");
        ExecuteNonQuery("PRAGMA temp_store = MEMORY;");

        EnsureSchema();
    }

    public string GetJournalMode()
    {
        lock (_sync)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode;";
            return Convert.ToString(cmd.ExecuteScalar()) ?? string.Empty;
        }
    }

    private int GetUserVersion()
    {
        lock (_sync)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = "PRAGMA user_version;";
            return Convert.ToInt32(cmd.ExecuteScalar());
        }
    }

    private void EnsureSchema()
    {
        int userVersion = GetUserVersion();
        if (userVersion >= CurrentSchemaVersion)
        {
            return;
        }

        if (userVersion < 1)
        {
            ExecuteNonQuery("""
            CREATE TABLE IF NOT EXISTS folders (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                parent_folder_id TEXT NULL,
                created_at_ms INTEGER NOT NULL,
                updated_at_ms INTEGER NOT NULL,
                deleted_at_ms INTEGER NULL,
                FOREIGN KEY (parent_folder_id) REFERENCES folders(id) ON DELETE SET NULL
            );

            CREATE TABLE IF NOT EXISTS notebooks (
                id TEXT PRIMARY KEY,
                title TEXT NOT NULL,
                folder_id TEXT NULL,
                cover_color_argb INTEGER NOT NULL DEFAULT 4280640491,
                cover_style INTEGER NOT NULL DEFAULT 1,
                paper_template INTEGER NOT NULL DEFAULT 1,
                paper_color INTEGER NOT NULL DEFAULT 0,
                page_size INTEGER NOT NULL DEFAULT 0,
                is_landscape INTEGER NOT NULL DEFAULT 0,
                canvas_mode INTEGER NOT NULL DEFAULT 0,
                scroll_direction INTEGER NOT NULL DEFAULT 0,
                is_favorite INTEGER NOT NULL DEFAULT 0,
                pdf_path TEXT NULL,
                created_at_ms INTEGER NOT NULL,
                updated_at_ms INTEGER NOT NULL,
                deleted_at_ms INTEGER NULL,
                FOREIGN KEY (folder_id) REFERENCES folders(id) ON DELETE SET NULL
            );

            CREATE TABLE IF NOT EXISTS pages (
                id TEXT PRIMARY KEY,
                notebook_id TEXT NOT NULL,
                page_index INTEGER NOT NULL,
                width REAL NOT NULL DEFAULT 794.0,
                height REAL NOT NULL DEFAULT 1123.0,
                paper_template INTEGER NOT NULL DEFAULT 1,
                paper_color INTEGER NOT NULL DEFAULT 0,
                rotation_degrees INTEGER NOT NULL DEFAULT 0,
                is_bookmarked INTEGER NOT NULL DEFAULT 0,
                pdf_source_path TEXT NULL,
                pdf_page_index INTEGER NULL,
                camera_x REAL NULL,
                camera_y REAL NULL,
                camera_zoom REAL NULL,
                deleted_at_ms INTEGER NULL,
                FOREIGN KEY (notebook_id) REFERENCES notebooks(id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_pages_notebook_idx
                ON pages(notebook_id, deleted_at_ms, page_index);

            CREATE TABLE IF NOT EXISTS strokes (
                id TEXT PRIMARY KEY,
                document_id TEXT NOT NULL,
                page_id TEXT NULL,
                page_index INTEGER NOT NULL,
                tool INTEGER NOT NULL,
                color_argb INTEGER NOT NULL,
                fill_color_argb INTEGER NOT NULL DEFAULT 0,
                base_width REAL NOT NULL,
                tip_sharpness REAL NOT NULL,
                origin_x REAL NOT NULL,
                origin_y REAL NOT NULL,
                points_blob BLOB NOT NULL,
                z_order INTEGER NOT NULL,
                is_deleted INTEGER NOT NULL DEFAULT 0,
                updated_at_ms INTEGER NOT NULL,
                is_geometric_shape INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS canvas_objects (
                id TEXT PRIMARY KEY,
                document_id TEXT NOT NULL,
                page_id TEXT NULL,
                page_index INTEGER NOT NULL,
                kind INTEGER NOT NULL,
                world_x REAL NOT NULL,
                world_y REAL NOT NULL,
                world_w REAL NOT NULL,
                world_h REAL NOT NULL,
                rotation_degrees REAL NOT NULL DEFAULT 0.0,
                z_order INTEGER NOT NULL DEFAULT 0,
                payload_json TEXT NOT NULL,
                is_deleted INTEGER NOT NULL DEFAULT 0,
                updated_at_ms INTEGER NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_canvas_objects_doc_page
                ON canvas_objects(document_id, page_index, is_deleted);

            CREATE VIRTUAL TABLE IF NOT EXISTS fts_documents USING fts5(
                document_id UNINDEXED,
                page_index UNINDEXED,
                title,
                body,
                tokenize = 'unicode61'
            );

            CREATE TABLE IF NOT EXISTS elements (
                id TEXT PRIMARY KEY,
                collection_name TEXT NOT NULL,
                title TEXT NOT NULL,
                strokes_json TEXT NOT NULL,
                objects_json TEXT NOT NULL,
                width REAL NOT NULL,
                height REAL NOT NULL,
                created_at_ms INTEGER NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_elements_collection
                ON elements(collection_name, created_at_ms DESC);

            CREATE VIRTUAL TABLE IF NOT EXISTS fts_handwriting USING fts5(
                notebook_id UNINDEXED,
                page_id UNINDEXED,
                recognized_text,
                tokenize = 'unicode61'
            );
            """);

            // Automatic migration from Phase 1 / 2A schema if strokes lacks page_id or fill_color_argb
            if (!ColumnExists("strokes", "page_id"))
            {
                ExecuteNonQuery("ALTER TABLE strokes ADD COLUMN page_id TEXT NULL;");
            }
            if (!ColumnExists("strokes", "fill_color_argb"))
            {
                ExecuteNonQuery("ALTER TABLE strokes ADD COLUMN fill_color_argb INTEGER NOT NULL DEFAULT 0;");
            }
            if (!ColumnExists("strokes", "is_geometric_shape"))
            {
                ExecuteNonQuery("ALTER TABLE strokes ADD COLUMN is_geometric_shape INTEGER NOT NULL DEFAULT 0;");
            }

            ExecuteNonQuery("""
                CREATE INDEX IF NOT EXISTS idx_strokes_doc_page
                    ON strokes(document_id, page_index, is_deleted);
                CREATE INDEX IF NOT EXISTS idx_strokes_page_id
                    ON strokes(page_id, is_deleted);
                """);

            if (TableExists("documents"))
            {
                ExecuteNonQuery("""
                    INSERT OR IGNORE INTO notebooks (id, title, canvas_mode, pdf_path, created_at_ms, updated_at_ms)
                    SELECT id, title, canvas_mode, pdf_path, updated_at_ms, updated_at_ms FROM documents;
                    """);
            }

            if (TableExists("search_fts"))
            {
                ExecuteNonQuery("""
                    INSERT INTO fts_documents (document_id, page_index, title, body)
                    SELECT document_id, page_index, title, body FROM search_fts
                    WHERE document_id NOT IN (SELECT DISTINCT document_id FROM fts_documents);
                    """);
            }

            // Materialize real pages rows for any migrated notebooks lacking pages, and backfill strokes.page_id
            MigrateMissingPagesAndBackfillStrokePageIds();
        }

        // Schema v2: per-page infinite canvas camera columns (nullable, backwards-compatible)
        if (userVersion < 2)
        {
            if (!ColumnExists("pages", "camera_x"))
            {
                ExecuteNonQuery("ALTER TABLE pages ADD COLUMN camera_x REAL NULL;");
            }
            if (!ColumnExists("pages", "camera_y"))
            {
                ExecuteNonQuery("ALTER TABLE pages ADD COLUMN camera_y REAL NULL;");
            }
            if (!ColumnExists("pages", "camera_zoom"))
            {
                ExecuteNonQuery("ALTER TABLE pages ADD COLUMN camera_zoom REAL NULL;");
            }
        }

        ExecuteNonQuery($"PRAGMA user_version = {CurrentSchemaVersion};");
    }

    private void MigrateMissingPagesAndBackfillStrokePageIds()
    {
        ExecuteInTransaction(() =>
        {
            var notebooksMissingPages = new List<(Guid Id, PaperTemplate Template, PaperColor Color, PageSize Size, bool IsLandscape, string? PdfPath)>();
            using (var nbCmd = CreateCommand("""
                SELECT n.id, n.paper_template, n.paper_color, n.page_size, n.is_landscape, n.pdf_path
                FROM notebooks n
                WHERE NOT EXISTS (SELECT 1 FROM pages p WHERE p.notebook_id = n.id);
                """))
            using (var r = nbCmd.ExecuteReader())
            {
                while (r.Read())
                {
                    notebooksMissingPages.Add((
                        Guid.Parse(r.GetString(0)),
                        (PaperTemplate)r.GetInt32(1),
                        (PaperColor)r.GetInt32(2),
                        (PageSize)r.GetInt32(3),
                        r.GetInt32(4) != 0,
                        r.IsDBNull(5) ? null : r.GetString(5)));
                }
            }

            foreach (var nb in notebooksMissingPages)
            {
                var pageIndices = new SortedSet<int> { 0 };
                using (var idxCmd = CreateCommand("SELECT DISTINCT page_index FROM strokes WHERE document_id = $docId;"))
                {
                    idxCmd.Parameters.AddWithValue("$docId", nb.Id.ToString("D"));
                    using var ir = idxCmd.ExecuteReader();
                    while (ir.Read())
                    {
                        int pIdx = ir.GetInt32(0);
                        if (pIdx >= 0) pageIndices.Add(pIdx);
                    }
                }

                var (w, h) = PageSizeDimensions.GetDipSize(nb.Size, nb.IsLandscape);
                foreach (int pIdx in pageIndices)
                {
                    var page = new PageModel
                    {
                        PageId = Guid.NewGuid(),
                        NotebookId = nb.Id,
                        PageIndex = pIdx,
                        Width = w,
                        Height = h,
                        Template = nb.Template,
                        PaperColor = nb.Color,
                        PdfSourcePath = nb.PdfPath,
                        PdfPageIndex = nb.PdfPath != null ? pIdx : null
                    };
                    UpsertPageInternal(page);

                    using var bfCmd = CreateCommand("""
                        UPDATE strokes
                        SET page_id = $pid
                        WHERE document_id = $docId AND page_index = $pIdx AND page_id IS NULL;
                        """);
                    bfCmd.Parameters.AddWithValue("$pid", page.PageId.ToString("D"));
                    bfCmd.Parameters.AddWithValue("$docId", nb.Id.ToString("D"));
                    bfCmd.Parameters.AddWithValue("$pIdx", pIdx);
                    bfCmd.ExecuteNonQuery();
                }
            }

            // Backfill any remaining strokes with NULL page_id whose notebook already has matching active pages
            using var backfillRemaining = CreateCommand("""
                UPDATE strokes
                SET page_id = (
                    SELECT p.id FROM pages p
                    WHERE p.notebook_id = strokes.document_id
                      AND p.page_index = strokes.page_index
                      AND p.deleted_at_ms IS NULL
                    LIMIT 1
                )
                WHERE page_id IS NULL;
                """);
            backfillRemaining.ExecuteNonQuery();
        });
    }

    private bool TableExists(string tableName)
    {
        using var cmd = CreateCommand("SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name LIMIT 1;");
        cmd.Parameters.AddWithValue("$name", tableName);
        return cmd.ExecuteScalar() != null;
    }

    private bool ColumnExists(string tableName, string columnName)
    {
        using var cmd = CreateCommand($"PRAGMA table_info({tableName});");
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public void ExecuteInTransaction(Action action)
    {
        lock (_sync)
        {
            if (_activeTx != null)
            {
                action();
                return;
            }

            using var tx = _conn.BeginTransaction();
            _activeTx = tx;
            try
            {
                action();
                tx.Commit();
            }
            catch
            {
                tx.Rollback();
                throw;
            }
            finally
            {
                _activeTx = null;
            }
        }
    }

    // -------------------------------------------------------------------------
    // Folder CRUD
    // -------------------------------------------------------------------------

    public FolderModel CreateFolder(string name, Guid? parentFolderId = null)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var folder = new FolderModel
        {
            Id = Guid.NewGuid(),
            Name = string.IsNullOrWhiteSpace(name) ? "New Folder" : name.Trim(),
            ParentFolderId = parentFolderId,
            CreatedAtUtcMs = now,
            UpdatedAtUtcMs = now
        };

        lock (_sync)
        {
            using var cmd = CreateCommand("""
                INSERT INTO folders (id, name, parent_folder_id, created_at_ms, updated_at_ms, deleted_at_ms)
                VALUES ($id, $name, $parent, $created, $updated, NULL);
                """);
            cmd.Parameters.AddWithValue("$id", folder.Id.ToString("D"));
            cmd.Parameters.AddWithValue("$name", folder.Name);
            cmd.Parameters.AddWithValue("$parent", (object?)folder.ParentFolderId?.ToString("D") ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$created", folder.CreatedAtUtcMs);
            cmd.Parameters.AddWithValue("$updated", folder.UpdatedAtUtcMs);
            cmd.ExecuteNonQuery();
        }
        BumpLibraryVersion();
        return folder;
    }

    public void RenameFolder(Guid folderId, string newName)
    {
        lock (_sync)
        {
            using var cmd = CreateCommand("UPDATE folders SET name = $name, updated_at_ms = $ts WHERE id = $id;");
            cmd.Parameters.AddWithValue("$name", newName.Trim());
            cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$id", folderId.ToString("D"));
            cmd.ExecuteNonQuery();
        }
        BumpLibraryVersion();
    }

    public IReadOnlyList<Guid> SoftDeleteFolder(Guid folderId)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var affectedNotebooks = new List<Guid>();
        ExecuteInTransaction(() =>
        {
            using (var selNb = CreateCommand("""
                WITH RECURSIVE sub(id) AS (
                    SELECT $id
                    UNION ALL
                    SELECT f.id FROM folders f JOIN sub ON f.parent_folder_id = sub.id
                )
                SELECT id FROM notebooks
                WHERE folder_id IN (SELECT id FROM sub) AND deleted_at_ms IS NULL;
                """))
            {
                selNb.Parameters.AddWithValue("$id", folderId.ToString("D"));
                using var r = selNb.ExecuteReader();
                while (r.Read())
                {
                    affectedNotebooks.Add(Guid.Parse(r.GetString(0)));
                }
            }

            using var cmd = CreateCommand("""
                WITH RECURSIVE sub(id) AS (
                    SELECT $id
                    UNION ALL
                    SELECT f.id FROM folders f JOIN sub ON f.parent_folder_id = sub.id
                )
                UPDATE folders
                SET deleted_at_ms = $ts, updated_at_ms = $ts
                WHERE id IN (SELECT id FROM sub) AND deleted_at_ms IS NULL;
                """);
            cmd.Parameters.AddWithValue("$ts", now);
            cmd.Parameters.AddWithValue("$id", folderId.ToString("D"));
            cmd.ExecuteNonQuery();

            using var nbCmd = CreateCommand("""
                WITH RECURSIVE sub(id) AS (
                    SELECT $id
                    UNION ALL
                    SELECT f.id FROM folders f JOIN sub ON f.parent_folder_id = sub.id
                )
                UPDATE notebooks
                SET deleted_at_ms = $ts, updated_at_ms = $ts
                WHERE folder_id IN (SELECT id FROM sub) AND deleted_at_ms IS NULL;
                """);
            nbCmd.Parameters.AddWithValue("$ts", now);
            nbCmd.Parameters.AddWithValue("$id", folderId.ToString("D"));
            nbCmd.ExecuteNonQuery();
        });
        BumpLibraryVersion();
        return affectedNotebooks;
    }

    public void RestoreFolder(Guid folderId)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        ExecuteInTransaction(() =>
        {
            // If parent folder is still deleted, detach restored folder to root so it is reachable
            using var detachCmd = CreateCommand("""
                UPDATE folders
                SET parent_folder_id = NULL
                WHERE id = $id
                  AND parent_folder_id IN (SELECT id FROM folders WHERE deleted_at_ms IS NOT NULL);
                """);
            detachCmd.Parameters.AddWithValue("$id", folderId.ToString("D"));
            detachCmd.ExecuteNonQuery();

            using var cmd = CreateCommand("""
                WITH RECURSIVE sub(id) AS (
                    SELECT $id
                    UNION ALL
                    SELECT f.id FROM folders f JOIN sub ON f.parent_folder_id = sub.id
                )
                UPDATE folders
                SET deleted_at_ms = NULL, updated_at_ms = $ts
                WHERE id IN (SELECT id FROM sub);
                """);
            cmd.Parameters.AddWithValue("$ts", now);
            cmd.Parameters.AddWithValue("$id", folderId.ToString("D"));
            cmd.ExecuteNonQuery();

            using var nbCmd = CreateCommand("""
                WITH RECURSIVE sub(id) AS (
                    SELECT $id
                    UNION ALL
                    SELECT f.id FROM folders f JOIN sub ON f.parent_folder_id = sub.id
                )
                UPDATE notebooks
                SET deleted_at_ms = NULL, updated_at_ms = $ts
                WHERE folder_id IN (SELECT id FROM sub);
                """);
            nbCmd.Parameters.AddWithValue("$ts", now);
            nbCmd.Parameters.AddWithValue("$id", folderId.ToString("D"));
            nbCmd.ExecuteNonQuery();
        });
        BumpLibraryVersion();
    }

    public List<FolderModel> ListFolders(Guid? parentFolderId, bool trashOnly = false)
    {
        lock (_sync)
        {
            string sql = trashOnly
                ? "SELECT id, name, parent_folder_id, created_at_ms, updated_at_ms, deleted_at_ms FROM folders WHERE deleted_at_ms IS NOT NULL ORDER BY updated_at_ms DESC;"
                : (parentFolderId.HasValue
                    ? "SELECT id, name, parent_folder_id, created_at_ms, updated_at_ms, deleted_at_ms FROM folders WHERE parent_folder_id = $parent AND deleted_at_ms IS NULL ORDER BY name COLLATE NOCASE ASC;"
                    : "SELECT id, name, parent_folder_id, created_at_ms, updated_at_ms, deleted_at_ms FROM folders WHERE parent_folder_id IS NULL AND deleted_at_ms IS NULL ORDER BY name COLLATE NOCASE ASC;");

            using var cmd = CreateCommand(sql);
            if (!trashOnly && parentFolderId.HasValue)
            {
                cmd.Parameters.AddWithValue("$parent", parentFolderId.Value.ToString("D"));
            }

            var list = new List<FolderModel>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(ReadFolder(reader));
            }
            return list;
        }
    }

    public List<FolderModel> GetFolderBreadcrumb(Guid? folderId)
    {
        var chain = new List<FolderModel>();
        if (!folderId.HasValue) return chain;

        lock (_sync)
        {
            Guid? current = folderId;
            int guard = 0;
            while (current.HasValue && guard++ < 32)
            {
                using var cmd = CreateCommand("SELECT id, name, parent_folder_id, created_at_ms, updated_at_ms, deleted_at_ms FROM folders WHERE id = $id;");
                cmd.Parameters.AddWithValue("$id", current.Value.ToString("D"));
                using var reader = cmd.ExecuteReader();
                if (!reader.Read()) break;
                var f = ReadFolder(reader);
                chain.Add(f);
                current = f.ParentFolderId;
            }
        }
        chain.Reverse();
        return chain;
    }

    private static FolderModel ReadFolder(SqliteDataReader r) => new()
    {
        Id = Guid.Parse(r.GetString(0)),
        Name = r.GetString(1),
        ParentFolderId = r.IsDBNull(2) ? null : Guid.Parse(r.GetString(2)),
        CreatedAtUtcMs = r.GetInt64(3),
        UpdatedAtUtcMs = r.GetInt64(4),
        DeletedAtUtcMs = r.IsDBNull(5) ? null : r.GetInt64(5)
    };

    // -------------------------------------------------------------------------
    // Notebook & Document CRUD
    // -------------------------------------------------------------------------

    public DocumentModel CreateNotebook(NotebookModel nb, int initialPageCount = 1)
    {
        var doc = DocumentModel.FromNotebookModel(nb);
        var (w, h) = nb.GetDefaultPageDimensions();
        int count = Math.Max(1, initialPageCount);
        for (int i = 0; i < count; i++)
        {
            doc.Pages.Add(new PageModel
            {
                PageId = Guid.NewGuid(),
                NotebookId = doc.Id,
                PageIndex = i,
                Width = w,
                Height = h,
                Template = nb.PaperTemplate,
                PaperColor = nb.PaperColor,
                PdfSourcePath = nb.PdfPath,
                PdfPageIndex = nb.PdfPath != null ? i : null
            });
        }
        UpsertDocument(doc);
        return doc;
    }

    public DocumentModel CreateQuickNote(Guid? folderId = null)
    {
        var nb = new NotebookModel
        {
            Id = Guid.NewGuid(),
            Title = $"QuickNote {DateTime.Now:MMM d, HH:mm}",
            FolderId = folderId,
            CoverColorArgb = 0xFF0EA5E9,
            CoverStyle = NotebookCoverStyle.Minimal,
            PaperTemplate = PaperTemplate.Ruled,
            PaperColor = PaperColor.White,
            PageSize = PageSize.A4,
            CanvasMode = CanvasMode.FixedPages,
            ScrollDirection = ScrollDirection.Vertical
        };
        return CreateNotebook(nb, initialPageCount: 1);
    }

    public void UpsertDocument(DocumentModel doc)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        doc.UpdatedAtUtcMs = now;

        ExecuteInTransaction(() =>
        {
            using var cmd = CreateCommand("""
                INSERT INTO notebooks (
                    id, title, folder_id, cover_color_argb, cover_style,
                    paper_template, paper_color, page_size, is_landscape,
                    canvas_mode, scroll_direction, is_favorite, pdf_path,
                    created_at_ms, updated_at_ms, deleted_at_ms
                ) VALUES (
                    $id, $title, $folder, $coverColor, $coverStyle,
                    $template, $paperColor, $pageSize, $landscape,
                    $canvasMode, $scrollDir, $fav, $pdf,
                    $created, $updated, $deleted
                )
                ON CONFLICT(id) DO UPDATE SET
                    title = excluded.title,
                    folder_id = excluded.folder_id,
                    cover_color_argb = excluded.cover_color_argb,
                    cover_style = excluded.cover_style,
                    paper_template = excluded.paper_template,
                    paper_color = excluded.paper_color,
                    page_size = excluded.page_size,
                    is_landscape = excluded.is_landscape,
                    canvas_mode = excluded.canvas_mode,
                    scroll_direction = excluded.scroll_direction,
                    is_favorite = excluded.is_favorite,
                    pdf_path = excluded.pdf_path,
                    updated_at_ms = excluded.updated_at_ms,
                    deleted_at_ms = excluded.deleted_at_ms;
                """);
            cmd.Parameters.AddWithValue("$id", doc.Id.ToString("D"));
            cmd.Parameters.AddWithValue("$title", doc.Title);
            cmd.Parameters.AddWithValue("$folder", (object?)doc.FolderId?.ToString("D") ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$coverColor", unchecked((long)doc.CoverColorArgb));
            cmd.Parameters.AddWithValue("$coverStyle", (int)doc.CoverStyle);
            cmd.Parameters.AddWithValue("$template", (int)doc.PaperTemplate);
            cmd.Parameters.AddWithValue("$paperColor", (int)doc.PaperColor);
            cmd.Parameters.AddWithValue("$pageSize", (int)doc.PageSize);
            cmd.Parameters.AddWithValue("$landscape", doc.IsLandscape ? 1 : 0);
            cmd.Parameters.AddWithValue("$canvasMode", (int)doc.CanvasMode);
            cmd.Parameters.AddWithValue("$scrollDir", (int)doc.ScrollDirection);
            cmd.Parameters.AddWithValue("$fav", doc.IsFavorite ? 1 : 0);
            cmd.Parameters.AddWithValue("$pdf", (object?)doc.PdfPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$created", doc.CreatedAtUtcMs);
            cmd.Parameters.AddWithValue("$updated", now);
            cmd.Parameters.AddWithValue("$deleted", (object?)doc.DeletedAtUtcMs ?? DBNull.Value);
            cmd.ExecuteNonQuery();

            foreach (var page in doc.Pages)
            {
                page.NotebookId = doc.Id;
                UpsertPageInternal(page);
            }

            IndexSearchText(doc.Id, null, doc.Title, string.Empty);
        });
        BumpLibraryVersion();
    }

    public void RenameNotebook(Guid notebookId, string newTitle)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        ExecuteInTransaction(() =>
        {
            using var cmd = CreateCommand("UPDATE notebooks SET title = $title, updated_at_ms = $ts WHERE id = $id;");
            cmd.Parameters.AddWithValue("$title", newTitle.Trim());
            cmd.Parameters.AddWithValue("$ts", now);
            cmd.Parameters.AddWithValue("$id", notebookId.ToString("D"));
            cmd.ExecuteNonQuery();

            IndexSearchText(notebookId, null, newTitle.Trim(), string.Empty);
        });
        BumpLibraryVersion();
    }

    public void SetNotebookFavorite(Guid notebookId, bool isFavorite)
    {
        lock (_sync)
        {
            using var cmd = CreateCommand("UPDATE notebooks SET is_favorite = $fav, updated_at_ms = $ts WHERE id = $id;");
            cmd.Parameters.AddWithValue("$fav", isFavorite ? 1 : 0);
            cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$id", notebookId.ToString("D"));
            cmd.ExecuteNonQuery();
        }
        BumpLibraryVersion();
    }

    public void SetNotebookPaperTemplate(Guid notebookId, PaperTemplate template)
    {
        _ = SetAllPagesPaperTemplate(notebookId, template);
    }

    public void SetNotebookDefaultPaperTemplate(Guid notebookId, PaperTemplate template)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_sync)
        {
            using var nbCmd = CreateCommand("UPDATE notebooks SET paper_template = $tpl, updated_at_ms = $ts WHERE id = $id;");
            nbCmd.Parameters.AddWithValue("$tpl", (int)template);
            nbCmd.Parameters.AddWithValue("$ts", now);
            nbCmd.Parameters.AddWithValue("$id", notebookId.ToString("D"));
            nbCmd.ExecuteNonQuery();
        }
        BumpLibraryVersion();
    }

    public void SetSinglePagePaperTemplate(Guid pageId, PaperTemplate template)
    {
        ExecuteInTransaction(() =>
        {
            Guid? notebookId = null;
            using (var findCmd = CreateCommand("SELECT notebook_id FROM pages WHERE id = $id LIMIT 1;"))
            {
                findCmd.Parameters.AddWithValue("$id", pageId.ToString("D"));
                var raw = findCmd.ExecuteScalar();
                if (raw != null && raw != DBNull.Value)
                {
                    notebookId = Guid.Parse(Convert.ToString(raw)!);
                }
            }

            using (var pgCmd = CreateCommand("UPDATE pages SET paper_template = $tpl WHERE id = $id;"))
            {
                pgCmd.Parameters.AddWithValue("$tpl", (int)template);
                pgCmd.Parameters.AddWithValue("$id", pageId.ToString("D"));
                pgCmd.ExecuteNonQuery();
            }

            if (notebookId.HasValue)
            {
                TouchNotebookInternal(notebookId.Value);
            }
        });
    }

    public IReadOnlyDictionary<Guid, PaperTemplate> SetAllPagesPaperTemplate(Guid notebookId, PaperTemplate template)
    {
        var previous = new Dictionary<Guid, PaperTemplate>();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        ExecuteInTransaction(() =>
        {
            var pages = LoadPages(notebookId, includeDeleted: false);
            foreach (var p in pages)
            {
                previous[p.PageId] = p.Template;
            }

            using (var nbCmd = CreateCommand("UPDATE notebooks SET paper_template = $tpl, updated_at_ms = $ts WHERE id = $id;"))
            {
                nbCmd.Parameters.AddWithValue("$tpl", (int)template);
                nbCmd.Parameters.AddWithValue("$ts", now);
                nbCmd.Parameters.AddWithValue("$id", notebookId.ToString("D"));
                nbCmd.ExecuteNonQuery();
            }

            using (var pgCmd = CreateCommand("UPDATE pages SET paper_template = $tpl WHERE notebook_id = $id AND deleted_at_ms IS NULL;"))
            {
                pgCmd.Parameters.AddWithValue("$tpl", (int)template);
                pgCmd.Parameters.AddWithValue("$id", notebookId.ToString("D"));
                pgCmd.ExecuteNonQuery();
            }
        });
        BumpLibraryVersion();
        return previous;
    }

    public void SetNotebookDefaultPaperColor(Guid notebookId, PaperColor color)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_sync)
        {
            using var nbCmd = CreateCommand("UPDATE notebooks SET paper_color = $pc, updated_at_ms = $ts WHERE id = $id;");
            nbCmd.Parameters.AddWithValue("$pc", (int)color);
            nbCmd.Parameters.AddWithValue("$ts", now);
            nbCmd.Parameters.AddWithValue("$id", notebookId.ToString("D"));
            nbCmd.ExecuteNonQuery();
        }
        BumpLibraryVersion();
    }

    public void SetSinglePagePaperColor(Guid pageId, PaperColor color)
    {
        ExecuteInTransaction(() =>
        {
            Guid? notebookId = null;
            using (var findCmd = CreateCommand("SELECT notebook_id FROM pages WHERE id = $id LIMIT 1;"))
            {
                findCmd.Parameters.AddWithValue("$id", pageId.ToString("D"));
                var raw = findCmd.ExecuteScalar();
                if (raw != null && raw != DBNull.Value)
                {
                    notebookId = Guid.Parse(Convert.ToString(raw)!);
                }
            }

            using (var pgCmd = CreateCommand("UPDATE pages SET paper_color = $pc WHERE id = $id;"))
            {
                pgCmd.Parameters.AddWithValue("$pc", (int)color);
                pgCmd.Parameters.AddWithValue("$id", pageId.ToString("D"));
                pgCmd.ExecuteNonQuery();
            }

            if (notebookId.HasValue)
            {
                TouchNotebookInternal(notebookId.Value);
            }
        });
    }

    public IReadOnlyDictionary<Guid, PaperColor> SetAllPagesPaperColor(Guid notebookId, PaperColor color)
    {
        var previous = new Dictionary<Guid, PaperColor>();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        ExecuteInTransaction(() =>
        {
            var pages = LoadPages(notebookId, includeDeleted: false);
            foreach (var p in pages)
            {
                previous[p.PageId] = p.PaperColor;
            }

            using (var nbCmd = CreateCommand("UPDATE notebooks SET paper_color = $pc, updated_at_ms = $ts WHERE id = $id;"))
            {
                nbCmd.Parameters.AddWithValue("$pc", (int)color);
                nbCmd.Parameters.AddWithValue("$ts", now);
                nbCmd.Parameters.AddWithValue("$id", notebookId.ToString("D"));
                nbCmd.ExecuteNonQuery();
            }

            using (var pgCmd = CreateCommand("UPDATE pages SET paper_color = $pc WHERE notebook_id = $id AND deleted_at_ms IS NULL;"))
            {
                pgCmd.Parameters.AddWithValue("$pc", (int)color);
                pgCmd.Parameters.AddWithValue("$id", notebookId.ToString("D"));
                pgCmd.ExecuteNonQuery();
            }
        });
        BumpLibraryVersion();
        return previous;
    }

    public void UpdateNotebookCanvasMode(Guid notebookId, CanvasMode mode)
    {
        lock (_sync)
        {
            using var cmd = CreateCommand("UPDATE notebooks SET canvas_mode = $mode, updated_at_ms = $ts WHERE id = $id;");
            cmd.Parameters.AddWithValue("$mode", (int)mode);
            cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$id", notebookId.ToString("D"));
            cmd.ExecuteNonQuery();
        }
        BumpLibraryVersion();
    }

    public void SavePageCamera(Guid pageId, double worldX, double worldY, float zoom)
    {
        if (!double.IsFinite(worldX) || !double.IsFinite(worldY) || !float.IsFinite(zoom) || zoom <= 0f)
            return;

        lock (_sync)
        {
            using var cmd = CreateCommand("""
                UPDATE pages
                SET camera_x = $cx, camera_y = $cy, camera_zoom = $cz
                WHERE id = $id;
                """);
            cmd.Parameters.AddWithValue("$cx", worldX);
            cmd.Parameters.AddWithValue("$cy", worldY);
            cmd.Parameters.AddWithValue("$cz", (double)zoom);
            cmd.Parameters.AddWithValue("$id", pageId.ToString("D"));
            cmd.ExecuteNonQuery();
        }
    }

    public void SetNotebookScrollDirection(Guid notebookId, ScrollDirection scrollDirection)
    {
        ExecuteInTransaction(() =>
        {
            var (canvasMode, oldScrollDir) = GetNotebookLayoutModeInternal(notebookId);
            Dictionary<Guid, RectD>? oldRects = null;
            List<PageModel>? pages = null;
            if (canvasMode == CanvasMode.FixedPages && oldScrollDir != scrollDirection)
            {
                pages = LoadPages(notebookId, includeDeleted: false);
                oldRects = ComputePageRectsById(pages, oldScrollDir);
            }

            using var cmd = CreateCommand("UPDATE notebooks SET scroll_direction = $sd, updated_at_ms = $ts WHERE id = $id;");
            cmd.Parameters.AddWithValue("$sd", (int)scrollDirection);
            cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$id", notebookId.ToString("D"));
            cmd.ExecuteNonQuery();

            if (oldRects != null && pages != null)
            {
                TranslateStrokesForLayoutChangeInternal(notebookId, oldRects, pages, scrollDirection);
            }
        });
        BumpLibraryVersion();
    }

    public void MoveNotebook(Guid notebookId, Guid? targetFolderId)
    {
        lock (_sync)
        {
            using var cmd = CreateCommand("UPDATE notebooks SET folder_id = $folder, updated_at_ms = $ts WHERE id = $id;");
            cmd.Parameters.AddWithValue("$folder", (object?)targetFolderId?.ToString("D") ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$id", notebookId.ToString("D"));
            cmd.ExecuteNonQuery();
        }
        BumpLibraryVersion();
    }

    public void SoftDeleteNotebook(Guid notebookId)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_sync)
        {
            using var cmd = CreateCommand("UPDATE notebooks SET deleted_at_ms = $ts, updated_at_ms = $ts WHERE id = $id;");
            cmd.Parameters.AddWithValue("$ts", now);
            cmd.Parameters.AddWithValue("$id", notebookId.ToString("D"));
            cmd.ExecuteNonQuery();
        }
        BumpLibraryVersion();
    }

    public void RestoreNotebook(Guid notebookId)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_sync)
        {
            using var cmd = CreateCommand("UPDATE notebooks SET deleted_at_ms = NULL, updated_at_ms = $ts WHERE id = $id;");
            cmd.Parameters.AddWithValue("$ts", now);
            cmd.Parameters.AddWithValue("$id", notebookId.ToString("D"));
            cmd.ExecuteNonQuery();
        }
        BumpLibraryVersion();
    }

    public void EmptyTrash()
    {
        ExecuteInTransaction(() =>
        {
            using var ftsDel = CreateCommand("""
                DELETE FROM fts_documents
                WHERE document_id IN (SELECT id FROM notebooks WHERE deleted_at_ms IS NOT NULL);
                """);
            ftsDel.ExecuteNonQuery();

            using var ftsHwDel = CreateCommand("""
                DELETE FROM fts_handwriting
                WHERE notebook_id IN (SELECT id FROM notebooks WHERE deleted_at_ms IS NOT NULL)
                   OR page_id IN (SELECT id FROM pages WHERE deleted_at_ms IS NOT NULL);
                """);
            ftsHwDel.ExecuteNonQuery();

            using var strokeDel = CreateCommand("""
                DELETE FROM strokes
                WHERE document_id IN (SELECT id FROM notebooks WHERE deleted_at_ms IS NOT NULL)
                   OR page_id IN (SELECT id FROM pages WHERE deleted_at_ms IS NOT NULL);
                """);
            strokeDel.ExecuteNonQuery();

            using var objDel = CreateCommand("""
                DELETE FROM canvas_objects
                WHERE document_id IN (SELECT id FROM notebooks WHERE deleted_at_ms IS NOT NULL)
                   OR page_id IN (SELECT id FROM pages WHERE deleted_at_ms IS NOT NULL);
                """);
            objDel.ExecuteNonQuery();

            using var pageDel = CreateCommand("DELETE FROM pages WHERE deleted_at_ms IS NOT NULL;");
            pageDel.ExecuteNonQuery();

            using var nbDel = CreateCommand("DELETE FROM notebooks WHERE deleted_at_ms IS NOT NULL;");
            nbDel.ExecuteNonQuery();

            using var folderDel = CreateCommand("DELETE FROM folders WHERE deleted_at_ms IS NOT NULL;");
            folderDel.ExecuteNonQuery();
        });
        BumpLibraryVersion();
    }

    public List<NotebookModel> ListNotebooks(
        Guid? folderId = null,
        bool favoritesOnly = false,
        bool trashOnly = false,
        bool allActive = false)
    {
        lock (_sync)
        {
            string where;
            if (trashOnly)
            {
                where = "WHERE deleted_at_ms IS NOT NULL";
            }
            else if (favoritesOnly)
            {
                where = "WHERE deleted_at_ms IS NULL AND is_favorite = 1";
            }
            else if (allActive)
            {
                where = "WHERE deleted_at_ms IS NULL";
            }
            else if (folderId.HasValue)
            {
                where = "WHERE deleted_at_ms IS NULL AND folder_id = $folder";
            }
            else
            {
                where = "WHERE deleted_at_ms IS NULL AND folder_id IS NULL";
            }

            using var cmd = CreateCommand($"""
                SELECT id, title, folder_id, cover_color_argb, cover_style,
                       paper_template, paper_color, page_size, is_landscape,
                       canvas_mode, scroll_direction, is_favorite, pdf_path,
                       created_at_ms, updated_at_ms, deleted_at_ms
                FROM notebooks
                {where}
                ORDER BY updated_at_ms DESC;
                """);
            if (!trashOnly && !favoritesOnly && !allActive && folderId.HasValue)
            {
                cmd.Parameters.AddWithValue("$folder", folderId.Value.ToString("D"));
            }

            var list = new List<NotebookModel>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(ReadNotebook(reader));
            }
            return list;
        }
    }

    private static NotebookModel ReadNotebook(SqliteDataReader r) => new()
    {
        Id = Guid.Parse(r.GetString(0)),
        Title = r.GetString(1),
        FolderId = r.IsDBNull(2) ? null : Guid.Parse(r.GetString(2)),
        CoverColorArgb = unchecked((uint)r.GetInt64(3)),
        CoverStyle = (NotebookCoverStyle)r.GetInt32(4),
        PaperTemplate = (PaperTemplate)r.GetInt32(5),
        PaperColor = (PaperColor)r.GetInt32(6),
        PageSize = (PageSize)r.GetInt32(7),
        IsLandscape = r.GetInt32(8) != 0,
        CanvasMode = (CanvasMode)r.GetInt32(9),
        ScrollDirection = (ScrollDirection)r.GetInt32(10),
        IsFavorite = r.GetInt32(11) != 0,
        PdfPath = r.IsDBNull(12) ? null : r.GetString(12),
        CreatedAtUtcMs = r.GetInt64(13),
        UpdatedAtUtcMs = r.GetInt64(14),
        DeletedAtUtcMs = r.IsDBNull(15) ? null : r.GetInt64(15)
    };

    public DocumentModel? LoadDocument(Guid documentId)
    {
        lock (_sync)
        {
            NotebookModel? nb = null;
            using (var cmd = CreateCommand("""
                SELECT id, title, folder_id, cover_color_argb, cover_style,
                       paper_template, paper_color, page_size, is_landscape,
                       canvas_mode, scroll_direction, is_favorite, pdf_path,
                       created_at_ms, updated_at_ms, deleted_at_ms
                FROM notebooks WHERE id = $id;
                """))
            {
                cmd.Parameters.AddWithValue("$id", documentId.ToString("D"));
                using var reader = cmd.ExecuteReader();
                if (!reader.Read()) return null;
                nb = ReadNotebook(reader);
            }

            var doc = DocumentModel.FromNotebookModel(nb);
            var pages = LoadPages(documentId, includeDeleted: false);
            var strokes = LoadStrokes(documentId, includeDeleted: false);

            if (pages.Count > 0)
            {
                var byIndex = new Dictionary<int, PageModel>();
                foreach (var p in pages)
                {
                    doc.Pages.Add(p);
                    byIndex[p.PageIndex] = p;
                }
                foreach (var s in strokes)
                {
                    if (byIndex.TryGetValue(s.PageIndex, out var page))
                    {
                        page.Strokes.Add(s);
                    }
                    else
                    {
                        doc.Pages[0].Strokes.Add(s);
                    }
                }
            }
            else
            {
                var byPage = new Dictionary<int, PageModel>();
                foreach (var s in strokes)
                {
                    if (!byPage.TryGetValue(s.PageIndex, out var page))
                    {
                        page = new PageModel { NotebookId = documentId, PageIndex = s.PageIndex, Template = doc.PaperTemplate, PaperColor = doc.PaperColor };
                        byPage[s.PageIndex] = page;
                    }
                    page.Strokes.Add(s);
                }

                if (byPage.Count == 0)
                {
                    var (w, h) = nb.GetDefaultPageDimensions();
                    doc.Pages.Add(new PageModel { NotebookId = documentId, PageIndex = 0, Width = w, Height = h, Template = doc.PaperTemplate, PaperColor = doc.PaperColor });
                }
                else
                {
                    foreach (var kv in byPage.OrderBy(k => k.Key))
                    {
                        doc.Pages.Add(kv.Value);
                    }
                }
            }

            return doc;
        }
    }

    // -------------------------------------------------------------------------
    // Multi-Page CRUD
    // -------------------------------------------------------------------------

    public List<PageModel> LoadPages(Guid notebookId, bool includeDeleted = false)
    {
        lock (_sync)
        {
            string sql = """
                SELECT id, notebook_id, page_index, width, height, paper_template, paper_color,
                       rotation_degrees, is_bookmarked, pdf_source_path, pdf_page_index, deleted_at_ms,
                       camera_x, camera_y, camera_zoom
                FROM pages
                WHERE notebook_id = $nb
                """ + (includeDeleted ? "" : " AND deleted_at_ms IS NULL") + " ORDER BY page_index ASC;";

            using var cmd = CreateCommand(sql);
            cmd.Parameters.AddWithValue("$nb", notebookId.ToString("D"));
            var list = new List<PageModel>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new PageModel
                {
                    PageId = Guid.Parse(r.GetString(0)),
                    NotebookId = Guid.Parse(r.GetString(1)),
                    PageIndex = r.GetInt32(2),
                    Width = r.GetDouble(3),
                    Height = r.GetDouble(4),
                    Template = (PaperTemplate)r.GetInt32(5),
                    PaperColor = (PaperColor)r.GetInt32(6),
                    RotationDegrees = r.GetInt32(7),
                    IsBookmarked = r.GetInt32(8) != 0,
                    PdfSourcePath = r.IsDBNull(9) ? null : r.GetString(9),
                    PdfPageIndex = r.IsDBNull(10) ? null : r.GetInt32(10),
                    DeletedAtUtcMs = r.IsDBNull(11) ? null : r.GetInt64(11),
                    CameraWorldX = r.IsDBNull(12) ? null : r.GetDouble(12),
                    CameraWorldY = r.IsDBNull(13) ? null : r.GetDouble(13),
                    CameraZoom = r.IsDBNull(14) ? null : (float)r.GetDouble(14)
                });
            }
            return list;
        }
    }

    public bool PageExists(Guid pageId)
    {
        lock (_sync)
        {
            using var cmd = CreateCommand("SELECT 1 FROM pages WHERE id = $id LIMIT 1;");
            cmd.Parameters.AddWithValue("$id", pageId.ToString("D"));
            return cmd.ExecuteScalar() != null;
        }
    }

    public PageModel AddPage(Guid notebookId, int insertAtIndex, PageModel? templatePage = null, PaperTemplate? templateOverride = null)
    {
        PageModel created = null!;
        ExecuteInTransaction(() =>
        {
            var (canvasMode, scrollDir) = GetNotebookLayoutModeInternal(notebookId);
            var pages = LoadPages(notebookId, includeDeleted: false);
            var oldRects = canvasMode == CanvasMode.FixedPages ? ComputePageRectsById(pages, scrollDir) : null;
            int clampedIndex = Math.Clamp(insertAtIndex, 0, pages.Count);

            created = templatePage != null
                ? templatePage.CloneMetadata(clampedIndex)
                : new PageModel
                {
                    PageId = Guid.NewGuid(),
                    NotebookId = notebookId,
                    PageIndex = clampedIndex
                };
            created.NotebookId = notebookId;
            created.PageIndex = clampedIndex;
            if (templateOverride.HasValue)
            {
                created.Template = templateOverride.Value;
            }

            pages.Insert(clampedIndex, created);
            UpsertPageInternal(created);
            ReindexPagesInternal(notebookId, pages);
            if (oldRects != null)
            {
                TranslateStrokesForLayoutChangeInternal(notebookId, oldRects, pages, scrollDir);
            }
            TouchNotebookInternal(notebookId);
        });
        return created;
    }

    internal void InsertPageExact(Guid notebookId, PageModel page)
    {
        ExecuteInTransaction(() =>
        {
            var (canvasMode, scrollDir) = GetNotebookLayoutModeInternal(notebookId);
            var pages = LoadPages(notebookId, includeDeleted: false);
            var oldRects = canvasMode == CanvasMode.FixedPages ? ComputePageRectsById(pages, scrollDir) : null;
            int clampedIndex = Math.Clamp(page.PageIndex, 0, pages.Count);
            page.NotebookId = notebookId;
            page.PageIndex = clampedIndex;
            page.DeletedAtUtcMs = null;
            pages.Insert(clampedIndex, page);
            UpsertPageInternal(page);
            ReindexPagesInternal(notebookId, pages);
            if (oldRects != null)
            {
                TranslateStrokesForLayoutChangeInternal(notebookId, oldRects, pages, scrollDir);
            }
            TouchNotebookInternal(notebookId);
        });
    }

    public PageModel DuplicatePage(Guid notebookId, Guid sourcePageId)
    {
        PageModel copy = null!;
        ExecuteInTransaction(() =>
        {
            var (canvasMode, scrollDir) = GetNotebookLayoutModeInternal(notebookId);
            var pages = LoadPages(notebookId, includeDeleted: false);
            var oldRects = canvasMode == CanvasMode.FixedPages ? ComputePageRectsById(pages, scrollDir) : null;
            int srcIdx = pages.FindIndex(p => p.PageId == sourcePageId);
            if (srcIdx < 0) throw new InvalidOperationException($"Page {sourcePageId} not found.");

            var src = pages[srcIdx];
            copy = src.CloneMetadata(srcIdx + 1, preserveCamera: canvasMode == CanvasMode.InfiniteCanvas);
            pages.Insert(srcIdx + 1, copy);
            UpsertPageInternal(copy);
            ReindexPagesInternal(notebookId, pages);
            if (oldRects != null)
            {
                TranslateStrokesForLayoutChangeInternal(notebookId, oldRects, pages, scrollDir);
            }

            double dx = 0.0;
            double dy = 0.0;
            if (canvasMode == CanvasMode.FixedPages)
            {
                var newRects = ComputePageRectsById(pages, scrollDir);
                if (newRects.TryGetValue(src.PageId, out var srcRect) &&
                    newRects.TryGetValue(copy.PageId, out var copyRect))
                {
                    dx = copyRect.MinX - srcRect.MinX;
                    dy = copyRect.MinY - srcRect.MinY;
                }
            }

            // Duplicate active strokes on that page onto the new page, translated to the new page's rect
            var srcStrokes = LoadStrokesByPageIdInternal(notebookId, src.PageId, includeDeleted: false);
            foreach (var s in srcStrokes)
            {
                var clonedStroke = new Stroke(
                    Guid.NewGuid(),
                    copy.PageIndex,
                    s.Tool,
                    s.ColorArgb,
                    s.BaseWidth,
                    s.TipSharpness,
                    s.OriginX + dx,
                    s.OriginY + dy,
                    (StrokePoint[])s.Points.Clone(),
                    s.ZOrder,
                    isDeleted: false,
                    fillColorArgb: s.FillColorArgb,
                    isGeometricShape: s.IsGeometricShape);
                UpsertStroke(notebookId, clonedStroke, copy.PageId);
            }

            // Duplicate active canvas_objects on that page onto the new page, translated to the new page's rect
            var srcObjects = LoadCanvasObjectsByPageIdInternal(notebookId, src.PageId, includeDeleted: false);
            foreach (var obj in srcObjects)
            {
                var clonedObj = obj.Clone(isDeleted: false, newId: Guid.NewGuid());
                clonedObj.PageIndex = copy.PageIndex;
                clonedObj.PageId = copy.PageId;
                clonedObj.WorldRect = new RectD(
                    obj.WorldRect.MinX + dx,
                    obj.WorldRect.MinY + dy,
                    obj.WorldRect.Width,
                    obj.WorldRect.Height);
                if (obj.Kind == CanvasObjectKind.PdfHighlight && obj.HighlightRects.Count > 0)
                {
                    clonedObj.HighlightRects = obj.HighlightRects
                        .Select(r => RectD.FromMinMax(r.MinX + dx, r.MinY + dy, r.MaxX + dx, r.MaxY + dy))
                        .ToList();
                }
                UpsertCanvasObject(notebookId, clonedObj);
            }

            TouchNotebookInternal(notebookId);
        });
        return copy;
    }

    public int RotatePage(Guid notebookId, Guid pageId, int deltaDegrees = 90)
    {
        int newRot = 0;
        ExecuteInTransaction(() =>
        {
            var (canvasMode, scrollDir) = GetNotebookLayoutModeInternal(notebookId);
            var oldPages = LoadPages(notebookId, includeDeleted: false);
            var oldRects = canvasMode == CanvasMode.FixedPages ? ComputePageRectsById(oldPages, scrollDir) : null;

            using var getCmd = CreateCommand("SELECT rotation_degrees FROM pages WHERE id = $id;");
            getCmd.Parameters.AddWithValue("$id", pageId.ToString("D"));
            var raw = getCmd.ExecuteScalar();
            int current = raw == null ? 0 : Convert.ToInt32(raw);
            newRot = ((current + deltaDegrees) % 360 + 360) % 360;

            using var upd = CreateCommand("UPDATE pages SET rotation_degrees = $rot WHERE id = $id;");
            upd.Parameters.AddWithValue("$rot", newRot);
            upd.Parameters.AddWithValue("$id", pageId.ToString("D"));
            upd.ExecuteNonQuery();

            if (oldRects != null)
            {
                var newPages = LoadPages(notebookId, includeDeleted: false);
                TranslateStrokesForLayoutChangeInternal(notebookId, oldRects, newPages, scrollDir);
            }

            TouchNotebookInternal(notebookId);
        });
        return newRot;
    }

    public void ReorderPage(Guid notebookId, Guid pageId, int newIndex)
    {
        ExecuteInTransaction(() =>
        {
            var (canvasMode, scrollDir) = GetNotebookLayoutModeInternal(notebookId);
            var pages = LoadPages(notebookId, includeDeleted: false);
            var oldRects = canvasMode == CanvasMode.FixedPages ? ComputePageRectsById(pages, scrollDir) : null;
            int oldIdx = pages.FindIndex(p => p.PageId == pageId);
            if (oldIdx < 0) return;

            var page = pages[oldIdx];
            pages.RemoveAt(oldIdx);
            int targetIdx = Math.Clamp(newIndex, 0, pages.Count);
            pages.Insert(targetIdx, page);
            ReindexPagesInternal(notebookId, pages);
            if (oldRects != null)
            {
                TranslateStrokesForLayoutChangeInternal(notebookId, oldRects, pages, scrollDir);
            }
            TouchNotebookInternal(notebookId);
        });
    }

    public void SetPageBookmarked(Guid pageId, bool isBookmarked)
    {
        lock (_sync)
        {
            using var cmd = CreateCommand("UPDATE pages SET is_bookmarked = $bm WHERE id = $id;");
            cmd.Parameters.AddWithValue("$bm", isBookmarked ? 1 : 0);
            cmd.Parameters.AddWithValue("$id", pageId.ToString("D"));
            cmd.ExecuteNonQuery();
        }
        BumpLibraryVersion();
    }

    public void SoftDeletePage(Guid notebookId, Guid pageId)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        ExecuteInTransaction(() =>
        {
            var (canvasMode, scrollDir) = GetNotebookLayoutModeInternal(notebookId);
            var oldPages = LoadPages(notebookId, includeDeleted: false);
            var oldRects = canvasMode == CanvasMode.FixedPages ? ComputePageRectsById(oldPages, scrollDir) : null;

            using var cmd = CreateCommand("UPDATE pages SET deleted_at_ms = $ts WHERE id = $id;");
            cmd.Parameters.AddWithValue("$ts", now);
            cmd.Parameters.AddWithValue("$id", pageId.ToString("D"));
            cmd.ExecuteNonQuery();

            var remaining = LoadPages(notebookId, includeDeleted: false);
            ReindexPagesInternal(notebookId, remaining);
            if (oldRects != null)
            {
                TranslateStrokesForLayoutChangeInternal(notebookId, oldRects, remaining, scrollDir);
            }
            TouchNotebookInternal(notebookId);
        });
    }

    public void RestorePage(Guid notebookId, Guid pageId, int? restoreAtIndex = null)
    {
        ExecuteInTransaction(() =>
        {
            var (canvasMode, scrollDir) = GetNotebookLayoutModeInternal(notebookId);
            var oldPages = LoadPages(notebookId, includeDeleted: false);
            var oldRects = canvasMode == CanvasMode.FixedPages ? ComputePageRectsById(oldPages, scrollDir) : null;

            using var cmd = CreateCommand("UPDATE pages SET deleted_at_ms = NULL WHERE id = $id;");
            cmd.Parameters.AddWithValue("$id", pageId.ToString("D"));
            cmd.ExecuteNonQuery();

            var pages = LoadPages(notebookId, includeDeleted: false);
            if (restoreAtIndex.HasValue)
            {
                int idx = pages.FindIndex(p => p.PageId == pageId);
                if (idx >= 0)
                {
                    var p = pages[idx];
                    pages.RemoveAt(idx);
                    pages.Insert(Math.Clamp(restoreAtIndex.Value, 0, pages.Count), p);
                }
            }
            ReindexPagesInternal(notebookId, pages);
            if (oldRects != null)
            {
                TranslateStrokesForLayoutChangeInternal(notebookId, oldRects, pages, scrollDir);
            }
            TouchNotebookInternal(notebookId);
        });
    }

    private (CanvasMode CanvasMode, ScrollDirection ScrollDirection) GetNotebookLayoutModeInternal(Guid notebookId)
    {
        using var cmd = CreateCommand("SELECT canvas_mode, scroll_direction FROM notebooks WHERE id = $id;");
        cmd.Parameters.AddWithValue("$id", notebookId.ToString("D"));
        using var r = cmd.ExecuteReader();
        if (r.Read())
        {
            return ((CanvasMode)r.GetInt32(0), (ScrollDirection)r.GetInt32(1));
        }
        return (CanvasMode.FixedPages, ScrollDirection.Vertical);
    }

    private static Dictionary<Guid, RectD> ComputePageRectsById(IReadOnlyList<PageModel> pages, ScrollDirection scrollDirection)
    {
        var engine = new PageLayoutEngine();
        engine.UpdateLayout(pages, scrollDirection);
        var map = new Dictionary<Guid, RectD>(engine.Layouts.Count);
        foreach (var layout in engine.Layouts)
        {
            map[layout.PageId] = layout.WorldRect;
        }
        return map;
    }

    private void TranslateStrokesForLayoutChangeInternal(
        Guid notebookId,
        Dictionary<Guid, RectD> oldRects,
        IReadOnlyList<PageModel> newPages,
        ScrollDirection newScrollDir)
    {
        var newRects = ComputePageRectsById(newPages, newScrollDir);
        string nbStr = notebookId.ToString("D");
        foreach (var (pageId, newRect) in newRects)
        {
            if (!oldRects.TryGetValue(pageId, out var oldRect)) continue;
            double dx = newRect.MinX - oldRect.MinX;
            double dy = newRect.MinY - oldRect.MinY;
            if (Math.Abs(dx) < 1e-6 && Math.Abs(dy) < 1e-6) continue;

            using var upd = CreateCommand("""
                UPDATE strokes
                SET origin_x = origin_x + $dx,
                    origin_y = origin_y + $dy
                WHERE document_id = $nb AND page_id = $pid;
                """);
            upd.Parameters.AddWithValue("$dx", dx);
            upd.Parameters.AddWithValue("$dy", dy);
            upd.Parameters.AddWithValue("$nb", nbStr);
            upd.Parameters.AddWithValue("$pid", pageId.ToString("D"));
            upd.ExecuteNonQuery();

            using var objUpd = CreateCommand("""
                UPDATE canvas_objects
                SET world_x = world_x + $dx,
                    world_y = world_y + $dy
                WHERE document_id = $nb AND page_id = $pid;
                """);
            objUpd.Parameters.AddWithValue("$dx", dx);
            objUpd.Parameters.AddWithValue("$dy", dy);
            objUpd.Parameters.AddWithValue("$nb", nbStr);
            objUpd.Parameters.AddWithValue("$pid", pageId.ToString("D"));
            objUpd.ExecuteNonQuery();

            // Also shift HighlightRects inside payload_json for PdfHighlight objects
            var hlUpdates = new List<(string Id, string Json)>();
            using (var hlSel = CreateCommand("""
                SELECT id, payload_json
                FROM canvas_objects
                WHERE document_id = $nb AND page_id = $pid AND kind = $kind;
                """))
            {
                hlSel.Parameters.AddWithValue("$nb", nbStr);
                hlSel.Parameters.AddWithValue("$pid", pageId.ToString("D"));
                hlSel.Parameters.AddWithValue("$kind", (int)CanvasObjectKind.PdfHighlight);
                using var hr = hlSel.ExecuteReader();
                while (hr.Read())
                {
                    string objId = hr.GetString(0);
                    string json = hr.GetString(1);
                    var dto = JsonSerializer.Deserialize<CanvasObjectPayloadDto>(json);
                    if (dto?.HighlightRects != null && dto.HighlightRects.Count > 0)
                    {
                        for (int i = 0; i < dto.HighlightRects.Count; i++)
                        {
                            var rectArr = dto.HighlightRects[i];
                            if (rectArr.Length == 4)
                            {
                                rectArr[0] += dx;
                                rectArr[1] += dy;
                                rectArr[2] += dx;
                                rectArr[3] += dy;
                            }
                        }
                        hlUpdates.Add((objId, JsonSerializer.Serialize(dto)));
                    }
                }
            }
            foreach (var (objId, updatedJson) in hlUpdates)
            {
                using var hlUpd = CreateCommand("UPDATE canvas_objects SET payload_json = $json WHERE id = $id;");
                hlUpd.Parameters.AddWithValue("$json", updatedJson);
                hlUpd.Parameters.AddWithValue("$id", objId);
                hlUpd.ExecuteNonQuery();
            }
        }
    }

    private List<Stroke> LoadStrokesByPageIdInternal(Guid documentId, Guid pageId, bool includeDeleted)
    {
        var sql = """
            SELECT id, page_index, tool, color_argb, fill_color_argb, base_width, tip_sharpness,
                   origin_x, origin_y, points_blob, z_order, is_deleted, is_geometric_shape
            FROM strokes
            WHERE document_id = $docId AND page_id = $pid
            """;
        if (!includeDeleted) sql += " AND is_deleted = 0";
        sql += " ORDER BY z_order ASC;";

        using var cmd = CreateCommand(sql);
        cmd.Parameters.AddWithValue("$docId", documentId.ToString("D"));
        cmd.Parameters.AddWithValue("$pid", pageId.ToString("D"));

        var list = new List<Stroke>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadStroke(reader));
        }
        return list;
    }

    private void UpsertPageInternal(PageModel page)
    {
        using var cmd = CreateCommand("""
            INSERT INTO pages (
                id, notebook_id, page_index, width, height, paper_template, paper_color,
                rotation_degrees, is_bookmarked, pdf_source_path, pdf_page_index,
                camera_x, camera_y, camera_zoom, deleted_at_ms
            ) VALUES (
                $id, $nb, $idx, $w, $h, $tpl, $pc, $rot, $bm, $pdfPath, $pdfIdx,
                $cx, $cy, $cz, $del
            )
            ON CONFLICT(id) DO UPDATE SET
                page_index = excluded.page_index,
                width = excluded.width,
                height = excluded.height,
                paper_template = excluded.paper_template,
                paper_color = excluded.paper_color,
                rotation_degrees = excluded.rotation_degrees,
                is_bookmarked = excluded.is_bookmarked,
                pdf_source_path = excluded.pdf_source_path,
                pdf_page_index = excluded.pdf_page_index,
                camera_x = COALESCE(excluded.camera_x, pages.camera_x),
                camera_y = COALESCE(excluded.camera_y, pages.camera_y),
                camera_zoom = COALESCE(excluded.camera_zoom, pages.camera_zoom),
                deleted_at_ms = excluded.deleted_at_ms;
            """);
        cmd.Parameters.AddWithValue("$id", page.PageId.ToString("D"));
        cmd.Parameters.AddWithValue("$nb", page.NotebookId.ToString("D"));
        cmd.Parameters.AddWithValue("$idx", page.PageIndex);
        cmd.Parameters.AddWithValue("$w", page.Width);
        cmd.Parameters.AddWithValue("$h", page.Height);
        cmd.Parameters.AddWithValue("$tpl", (int)page.Template);
        cmd.Parameters.AddWithValue("$pc", (int)page.PaperColor);
        cmd.Parameters.AddWithValue("$rot", page.RotationDegrees);
        cmd.Parameters.AddWithValue("$bm", page.IsBookmarked ? 1 : 0);
        cmd.Parameters.AddWithValue("$pdfPath", (object?)page.PdfSourcePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$pdfIdx", (object?)page.PdfPageIndex ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cx", (object?)page.CameraWorldX ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cy", (object?)page.CameraWorldY ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cz", page.CameraZoom.HasValue ? (double)page.CameraZoom.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$del", (object?)page.DeletedAtUtcMs ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private void ReindexPagesInternal(Guid notebookId, List<PageModel> pages)
    {
        for (int i = 0; i < pages.Count; i++)
        {
            pages[i].PageIndex = i;
            using var cmd = CreateCommand("UPDATE pages SET page_index = $idx WHERE id = $id;");
            cmd.Parameters.AddWithValue("$idx", i);
            cmd.Parameters.AddWithValue("$id", pages[i].PageId.ToString("D"));
            cmd.ExecuteNonQuery();

            using var sCmd = CreateCommand("UPDATE strokes SET page_index = $idx WHERE document_id = $nb AND page_id = $pid;");
            sCmd.Parameters.AddWithValue("$idx", i);
            sCmd.Parameters.AddWithValue("$nb", notebookId.ToString("D"));
            sCmd.Parameters.AddWithValue("$pid", pages[i].PageId.ToString("D"));
            sCmd.ExecuteNonQuery();

            using var cCmd = CreateCommand("UPDATE canvas_objects SET page_index = $idx WHERE document_id = $nb AND page_id = $pid;");
            cCmd.Parameters.AddWithValue("$idx", i);
            cCmd.Parameters.AddWithValue("$nb", notebookId.ToString("D"));
            cCmd.Parameters.AddWithValue("$pid", pages[i].PageId.ToString("D"));
            cCmd.ExecuteNonQuery();
        }
    }

    private void TouchNotebookInternal(Guid notebookId)
    {
        using var cmd = CreateCommand("UPDATE notebooks SET updated_at_ms = $ts WHERE id = $id;");
        cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$id", notebookId.ToString("D"));
        cmd.ExecuteNonQuery();
        BumpLibraryVersion();
    }

    // -------------------------------------------------------------------------
    // Strokes CRUD
    // -------------------------------------------------------------------------

    public void UpsertStroke(Guid documentId, Stroke stroke, Guid? pageId = null)
    {
        var blob = Stroke.SerializePoints(stroke.Points);
        lock (_sync)
        {
            using var cmd = CreateCommand("""
                INSERT INTO strokes (
                    id, document_id, page_id, page_index, tool, color_argb, fill_color_argb, base_width, tip_sharpness,
                    origin_x, origin_y, points_blob, z_order, is_deleted, updated_at_ms, is_geometric_shape
                ) VALUES (
                    $id, $docId, $pageId, $page, $tool, $color, $fillColor, $width, $sharp,
                    $ox, $oy, $blob, $z, $del, $ts, $isGeo
                )
                ON CONFLICT(id) DO UPDATE SET
                    page_id = COALESCE(excluded.page_id, strokes.page_id),
                    page_index = excluded.page_index,
                    color_argb = excluded.color_argb,
                    fill_color_argb = excluded.fill_color_argb,
                    base_width = excluded.base_width,
                    origin_x = excluded.origin_x,
                    origin_y = excluded.origin_y,
                    points_blob = excluded.points_blob,
                    is_deleted = excluded.is_deleted,
                    z_order = excluded.z_order,
                    updated_at_ms = excluded.updated_at_ms,
                    is_geometric_shape = excluded.is_geometric_shape;
                """);
            cmd.Parameters.AddWithValue("$id", stroke.Id.ToString("D"));
            cmd.Parameters.AddWithValue("$docId", documentId.ToString("D"));
            cmd.Parameters.AddWithValue("$pageId", (object?)pageId?.ToString("D") ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$page", stroke.PageIndex);
            cmd.Parameters.AddWithValue("$tool", (int)stroke.Tool);
            cmd.Parameters.AddWithValue("$color", unchecked((long)stroke.ColorArgb));
            cmd.Parameters.AddWithValue("$fillColor", unchecked((long)stroke.FillColorArgb));
            cmd.Parameters.AddWithValue("$width", stroke.BaseWidth);
            cmd.Parameters.AddWithValue("$sharp", stroke.TipSharpness);
            cmd.Parameters.AddWithValue("$ox", stroke.OriginX);
            cmd.Parameters.AddWithValue("$oy", stroke.OriginY);
            cmd.Parameters.Add("$blob", SqliteType.Blob).Value = blob;
            cmd.Parameters.AddWithValue("$z", stroke.ZOrder);
            cmd.Parameters.AddWithValue("$del", stroke.IsDeleted ? 1 : 0);
            cmd.Parameters.AddWithValue("$ts", stroke.UpdatedAtUtcMs);
            cmd.Parameters.AddWithValue("$isGeo", stroke.IsGeometricShape ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
    }

    public void SetStrokeDeleted(Guid strokeId, bool isDeleted)
    {
        lock (_sync)
        {
            using var cmd = CreateCommand("""
                UPDATE strokes SET is_deleted = $del, updated_at_ms = $ts WHERE id = $id;
                """);
            cmd.Parameters.AddWithValue("$del", isDeleted ? 1 : 0);
            cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$id", strokeId.ToString("D"));
            cmd.ExecuteNonQuery();
        }
    }

    public List<Stroke> LoadStrokes(Guid documentId, int? pageIndex = null, bool includeDeleted = false)
    {
        lock (_sync)
        {
            var sql = """
                SELECT s.id, s.page_index, s.tool, s.color_argb, s.fill_color_argb, s.base_width, s.tip_sharpness,
                       s.origin_x, s.origin_y, s.points_blob, s.z_order, s.is_deleted, s.is_geometric_shape
                FROM strokes s
                LEFT JOIN pages p ON s.page_id = p.id
                WHERE s.document_id = $docId
                """;
            if (pageIndex.HasValue) sql += " AND s.page_index = $page";
            if (!includeDeleted) sql += " AND s.is_deleted = 0 AND (s.page_id IS NULL OR p.deleted_at_ms IS NULL)";
            sql += " ORDER BY s.z_order ASC;";

            using var cmd = CreateCommand(sql);
            cmd.Parameters.AddWithValue("$docId", documentId.ToString("D"));
            if (pageIndex.HasValue) cmd.Parameters.AddWithValue("$page", pageIndex.Value);

            var list = new List<Stroke>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(ReadStroke(reader));
            }

            return list;
        }
    }

    private static Stroke ReadStroke(SqliteDataReader reader)
    {
        var id = Guid.Parse(reader.GetString(0));
        int pIdx = reader.GetInt32(1);
        var tool = (StrokeTool)reader.GetInt32(2);
        uint color = unchecked((uint)reader.GetInt64(3));
        uint fillColor = unchecked((uint)reader.GetInt64(4));
        float width = (float)reader.GetDouble(5);
        float sharp = (float)reader.GetDouble(6);
        double ox = reader.GetDouble(7);
        double oy = reader.GetDouble(8);
        byte[] blob = reader.GetFieldValue<byte[]>(9);
        long z = reader.GetInt64(10);
        bool deleted = reader.GetInt32(11) != 0;
        bool isGeometric = reader.FieldCount > 12 && !reader.IsDBNull(12) && reader.GetInt32(12) != 0;

        var pts = Stroke.DeserializePoints(blob);
        return new Stroke(id, pIdx, tool, color, width, sharp, ox, oy, pts, z, deleted, fillColor, isGeometric);
    }

    // -------------------------------------------------------------------------
    // CanvasObjects CRUD (Images, TextBoxes, Tape, PdfHighlights) + Asset Store
    // -------------------------------------------------------------------------

    private sealed class CanvasObjectPayloadDto
    {
        public string? AssetPath { get; set; }
        public float CropLeft { get; set; }
        public float CropTop { get; set; }
        public float CropRight { get; set; } = 1.0f;
        public float CropBottom { get; set; } = 1.0f;
        public string? Text { get; set; }
        public string? FontFamily { get; set; }
        public float FontSize { get; set; } = 16.0f;
        public uint TextColorArgb { get; set; } = 0xFF0F172A;
        public uint BackgroundColorArgb { get; set; } = 0xF2FFFFFF;
        public uint BorderColorArgb { get; set; } = 0xFFCBD5E1;
        public uint FillColorArgb { get; set; } = 0xFF2563EB;
        public bool IsRevealed { get; set; }
        public List<double[]>? HighlightRects { get; set; }
    }

    public string StoreAssetBytes(ReadOnlySpan<byte> bytes, string extension)
        => StoreAssetBytes(bytes, extension, AssetsDirectory);

    public static string StoreAssetBytes(ReadOnlySpan<byte> bytes, string extension, string assetsDirectory)
    {
        Directory.CreateDirectory(assetsDirectory);
        string hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        string ext = NormalizeAssetExtension(extension);
        string destPath = Path.Combine(assetsDirectory, hash + ext);
        if (!File.Exists(destPath))
        {
            string tempPath = Path.Combine(assetsDirectory, $".{hash}-{Guid.NewGuid():N}.tmp");
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes);
                }
                File.Move(tempPath, destPath, overwrite: false);
            }
            catch (IOException) when (File.Exists(destPath))
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                throw;
            }
        }
        return destPath;
    }

    public static string StoreImageAsset(string sourceFilePath, string assetsDirectory)
    {
        byte[] bytes = File.ReadAllBytes(sourceFilePath);
        string ext = Path.GetExtension(sourceFilePath);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".png";
        return StoreAssetBytes(bytes, ext, assetsDirectory);
    }

    private static string NormalizeAssetExtension(string? ext)
    {
        if (string.IsNullOrWhiteSpace(ext)) return ".bin";
        string trimmed = ext.Trim().ToLowerInvariant();
        if (!trimmed.StartsWith('.')) trimmed = "." + trimmed;
        if (trimmed.Length > 12) return ".bin";
        for (int i = 1; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')))
                return ".bin";
        }
        return trimmed.Length > 1 ? trimmed : ".bin";
    }

    public void UpsertCanvasObject(Guid documentId, CanvasObject obj)
    {
        var dto = new CanvasObjectPayloadDto
        {
            AssetPath = obj.AssetPath,
            CropLeft = obj.CropLeft,
            CropTop = obj.CropTop,
            CropRight = obj.CropRight,
            CropBottom = obj.CropBottom,
            Text = obj.Text,
            FontFamily = obj.FontFamily,
            FontSize = obj.FontSize,
            TextColorArgb = obj.TextColorArgb,
            BackgroundColorArgb = obj.BackgroundColorArgb,
            BorderColorArgb = obj.BorderColorArgb,
            FillColorArgb = obj.FillColorArgb,
            IsRevealed = obj.IsRevealed,
            HighlightRects = obj.HighlightRects.Count > 0
                ? obj.HighlightRects.Select(r => new[] { r.MinX, r.MinY, r.MaxX, r.MaxY }).ToList()
                : null
        };
        string json = JsonSerializer.Serialize(dto);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        obj.UpdatedAtUtcMs = now;

        lock (_sync)
        {
            using var cmd = CreateCommand("""
                INSERT INTO canvas_objects (
                    id, document_id, page_id, page_index, kind,
                    world_x, world_y, world_w, world_h, rotation_degrees,
                    z_order, payload_json, is_deleted, updated_at_ms
                ) VALUES (
                    $id, $docId, $pageId, $page, $kind,
                    $wx, $wy, $ww, $wh, $rot,
                    $z, $json, $del, $ts
                )
                ON CONFLICT(id) DO UPDATE SET
                    page_id = COALESCE(excluded.page_id, canvas_objects.page_id),
                    page_index = excluded.page_index,
                    world_x = excluded.world_x,
                    world_y = excluded.world_y,
                    world_w = excluded.world_w,
                    world_h = excluded.world_h,
                    rotation_degrees = excluded.rotation_degrees,
                    z_order = excluded.z_order,
                    payload_json = excluded.payload_json,
                    is_deleted = excluded.is_deleted,
                    updated_at_ms = excluded.updated_at_ms;
                """);
            cmd.Parameters.AddWithValue("$id", obj.Id.ToString("D"));
            cmd.Parameters.AddWithValue("$docId", documentId.ToString("D"));
            cmd.Parameters.AddWithValue("$pageId", (object?)obj.PageId?.ToString("D") ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$page", obj.PageIndex);
            cmd.Parameters.AddWithValue("$kind", (int)obj.Kind);
            cmd.Parameters.AddWithValue("$wx", obj.WorldRect.MinX);
            cmd.Parameters.AddWithValue("$wy", obj.WorldRect.MinY);
            cmd.Parameters.AddWithValue("$ww", obj.WorldRect.Width);
            cmd.Parameters.AddWithValue("$wh", obj.WorldRect.Height);
            cmd.Parameters.AddWithValue("$rot", obj.RotationDegrees);
            cmd.Parameters.AddWithValue("$z", obj.ZOrder);
            cmd.Parameters.AddWithValue("$json", json);
            cmd.Parameters.AddWithValue("$del", obj.IsDeleted ? 1 : 0);
            cmd.Parameters.AddWithValue("$ts", now);
            cmd.ExecuteNonQuery();
        }
    }

    public void SetCanvasObjectDeleted(Guid objectId, bool isDeleted)
    {
        lock (_sync)
        {
            using var cmd = CreateCommand("UPDATE canvas_objects SET is_deleted = $del, updated_at_ms = $ts WHERE id = $id;");
            cmd.Parameters.AddWithValue("$del", isDeleted ? 1 : 0);
            cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$id", objectId.ToString("D"));
            cmd.ExecuteNonQuery();
        }
    }

    public List<CanvasObject> LoadCanvasObjects(Guid documentId, int? pageIndex = null, bool includeDeleted = false)
    {
        lock (_sync)
        {
            var sql = """
                SELECT c.id, c.page_id, c.page_index, c.kind,
                       c.world_x, c.world_y, c.world_w, c.world_h,
                       c.rotation_degrees, c.z_order, c.payload_json, c.is_deleted, c.updated_at_ms
                FROM canvas_objects c
                LEFT JOIN pages p ON c.page_id = p.id
                WHERE c.document_id = $docId
                """;
            if (pageIndex.HasValue) sql += " AND c.page_index = $page";
            if (!includeDeleted) sql += " AND c.is_deleted = 0 AND (c.page_id IS NULL OR p.deleted_at_ms IS NULL)";
            sql += " ORDER BY c.z_order ASC, c.updated_at_ms ASC;";

            using var cmd = CreateCommand(sql);
            cmd.Parameters.AddWithValue("$docId", documentId.ToString("D"));
            if (pageIndex.HasValue) cmd.Parameters.AddWithValue("$page", pageIndex.Value);

            var list = new List<CanvasObject>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(ReadCanvasObject(r));
            }
            return list;
        }
    }

    private List<CanvasObject> LoadCanvasObjectsByPageIdInternal(Guid documentId, Guid pageId, bool includeDeleted)
    {
        var sql = """
            SELECT id, page_id, page_index, kind,
                   world_x, world_y, world_w, world_h,
                   rotation_degrees, z_order, payload_json, is_deleted, updated_at_ms
            FROM canvas_objects
            WHERE document_id = $docId AND page_id = $pid
            """;
        if (!includeDeleted) sql += " AND is_deleted = 0";
        sql += " ORDER BY z_order ASC, updated_at_ms ASC;";

        using var cmd = CreateCommand(sql);
        cmd.Parameters.AddWithValue("$docId", documentId.ToString("D"));
        cmd.Parameters.AddWithValue("$pid", pageId.ToString("D"));

        var list = new List<CanvasObject>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(ReadCanvasObject(r));
        }
        return list;
    }

    private static CanvasObject ReadCanvasObject(SqliteDataReader r)
    {
        string json = r.GetString(10);
        var dto = JsonSerializer.Deserialize<CanvasObjectPayloadDto>(json) ?? new CanvasObjectPayloadDto();
        double wx = r.GetDouble(4);
        double wy = r.GetDouble(5);
        double ww = r.GetDouble(6);
        double wh = r.GetDouble(7);

        return new CanvasObject
        {
            Id = Guid.Parse(r.GetString(0)),
            PageId = r.IsDBNull(1) ? null : Guid.Parse(r.GetString(1)),
            PageIndex = r.GetInt32(2),
            Kind = (CanvasObjectKind)r.GetInt32(3),
            WorldRect = new RectD(wx, wy, ww, wh),
            RotationDegrees = r.GetDouble(8),
            ZOrder = r.GetInt64(9),
            IsDeleted = r.GetInt32(11) != 0,
            UpdatedAtUtcMs = r.GetInt64(12),
            AssetPath = dto.AssetPath,
            CropLeft = dto.CropLeft,
            CropTop = dto.CropTop,
            CropRight = dto.CropRight,
            CropBottom = dto.CropBottom,
            Text = dto.Text ?? string.Empty,
            FontFamily = string.IsNullOrWhiteSpace(dto.FontFamily) ? "Segoe UI" : dto.FontFamily,
            FontSize = dto.FontSize > 0 ? dto.FontSize : 16.0f,
            TextColorArgb = dto.TextColorArgb,
            BackgroundColorArgb = dto.BackgroundColorArgb,
            BorderColorArgb = dto.BorderColorArgb,
            FillColorArgb = dto.FillColorArgb,
            IsRevealed = dto.IsRevealed,
            HighlightRects = dto.HighlightRects != null
                ? dto.HighlightRects.Where(a => a.Length == 4).Select(a => RectD.FromMinMax(a[0], a[1], a[2], a[3])).ToList()
                : new List<RectD>()
        };
    }

    // -------------------------------------------------------------------------
    // Elements (Reusable Stickers & Diagrams) CRUD + Normalization / Instantiation
    // -------------------------------------------------------------------------

    private sealed class ElementStrokeDto
    {
        public int Tool { get; set; }
        public uint ColorArgb { get; set; }
        public uint FillColorArgb { get; set; }
        public float BaseWidth { get; set; }
        public float TipSharpness { get; set; }
        public double OriginX { get; set; }
        public double OriginY { get; set; }
        public string PointsBase64 { get; set; } = string.Empty;
        public bool IsGeometricShape { get; set; }
    }

    private sealed class ElementObjectDto
    {
        public int Kind { get; set; }
        public double WorldX { get; set; }
        public double WorldY { get; set; }
        public double WorldW { get; set; }
        public double WorldH { get; set; }
        public double RotationDegrees { get; set; }
        public CanvasObjectPayloadDto Payload { get; set; } = new();
    }

    public static ElementModel NormalizeAndCreateElement(
        string collectionName,
        string title,
        IReadOnlyList<Stroke> strokes,
        IReadOnlyList<CanvasObject> objects)
    {
        RectD bounds = RectD.Empty;
        for (int i = 0; i < strokes.Count; i++)
        {
            if (!strokes[i].IsDeleted) bounds = bounds.Union(strokes[i].Bounds);
        }
        for (int i = 0; i < objects.Count; i++)
        {
            if (!objects[i].IsDeleted) bounds = bounds.Union(objects[i].GetBounds());
        }

        double cx = bounds.IsEmpty ? 0.0 : (bounds.MinX + bounds.MaxX) * 0.5;
        double cy = bounds.IsEmpty ? 0.0 : (bounds.MinY + bounds.MaxY) * 0.5;

        var strokeDtos = new List<ElementStrokeDto>(strokes.Count);
        for (int i = 0; i < strokes.Count; i++)
        {
            var s = strokes[i];
            if (s.IsDeleted) continue;
            strokeDtos.Add(new ElementStrokeDto
            {
                Tool = (int)s.Tool,
                ColorArgb = s.ColorArgb,
                FillColorArgb = s.FillColorArgb,
                BaseWidth = s.BaseWidth,
                TipSharpness = s.TipSharpness,
                OriginX = s.OriginX - cx,
                OriginY = s.OriginY - cy,
                PointsBase64 = Convert.ToBase64String(Stroke.SerializePoints(s.Points)),
                IsGeometricShape = s.IsGeometricShape
            });
        }

        var objectDtos = new List<ElementObjectDto>(objects.Count);
        for (int i = 0; i < objects.Count; i++)
        {
            var o = objects[i];
            if (o.IsDeleted) continue;
            objectDtos.Add(new ElementObjectDto
            {
                Kind = (int)o.Kind,
                WorldX = o.WorldRect.MinX - cx,
                WorldY = o.WorldRect.MinY - cy,
                WorldW = o.WorldRect.Width,
                WorldH = o.WorldRect.Height,
                RotationDegrees = o.RotationDegrees,
                Payload = new CanvasObjectPayloadDto
                {
                    AssetPath = o.AssetPath,
                    CropLeft = o.CropLeft,
                    CropTop = o.CropTop,
                    CropRight = o.CropRight,
                    CropBottom = o.CropBottom,
                    Text = o.Text,
                    FontFamily = o.FontFamily,
                    FontSize = o.FontSize,
                    TextColorArgb = o.TextColorArgb,
                    BackgroundColorArgb = o.BackgroundColorArgb,
                    BorderColorArgb = o.BorderColorArgb,
                    FillColorArgb = o.FillColorArgb,
                    IsRevealed = o.IsRevealed,
                    HighlightRects = o.HighlightRects.Count > 0
                        ? o.HighlightRects.Select(r => new[] { r.MinX - cx, r.MinY - cy, r.MaxX - cx, r.MaxY - cy }).ToList()
                        : null
                }
            });
        }

        return new ElementModel
        {
            Id = Guid.NewGuid(),
            CollectionName = string.IsNullOrWhiteSpace(collectionName) ? "General" : collectionName.Trim(),
            Title = string.IsNullOrWhiteSpace(title) ? "Saved Element" : title.Trim(),
            StrokesJson = JsonSerializer.Serialize(strokeDtos),
            ObjectsJson = JsonSerializer.Serialize(objectDtos),
            Width = bounds.IsEmpty ? 0.0 : bounds.Width,
            Height = bounds.IsEmpty ? 0.0 : bounds.Height,
            CreatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
    }

    public static (List<Stroke> Strokes, List<CanvasObject> Objects) InstantiateElement(
        ElementModel element,
        double centerX,
        double centerY,
        int targetPageIndex,
        Guid? targetPageId,
        long startingZOrder = 1)
    {
        var strokes = new List<Stroke>();
        var objects = new List<CanvasObject>();
        long z = Math.Max(1, startingZOrder);

        var strokeDtos = JsonSerializer.Deserialize<List<ElementStrokeDto>>(element.StrokesJson);
        if (strokeDtos != null)
        {
            foreach (var dto in strokeDtos)
            {
                byte[] blob = string.IsNullOrEmpty(dto.PointsBase64)
                    ? Array.Empty<byte>()
                    : Convert.FromBase64String(dto.PointsBase64);
                var pts = Stroke.DeserializePoints(blob);
                strokes.Add(new Stroke(
                    Guid.NewGuid(),
                    targetPageIndex,
                    (StrokeTool)dto.Tool,
                    dto.ColorArgb,
                    dto.BaseWidth,
                    dto.TipSharpness,
                    dto.OriginX + centerX,
                    dto.OriginY + centerY,
                    pts,
                    z++,
                    isDeleted: false,
                    fillColorArgb: dto.FillColorArgb,
                    isGeometricShape: dto.IsGeometricShape));
            }
        }

        var objectDtos = JsonSerializer.Deserialize<List<ElementObjectDto>>(element.ObjectsJson);
        if (objectDtos != null)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var dto in objectDtos)
            {
                var p = dto.Payload ?? new CanvasObjectPayloadDto();
                objects.Add(new CanvasObject
                {
                    Id = Guid.NewGuid(),
                    PageId = targetPageId,
                    PageIndex = targetPageIndex,
                    Kind = (CanvasObjectKind)dto.Kind,
                    WorldRect = new RectD(dto.WorldX + centerX, dto.WorldY + centerY, dto.WorldW, dto.WorldH),
                    RotationDegrees = dto.RotationDegrees,
                    ZOrder = z++,
                    IsDeleted = false,
                    UpdatedAtUtcMs = now,
                    AssetPath = p.AssetPath,
                    CropLeft = p.CropLeft,
                    CropTop = p.CropTop,
                    CropRight = p.CropRight,
                    CropBottom = p.CropBottom,
                    Text = p.Text ?? string.Empty,
                    FontFamily = string.IsNullOrWhiteSpace(p.FontFamily) ? "Segoe UI" : p.FontFamily,
                    FontSize = p.FontSize > 0 ? p.FontSize : 16.0f,
                    TextColorArgb = p.TextColorArgb,
                    BackgroundColorArgb = p.BackgroundColorArgb,
                    BorderColorArgb = p.BorderColorArgb,
                    FillColorArgb = p.FillColorArgb,
                    IsRevealed = p.IsRevealed,
                    HighlightRects = p.HighlightRects != null
                        ? p.HighlightRects.Where(a => a.Length == 4)
                            .Select(a => RectD.FromMinMax(a[0] + centerX, a[1] + centerY, a[2] + centerX, a[3] + centerY))
                            .ToList()
                        : new List<RectD>()
                });
            }
        }

        return (strokes, objects);
    }

    public void SaveElement(ElementModel element)
    {
        lock (_sync)
        {
            using var cmd = CreateCommand("""
                INSERT INTO elements (
                    id, collection_name, title, strokes_json, objects_json, width, height, created_at_ms
                ) VALUES (
                    $id, $col, $title, $sJson, $oJson, $w, $h, $ts
                )
                ON CONFLICT(id) DO UPDATE SET
                    collection_name = excluded.collection_name,
                    title = excluded.title,
                    strokes_json = excluded.strokes_json,
                    objects_json = excluded.objects_json,
                    width = excluded.width,
                    height = excluded.height,
                    created_at_ms = excluded.created_at_ms;
                """);
            cmd.Parameters.AddWithValue("$id", element.Id.ToString("D"));
            cmd.Parameters.AddWithValue("$col", string.IsNullOrWhiteSpace(element.CollectionName) ? "General" : element.CollectionName.Trim());
            cmd.Parameters.AddWithValue("$title", string.IsNullOrWhiteSpace(element.Title) ? "Saved Element" : element.Title.Trim());
            cmd.Parameters.AddWithValue("$sJson", element.StrokesJson);
            cmd.Parameters.AddWithValue("$oJson", element.ObjectsJson);
            cmd.Parameters.AddWithValue("$w", element.Width);
            cmd.Parameters.AddWithValue("$h", element.Height);
            cmd.Parameters.AddWithValue("$ts", element.CreatedAtMs);
            cmd.ExecuteNonQuery();
        }
    }

    public List<ElementModel> ListElements(string? collectionName = null)
    {
        lock (_sync)
        {
            string sql = string.IsNullOrWhiteSpace(collectionName)
                ? "SELECT id, collection_name, title, strokes_json, objects_json, width, height, created_at_ms FROM elements ORDER BY collection_name COLLATE NOCASE ASC, created_at_ms DESC;"
                : "SELECT id, collection_name, title, strokes_json, objects_json, width, height, created_at_ms FROM elements WHERE collection_name = $col ORDER BY created_at_ms DESC;";
            using var cmd = CreateCommand(sql);
            if (!string.IsNullOrWhiteSpace(collectionName))
            {
                cmd.Parameters.AddWithValue("$col", collectionName.Trim());
            }

            var list = new List<ElementModel>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new ElementModel
                {
                    Id = Guid.Parse(r.GetString(0)),
                    CollectionName = r.GetString(1),
                    Title = r.GetString(2),
                    StrokesJson = r.GetString(3),
                    ObjectsJson = r.GetString(4),
                    Width = r.GetDouble(5),
                    Height = r.GetDouble(6),
                    CreatedAtMs = r.GetInt64(7)
                });
            }
            return list;
        }
    }

    public void DeleteElement(Guid elementId)
    {
        lock (_sync)
        {
            using var cmd = CreateCommand("DELETE FROM elements WHERE id = $id;");
            cmd.Parameters.AddWithValue("$id", elementId.ToString("D"));
            cmd.ExecuteNonQuery();
        }
    }

    // -------------------------------------------------------------------------
    // Full-text search (Documents + Offline Handwriting OCR)
    // -------------------------------------------------------------------------

    public PaperTemplate? GetNotebookPaperTemplate(Guid documentId)
    {
        lock (_sync)
        {
            using var cmd = CreateCommand("SELECT paper_template FROM notebooks WHERE id = $id LIMIT 1;");
            cmd.Parameters.AddWithValue("$id", documentId.ToString("D"));
            var result = cmd.ExecuteScalar();
            if (result == null || result == DBNull.Value) return null;
            return (PaperTemplate)Convert.ToInt32(result);
        }
    }

    public PaperColor? GetNotebookPaperColor(Guid documentId)
    {
        lock (_sync)
        {
            using var cmd = CreateCommand("SELECT paper_color FROM notebooks WHERE id = $id LIMIT 1;");
            cmd.Parameters.AddWithValue("$id", documentId.ToString("D"));
            var result = cmd.ExecuteScalar();
            if (result == null || result == DBNull.Value) return null;
            return (PaperColor)Convert.ToInt32(result);
        }
    }

    public int GetPageCount(Guid documentId, bool includeDeleted = false)
    {
        lock (_sync)
        {
            using var cmd = CreateCommand(includeDeleted
                ? "SELECT COUNT(*) FROM pages WHERE notebook_id = $docId;"
                : "SELECT COUNT(*) FROM pages WHERE notebook_id = $docId AND deleted_at_ms IS NULL;");
            cmd.Parameters.AddWithValue("$docId", documentId.ToString("D"));
            return Convert.ToInt32(cmd.ExecuteScalar());
        }
    }

    public void UpsertHandwritingIndex(Guid notebookId, Guid pageId, string recognizedText)
    {
        lock (_sync)
        {
            using var del = CreateCommand("""
                DELETE FROM fts_handwriting
                WHERE notebook_id = $nbId AND page_id = $pageId;
                """);
            del.Parameters.AddWithValue("$nbId", notebookId.ToString("D"));
            del.Parameters.AddWithValue("$pageId", pageId.ToString("D"));
            del.ExecuteNonQuery();

            if (!string.IsNullOrWhiteSpace(recognizedText))
            {
                using var ins = CreateCommand("""
                    INSERT INTO fts_handwriting (notebook_id, page_id, recognized_text)
                    VALUES ($nbId, $pageId, $text);
                    """);
                ins.Parameters.AddWithValue("$nbId", notebookId.ToString("D"));
                ins.Parameters.AddWithValue("$pageId", pageId.ToString("D"));
                ins.Parameters.AddWithValue("$text", recognizedText.Trim());
                ins.ExecuteNonQuery();
            }
        }
    }

    public void IndexSearchText(Guid documentId, int? pageIndex, string title, string body)
    {
        lock (_sync)
        {
            using var del = CreateCommand("""
                DELETE FROM fts_documents
                WHERE document_id = $docId AND (page_index IS $page OR (page_index = $page));
                """);
            del.Parameters.AddWithValue("$docId", documentId.ToString("D"));
            del.Parameters.AddWithValue("$page", (object?)pageIndex ?? DBNull.Value);
            del.ExecuteNonQuery();

            using var ins = CreateCommand("""
                INSERT INTO fts_documents (document_id, page_index, title, body)
                VALUES ($docId, $page, $title, $body);
                """);
            ins.Parameters.AddWithValue("$docId", documentId.ToString("D"));
            ins.Parameters.AddWithValue("$page", (object?)pageIndex ?? DBNull.Value);
            ins.Parameters.AddWithValue("$title", title);
            ins.Parameters.AddWithValue("$body", body);
            ins.ExecuteNonQuery();
        }
        BumpLibraryVersion();
    }

    public List<SearchHit> Search(string ftsQuery, int limit = 50)
    {
        if (string.IsNullOrWhiteSpace(ftsQuery)) return new List<SearchHit>();

        lock (_sync)
        {
            var hits = new List<SearchHit>();
            var seen = new HashSet<(Guid DocId, int? PageIdx)>();

            using (var cmd = CreateCommand("""
                SELECT f.document_id, f.title, f.page_index, snippet(fts_documents, 3, '[', ']', '...', 12)
                FROM fts_documents f
                INNER JOIN notebooks n ON n.id = f.document_id AND n.deleted_at_ms IS NULL
                WHERE fts_documents MATCH $q
                ORDER BY rank
                LIMIT $lim;
                """))
            {
                cmd.Parameters.AddWithValue("$q", ftsQuery);
                cmd.Parameters.AddWithValue("$lim", limit);

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var docId = Guid.Parse(reader.GetString(0));
                    var title = reader.GetString(1);
                    int? pageIdx = reader.IsDBNull(2) ? null : Convert.ToInt32(reader.GetValue(2));
                    var snippet = reader.IsDBNull(3) ? string.Empty : reader.GetString(3);
                    if (seen.Add((docId, pageIdx)))
                    {
                        hits.Add(new SearchHit(docId, title, pageIdx, snippet));
                    }
                }
            }

            if (hits.Count < limit)
            {
                using var hwCmd = CreateCommand("""
                    SELECT h.notebook_id, n.title, p.page_index, snippet(fts_handwriting, 2, '[', ']', '...', 12)
                    FROM fts_handwriting h
                    INNER JOIN notebooks n ON n.id = h.notebook_id AND n.deleted_at_ms IS NULL
                    INNER JOIN pages p ON p.id = h.page_id AND p.deleted_at_ms IS NULL
                    WHERE fts_handwriting MATCH $q
                    ORDER BY rank
                    LIMIT $lim;
                    """);
                hwCmd.Parameters.AddWithValue("$q", ftsQuery);
                hwCmd.Parameters.AddWithValue("$lim", limit - hits.Count);

                using var hwReader = hwCmd.ExecuteReader();
                while (hwReader.Read())
                {
                    var docId = Guid.Parse(hwReader.GetString(0));
                    var title = hwReader.GetString(1);
                    int? pageIdx = hwReader.IsDBNull(2) ? null : Convert.ToInt32(hwReader.GetValue(2));
                    var snippet = hwReader.IsDBNull(3) ? string.Empty : hwReader.GetString(3);
                    if (seen.Add((docId, pageIdx)))
                    {
                        hits.Add(new SearchHit(docId, title, pageIdx, snippet));
                    }
                }
            }

            return hits;
        }
    }

    public void CheckpointWal()
    {
        lock (_sync)
        {
            ExecuteNonQuery("PRAGMA wal_checkpoint(TRUNCATE);");
        }
    }

    private SqliteCommand CreateCommand(string sql)
    {
        var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = _activeTx;
        return cmd;
    }

    private void ExecuteNonQuery(string sql)
    {
        using var cmd = CreateCommand(sql);
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _activeTx?.Dispose();
            _conn.Dispose();
        }
    }
}
