# Feature: PDF & Local Storage

## How a User Reaches It
- In `UNotes.App`, click **Open PDF** (`BtnOpenPdf`) to load a PDF document, or pass `--open-pdf <path>` on the CLI.
- Click **Export PDF** (`BtnExportPdf`) to export the annotated document with original selectable text + vector ink paths.
- Strokes and document edits persist incrementally to the local write-ahead-log database.

## How to Drive It
Run the core test suite covering `SqliteStoreTests` and `PdfServiceTests`:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .agents/skills/verify-unotes/scripts/verify-unotes.ps1 test-core
```

## End State That Proves It Works
- **Database:** Incremental per-stroke saves, undo/redo command stack, abrupt reopen/crash recovery with WAL intact, and full-text search over document titles + extracted PDF text all pass.
- **300-page PDF:** `PdfFixtureGenerator` builds a valid 300-page PDF with unique per-page text and bookmarks; `PdfService.OpenAsync` loads metadata/TOC in `< 200 ms` without eager rasterization; on-demand BGRA rasterization succeeds for pages 1, 150, 300; `FPDFText` extraction returns exact text and character boxes; full-text search finds page 150 text; `PdfVectorExporter` writes a valid annotated PDF preserving selectable text and vector ink paths.

## Gotchas
- `pdfium.dll` must be present alongside the test/app binaries (`x64/pdfium.dll` or `pdfium.dll` in output directory). `verify-unotes.ps1 doctor` checks this.
- All PDF engine calls must execute on `PdfService`'s single serialized worker thread — never call the PDF engine concurrently from multiple threads.
