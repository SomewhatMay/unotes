# Shapes, Hold-to-Snap, Freehand Lasso, Media Objects & Multi-Page PDF

Verifies all Phase 2B GoodNotes V1 completion features across `UNotes.Core`, `UNotes.App`, and `UNotes.Core.Tests`.

## Core Engine Verification (`test-core`)

Run the full xUnit suite (21 tests including `Phase2BTests`):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .agents/skills/verify-unotes/scripts/verify-unotes.ps1 test-core -Configuration Release
```

### Covered Gates
- **Shapes & Hold-to-Snap (`ShapeRecognizer`):** Recognizes and snaps Line, Arc, Circle, Ellipse, Triangle, Rectangle, and Polygon; supports optional 20% translucent fill (`Stroke.FillColorArgb`) tessellated with `CanvasFilledRegionDetermination.Winding`.
- **Freehand Lasso (`LassoEngine`):** Point-in-polygon + AABB selection with selective `LassoFilter` flags (`Handwriting`, `Images`, `TextBoxes`, `Tape`), affine transforms (translate, scale, rotate around pivot), recolor, and clone/paste.
- **Media & Study Objects (`SqliteStore`):** Persists `canvas_objects` (`Image` with content-addressed asset copy + rectangular crop, DirectWrite `TextBox`, `Tape` reveal/conceal state, `PdfHighlight`) and `strokes.fill_color_argb` across SQLite WAL restarts with full Undo/Redo (`AddCanvasObjectOperation`, `UpdateCanvasObjectOperation`, `DeleteCanvasObjectOperation`, `TransformSelectionOperation`, `SelectionBatchOperation`).
- **Multi-Page PDF Streaming & Hyperlinks (`PdfService`):** On-demand BGRA rasterization for pages 0, 10, 150, 299 of a 300-page PDF + `GetPageLinksAsync` extracting internal page destinations and external URIs.

## App Smoke & Compact Toolbar Verification (`smoke`)

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .agents/skills/verify-unotes/scripts/verify-unotes.ps1 build -Configuration Release
powershell -NoProfile -ExecutionPolicy Bypass -File .agents/skills/verify-unotes/scripts/verify-unotes.ps1 smoke -Configuration Release
```

Confirm:
- All 37 `AutomationId`s (14 Phase 1 + 16 Phase 2A + 7 Phase 2B: `ToolShapes`, `ToolLasso`, `BtnInsertImage`, `ToolTextBox`, `ToolTape`, `ToolLaser`, `BtnMoreMenu`) are reported in `automationIdsPresent`.
- Compact dark frosted Acrylic `FloatingToolbar` fits cleanly on 1280–1424px screens with zero horizontal scrollbar (secondary/diagnostic buttons housed in `⋯` `BtnMoreMenu` flyout).
- All Phase 1 & 2A performance gates remain green (`framePrepP99Under16Ms`, `strokeEraseP95Under4Ms`, `precisionEraseP95Under4Ms`, `deviceLostRecoveryOk`).
