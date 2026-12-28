# Pro Features (Phase 3)

Verification guide for uNotes Phase 3 Pro features:

1. **Favorite Pen Slots (`FavoritePenSlot0`..`4`):**
   - Persisted in `AppSettings.FavoritePenSlots` (default 3 slots: Black Fountain 2.6, Blue Ball 2.2, Yellow Highlighter 16.0; max 5).
   - 1-tap switching of Tool + Color + Width + HighlighterSnap from `FloatingToolbar`; `+` pins current combo; right-click replaces or removes.
2. **Smart Ink Gestures (`InkGestureRecognizer`):**
   - **Scribble-to-Erase:** Rapid zig-zag scribbles (≥3 sharp reversals ≥125° over compact region) on pen-up cancel the scribble and erase intersecting strokes with full Undo/Redo + database persistence.
   - **Circle-to-Lasso:** Drawing a closed loop + ~450ms hold around existing strokes/objects converts directly into an active Lasso selection (evaluated before Shape hold-to-snap).
   - Toggleable via `AppSettings.EnableSmartInkGestures` and `SettingsDialog`.
3. **On-Screen Ruler & Protractor (`ToolRuler`, `RulerState`):**
   - Frosted dark translucent ruler with 10/50 tick marks, center alignment notch, end rotation handles, and live degree pill.
   - Snaps to 45° increments within ±2.5°; drag body to move, drag rotation handles or scroll wheel over ruler to rotate, draw within 14 DIPs of either edge to snap ink cleanly.
4. **Elements Tray (`ToolElements`, `BtnSaveElement`, `ElementModel`):**
   - Save any Lasso selection into the database `elements` grouped by collection; click in Elements popover to stamp a cloned copy with Undo/Redo + immediate Lasso selection.
5. **Split View (`BtnSplitView`, `BtnCloseSplitView`):**
   - Side-by-side two documents in `MainWindow` with draggable 8 DIP splitter, `"Open in Split View"` on tab context menu, and `BtnSplitView` in `TopHeaderBar`.
6. **Offline Handwriting Search (`fts_handwriting`, `HandwritingOcrService`):**
   - Debounced (~1.5s) low-priority system ink-analyzer background indexing into full-text index `fts_handwriting`, integrated into `SqliteStore.Search(...)`.
