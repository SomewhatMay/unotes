# Feature: Ink, Erase & Infinite Canvas

## How a User Reaches It
- In `UNotes.App`, select **Pen** (`ToolPen`), **Highlighter** (`ToolHighlighter`), **Stroke Eraser** (`ToolStrokeEraser`), **Precision Eraser** (`ToolPrecisionEraser`), **Highlighter Only** (`ToggleHighlighterOnly`), or **Infinite Canvas** (`ToggleCanvasMode`) on the floating toolbar.
- Click **Load 10k Stress** (`BtnLoad10k`) to populate 10,000 realistic strokes on the active canvas.

## How to Drive It
Run the core unit & benchmark suite and the app benchmark mode:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .agents/skills/verify-unotes/scripts/verify-unotes.ps1 test-core
powershell -NoProfile -ExecutionPolicy Bypass -File .agents/skills/verify-unotes/scripts/verify-unotes.ps1 smoke -Configuration Release
powershell -NoProfile -ExecutionPolicy Bypass -File .agents/skills/verify-unotes/scripts/verify-unotes.ps1 ink-perf -Configuration Release
```

## End State That Proves It Works
- `dotnet test` passes all `EraseEngineTests`, `RTreeIndexTests`, and `InfiniteCanvasTests`.
- On 10,000 realistic strokes:
  - Stroke eraser compute `p95 <= 4.0 ms`.
  - Precision (segment-split) eraser compute `p95 <= 4.0 ms` and produces valid surviving stroke fragments.
  - Highlighter-only filter erases highlighter strokes while leaving pen ink untouched.
  - Median dirty tiles per erase step is localized (`<= 4` tiles, never full page).
- Infinite canvas strokes at `(50000, -50000)` round-trip with sub-pixel camera-relative `float` precision and LRU tile cache stays strictly `<= configured VRAM byte budget`.

## Gotchas
- Run benchmarks in `Release` configuration (`-Configuration Release`) so JIT optimizations reflect real performance.
- Do not rely on `Debug` timings for the `p95 <= 4 ms` gate.
