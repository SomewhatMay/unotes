using System.Globalization;
using System.Text;
using UNotes.Core.Model;

namespace UNotes.Core.Pdf;

/// <summary>
/// Exports an annotated document (original PDF selectable text + vector ink paths +
/// Multiply-blended highlighter ExtGState) into a valid standalone PDF 1.4 file.
/// </summary>
public static class PdfVectorExporter
{
    public static void ExportAnnotatedPdf(
        string outputPath,
        IReadOnlyList<PageModel> pages,
        IReadOnlyDictionary<int, string>? originalPageTexts = null)
    {
        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        int pageCount = Math.Max(1, pages.Count);
        // Objects:
        // 1: Catalog
        // 2: Pages
        // 3: Font /Helvetica
        // 4: ExtGState /GS_HL (Multiply blend + alpha)
        // 5: ExtGState /GS_INK (Normal blend + opaque)
        // Per page i: pageObj = 6 + i*2, contentObj = 6 + i*2 + 1
        int firstPageObj = 6;
        int totalObjects = firstPageObj + pageCount * 2 - 1;
        var offsets = new long[totalObjects + 1];

        using var ms = new MemoryStream(pageCount * 2048);
        WriteAscii(ms, "%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");

        offsets[1] = ms.Position;
        WriteAscii(ms, "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");

        offsets[2] = ms.Position;
        var kids = new StringBuilder();
        for (int i = 0; i < pageCount; i++)
        {
            kids.Append(firstPageObj + i * 2).Append(" 0 R ");
        }
        WriteAscii(ms, $"2 0 obj\n<< /Type /Pages /Kids [ {kids}] /Count {pageCount} >>\nendobj\n");

        offsets[3] = ms.Position;
        WriteAscii(ms, "3 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n");

        offsets[4] = ms.Position;
        WriteAscii(ms, "4 0 obj\n<< /Type /ExtGState /BM /Multiply /CA 0.42 /ca 0.42 >>\nendobj\n");

        offsets[5] = ms.Position;
        WriteAscii(ms, "5 0 obj\n<< /Type /ExtGState /BM /Normal /CA 1.0 /ca 1.0 >>\nendobj\n");

        for (int i = 0; i < pageCount; i++)
        {
            var page = i < pages.Count ? pages[i] : new PageModel { PageIndex = i };
            double pdfW = page.Width * 0.75;   // 96 DIP -> 72 pt
            double pdfH = page.Height * 0.75;

            int pageObj = firstPageObj + i * 2;
            int contentObj = pageObj + 1;

            offsets[pageObj] = ms.Position;
            WriteAscii(ms,
                $"{pageObj} 0 obj\n" +
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {Fmt(pdfW)} {Fmt(pdfH)}] " +
                $"/Resources << /Font << /F1 3 0 R >> /ExtGState << /GS_HL 4 0 R /GS_INK 5 0 R >> >> " +
                $"/Contents {contentObj} 0 R >>\n" +
                $"endobj\n");

            var sb = new StringBuilder(1024);

            // Preserve original selectable text layer
            if (originalPageTexts != null && originalPageTexts.TryGetValue(page.PageIndex, out var pageText) && !string.IsNullOrWhiteSpace(pageText))
            {
                sb.AppendLine("q");
                sb.AppendLine("BT");
                sb.AppendLine("/F1 12 Tf");
                sb.AppendLine($"72 {Fmt(pdfH - 72)} Td");
                foreach (var line in pageText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Take(40))
                {
                    sb.Append('(').Append(EscapePdfString(line)).AppendLine(") Tj");
                    sb.AppendLine("0 -16 Td");
                }
                sb.AppendLine("ET");
                sb.AppendLine("Q");
            }

            // Pass 1: Highlighter strokes with Multiply blend
            sb.AppendLine("q /GS_HL gs 1 J 1 j");
            foreach (var s in page.Strokes)
            {
                if (s.IsDeleted || s.Tool != StrokeTool.Highlighter || s.Points.Length == 0) continue;
                EmitStrokeVectorPath(sb, s, pdfH);
            }
            sb.AppendLine("Q");

            // Pass 2: Committed ink strokes (FountainPen / BallPen)
            sb.AppendLine("q /GS_INK gs 1 J 1 j");
            foreach (var s in page.Strokes)
            {
                if (s.IsDeleted || s.Tool == StrokeTool.Highlighter || s.Points.Length == 0) continue;
                EmitStrokeVectorPath(sb, s, pdfH);
            }
            sb.AppendLine("Q");

            byte[] contentBytes = Encoding.ASCII.GetBytes(sb.ToString());
            offsets[contentObj] = ms.Position;
            WriteAscii(ms, $"{contentObj} 0 obj\n<< /Length {contentBytes.Length} >>\nstream\n");
            ms.Write(contentBytes, 0, contentBytes.Length);
            WriteAscii(ms, "endstream\nendobj\n");
        }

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

    private static void EmitStrokeVectorPath(StringBuilder sb, Stroke s, double pdfHeight)
    {
        double r = ((s.ColorArgb >> 16) & 0xFF) / 255.0;
        double g = ((s.ColorArgb >> 8) & 0xFF) / 255.0;
        double b = (s.ColorArgb & 0xFF) / 255.0;
        double w = Math.Max(0.5, s.BaseWidth * 0.75);

        sb.Append($"{Fmt(r)} {Fmt(g)} {Fmt(b)} RG {Fmt(w)} w ");
        var (x0, y0) = s.GetWorldXY(0);
        sb.Append($"{Fmt(x0 * 0.75)} {Fmt(pdfHeight - y0 * 0.75)} m ");
        for (int i = 1; i < s.Points.Length; i++)
        {
            var (xi, yi) = s.GetWorldXY(i);
            sb.Append($"{Fmt(xi * 0.75)} {Fmt(pdfHeight - yi * 0.75)} l ");
        }
        sb.AppendLine("S");
    }

    private static string EscapePdfString(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (c < 32 || c > 126) continue;
            if (c == '(' || c == ')' || c == '\\') sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string Fmt(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    private static void WriteAscii(Stream s, string text)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        s.Write(bytes, 0, bytes.Length);
    }
}
