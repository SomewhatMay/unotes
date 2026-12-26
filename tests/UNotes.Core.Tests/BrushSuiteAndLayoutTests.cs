using System.Numerics;
using UNotes.Core.Geometry;
using UNotes.Core.Model;
using Xunit;

namespace UNotes.Core.Tests;

public sealed class BrushSuiteAndLayoutTests
{
    [Fact]
    public void StrokeTessellator_BrushPen_And_Pencil_RespondToPressureAndTilt()
    {
        // BrushPen has wider dynamic range than BallPen and reacts to tilt
        float brushLight = StrokeTessellator.ComputeHalfWidth(StrokeTool.BrushPen, 4f, 0.5f, 0.1f, 0f, 0f);
        float brushHeavy = StrokeTessellator.ComputeHalfWidth(StrokeTool.BrushPen, 4f, 0.5f, 0.95f, 0f, 0f);
        float brushTilted = StrokeTessellator.ComputeHalfWidth(StrokeTool.BrushPen, 4f, 0.5f, 0.5f, 0.7f, 0.5f);
        float brushUpright = StrokeTessellator.ComputeHalfWidth(StrokeTool.BrushPen, 4f, 0.5f, 0.5f, 0f, 0f);

        Assert.True(brushHeavy > brushLight * 3.0f);
        Assert.True(brushTilted > brushUpright);

        // Pencil responds to pressure & tilt and produces softer alpha at light pressure
        float pencilLightW = StrokeTessellator.ComputeHalfWidth(StrokeTool.Pencil, 3f, 0.5f, 0.15f, 0f, 0f);
        float pencilHeavyW = StrokeTessellator.ComputeHalfWidth(StrokeTool.Pencil, 3f, 0.5f, 0.9f, 0.6f, 0.2f);
        Assert.True(pencilHeavyW > pencilLightW);

        var lightPts = new[] { new StrokePoint(0, 0, 0.15f, 0, 0, 0), new StrokePoint(20, 0, 0.15f, 0, 0, 1000) };
        var heavyPts = new[] { new StrokePoint(0, 0, 0.95f, 0, 0, 0), new StrokePoint(20, 0, 0.95f, 0, 0, 1000) };
        var lightPencil = new Stroke(Guid.NewGuid(), 0, StrokeTool.Pencil, 0xFF222222, 3f, 0.5f, 0, 0, lightPts);
        var heavyPencil = new Stroke(Guid.NewGuid(), 0, StrokeTool.Pencil, 0xFF222222, 3f, 0.5f, 0, 0, heavyPts);

        Assert.True(StrokeTessellator.ComputeAlphaMultiplier(lightPencil) < StrokeTessellator.ComputeAlphaMultiplier(heavyPencil));
        Assert.Equal(1.0f, StrokeTessellator.ComputeAlphaMultiplier(
            new Stroke(Guid.NewGuid(), 0, StrokeTool.FountainPen, 0xFF000000, 3f, 0.5f, 0, 0, lightPts)));

        // All 5 tools tessellate cleanly to closed polygons
        Span<Vector2> verts = stackalloc Vector2[StrokeTessellator.GetMaxOutlineVertexCount(heavyPts.Length)];
        foreach (StrokeTool tool in Enum.GetValues<StrokeTool>())
        {
            var s = new Stroke(Guid.NewGuid(), 0, tool, 0xFF1A1A2E, 4f, 0.55f, 10, 20, heavyPts);
            int count = StrokeTessellator.TessellateOutline(s, 0, 0, 1.0f, verts);
            Assert.Equal(4, count);
        }
    }

    [Fact]
    public void HighlighterSnap_SnapsWobblyLineToStraightHorizontalSegment()
    {
        var raw = new (double X, double Y, float Pressure, float TiltX, float TiltY, long TimestampUs)[]
        {
            (100, 200, 0.5f, 0, 0, 0),
            (130, 207, 0.5f, 0, 0, 1000),
            (160, 194, 0.5f, 0, 0, 2000),
            (200, 203, 0.5f, 0, 0, 3000) // ~1.7 degrees -> should axis-lock to Y=200
        };

        var snapped = HighlighterSnap.SnapToStraightLine(raw, snapToAxis: true);
        Assert.True(snapped.Count >= 10);
        Assert.Equal(100.0, snapped[0].X, 4);
        Assert.Equal(200.0, snapped[0].Y, 4);
        Assert.Equal(200.0, snapped[^1].X, 4);
        Assert.Equal(200.0, snapped[^1].Y, 4);

        // Every intermediate point lies strictly on Y = 200
        foreach (var pt in snapped)
        {
            Assert.Equal(200.0, pt.Y, 4);
        }
    }

    [Fact]
    public void PageLayoutEngine_VerticalAndHorizontalLayouts_MapWorldToPageCorrectly()
    {
        var pages = new List<PageModel>
        {
            new() { PageIndex = 0, Width = 794, Height = 1123 },
            new() { PageIndex = 1, Width = 794, Height = 1123, RotationDegrees = 90 }, // 1123 x 794
            new() { PageIndex = 2, Width = 794, Height = 1123 }
        };

        var layout = new PageLayoutEngine();
        layout.UpdateLayout(pages, ScrollDirection.Vertical);
        Assert.Equal(3, layout.Layouts.Count);
        Assert.Equal(1123 + PageLayoutEngine.VerticalPageGapDip, layout.GetPageRect(1).Y, 3);
        Assert.Equal(1123, layout.GetPageRect(1).Width, 3);
        Assert.Equal(794, layout.GetPageRect(1).Height, 3);
        Assert.Equal(0, layout.WorldToPage(400, 500));
        Assert.Equal(1, layout.WorldToPage(500, 1400));
        Assert.Equal(2, layout.WorldToPage(400, 2500));

        layout.UpdateLayout(pages, ScrollDirection.Horizontal);
        Assert.Equal(794 + PageLayoutEngine.HorizontalPageGapDip, layout.GetPageRect(1).X, 3);
        Assert.Equal(0, layout.WorldToPage(400, 400));
        Assert.Equal(1, layout.WorldToPage(1200, 400));
        Assert.Equal(2, layout.WorldToPage(2200, 400));
    }
}
