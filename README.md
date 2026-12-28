<div align="center">

<img src="docs/images/unotes-banner.png" alt="uNotes" width="100%" />

# uNotes

**Offline-first, hardware-accelerated handwritten notes & PDF annotation for Windows 11.**

Built from scratch on **WinUI 3**, **Win2D (Direct2D)**, **PDFium**, and **SQLite (WAL + FTS5)** for zero-lag stylus input and sub-millisecond erasing — even on 10,000+ stroke notebooks and 300-page PDFs.

<p>
  <a href="https://github.com/SomewhatMay/unotes/releases/latest"><img src="https://img.shields.io/github/v/release/SomewhatMay/unotes?style=flat-square&logo=github&color=6366f1" alt="Latest Release" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/SomewhatMay/unotes?style=flat-square&color=10b981" alt="License: GPL-3.0" /></a>
  <img src="https://img.shields.io/badge/platform-Windows%2011%20x64-0078D4?style=flat-square&logo=windows11&logoColor=white" alt="Platform: Windows 11 x64" />
  <img src="https://img.shields.io/badge/.NET-9.0-512BD4?style=flat-square&logo=dotnet&logoColor=white" alt=".NET 9" />
  <img src="https://img.shields.io/badge/Engine-WinUI%203%20%2B%20Win2D%20%2B%20PDFium-0ea5e9?style=flat-square" alt="WinUI 3 + Win2D + PDFium" />
</p>

<p>
  <a href="https://github.com/SomewhatMay/unotes/releases/latest"><strong>Download Installer (.exe)</strong></a> ·
  <a href="#features">Features</a> ·
  <a href="#performance">Performance</a> ·
  <a href="#architecture">Architecture</a> ·
  <a href="#build-from-source">Build from Source</a>
</p>

<br />

<img src="docs/images/workspace.png" alt="uNotes Workspace with 10,000 strokes, Zoom Window, and Telemetry HUD" width="100%" />

</div>

---

## Why uNotes?

Most Windows note-taking apps force an uncomfortable trade-off:
- Heavy legacy apps lag behind your stylus and stall for **500–1000 ms** when erasing on large pages.
- Web/canvas tools require an internet connection or handle multi-page PDF annotation poorly.

**uNotes** bypasses high-level canvas wrappers and talks directly to the Windows 11 graphics & input stack:
- **Off-UI-thread stylus input** via `CreateCoreIndependentInputSource` with hardware `PointerPoint.Timestamp` capture.
- **Pre-composited 512×512 LRU tile cache** + **Hot Vector Ring** so wet ink transitions to dry ink with **zero pixel shift or blur**.
- **R-tree + segment-chunk spatial index** for sub-millisecond stroke and precision erasing at 10,000+ strokes.
- **100% local & offline** — all notebooks, annotations, and full-text / handwriting search live in SQLite WAL on your machine.

---

## Screenshots

<table>
  <tr>
    <td width="50%" align="center">
      <img src="docs/images/workspace.png" alt="uNotes Workspace" />
      <br />
      <sub><strong>Ink Workspace</strong> — 10,000 strokes, 2.5× Auto-Advance Zoom Window, and live Telemetry HUD</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/images/library.png" alt="uNotes Library" />
      <br />
      <sub><strong>Document Library</strong> — Nested folders, QuickNote, Favorites, Trash, and instant FTS5 search</sub>
    </td>
  </tr>
</table>

---

## Performance

Measured in Release mode on a **10,000-stroke stress page** (`--benchmark` / `--stress-10k`):

| Metric | Target | Intel Iris Xe (Laptop) | RTX 3060 Ti (Desktop) |
| :--- | :---: | :---: | :---: |
| **Frame prep (p99)** | `< 16.0 ms` | **`5.60 ms`** | **`1.11 ms`** |
| **Stroke erase (p95, 10k strokes)** | `< 4.0 ms` | **`0.13 ms`** | **`0.011 ms`** |
| **Precision erase (p95, 10k strokes)** | `< 4.0 ms` | **`< 0.30 ms`** | **`0.031 ms`** |
| **Resident GPU tile VRAM** | Bounded LRU | **`~12–17 MB`** | **`~12–17 MB`** |
| **GPU device-lost recovery** | Seamless | **`< 160 ms`** | **`86.7 ms`** |

---

## Features

### Ink & Drawing Engine
- **Pen suite:** Fountain Pen, Ballpoint Pen, Brush Pen, Pencil, and Straight-Line Highlighter with configurable stabilization and **Favorite Pen Slots** (up to 5).
- **Sub-millisecond erasers:** Stroke Eraser, Precision Eraser (splits strokes cleanly along segment chunks), and Highlighter-Only mode.
- **Smart ink gestures:** Cursive-safe **Scribble-to-Erase** and **Circle-to-Lasso**, plus customizable **two-button stylus mapping** (defaults: closer-to-tip button erases, upper button activates temporary Lasso).
- **Geometric shapes:** Line, Circle, Ellipse, Triangle, and Rectangle with hold-to-snap, `Shift` proportion lock, crisp 90° miter corners, and adjustable fill opacity.
- **Freehand Lasso & Select/Move:** Selective filters (ink, shapes, images, text), move, resize, rotate, recolor, cut/copy/paste, and delete.
- **Study & presentation tools:** DirectWrite **Text Boxes**, **Images** with crop, tap-to-reveal **Study Tape**, hold-until-release **Laser Pointer**, on-screen **Ruler & Protractor** with angle guides, and reusable **Elements / Stickers** tray.

### PDF & Multi-Page Workspace
- **300+ page PDF support:** Lazy-loaded PDFium worker with bounded LRU raster cache, native text selection/highlighting, hyperlinks, and **vector PDF export**.
- **12 paper templates & mixed pages:** Blank, Ruled, Wide/Narrow Ruled, Grid, Dot Grid, Cornell, Isometric, Music Staff, and more — mix templates per page or apply across the notebook with full Undo/Redo.
- **Fixed-Page & Infinite Canvas modes** plus vertical left-edge **Binder Tabs** for instant page add, reorder, duplicate, and template switching.
- **Productivity layout:** Multi-document browser-style tabs, side-by-side **Split View**, **Zoom Window** with Auto-Advance, **Full-Screen (`F11`)** floating pill toolbar, and **Light / Dark / System** themes.
- **Offline handwriting OCR:** Background Windows Ink recognition indexed into SQLite **FTS5** so handwritten notes are searchable alongside typed titles and PDF text.

---

## Keyboard & Stylus Shortcuts

| Shortcut | Action |
| :--- | :--- |
| `Ctrl+Z` / `Ctrl+Y` | Undo / Redo |
| `F11` | Toggle Full-Screen focus mode |
| `Shift` (while drawing shapes) | Lock proportions (exact square / circle / 45° line) |
| `Ctrl + Scroll` / Pinch | Zoom canvas |
| `Shift + Scroll` | Horizontal scroll |
| Middle-click tab | Close tab |
| Stylus closer-to-tip button | Hold to Erase *(configurable in Settings)* |
| Stylus upper barrel button | Hold for temporary Lasso *(configurable in Settings)* |

---

## Architecture

```mermaid
flowchart LR
    subgraph Input["Off-UI Input Thread"]
        IPS[CreateCoreIndependentInputSource] --> GA[GestureArbiter & Pen Button Router]
    end
    subgraph Core["UNotes.Core (Pure .NET 9)"]
        DOC[DocumentModel & Undo/Redo]
        RT[R-Tree + Segment Spatial Index]
        PDF[PDFium Worker & Vector Exporter]
        DB[(SQLite WAL + FTS5)]
    end
    subgraph Render["Win2D / Direct2D Render Thread"]
        HVR[Hot Vector Ring + Wet Ink]
        LRU[512x512 Pre-Composited LRU Tile Cache]
        SC[CanvasSwapChainPanel]
    end

    GA --> DOC
    GA --> HVR
    DOC <--> RT
    DOC <--> DB
    DOC --> LRU
    PDF --> LRU
    LRU --> SC
    HVR --> SC
```

---

## Install

1. Download **`uNotes-win-Setup.exe`** from the [Latest Release](https://github.com/SomewhatMay/unotes/releases/latest).
2. Run the installer — it installs per-user into `%LOCALAPPDATA%\uNotes` (no admin prompt required) while keeping your notebooks and settings safely separate in `%APPDATA%\uNotes`.
3. **Automatic updates:** uNotes checks GitHub Releases in the background on startup and downloads them automatically; install from Settings (or check manually via **Settings → Check for Updates**).

### Release channels

Pick a channel under **Settings → Update channel**. You can switch at any time, in either direction.

| Channel | What you get | Version looks like |
| :--- | :--- | :--- |
| **Stable** | Tested releases. The default. | `1.0.3` |
| **Beta** | Finished features still being tested. | `1.1.0-beta.1` |
| **Nightly** | The newest code, built every night it changes. May break. | `1.1.0-nightly.20261228.42` |

Beta and Nightly also receive any newer stable release. All channels share the same notebooks, so uNotes saves a copy of your library to `%APPDATA%\uNotes\backups` before installing or leaving a Beta or Nightly build (the last 3 copies are kept).

To start on a pre-release directly, download its `Setup.exe` from [Releases](https://github.com/SomewhatMay/unotes/releases). It replaces the installed version and keeps your notebooks.

> **Code Signing Policy:** Free code signing provided by [SignPath.io](https://signpath.io/), certificate by [SignPath Foundation](https://signpath.org/). Release binaries (`uNotes-win-Setup.exe` and `UNotes.App.exe`) are built transparently from tagged commits via public [GitHub Actions](.github/workflows/release.yml) workflows. *(Signing application in progress — until approved, if Windows SmartScreen shows "Windows protected your PC", click **More info → Run anyway**, or build from source below.)*

- **Privacy:** uNotes is 100% offline and collects zero user data — see [PRIVACY.md](PRIVACY.md).

---

## Build from Source

### Prerequisites
- **Windows 11** (`x64`)
- **[.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)**

### Build, Test & Run
```powershell
git clone https://github.com/SomewhatMay/unotes.git
cd unotes

dotnet build uNotes.sln -c Release -p:Platform=x64
dotnet test tests/UNotes.Core.Tests/UNotes.Core.Tests.csproj -c Release

.\src\UNotes.App\bin\x64\Release\net9.0-windows10.0.19041.0\win-x64\UNotes.App.exe
```

### Verification & Benchmarks
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .agents\skills\verify-unotes\scripts\verify-unotes.ps1 build -Configuration Release
powershell -NoProfile -ExecutionPolicy Bypass -File .agents\skills\verify-unotes\scripts\verify-unotes.ps1 test-core -Configuration Release
powershell -NoProfile -ExecutionPolicy Bypass -File .agents\skills\verify-unotes\scripts\verify-unotes.ps1 smoke -Configuration Release
```

### Releasing
The [Release workflow](.github/workflows/release.yml) builds and publishes every channel. Nightlies run on a schedule. For the others, open **Actions → Release → Run workflow** and pick a channel, or:

```powershell
gh workflow run release.yml -f channel=beta
gh workflow run release.yml -f channel=stable                      # master only
gh workflow run release.yml -f channel=nightly --ref my-branch     # try a branch before merging it
```

Version numbers come from the existing tags. For a minor or major release, raise `<Version>` in `UNotes.App.csproj` first.

To test packaging without publishing (needs PowerShell 7):
```powershell
dotnet tool install -g vpk --version 1.2.161
pwsh scripts/publish-release.ps1 -Channel nightly -Version 1.0.3-nightly.20261228.1 -LocalOnly
```

Use `UNotes.App.exe --data-dir <folder>` to run a build against a separate library.

---

## License

uNotes is free software licensed under the **GNU General Public License v3.0** — see [LICENSE](LICENSE) for details.
