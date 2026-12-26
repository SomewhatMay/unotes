# uNotes

An offline-first, hardware-accelerated handwritten notes and PDF annotation app for Windows 11.

Built with **WinUI 3**, **Win2D (Direct2D)**, **PDFium**, and **SQLite (WAL + FTS5)** for sub-millisecond erasing, zero-lag off-UI-thread stylus input, and crisp vector ink on large multi-page notebooks and PDFs.

## Highlights

- **Ultra-low-latency ink engine:** Off-UI-thread `CreateCoreIndependentInputSource` pointer collection, hardware timestamps, 512×512 pre-composited LRU tile cache, Hot Vector Ring for zero-shift wet-to-dry sharpness, and R-tree spatial indexing for sub-millisecond stroke & precision erasing even on 10,000+ stroke pages.
- **Full pen & annotation toolkit:** Fountain/Ballpoint/Brush Pen, Pencil, Straight-Line Highlighter, Favorite Pen Slots, Stroke/Precision/Highlighter-Only Eraser, Freehand Lasso (with selective filters, move/scale/rotate/recolor/copy/paste), Shapes with hold-to-snap + proportion lock (`Shift`) + fill opacity, Images with crop, DirectWrite Text Boxes, Study Tape, Laser Pointer, On-Screen Ruler/Protractor, and Elements/Stickers tray.
- **Smart ink gestures & stylus buttons:** Configurable two-button stylus mapping (e.g., Eraser + temporary Lasso), cursive-safe Scribble-to-Erase, and Circle-to-Lasso.
- **Multi-page PDF & notebook workspace:** Lazy-loaded multi-page PDF streaming via PDFium, native PDF text selection/highlighting, hyperlinks, vector PDF export, 12 paper templates with per-page mixed styles, fixed-page & infinite-canvas modes, side-by-side Split View, Zoom Window with auto-advance, and Light/Dark/System themes.
- **Offline library & search:** Nested folders, covers, QuickNote, Favorites, Trash/restore, SQLite WAL incremental persistence, and offline Windows Ink handwriting OCR indexed into SQLite FTS5.
- **Automatic updates:** Built-in [Velopack](https://velopack.io/) updater backed by GitHub Releases.

## Install

Download `uNotes-win-Setup.exe` from the [Releases](https://github.com/SomewhatMay/unotes/releases) page and run it. Future updates are detected automatically inside the app (and via **Settings → Check for Updates**).

## Build from Source

### Prerequisites
- Windows 11 (`x64`)
- [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)

### Build, Test & Run
```powershell
dotnet build uNotes.sln -c Release -p:Platform=x64
dotnet test tests/UNotes.Core.Tests/UNotes.Core.Tests.csproj -c Release
.\src\UNotes.App\bin\x64\Release\net9.0-windows10.0.19041.0\win-x64\UNotes.App.exe
```

### Publishing a Release Installer
```powershell
dotnet tool install -g vpk
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/publish-release.ps1 -Version 1.0.0
```
Pass `-LocalOnly` to pack the installer into `artifacts/releases/` without uploading to GitHub Releases.

## License

uNotes is licensed under the **GNU General Public License v3.0** — see [LICENSE](LICENSE) for details.
