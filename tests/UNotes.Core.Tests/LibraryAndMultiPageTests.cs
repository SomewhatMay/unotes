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

                // FTS5 search matches title and PDF/page text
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
