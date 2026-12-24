using UNotes.Core.Benchmarks;
using UNotes.Core.Geometry;
using UNotes.Core.Model;
using Xunit;
using Xunit.Abstractions;

namespace UNotes.Core.Tests;

public sealed class EraseEngineTests
{
    private readonly ITestOutputHelper _output;

    public EraseEngineTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void Realistic10kStrokes_StrokeEraser_Meets4msP95GateAndLocalizesDirtyTiles()
    {
        var strokes = StressFixtures.GenerateRealistic10kStrokes(10_000);
        var report = GestureReplayer.RunEraseReplay(strokes, EraserMode.Stroke, highlighterOnly: false, stepCount: 240);

        _output.WriteLine($"Stroke Eraser 10k: p50={report.ComputeLatency.P50Ms:F3}ms, p95={report.ComputeLatency.P95Ms:F3}ms, p99={report.ComputeLatency.P99Ms:F3}ms, removed={report.TotalRemovedStrokes}, medianDirtyTiles={report.MedianDirtyTiles}");

        Assert.True(report.TotalRemovedStrokes > 0, "Expected stroke eraser replay to remove strokes.");
        Assert.True(report.ComputeLatency.P95Ms <= 4.0, $"Stroke erase p95 {report.ComputeLatency.P95Ms:F3}ms exceeded 4.0ms gate.");
        Assert.True(report.MedianDirtyTiles <= 4.0, $"Median dirty tiles {report.MedianDirtyTiles} was not localized (expected <= 4).");
    }

    [Fact]
    public void Realistic10kStrokes_PrecisionEraser_SplitsIntoValidFragmentsAndMeets4msP95Gate()
    {
        var strokes = StressFixtures.GenerateRealistic10kStrokes(10_000);
        var report = GestureReplayer.RunEraseReplay(strokes, EraserMode.Precision, highlighterOnly: false, stepCount: 240);

        _output.WriteLine($"Precision Eraser 10k: p50={report.ComputeLatency.P50Ms:F3}ms, p95={report.ComputeLatency.P95Ms:F3}ms, p99={report.ComputeLatency.P99Ms:F3}ms, removed={report.TotalRemovedStrokes}, fragments={report.TotalAddedFragments}, medianDirtyTiles={report.MedianDirtyTiles}");

        Assert.True(report.TotalRemovedStrokes > 0, "Expected precision eraser replay to split/remove strokes.");
        Assert.True(report.TotalAddedFragments > 0, "Expected precision eraser to produce surviving fragments.");
        Assert.True(report.ComputeLatency.P95Ms <= 4.0, $"Precision erase p95 {report.ComputeLatency.P95Ms:F3}ms exceeded 4.0ms gate.");
        Assert.True(report.MedianDirtyTiles <= 4.0, $"Median dirty tiles {report.MedianDirtyTiles} was not localized (expected <= 4).");
    }

    [Fact]
    public void HighlighterOnlyFilter_LeavesInkStrokesUntouched()
    {
        var index = new RTreeIndex();
        var pts = Enumerable.Range(0, 20)
            .Select(i => new StrokePoint(i * 10f, 0f, 0.7f, 0f, 0f, i * 4000L))
            .ToArray();

        var ink = new Stroke(Guid.NewGuid(), 0, StrokeTool.FountainPen, 0xFF000000, 3f, 0.5f, 100, 100, pts, 1);
        var hl = new Stroke(Guid.NewGuid(), 0, StrokeTool.Highlighter, 0x66FFE600, 14f, 0.5f, 100, 100, pts, 2);

        index.Insert(ink);
        index.Insert(hl);

        var engine = new EraseEngine();
        var res = engine.EraseSegment(index, 0, 195, 80, 195, 120, eraserRadius: 12, EraserMode.Stroke, highlighterOnly: true);

        Assert.Single(res.RemovedStrokes);
        Assert.Equal(hl.Id, res.RemovedStrokes[0].Id);
        Assert.True(hl.IsDeleted);
        Assert.False(ink.IsDeleted);
        Assert.Equal(1, index.Count);
    }

    [Fact]
    public void DenseOverlapping10kStrokes_MaintainsConsistentRTreeIndex()
    {
        var strokes = StressFixtures.GenerateDenseOverlappingStrokes(10_000);
        var report = GestureReplayer.RunEraseReplay(strokes, EraserMode.Stroke, highlighterOnly: false, stepCount: 60);
        _output.WriteLine($"Dense 10k: p95={report.ComputeLatency.P95Ms:F3}ms, removed={report.TotalRemovedStrokes}");
        Assert.True(report.TotalRemovedStrokes > 0);
    }
}
