using System.Collections.Concurrent;
using System.Numerics;
using UNotes.Core.Model;
using UNotes.Core.Storage;
using Windows.Foundation;
using Windows.UI.Input.Inking;
using Windows.UI.Input.Inking.Analysis;

namespace UNotes.App.Services;

/// <summary>
/// Offline local handwriting OCR indexer using the system ink analyzer.
/// Debounced (~1.5s after stroke commits) on a low-priority background queue so it NEVER
/// contends with RenderThread or active writing/erasing. Degrades silently if the OS/sandbox
/// lacks a handwriting recognizer.
/// </summary>
public sealed class HandwritingOcrService : IDisposable
{
    private readonly SqliteStore _store;
    private readonly ConcurrentDictionary<(Guid NotebookId, Guid PageId), CancellationTokenSource> _pending = new();
    private readonly TimeSpan _debounceDelay;
    private volatile bool _disposed;

    public HandwritingOcrService(SqliteStore store, TimeSpan? debounceDelay = null)
    {
        _store = store;
        _debounceDelay = debounceDelay ?? TimeSpan.FromMilliseconds(1500);
    }

    public void SchedulePageRecognition(Guid notebookId, Guid pageId, int pageIndex)
    {
        if (_disposed || notebookId == Guid.Empty || pageId == Guid.Empty) return;

        var key = (notebookId, pageId);
        var cts = new CancellationTokenSource();
        if (_pending.TryGetValue(key, out var previous))
        {
            try { previous.Cancel(); } catch { }
            try { previous.Dispose(); } catch { }
        }
        _pending[key] = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_debounceDelay, cts.Token).ConfigureAwait(false);
                if (cts.IsCancellationRequested || _disposed) return;

                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                await RecognizeAndIndexPageAsync(notebookId, pageId, pageIndex, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Debounced by newer stroke activity
            }
            catch
            {
                // Silently degrade on systems/sandboxes without handwriting recognition packages
            }
            finally
            {
                _pending.TryRemove(new KeyValuePair<(Guid, Guid), CancellationTokenSource>(key, cts));
                try { cts.Dispose(); } catch { }
            }
        });
    }

    private async Task RecognizeAndIndexPageAsync(Guid notebookId, Guid pageId, int pageIndex, CancellationToken ct)
    {
        var strokes = _store.LoadStrokes(notebookId, pageIndex: pageIndex, includeDeleted: false);
        if (ct.IsCancellationRequested || _disposed) return;

        // Filter out highlighters (recognize pen/pencil strokes only)
        var penStrokes = new List<Stroke>(strokes.Count);
        for (int i = 0; i < strokes.Count; i++)
        {
            var s = strokes[i];
            if (!s.IsDeleted && s.Tool != StrokeTool.Highlighter && s.Points.Length >= 2)
            {
                penStrokes.Add(s);
            }
        }

        if (penStrokes.Count == 0)
        {
            _store.UpsertHandwritingIndex(notebookId, pageId, string.Empty);
            return;
        }

        string recognized = await RunSystemInkAnalyzerAsync(penStrokes, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested || _disposed) return;

        _store.UpsertHandwritingIndex(notebookId, pageId, recognized);
    }

    private static async Task<string> RunSystemInkAnalyzerAsync(IReadOnlyList<Stroke> strokes, CancellationToken ct)
    {
        try
        {
            var builder = new InkStrokeBuilder();
            var systemStrokes = new List<InkStroke>(strokes.Count);

            for (int i = 0; i < strokes.Count; i++)
            {
                if (ct.IsCancellationRequested) return string.Empty;
                var s = strokes[i];
                var pts = s.Points;
                if (pts.Length < 2) continue;

                var inkPoints = new List<InkPoint>(pts.Length);
                for (int p = 0; p < pts.Length; p++)
                {
                    double wx = s.OriginX + pts[p].X;
                    double wy = s.OriginY + pts[p].Y;
                    float pressure = Math.Clamp(pts[p].Pressure, 0.05f, 1.0f);
                    inkPoints.Add(new InkPoint(new Point(wx, wy), pressure));
                }

                var inkStroke = builder.CreateStrokeFromInkPoints(inkPoints, Matrix3x2.Identity);
                systemStrokes.Add(inkStroke);
            }

            if (systemStrokes.Count == 0) return string.Empty;

            var analyzer = new InkAnalyzer();
            analyzer.AddDataForStrokes(systemStrokes);
            var result = await analyzer.AnalyzeAsync().AsTask(ct).ConfigureAwait(false);
            if (result.Status != InkAnalysisStatus.Updated)
            {
                return string.Empty;
            }

            return analyzer.AnalysisRoot?.RecognizedText ?? string.Empty;
        }
        catch
        {
            // Defensively swallow COMException / recognizer-unavailable errors
            return string.Empty;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var kv in _pending)
        {
            try { kv.Value.Cancel(); } catch { }
            try { kv.Value.Dispose(); } catch { }
        }
        _pending.Clear();
    }
}
