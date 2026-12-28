using System.Diagnostics;
using UNotes.Core.Model;
using UNotes.Core.Pdf;
using UNotes.Core.Storage;
using Xunit;
using Xunit.Abstractions;

namespace UNotes.Core.Tests;

public sealed class PdfServiceTests
{
    private readonly ITestOutputHelper _output;

    public PdfServiceTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task SeveralOpenPdfs_RenderAndCloseConcurrently()
    {
        string path = Path.Combine(Path.GetTempPath(), $"unotes-pdf-{Guid.NewGuid():N}.pdf");
        PdfFixtureGenerator.GenerateMultiPagePdf(path, pageCount: 40, chapterInterval: 10);
        try
        {
            await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
            {
                for (int round = 0; round < 5; round++)
                {
                    using var pdf = new PdfService();
                    Assert.Equal(40, (await pdf.OpenAsync(path)).PageCount);
                    for (int page = 0; page < 40; page++)
                        Assert.NotNull(await pdf.RenderPageBgraAsync(page, 64, 82));
                }
            })));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Pdf300Page_LazyLoad_OnDemandBgraRaster_TextExtraction_Fts5_AndVectorExport()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"unotes-pdf-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string fixturePdf = Path.Combine(tempDir, "fixture-300.pdf");
        string exportedPdf = Path.Combine(tempDir, "annotated-export.pdf");
        string dbPath = Path.Combine(tempDir, "pdf-search.db");

        try
        {
            PdfFixtureGenerator.GenerateMultiPagePdf(fixturePdf, pageCount: 300, chapterInterval: 30);

            using var pdf = new PdfService();

            // 1. Lazy open < 200ms (no eager rasterization)
            var sw = Stopwatch.StartNew();
            var info = await pdf.OpenAsync(fixturePdf);
            sw.Stop();
            _output.WriteLine($"Opened 300-page PDF in {sw.Elapsed.TotalMilliseconds:F1}ms, outlines={info.Outlines.Count}");

            Assert.Equal(300, info.PageCount);
            Assert.True(sw.Elapsed.TotalMilliseconds < 200.0, $"Opening 300-page PDF took {sw.Elapsed.TotalMilliseconds:F1}ms (gate < 200ms).");
            Assert.Equal(10, info.Outlines.Count);
            Assert.Contains("Chapter 1", info.Outlines[0].Title);

            // 2. On-demand BGRA rasterization for pages 1 (0), 150 (149), 300 (299)
            foreach (int pageIdx in new[] { 0, 149, 299 })
            {
                var tile = await pdf.RenderPageBgraAsync(pageIdx, 512, 662);
                Assert.NotNull(tile);
                Assert.Equal(512 * 4 * 662, tile!.BgraPixels.Length);
                // Confirm non-blank content (some pixels darker than white 255)
                bool hasInk = false;
                for (int i = 0; i < tile.BgraPixels.Length; i += 4)
                {
                    if (tile.BgraPixels[i] < 240 || tile.BgraPixels[i + 1] < 240 || tile.BgraPixels[i + 2] < 240)
                    {
                        hasInk = true;
                        break;
                    }
                }
                Assert.True(hasInk, $"Rendered page {pageIdx} appeared completely blank.");
            }

            // 3. FPDFText extraction + char boxes + full-text search for page 150
            var page150Text = await pdf.ExtractPageTextAsync(149);
            Assert.Contains("UniqueMarker_PAGE_0150", page150Text.Text);
            Assert.True(page150Text.CharBoxes.Count > 20, "Expected FPDFTextGetCharBox to return character bounding boxes.");

            using (var store = new SqliteStore(dbPath))
            {
                var doc = DocumentModel.CreateDefault("300-Page Textbook");
                doc.PdfPath = fixturePdf;
                store.UpsertDocument(doc);
                store.IndexSearchText(doc.Id, 149, doc.Title, page150Text.Text);

                var hits = store.Search("UniqueMarker_PAGE_0150");
                Assert.Single(hits);
                Assert.Equal(149, hits[0].PageIndex);
            }

            // 4. Vector ink + Multiply highlighter PDF export preserving selectable text
            var annotatedPage = new PageModel { PageIndex = 0, Width = 816, Height = 1056 };
            annotatedPage.Strokes.Add(Stroke.CreateFromWorldPoints(
                0, StrokeTool.Highlighter, 0x66FFE600, 16f, 0.5f,
                [(100, 120, 0.8f, 0, 0, 1000), (350, 120, 0.8f, 0, 0, 2000)]));
            annotatedPage.Strokes.Add(Stroke.CreateFromWorldPoints(
                0, StrokeTool.FountainPen, 0xFF1A1A2E, 2.5f, 0.6f,
                [(120, 180, 0.6f, 0, 0, 3000), (240, 210, 0.9f, 0, 0, 4000), (360, 195, 0.5f, 0, 0, 5000)]));

            var origTexts = new Dictionary<int, string> { [0] = page150Text.Text };
            PdfVectorExporter.ExportAnnotatedPdf(exportedPdf, [annotatedPage], origTexts);

            Assert.True(File.Exists(exportedPdf));
            string rawPdf = await File.ReadAllTextAsync(exportedPdf);
            Assert.Contains("/BM /Multiply", rawPdf);

            // Re-open exported PDF via the PDF engine to verify validity & preserved selectable text
            var exportedInfo = await pdf.OpenAsync(exportedPdf);
            Assert.Equal(1, exportedInfo.PageCount);
            var exportedText = await pdf.ExtractPageTextAsync(0);
            Assert.Contains("UniqueMarker_PAGE_0150", exportedText.Text);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
