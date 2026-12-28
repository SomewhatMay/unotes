---
name: verify-unotes
description: Build, test, benchmark, and smoke-verify the uNotes WinUI 3 + Win2D + PDFium + SQLite ink engine on Windows 11.
---

# Verify uNotes

Entry point for verifying **uNotes** (`uNotes.sln`, unpackaged WinUI 3 `win-x64` app + `UNotes.Core` engine).

## Doctor

Run the read-only health check first to verify `.NET 9 SDK`, solution files, build outputs (`UNotes.App.exe` + `pdfium.dll`), and that this skill's helper script answers `--help`:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .agents/skills/verify-unotes/scripts/verify-unotes.ps1 doctor
```

## Launch

Build the unpackaged `win-x64` app and verify it reaches a usable state (swap chain attached, 10k-stroke stress fixture rendered, toolbar controls reachable, simulated device-lost recovery passing, clean exit 0):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .agents/skills/verify-unotes/scripts/verify-unotes.ps1 build -Configuration Release
powershell -NoProfile -ExecutionPolicy Bypass -File .agents/skills/verify-unotes/scripts/verify-unotes.ps1 smoke -Configuration Release
```

## Drive

Feature verification guides live in `features/`:
- [Ink, Erase & Infinite Canvas](features/ink-and-erase.md) — 10k-stroke Stroke/Precision/Highlighter-Only erase benchmarks, dirty tile localization, infinite canvas ±50k precision, bounded LRU VRAM cache.
- [PDF & SQLite Storage](features/pdf-and-storage.md) — 300-page PDF lazy load, on-demand BGRA rasterization, `FPDFText` extraction, vector PDF export, SQLite WAL incremental persistence, undo/redo, crash recovery, FTS5 search.
- [Library, Tabs & Workspace Toolbar](features/library-and-workspace.md) — Nested folders, notebooks, QuickNote, Favorites, Trash, multi-doc `TabView`, multi-page sidebar, Brush/Pencil/Straight-Line Highlighter, Read-Only mode, Zoom Window Auto-Advance.
- [Shapes, Lasso, Media & Multi-Page PDF](features/shapes-lasso-media-pdf.md) — Hold-to-Snap & Shapes (+ Fill), Freehand Lasso (selective filters, move/scale/rotate/recolor/copy/paste), Images (+ Crop), DirectWrite TextBoxes, Study Tape, Laser Pointer (Dot/Trail), multi-page PDF LRU streaming, native PDF text selection & hyperlinks.
- [Pro Features](features/pro-features.md) — Favorite Pen Slots, Smart Ink Gestures (Scribble-to-Erase & Circle-to-Lasso), On-Screen Ruler & Protractor, Elements Tray, Side-by-Side Split View, Offline Handwriting OCR Search (`fts_handwriting`).
- [App Smoke, Overlay & Device-Lost](features/app-smoke.md) — Unpackaged `UNotes.App.exe` launch, `CanvasSwapChainPanel`, independent input, floating Acrylic toolbar `AutomationId`s, Zoom Window, `--simulate-device-lost` recovery, diagnostics JSON.

## Cleanup

Stop any background `UNotes.App` processes launched by the helper (tracked by PID file in `.verify-unotes/pids.json`) and remove temporary diagnostics/fixture files:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .agents/skills/verify-unotes/scripts/verify-unotes.ps1 cleanup
```

Use `-DryRun` on `cleanup` to inspect what would be stopped/removed without mutating anything.

## Helpers

- `scripts/verify-unotes.ps1` — single composable CLI with JSON output:
  - `powershell -NoProfile -ExecutionPolicy Bypass -File .agents/skills/verify-unotes/scripts/verify-unotes.ps1 --help`
  - Subcommands: `doctor`, `build`, `test-core`, `benchmark`, `smoke`, `swiftness`, `ink-perf`, `cleanup`
  - Common flags: `-Configuration Release|Debug`, `-Runs <N>` (for `swiftness` and `ink-perf`, default 5), `-DryRun` (for `cleanup`), `-KeepArtifacts` (for `smoke`/`benchmark`/`swiftness`/`ink-perf`).
