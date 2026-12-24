using System.Numerics;
using UNotes.Core.Camera;
using UNotes.Core.Geometry;
using UNotes.Core.Model;
using Xunit;

namespace UNotes.Core.Tests;

public sealed class InfiniteCanvasTests
{
    [Fact]
    public void DistantWorldCoordinates_MaintainSubPixelCameraRelativePrecision()
    {
        var camera = new ViewportCamera
        {
            Mode = CanvasMode.InfiniteCanvas,
            WorldX = 50_000.0,
            WorldY = -50_000.0,
            ViewportWidthDip = 1280,
            ViewportHeightDip = 800
        };
        camera.SetZoomDirect(2.0);

        var stroke = Stroke.CreateFromWorldPoints(
            pageIndex: 0,
            tool: StrokeTool.FountainPen,
            colorArgb: 0xFF111827,
            baseWidth: 2.5f,
            tipSharpness: 0.5f,
            worldPoints:
            [
                (50_100.25, -49_850.75, 0.6f, 0f, 0f, 1000),
                (50_110.50, -49_840.25, 0.8f, 0f, 0f, 5000),
                (50_120.75, -49_830.00, 0.7f, 0f, 0f, 9000)
            ]);

        // Verify double -> float camera-relative projection has zero jitter
        Vector2 s0 = camera.WorldToScreen(50_100.25, -49_850.75);
        Assert.InRange(Math.Abs(s0.X - 200.5f), 0f, 1e-4f);
        Assert.InRange(Math.Abs(s0.Y - 298.5f), 0f, 1e-4f);

        // Verify StrokeTessellator emits valid outline around expected camera-relative position
        var outline = new Vector2[StrokeTessellator.GetMaxOutlineVertexCount(stroke.Points.Length)];
        int count = StrokeTessellator.TessellateOutline(stroke, camera.WorldX, camera.WorldY, (float)camera.Zoom, outline);
        Assert.Equal(6, count);
        foreach (var v in outline)
        {
            Assert.InRange(v.X, 190f, 260f);
            Assert.InRange(v.Y, 285f, 355f);
        }
    }

    [Fact]
    public void LruTileCache_EnforcesStrictVramBudgetUnderProlongedTraversal()
    {
        const long tileBytes = 512L * 512L * 4L * 3L; // 3 MB per 3-layer 512x512 tile
        const long maxBudget = 64L * 1024L * 1024L;   // 64 MB cap (max 21 tiles)
        int evicted = 0;

        using var cache = new LruTileCache<int>(maxBudget, _ => evicted++);

        // Simulate panning across > 100,000 world units (200+ tiles)
        for (int tx = -100; tx < 100; tx++)
        {
            var key = new TileKey(0, tx, tx / 3, 1);
            cache.Put(key, tx, tileBytes);
            Assert.True(cache.CurrentBytes <= maxBudget, $"Cache exceeded budget: {cache.CurrentBytes} > {maxBudget}");
        }

        Assert.True(evicted > 150, "Expected LRU evictions during prolonged traversal.");
        Assert.True(cache.Count <= (int)(maxBudget / tileBytes));
    }
}
