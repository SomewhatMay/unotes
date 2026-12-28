using Microsoft.Data.Sqlite;
using UNotes.Core.Geometry;
using UNotes.Core.Model;
using UNotes.Core.Storage;
using Xunit;

namespace UNotes.Core.Tests;

public sealed class LibraryAndMultiPageTests
{
    [Fact]
    public void Library_NestedFolders_Notebooks_QuickNote_Favorites_Trash_Fts5_AndRestartPersistence()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"unotes-lib-{Guid.NewGuid():N}.db");
        try
        {
            Guid rootFolderId;
            Guid childFolderId;
            Guid notebookId;
            Guid quickNoteId;
            Guid trashedNotebookId;

            using (var store = new SqliteStore(dbPath, synchronousFull: true))
            {
                var rootFolder = store.CreateFolder("University");
                rootFolderId = rootFolder.Id;
                var childFolder = store.CreateFolder("SYDE 161", rootFolder.Id);
                childFolderId = childFolder.Id;

                var breadcrumb = store.GetFolderBreadcrumb(childFolderId);
                Assert.Equal(2, breadcrumb.Count);
                Assert.Equal("University", breadcrumb[0].Name);
                Assert.Equal("SYDE 161", breadcrumb[1].Name);

                var nbModel = new NotebookModel
                {
                    Title = "Design Engineering Notes",
                    FolderId = childFolderId,
                    CoverColorArgb = 0xFF7C3AED,
                    CoverStyle = NotebookCoverStyle.Academic,
                    PaperTemplate = PaperTemplate.Cornell,
                    PaperColor = PaperColor.Cream,
                    PageSize = PageSize.Letter,
                    IsLandscape = true,
                    CanvasMode = CanvasMode.FixedPages,
                    ScrollDirection = ScrollDirection.Horizontal
                };
                var nbDoc = store.CreateNotebook(nbModel, initialPageCount: 2);
                notebookId = nbDoc.Id;
                store.SetNotebookFavorite(notebookId, true);
                store.IndexSearchText(notebookId, 0, nbModel.Title, "Iterative prototyping and user discovery");

                var quick = store.CreateQuickNote(folderId: null);
                quickNoteId = quick.Id;

                var trashTarget = store.CreateNotebook(new NotebookModel { Title = "Old Scratchpad" });
                trashedNotebookId = trashTarget.Id;
                store.SoftDeleteNotebook(trashedNotebookId);

                Assert.Single(store.ListNotebooks(trashOnly: true));
                Assert.Empty(store.Search("Scratchpad")); // soft-deleted excluded from search
                Assert.Single(store.ListNotebooks(favoritesOnly: true));
                Assert.Single(store.ListNotebooks(folderId: childFolderId));
                Assert.Single(store.ListNotebooks(folderId: null)); // QuickNote at root
            }

            // Reopen from disk to verify full restart persistence
            using (var reopened = new SqliteStore(dbPath, synchronousFull: true))
            {
                Assert.Single(reopened.ListFolders(parentFolderId: null));
                Assert.Single(reopened.ListFolders(parentFolderId: rootFolderId));

                var loaded = reopened.LoadDocument(notebookId);
                Assert.NotNull(loaded);
                Assert.Equal("Design Engineering Notes", loaded!.Title);
                Assert.Equal(PaperTemplate.Cornell, loaded.PaperTemplate);
                Assert.Equal(PaperColor.Cream, loaded.PaperColor);
                Assert.Equal(PageSize.Letter, loaded.PageSize);
                Assert.True(loaded.IsLandscape);
                Assert.Equal(ScrollDirection.Horizontal, loaded.ScrollDirection);
                Assert.True(loaded.IsFavorite);
                Assert.Equal(2, loaded.Pages.Count);

                Assert.NotNull(reopened.LoadDocument(quickNoteId));

                // full-text search matches title and PDF/page text
                var hits = reopened.Search("prototyping");
                Assert.Single(hits);
                Assert.Equal(notebookId, hits[0].DocumentId);

                // Restore from Trash, then soft-delete again and EmptyTrash
                reopened.RestoreNotebook(trashedNotebookId);
                Assert.Empty(reopened.ListNotebooks(trashOnly: true));
                Assert.NotEmpty(reopened.Search("Scratchpad"));

                reopened.SoftDeleteNotebook(trashedNotebookId);
                reopened.EmptyTrash();
                Assert.Null(reopened.LoadDocument(trashedNotebookId));
            }
        }
        finally
        {
            TryDelete(dbPath);
            TryDelete(dbPath + "-wal");
            TryDelete(dbPath + "-shm");
        }
    }

    [Fact]
    public void MultiPage_AddDuplicateRotateReorderBookmarkDelete_WithUndoRedo()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"unotes-pages-{Guid.NewGuid():N}.db");
        try
        {
            using var store = new SqliteStore(dbPath, synchronousFull: true);
            var doc = store.CreateNotebook(new NotebookModel
            {
                Title = "Calculus Multi-Page",
                PaperTemplate = PaperTemplate.Dotted,
                PaperColor = PaperColor.Dark
            }, initialPageCount: 2);

            var undo = new UndoRedoManager();
            var p0 = doc.Pages[0];
            var p1 = doc.Pages[1];

            // Add a stroke to page 0
            var s0 = MakeStroke(p0.PageIndex, 20, 40, z: 1);
            var addStroke = new AddStrokeOperation(s0, p0.PageId);
            addStroke.Apply(store, doc.Id);
            undo.Record(addStroke);

            // Add a 3rd page at index 1 via undoable op
            var newPage = new PageModel
            {
                PageId = Guid.NewGuid(),
                NotebookId = doc.Id,
                PageIndex = 1,
                Width = p0.Width,
                Height = p0.Height,
                Template = PaperTemplate.Dotted,
                PaperColor = PaperColor.Dark
            };
            var addPageOp = new AddPageOperation(newPage);
            addPageOp.Apply(store, doc.Id);
            undo.Record(addPageOp);
            Assert.Equal(3, store.LoadPages(doc.Id).Count);

            // Undo & Redo AddPage
            Assert.True(undo.Undo(store, doc.Id));
            Assert.Equal(2, store.LoadPages(doc.Id).Count);
            Assert.True(undo.Redo(store, doc.Id));
            Assert.Equal(3, store.LoadPages(doc.Id).Count);

            // Duplicate page 0 (copies its stroke too!)
            var dup = store.DuplicatePage(doc.Id, p0.PageId);
            Assert.Equal(4, store.LoadPages(doc.Id).Count);
            Assert.Single(store.LoadStrokes(doc.Id, pageIndex: dup.PageIndex));

            // Rotate duplicated page 90° and verify undo/redo
            var rotOp = new RotatePageOperation(dup.PageId, 90);
            rotOp.Apply(store, doc.Id);
            undo.Record(rotOp);
            Assert.Equal(90, store.LoadPages(doc.Id).Single(p => p.PageId == dup.PageId).RotationDegrees);
            Assert.True(undo.Undo(store, doc.Id));
            Assert.Equal(0, store.LoadPages(doc.Id).Single(p => p.PageId == dup.PageId).RotationDegrees);
            Assert.True(undo.Redo(store, doc.Id));
            Assert.Equal(90, store.LoadPages(doc.Id).Single(p => p.PageId == dup.PageId).RotationDegrees);

            // Bookmark page
            store.SetPageBookmarked(p1.PageId, true);
            Assert.True(store.LoadPages(doc.Id).Single(p => p.PageId == p1.PageId).IsBookmarked);

            // Reorder page and verify undo
            var pagesBeforeReorder = store.LoadPages(doc.Id);
            int p1OldIdx = pagesBeforeReorder.Single(p => p.PageId == p1.PageId).PageIndex;
            var reorderOp = new ReorderPageOperation(p1.PageId, p1OldIdx, 0);
            reorderOp.Apply(store, doc.Id);
            undo.Record(reorderOp);
            Assert.Equal(p1.PageId, store.LoadPages(doc.Id)[0].PageId);

            // Delete page and undo restore
            var delOp = new DeletePageOperation(newPage.PageId, store.LoadPages(doc.Id).Single(p => p.PageId == newPage.PageId).PageIndex);
            delOp.Apply(store, doc.Id);
            undo.Record(delOp);
            Assert.Equal(3, store.LoadPages(doc.Id).Count);
            Assert.True(undo.Undo(store, doc.Id));
            Assert.Equal(4, store.LoadPages(doc.Id).Count);
        }
        finally
        {
            TryDelete(dbPath);
            TryDelete(dbPath + "-wal");
            TryDelete(dbPath + "-shm");
        }
    }

    [Fact]
    public void SoftDeletePage_ExcludesDeletedPageStrokes_TranslatesSurvivingStrokes_AndEmptyTrashPurges()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"unotes-delpage-{Guid.NewGuid():N}.db");
        try
        {
            using var store = new SqliteStore(dbPath, synchronousFull: true);
            var doc = store.CreateNotebook(new NotebookModel
            {
                Title = "Stroke Sync Notebook",
                CanvasMode = CanvasMode.FixedPages,
                ScrollDirection = ScrollDirection.Vertical
            }, initialPageCount: 2);

            var layout = new PageLayoutEngine();
            layout.UpdateLayout(doc.Pages, ScrollDirection.Vertical);
            var p0Rect = layout.GetPageRect(0);
            var p1Rect = layout.GetPageRect(1);

            var strokeOnP0 = MakeStroke(0, p0Rect.MinX + 50, p0Rect.MinY + 60, z: 1);
            var strokeOnP1 = MakeStroke(1, p1Rect.MinX + 80, p1Rect.MinY + 90, z: 2);
            store.UpsertStroke(doc.Id, strokeOnP0, doc.Pages[0].PageId);
            store.UpsertStroke(doc.Id, strokeOnP1, doc.Pages[1].PageId);

            // Duplicate Page 0: cloned stroke must be translated to the new Page 1 rect
            var dupPage = store.DuplicatePage(doc.Id, doc.Pages[0].PageId);
            var pagesAfterDup = store.LoadPages(doc.Id);
            layout.UpdateLayout(pagesAfterDup, ScrollDirection.Vertical);
            var dupRect = layout.GetPageRect(dupPage.PageIndex);
            var dupStroke = Assert.Single(store.LoadStrokes(doc.Id, pageIndex: dupPage.PageIndex));
            Assert.Equal(dupRect.MinX + 50, dupStroke.OriginX, precision: 3);
            Assert.Equal(dupRect.MinY + 60, dupStroke.OriginY, precision: 3);

            // Toggle Vertical -> Horizontal: surviving strokes must translate to Horizontal rects
            store.SetNotebookScrollDirection(doc.Id, ScrollDirection.Horizontal);
            layout.UpdateLayout(pagesAfterDup, ScrollDirection.Horizontal);
            var p2HorizRect = layout.GetPageRect(2);
            var p2StrokeHoriz = Assert.Single(store.LoadStrokes(doc.Id, pageIndex: 2));
            Assert.Equal(p2HorizRect.MinX + 80, p2StrokeHoriz.OriginX, precision: 3);
            Assert.Equal(p2HorizRect.MinY + 90, p2StrokeHoriz.OriginY, precision: 3);

            // Toggle back to Vertical and SoftDelete Page 0
            store.SetNotebookScrollDirection(doc.Id, ScrollDirection.Vertical);
            store.SoftDeletePage(doc.Id, doc.Pages[0].PageId);

            // Deleted Page 0's stroke must NOT resurrect in LoadStrokes or LoadDocument
            var activeStrokes = store.LoadStrokes(doc.Id, includeDeleted: false);
            Assert.DoesNotContain(activeStrokes, s => s.Id == strokeOnP0.Id);
            Assert.Equal(2, activeStrokes.Count);

            var reloadedDoc = store.LoadDocument(doc.Id);
            Assert.NotNull(reloadedDoc);
            Assert.Equal(2, reloadedDoc!.Pages.Count);
            Assert.DoesNotContain(reloadedDoc.Pages.SelectMany(p => p.Strokes), s => s.Id == strokeOnP0.Id);

            // Former Page 1 (dupPage) is now at index 0 (Y=0); its stroke shifted to Page 0's rect
            var newP0Stroke = Assert.Single(reloadedDoc.Pages[0].Strokes);
            Assert.Equal(50.0, newP0Stroke.OriginX, precision: 3);
            Assert.Equal(60.0, newP0Stroke.OriginY, precision: 3);

            // EmptyTrash must permanently purge the trashed page's strokes from the database
            store.EmptyTrash();
            var allStrokesIncludingDeleted = store.LoadStrokes(doc.Id, includeDeleted: true);
            Assert.DoesNotContain(allStrokesIncludingDeleted, s => s.Id == strokeOnP0.Id);
        }
        finally
        {
            TryDelete(dbPath);
            TryDelete(dbPath + "-wal");
            TryDelete(dbPath + "-shm");
        }
    }

    [Fact]
    public void Phase1Migration_MaterializesPagesAndBackfillsStrokePageIds()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"unotes-p1mig-{Guid.NewGuid():N}.db");
        try
        {
            Guid legacyDocId = Guid.NewGuid();
            Guid legacyStrokeId = Guid.NewGuid();
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            // Create a genuine Phase 1 schema DB (documents + strokes without page_id, no pages table)
            using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE documents (
                        id TEXT PRIMARY KEY,
                        title TEXT NOT NULL,
                        canvas_mode INTEGER NOT NULL,
                        pdf_path TEXT NULL,
                        updated_at_ms INTEGER NOT NULL
                    );
                    CREATE TABLE strokes (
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
                        updated_at_ms INTEGER NOT NULL
                    );
                    """;
                cmd.ExecuteNonQuery();

                using var insDoc = conn.CreateCommand();
                insDoc.CommandText = "INSERT INTO documents (id, title, canvas_mode, pdf_path, updated_at_ms) VALUES ($id, 'Legacy Phase 1 Note', 0, NULL, $ts);";
                insDoc.Parameters.AddWithValue("$id", legacyDocId.ToString("D"));
                insDoc.Parameters.AddWithValue("$ts", now);
                insDoc.ExecuteNonQuery();

                var legacyStroke = MakeStroke(0, 40, 50, z: 1);
                var blob = Stroke.SerializePoints(legacyStroke.Points);
                using var insStroke = conn.CreateCommand();
                insStroke.CommandText = """
                    INSERT INTO strokes (id, document_id, page_index, tool, color_argb, base_width, tip_sharpness,
                                         origin_x, origin_y, points_blob, z_order, is_deleted, updated_at_ms)
                    VALUES ($id, $docId, 0, 0, 4279900718, 3.0, 0.55, 40.0, 50.0, $blob, 1, 0, $ts);
                    """;
                insStroke.Parameters.AddWithValue("$id", legacyStrokeId.ToString("D"));
                insStroke.Parameters.AddWithValue("$docId", legacyDocId.ToString("D"));
                insStroke.Parameters.Add("$blob", SqliteType.Blob).Value = blob;
                insStroke.Parameters.AddWithValue("$ts", now);
                insStroke.ExecuteNonQuery();
            }

            // Open with Phase 2A SqliteStore — triggers automatic migration
            using var store = new SqliteStore(dbPath, synchronousFull: true);
            var pages = store.LoadPages(legacyDocId);
            Assert.Single(pages);
            Assert.Equal(0, pages[0].PageIndex);

            // Multi-page operations must succeed seamlessly on migrated Phase 1 DB
            var dup = store.DuplicatePage(legacyDocId, pages[0].PageId);
            Assert.Equal(2, store.LoadPages(legacyDocId).Count);
            Assert.Single(store.LoadStrokes(legacyDocId, pageIndex: dup.PageIndex));

            int rot = store.RotatePage(legacyDocId, pages[0].PageId, 90);
            Assert.Equal(90, rot);

            store.SetPageBookmarked(pages[0].PageId, true);
            Assert.True(store.LoadPages(legacyDocId).Single(p => p.PageId == pages[0].PageId).IsBookmarked);

            var added = store.AddPage(legacyDocId, 2);
            Assert.Equal(3, store.LoadPages(legacyDocId).Count);
            Assert.Equal(2, added.PageIndex);
        }
        finally
        {
            TryDelete(dbPath);
            TryDelete(dbPath + "-wal");
            TryDelete(dbPath + "-shm");
        }
    }

    [Fact]
    public void SoftDeleteFolder_RecursivelyHidesNestedSubfoldersAndNotebooks_AndRestoreRecovers()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"unotes-recfolder-{Guid.NewGuid():N}.db");
        try
        {
            using var store = new SqliteStore(dbPath, synchronousFull: true);
            var parent = store.CreateFolder("Year 1");
            var child = store.CreateFolder("Fall Term", parent.Id);
            var grandChild = store.CreateFolder("Physics 101", child.Id);

            var nbInParent = store.CreateNotebook(new NotebookModel { Title = "Parent Overview", FolderId = parent.Id });
            var nbInGrandChild = store.CreateNotebook(new NotebookModel { Title = "Quantum Mechanics Notes", FolderId = grandChild.Id });
            store.SetNotebookFavorite(nbInGrandChild.Id, true);

            Assert.Single(store.ListNotebooks(favoritesOnly: true));
            Assert.Single(store.Search("Quantum"));

            var trashedNotebookIds = store.SoftDeleteFolder(parent.Id);
            Assert.Contains(nbInParent.Id, trashedNotebookIds);
            Assert.Contains(nbInGrandChild.Id, trashedNotebookIds);

            // Nested subfolders and notebooks are hidden from Documents, Favorites, and Search
            Assert.Empty(store.ListFolders(parentFolderId: null));
            Assert.Empty(store.ListFolders(parentFolderId: parent.Id));
            Assert.Empty(store.ListFolders(parentFolderId: child.Id));
            Assert.Empty(store.ListNotebooks(favoritesOnly: true));
            Assert.Empty(store.Search("Quantum"));
            Assert.Empty(store.Search("Overview"));

            // RestoreFolder restores the entire subtree and notebooks
            store.RestoreFolder(parent.Id);
            Assert.Single(store.ListFolders(parentFolderId: null));
            Assert.Single(store.ListFolders(parentFolderId: parent.Id));
            Assert.Single(store.ListFolders(parentFolderId: child.Id));
            Assert.Single(store.ListNotebooks(favoritesOnly: true));
            Assert.Single(store.Search("Quantum"));
        }
        finally
        {
            TryDelete(dbPath);
            TryDelete(dbPath + "-wal");
            TryDelete(dbPath + "-shm");
        }
    }

    private static Stroke MakeStroke(int pageIdx, double ox, double oy, long z)
    {
        var pts = new StrokePoint[8];
        for (int i = 0; i < pts.Length; i++)
        {
            pts[i] = new StrokePoint(i * 5f, i * 2f, 0.7f, 0.1f, 0.1f, i * 4166L);
        }
        return new Stroke(Guid.NewGuid(), pageIdx, StrokeTool.BrushPen, 0xFF1A1A2E, 3.0f, 0.55f, ox, oy, pts, z);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
