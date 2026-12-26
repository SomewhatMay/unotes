# Feature: App Smoke, Overlay & Device-Lost Recovery

## How a User Reaches It
- Launch unpackaged `src/UNotes.App/bin/x64/Release/net9.0-windows10.0.19041.0/win-x64/UNotes.App.exe` directly (no MSIX install required).
- Floating Acrylic toolbar sits above the `CanvasSwapChainPanel` with stable `AutomationId`s:
  - `ToolPen`, `ToolHighlighter`, `ToolStrokeEraser`, `ToolPrecisionEraser`, `ToggleHighlighterOnly`, `ToggleCanvasMode`, `BtnOpenPdf`, `BtnLoad10k`, `BtnClearPage`, `BtnExportPdf`, `ToggleIndependentInput`, `ToggleZoomWindow`.
- Live telemetry HUD (`TelemetryHud`) displays input Hz, frame p50/p95/p99 ms, erase ms, dirty tiles, and resident VRAM MB.
- Zoom Window (`ZoomWindowHost`) provides a second camera view into the same tiled renderer.

## How to Drive It
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .agents/skills/verify-unotes/scripts/verify-unotes.ps1 smoke -Configuration Release
```

This launches `UNotes.App.exe` with:
`--stress-10k --benchmark --simulate-device-lost --diagnostics-out <path> --exit-after-diagnostics`

## End State That Proves It Works
- Process exits with code `0`.
- Diagnostics JSON reports:
  - `swapChainAttached == true`
  - `independentInputInitialized == true`
  - `framePrepP99Ms < 16.0`
  - `strokeEraseP95Ms <= 4.0`
  - `precisionEraseP95Ms <= 4.0`
  - `deviceLostRecoverySucceeded == true` and `deviceLostRecoveryMs < 250.0`
  - `automationIdsPresent` includes all expected toolbar `AutomationId`s.

## Gotchas
- Launching a real WinUI 3 GUI window requires an interactive Windows desktop session (run outside sandbox if the sandbox blocks GUI window creation).
- If a run is interrupted, run `verify-unotes.ps1 cleanup` to terminate any tracked `UNotes.App` process and remove `.verify-unotes/` temp files.
