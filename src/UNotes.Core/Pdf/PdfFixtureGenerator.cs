using System.Globalization;
using System.Text;

namespace UNotes.Core.Pdf;

/// <summary>
/// Pure-C# generator for valid multi-page PDF 1.4 fixtures (e.g., 300 pages) with
/// unique searchable text per page and a PDF outline (TOC/bookmarks) tree.
/// </summary>
public static class PdfFixtureGenerator
{
    public static void GenerateMultiPagePdf(string outputPath, int pageCount = 300, int chapterInterval = 30)
    {
        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        // Object layout:
        // 1: Catalog (with /Pages 2 0 R and /Outlines 3 0 R)
        // 2: Pages
        // 3: Outlines root
        // 4: Font (/Helvetica)
        // For page i in [0..pageCount-1]:
        //   pageObj = 5 + i * 2
        //   contentObj = 5 + i * 2 + 1
        // After pages: bookmark objects for each chapter (1..chapterCount)
        int firstPageObj = 5;
        int firstBookmarkObj = firstPageObj + pageCount * 2;
        var chapterPages = new List<int>();
        for (int p = 0; p < pageCount; p += Math.Max(1, chapterInterval))
        {
            chapterPages.Add(p);
        }

        int linkInternalObj = firstBookmarkObj + chapterPages.Count;
        int linkExternalObj = linkInternalObj + 1;
        int totalObjects = linkExternalObj;
        var offsets = new long[totalObjects + 1];

        using var ms = new MemoryStream(pageCount * 512);
        WriteAscii(ms, "%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");

        // 1: Catalog
        offsets[1] = ms.Position;
        WriteAscii(ms, "1 0 obj\n<< /Type /Catalog /Pages 2 0 R /Outlines 3 0 R >>\nendobj\n");

        // 2: Pages
        offsets[2] = ms.Position;
        var kids = new StringBuilder(pageCount * 8);
        for (int i = 0; i < pageCount; i++)
        {
            kids.Append(firstPageObj + i * 2).Append(" 0 R ");
        }
        WriteAscii(ms, $"2 0 obj\n<< /Type /Pages /Kids [ {kids}] /Count {pageCount} >>\nendobj\n");

        // 3: Outlines root
        offsets[3] = ms.Position;
        int firstBm = firstBookmarkObj;
        int lastBm = firstBookmarkObj + chapterPages.Count - 1;
        WriteAscii(ms, $"3 0 obj\n<< /Type /Outlines /First {firstBm} 0 R /Last {lastBm} 0 R /Count {chapterPages.Count} >>\nendobj\n");

        // 4: Font
        offsets[4] = ms.Position;
        WriteAscii(ms, "4 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n");

        // Pages + Content Streams
        for (int i = 0; i < pageCount; i++)
        {
            int pageObj = firstPageObj + i * 2;
            int contentObj = pageObj + 1;
            int pageNum = i + 1;

            offsets[pageObj] = ms.Position;
            string annotsEntry = i == 0 ? $" /Annots [{linkInternalObj} 0 R {linkExternalObj} 0 R]" : "";
            WriteAscii(ms,
                $"{pageObj} 0 obj\n" +
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] " +
                $"/Resources << /Font << /F1 4 0 R >> >> /Contents {contentObj} 0 R{annotsEntry} >>\n" +
                $"endobj\n");

            string content =
                $"BT\n" +
                $"/F1 20 Tf\n" +
                $"72 720 Td\n" +
                $"(uNotes Benchmark Fixture - Page {pageNum} of {pageCount}) Tj\n" +
                $"0 -36 Td\n" +
                $"/F1 12 Tf\n" +
                $"(UniqueMarker_PAGE_{pageNum:D4} Section_{(i / Math.Max(1, chapterInterval)) + 1}) Tj\n" +
                $"0 -24 Td\n" +
                $"(Hardware ink engine PDFium lazy tile rasterization and FTS5 verification.) Tj\n" +
                $"ET\n" +
                $"0.85 0.88 0.94 RG 1 w 72 640 m 540 640 l S\n";

            byte[] contentBytes = Encoding.ASCII.GetBytes(content);
            offsets[contentObj] = ms.Position;
            WriteAscii(ms, $"{contentObj} 0 obj\n<< /Length {contentBytes.Length} >>\nstream\n");
            ms.Write(contentBytes, 0, contentBytes.Length);
            WriteAscii(ms, "endstream\nendobj\n");
        }

        // Outline Bookmarks
        for (int c = 0; c < chapterPages.Count; c++)
        {
            int bmObj = firstBookmarkObj + c;
            int targetPageObj = firstPageObj + chapterPages[c] * 2;
            string prev = c > 0 ? $" /Prev {bmObj - 1} 0 R" : "";
            string next = c < chapterPages.Count - 1 ? $" /Next {bmObj + 1} 0 R" : "";

            offsets[bmObj] = ms.Position;
            WriteAscii(ms,
                $"{bmObj} 0 obj\n" +
                $"<< /Title (Chapter {c + 1} - Page {chapterPages[c] + 1}) /Parent 3 0 R{prev}{next} " +
                $"/Dest [{targetPageObj} 0 R /XYZ 0 792 0] >>\n" +
                $"endobj\n");
        }

        // Link annotations on page 0 (internal jump to page 10 or last page, plus external URI)
        int jumpTargetIdx = Math.Min(10, pageCount - 1);
        int jumpTargetObj = firstPageObj + jumpTargetIdx * 2;
        offsets[linkInternalObj] = ms.Position;
        WriteAscii(ms,
            $"{linkInternalObj} 0 obj\n" +
            $"<< /Type /Annot /Subtype /Link /Rect [72 680 280 704] /Border [0 0 0] " +
            $"/Dest [{jumpTargetObj} 0 R /XYZ 0 792 0] >>\n" +
            $"endobj\n");

        offsets[linkExternalObj] = ms.Position;
        WriteAscii(ms,
            $"{linkExternalObj} 0 obj\n" +
            $"<< /Type /Annot /Subtype /Link /Rect [72 650 280 672] /Border [0 0 0] " +
            $"/A << /S /URI /URI (https://example.com/unotes) >> >>\n" +
            $"endobj\n");

        long xrefOffset = ms.Position;
        WriteAscii(ms, $"xref\n0 {totalObjects + 1}\n");
        WriteAscii(ms, "0000000000 65535 f \n");
        for (int obj = 1; obj <= totalObjects; obj++)
        {
            WriteAscii(ms, offsets[obj].ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
        }

        WriteAscii(ms, $"trailer\n<< /Size {totalObjects + 1} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");
        File.WriteAllBytes(outputPath, ms.ToArray());
    }

    private static void WriteAscii(Stream s, string text)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        s.Write(bytes, 0, bytes.Length);
    }
}
