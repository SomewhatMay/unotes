using UNotes.Core.Model;
using UNotes.Core.Storage;
using Xunit;

namespace UNotes.Core.Tests;

public sealed class SqliteStoreTests
{
    [Fact]
    public void WalIncrementalPersistence_UndoRedo_CrashRecovery_AndFts5Search()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"unotes-test-{Guid.NewGuid():N}.db");
        try
        {
            var doc = DocumentModel.CreateDefault("Linear Algebra Lecture 7", CanvasMode.FixedPages);
            var s1 = MakeStroke(10, 20, z: 1);
            var s2 = MakeStroke(50, 80, z: 2);
            var s3 = MakeStroke(120, 140, z: 3);

            var undoMgr = new UndoRedoManager();

            using (var store = new SqliteStore(dbPath, synchronousFull: true))
            {
                Assert.Equal("wal", store.GetJournalMode(), ignoreCase: true);

                store.UpsertDocument(doc);
                store.IndexSearchText(doc.Id, 0, doc.Title, "Eigenvalues and eigenvectors of symmetric matrices.");

                var op1 = new AddStrokeOperation(s1);
                op1.Apply(store, doc.Id);
                undoMgr.Record(op1);

                var op2 = new AddStrokeOperation(s2);
                op2.Apply(store, doc.Id);
                undoMgr.Record(op2);

                var op3 = new AddStrokeOperation(s3);
                op3.Apply(store, doc.Id);
                undoMgr.Record(op3);

                // Undo s3, then redo s3, then undo s3 again -> s1 & s2 survive
                Assert.True(undoMgr.Undo(store, doc.Id));
                Assert.Equal(2, store.LoadStrokes(doc.Id).Count);

                Assert.True(undoMgr.Redo(store, doc.Id));
                Assert.Equal(3, store.LoadStrokes(doc.Id).Count);

                Assert.True(undoMgr.Undo(store, doc.Id));
                Assert.Equal(2, store.LoadStrokes(doc.Id).Count);

                // Simulate abrupt close without calling CheckpointWal()
            }

            // Reopen fresh connection from disk (crash recovery via WAL)
            using (var reopened = new SqliteStore(dbPath, synchronousFull: true))
            {
                var loadedDoc = reopened.LoadDocument(doc.Id);
                Assert.NotNull(loadedDoc);
                Assert.Equal(doc.Title, loadedDoc!.Title);

                var strokes = reopened.LoadStrokes(doc.Id);
                Assert.Equal(2, strokes.Count);
                Assert.Equal(s1.Id, strokes[0].Id);
                Assert.Equal(s2.Id, strokes[1].Id);
                Assert.Equal(s1.Points.Length, strokes[0].Points.Length);
                Assert.Equal(s1.OriginX, strokes[0].OriginX, 5);

                var hits = reopened.Search("eigenvectors");
                Assert.Single(hits);
                Assert.Equal(doc.Id, hits[0].DocumentId);
                Assert.Equal(0, hits[0].PageIndex);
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
    public void LightweightMetadataQueries_BoundedUndo_AndHandwritingIndexDoesNotBumpLibraryVersion()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"unotes_opt_{Guid.NewGuid():N}.db");
        try
        {
            using var store = new SqliteStore(dbPath, synchronousFull: false);
            var doc = new DocumentModel
            {
                Title = "Compute Opt Test",
                PaperTemplate = PaperTemplate.Cornell
            };
            store.UpsertDocument(doc);
            var p0 = store.AddPage(doc.Id, 0);
            store.AddPage(doc.Id, 1);

            Assert.Equal(PaperTemplate.Cornell, store.GetNotebookPaperTemplate(doc.Id));
            Assert.Null(store.GetNotebookPaperTemplate(Guid.NewGuid()));
            Assert.Equal(2, store.GetPageCount(doc.Id));

            long verBefore = store.LibraryVersion;
            store.UpsertHandwritingIndex(doc.Id, p0.PageId, "quantum mechanics");
            Assert.Equal(verBefore, store.LibraryVersion);

            var undo = new UndoRedoManager(maxHistory: 3);
            var strokes = Enumerable.Range(0, 5).Select(i => MakeStroke(i * 10, 0, i + 1)).ToList();
            foreach (var s in strokes)
            {
                store.UpsertStroke(doc.Id, s, p0.PageId);
                undo.Record(new AddStrokeOperation(s, p0.PageId));
            }
            Assert.Equal(3, undo.UndoCount);
            Assert.True(undo.Undo(store, doc.Id));
            Assert.True(undo.Undo(store, doc.Id));
            Assert.True(undo.Undo(store, doc.Id));
            Assert.False(undo.Undo(store, doc.Id));
            Assert.Equal(2, store.LoadStrokes(doc.Id, includeDeleted: false).Count);
        }
        finally
        {
            TryDelete(dbPath);
            TryDelete(dbPath + "-wal");
            TryDelete(dbPath + "-shm");
        }
    }

    private static Stroke MakeStroke(double ox, double oy, long z)
    {
        var pts = new StrokePoint[12];
        for (int i = 0; i < pts.Length; i++)
        {
            pts[i] = new StrokePoint(i * 4.5f, MathF.Sin(i) * 3f, 0.6f, 0.1f, -0.1f, i * 4166L);
        }
        return new Stroke(Guid.NewGuid(), 0, StrokeTool.FountainPen, 0xFF1A1A2E, 2.5f, 0.55f, ox, oy, pts, z);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
