# Library, Multi-Doc Tabs, Multi-Page Notebooks & Full Ink Toolbar

Covers Phase 2A verification for the GoodNotes-inspired Library shell, `TabView` multi-document tabs, multi-page notebooks, collapsible sidebar (Pages / Outlines / Bookmarks), and the full ink toolbar.

## Core Unit Tests (`test-core`)

Run the xUnit suite:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .agents/skills/verify-unotes/scripts/verify-unotes.ps1 test-core -Configuration Release
```

Verifies:
- **E2E-2 (Library & SQLite WAL Persistence):** Nested folders + breadcrumbs, notebooks with cover colors/styles, paper templates (`Blank`, `Ruled`, `Grid`, `Dotted`, `Cornell`), paper colors (`White`, `Cream`, `Dark`), page sizes (`A4`, `Letter`, Portrait/Landscape), `FixedPages` vs `InfiniteCanvas`, `Vertical` vs `Horizontal` scroll direction, QuickNote creation, Favorites, Trash soft-delete / restore / empty trash, FTS5 search (`fts_documents`), and restart persistence.
- **E2E-3 (Multi-Page & Undo/Redo):** Adding, duplicating (with strokes), rotating (90°), reordering, bookmarking, and deleting pages inside a notebook, wired to `UndoRedoManager`.
- **E2E-4 (Brush Suite & Straight-Line Highlighter):** `FountainPen`, `BallPen`, `BrushPen` (pressure + tilt), `Pencil` (soft graphite shading), `HighlighterSnap` straight-line + axis-lock geometry, and `PageLayoutEngine` multi-page world rects & `WorldToPage` lookup.

## UI Automation IDs

### Main Window & Library (`MainWindow`, `LibraryView`)
- `MainTabView` — WinUI 3 `TabView` hosting pinned `LibraryTab` + closable document tabs
- `LibraryTab` — Pinned non-closable Library tab
- `LibrarySearchBox` — Live FTS5 search input
- `NavDocuments`, `NavFavorites`, `NavTrash`, `BtnEmptyTrash` — Sidebar navigation & trash management
- `BtnQuickNote`, `BtnNewNotebook`, `BtnNewFolder`, `BtnImportPdf`, `LibraryGrid` — Library actions & card grid

### Workspace & Floating Toolbar (`WorkspaceView`)
- **All 14 original Phase 1 IDs preserved:** `ToolPen`, `ToolHighlighter`, `ToolStrokeEraser`, `ToolPrecisionEraser`, `ToggleHighlighterOnly`, `ToggleCanvasMode`, `BtnOpenPdf`, `BtnLoad10k`, `BtnClearPage`, `BtnExportPdf`, `ToggleIndependentInput`, `ToggleZoomWindow`, `ZoomWindowHost`, `TelemetryHud`
- **Phase 2A IDs:**
  - `TogglePageSidebar`, `PageSidebar`, `BtnAddPageAfter`, `BtnDuplicatePage`, `BtnRotatePage`
  - `BtnUndo`, `BtnRedo`
  - `ToggleHighlighterSnap`
  - `ColorPreset0`, `ColorPreset1`, `ColorPreset2`, `BtnColorPicker`
  - `ThicknessPreset0`, `ThicknessPreset1`, `ThicknessPreset2`
  - `ToggleScrollDirection`, `ToggleReadOnly`, `ToggleZoomAutoAdvance`, `ToggleTelemetryHud`
