using Microsoft.Data.Sqlite;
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
    public AddStrokeOperation(Stroke stroke) => Stroke = stroke;

    public void Apply(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        Stroke.IsDeleted = false;
        store.UpsertStroke(documentId, Stroke);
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

    public EraseBatchOperation(IReadOnlyList<Stroke> removedStrokes, IReadOnlyList<Stroke> addedFragments)
    {
        RemovedStrokes = removedStrokes;
        AddedFragments = addedFragments;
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
                store.UpsertStroke(documentId, f);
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

public sealed class UndoRedoManager
{
    private readonly Stack<IUndoableOperation> _undo = new();
    private readonly Stack<IUndoableOperation> _redo = new();

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public int UndoCount => _undo.Count;
    public int RedoCount => _redo.Count;

    public void Record(IUndoableOperation op)
    {
        _undo.Push(op);
        _redo.Clear();
    }

    public bool Undo(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        if (_undo.Count == 0) return false;
        var op = _undo.Pop();
        op.Revert(store, documentId, onStrokeAdded, onStrokeDeleted);
        _redo.Push(op);
        return true;
    }

    public bool Redo(SqliteStore store, Guid documentId, Action<Stroke>? onStrokeAdded = null, Action<Guid>? onStrokeDeleted = null)
    {
        if (_redo.Count == 0) return false;
        var op = _redo.Pop();
        op.Apply(store, documentId, onStrokeAdded, onStrokeDeleted);
        _undo.Push(op);
        return true;
    }

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
    }
}

/// <summary>
/// Crash-safe SQLite WAL persistence with compact binary stroke blobs,
/// incremental per-operation writes, and FTS5 search over document titles and extracted PDF text.
/// </summary>
public sealed class SqliteStore : IDisposable
{
    private readonly SqliteConnection _conn;
    private SqliteTransaction? _activeTx;

    public string DatabasePath { get; }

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
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode;";
        return Convert.ToString(cmd.ExecuteScalar()) ?? string.Empty;
    }

    private void EnsureSchema()
    {
        ExecuteNonQuery("""
            CREATE TABLE IF NOT EXISTS documents (
                id TEXT PRIMARY KEY,
                title TEXT NOT NULL,
                canvas_mode INTEGER NOT NULL,
                pdf_path TEXT NULL,
                updated_at_ms INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS strokes (
                id TEXT PRIMARY KEY,
                document_id TEXT NOT NULL,
                page_index INTEGER NOT NULL,
                tool INTEGER NOT NULL,
                color_argb INTEGER NOT NULL,
                base_width REAL NOT NULL,
                tip_sharpness REAL NOT NULL,
                origin_x REAL NOT NULL,
                origin_y REAL NOT NULL,
                points_blob BLOB NOT NULL,
                z_order INTEGER NOT NULL,
                is_deleted INTEGER NOT NULL DEFAULT 0,
                updated_at_ms INTEGER NOT NULL,
                FOREIGN KEY (document_id) REFERENCES documents(id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_strokes_doc_page
                ON strokes(document_id, page_index, is_deleted);

            CREATE VIRTUAL TABLE IF NOT EXISTS search_fts USING fts5(
                document_id UNINDEXED,
                page_index UNINDEXED,
                title,
                body,
                tokenize = 'unicode61'
            );
            """);
    }

    public void ExecuteInTransaction(Action action)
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

    public void UpsertDocument(DocumentModel doc)
    {
        using var cmd = CreateCommand("""
            INSERT INTO documents (id, title, canvas_mode, pdf_path, updated_at_ms)
            VALUES ($id, $title, $mode, $pdf, $ts)
            ON CONFLICT(id) DO UPDATE SET
                title = excluded.title,
                canvas_mode = excluded.canvas_mode,
                pdf_path = excluded.pdf_path,
                updated_at_ms = excluded.updated_at_ms;
            """);
        cmd.Parameters.AddWithValue("$id", doc.Id.ToString("D"));
        cmd.Parameters.AddWithValue("$title", doc.Title);
        cmd.Parameters.AddWithValue("$mode", (int)doc.CanvasMode);
        cmd.Parameters.AddWithValue("$pdf", (object?)doc.PdfPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.ExecuteNonQuery();

        IndexSearchText(doc.Id, null, doc.Title, string.Empty);
    }

    public DocumentModel? LoadDocument(Guid documentId)
    {
        using var cmd = CreateCommand("SELECT title, canvas_mode, pdf_path FROM documents WHERE id = $id;");
        cmd.Parameters.AddWithValue("$id", documentId.ToString("D"));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;

        var doc = new DocumentModel
        {
            Id = documentId,
            Title = reader.GetString(0),
            CanvasMode = (CanvasMode)reader.GetInt32(1),
            PdfPath = reader.IsDBNull(2) ? null : reader.GetString(2)
        };

        var strokes = LoadStrokes(documentId, includeDeleted: false);
        var byPage = new Dictionary<int, PageModel>();
        foreach (var s in strokes)
        {
            if (!byPage.TryGetValue(s.PageIndex, out var page))
            {
                page = new PageModel { PageIndex = s.PageIndex };
                byPage[s.PageIndex] = page;
            }
            page.Strokes.Add(s);
        }

        if (byPage.Count == 0)
        {
            doc.Pages.Add(new PageModel { PageIndex = 0 });
        }
        else
        {
            foreach (var kv in byPage.OrderBy(k => k.Key))
            {
                doc.Pages.Add(kv.Value);
            }
        }

        return doc;
    }

    public void UpsertStroke(Guid documentId, Stroke stroke)
    {
        var blob = Stroke.SerializePoints(stroke.Points);
        using var cmd = CreateCommand("""
            INSERT INTO strokes (
                id, document_id, page_index, tool, color_argb, base_width, tip_sharpness,
                origin_x, origin_y, points_blob, z_order, is_deleted, updated_at_ms
            ) VALUES (
                $id, $docId, $page, $tool, $color, $width, $sharp,
                $ox, $oy, $blob, $z, $del, $ts
            )
            ON CONFLICT(id) DO UPDATE SET
                points_blob = excluded.points_blob,
                is_deleted = excluded.is_deleted,
                z_order = excluded.z_order,
                updated_at_ms = excluded.updated_at_ms;
            """);
        cmd.Parameters.AddWithValue("$id", stroke.Id.ToString("D"));
        cmd.Parameters.AddWithValue("$docId", documentId.ToString("D"));
        cmd.Parameters.AddWithValue("$page", stroke.PageIndex);
        cmd.Parameters.AddWithValue("$tool", (int)stroke.Tool);
        cmd.Parameters.AddWithValue("$color", unchecked((long)stroke.ColorArgb));
        cmd.Parameters.AddWithValue("$width", stroke.BaseWidth);
        cmd.Parameters.AddWithValue("$sharp", stroke.TipSharpness);
        cmd.Parameters.AddWithValue("$ox", stroke.OriginX);
        cmd.Parameters.AddWithValue("$oy", stroke.OriginY);
        cmd.Parameters.Add("$blob", SqliteType.Blob).Value = blob;
        cmd.Parameters.AddWithValue("$z", stroke.ZOrder);
        cmd.Parameters.AddWithValue("$del", stroke.IsDeleted ? 1 : 0);
        cmd.Parameters.AddWithValue("$ts", stroke.UpdatedAtUtcMs);
        cmd.ExecuteNonQuery();
    }

    public void SetStrokeDeleted(Guid strokeId, bool isDeleted)
    {
        using var cmd = CreateCommand("""
            UPDATE strokes SET is_deleted = $del, updated_at_ms = $ts WHERE id = $id;
            """);
        cmd.Parameters.AddWithValue("$del", isDeleted ? 1 : 0);
        cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$id", strokeId.ToString("D"));
        cmd.ExecuteNonQuery();
    }

    public List<Stroke> LoadStrokes(Guid documentId, int? pageIndex = null, bool includeDeleted = false)
    {
        var sql = """
            SELECT id, page_index, tool, color_argb, base_width, tip_sharpness,
                   origin_x, origin_y, points_blob, z_order, is_deleted
            FROM strokes
            WHERE document_id = $docId
            """;
        if (pageIndex.HasValue) sql += " AND page_index = $page";
        if (!includeDeleted) sql += " AND is_deleted = 0";
        sql += " ORDER BY z_order ASC;";

        using var cmd = CreateCommand(sql);
        cmd.Parameters.AddWithValue("$docId", documentId.ToString("D"));
        if (pageIndex.HasValue) cmd.Parameters.AddWithValue("$page", pageIndex.Value);

        var list = new List<Stroke>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var id = Guid.Parse(reader.GetString(0));
            int pIdx = reader.GetInt32(1);
            var tool = (StrokeTool)reader.GetInt32(2);
            uint color = unchecked((uint)reader.GetInt64(3));
            float width = (float)reader.GetDouble(4);
            float sharp = (float)reader.GetDouble(5);
            double ox = reader.GetDouble(6);
            double oy = reader.GetDouble(7);
            byte[] blob = (byte[])reader[8];
            long z = reader.GetInt64(9);
            bool deleted = reader.GetInt32(10) != 0;

            var pts = Stroke.DeserializePoints(blob);
            list.Add(new Stroke(id, pIdx, tool, color, width, sharp, ox, oy, pts, z, deleted));
        }

        return list;
    }

    public void IndexSearchText(Guid documentId, int? pageIndex, string title, string body)
    {
        using var del = CreateCommand("""
            DELETE FROM search_fts
            WHERE document_id = $docId AND (page_index IS $page OR (page_index = $page));
            """);
        del.Parameters.AddWithValue("$docId", documentId.ToString("D"));
        del.Parameters.AddWithValue("$page", (object?)pageIndex ?? DBNull.Value);
        del.ExecuteNonQuery();

        using var ins = CreateCommand("""
            INSERT INTO search_fts (document_id, page_index, title, body)
            VALUES ($docId, $page, $title, $body);
            """);
        ins.Parameters.AddWithValue("$docId", documentId.ToString("D"));
        ins.Parameters.AddWithValue("$page", (object?)pageIndex ?? DBNull.Value);
        ins.Parameters.AddWithValue("$title", title);
        ins.Parameters.AddWithValue("$body", body);
        ins.ExecuteNonQuery();
    }

    public List<SearchHit> Search(string ftsQuery, int limit = 50)
    {
        using var cmd = CreateCommand("""
            SELECT document_id, title, page_index, snippet(search_fts, 3, '[', ']', '...', 12)
            FROM search_fts
            WHERE search_fts MATCH $q
            ORDER BY rank
            LIMIT $lim;
            """);
        cmd.Parameters.AddWithValue("$q", ftsQuery);
        cmd.Parameters.AddWithValue("$lim", limit);

        var hits = new List<SearchHit>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var docId = Guid.Parse(reader.GetString(0));
            var title = reader.GetString(1);
            int? pageIdx = reader.IsDBNull(2) ? null : Convert.ToInt32(reader.GetValue(2));
            var snippet = reader.IsDBNull(3) ? string.Empty : reader.GetString(3);
            hits.Add(new SearchHit(docId, title, pageIdx, snippet));
        }
        return hits;
    }

    public void CheckpointWal()
    {
        ExecuteNonQuery("PRAGMA wal_checkpoint(TRUNCATE);");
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
        _activeTx?.Dispose();
        _conn.Dispose();
    }
}
