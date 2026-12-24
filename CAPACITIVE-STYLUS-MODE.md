# YuNotes – Capacitive Stylus Mode

Source files for adding optional **Capacitive Stylus Mode** support to YuNotes based on commit `9640dac`

Passive capacitive styluses are reported by Windows as standard touch input rather than digital pen input. This modification introduces an optional input mode where single-finger or capacitive-stylus touch draws on the canvas while two simultaneous touch contacts handle panning and pinch-zooming.

## Behavior

- **One finger / passive capacitive stylus:** Draws or uses the active tool (pen, highlighter, eraser, shape, select, text, tape, laser, etc.) using current tool settings.
- **Two fingers:** Cancels any in-flight single-touch stroke without leaving a mark, then pans and pinch-zooms the canvas (respects Zoom Lock).
- **Lifting one finger after navigation:** Enters a cooldown state so the remaining finger cannot draw until all touch contacts lift.
- **Active digital pen:** Preserves existing behavior and priority (pressure sensitivity, barrel button, eraser tip, palm rejection).
- **Mouse:** Preserves existing behavior.

When **Standard Mode** (default) is selected, YuNotes retains its original input behavior.

## Setting Location

**Settings → Touch and palm → Capacitive Stylus Mode**

- **Standard Mode** (default)
- **Capacitive Stylus Mode**
- Description: *"Use one finger or a capacitive stylus to draw. Use two fingers to pan and zoom."*

The setting is persisted in `AppSettings.TouchInputMode` (`%LOCALAPPDATA%\YuNotes\settings.json`) and takes effect immediately.

## Implementation Overview

1. **Dedicated input-mode abstraction (`src/YuNotes/Input/TouchInputController.cs`)**
   - Manages `Idle`, `Drawing`, `Navigation`, and `Cooldown` states.
   - Tracks simultaneous touch contacts independently by `PointerId`.
   - Computes midpoint-anchored pan and pinch-zoom viewport commands with zoom clamping, Zoom Lock support, and scroll-boundary limits.
   - Preserves active digital pen priority, palm rejection, and read-only (`EditingSuspended`) pass-through.

2. **Persistent setting and Settings UI (`src/YuNotes/Models/AppSettings.cs`, `src/YuNotes/Views/SettingsPage.*`)**
   - Adds `TouchInputMode` (`Standard = 0`, `CapacitiveStylus = 1`) to `AppSettings`.
   - Adds the `TouchModeCombo` selector row under **Touch and palm** with live updates, Undo toast, Modified indicator, Reset support, and search keywords.

3. **Canvas and tool routing (`src/YuNotes/Controls/*`, `src/YuNotes/Tools/*`)**
   - `InkCanvasControl.xaml.cs` and `InkCanvasControl.Viewport.cs`: Tracks touch and pen pointers, suppresses `ScrollViewer` DirectManipulation during active touch interaction while leaving interactive controls (buttons, scrollbars, inline text editors), mouse wheel, and touchpad unaffected, transfers capture to `InkCanvasControl` for two-finger navigation, and restores `ScrollViewer` state cleanly on release/reset.
   - `PageCanvas.cs` and `PageCanvas.Input.cs`: Routes single-touch presses into the existing drawing/editing pipeline in Capacitive Stylus Mode and adds `CancelActiveTouchGesture()` to discard in-flight strokes/shapes/drags/tape taps when a second finger lands.
   - `PageCanvas.Tape.cs`: Prevents duplicate tape toggling from `OnTapped` while Capacitive Stylus Mode handles touch through press/release.
   - `PageCanvas.Eraser.cs`: Displays the eraser circle only while actively erasing with a captured touch pointer.
   - `ITool.cs`, `PenTool.cs`, `ShapeTool.cs`, `SelectionTools.cs`, and `EraserTool.cs`: Adds `Cancel(EditorContext)` so interrupted gestures are discarded cleanly (`EraserTool` flushes any already-applied erase mutation notification to keep Undo consistent).

No new external dependencies were introduced.

## Files Included

```text
src/
└── YuNotes/
    ├── Controls/
    │   ├── InkCanvasControl.Viewport.cs
    │   ├── InkCanvasControl.xaml.cs
    │   ├── PageCanvas.Eraser.cs
    │   ├── PageCanvas.Input.cs
    │   ├── PageCanvas.Tape.cs
    │   └── PageCanvas.cs
    ├── Input/
    │   └── TouchInputController.cs          (new)
    ├── Models/
    │   └── AppSettings.cs
    ├── Tools/
    │   ├── EraserTool.cs
    │   ├── ITool.cs
    │   ├── PenTool.cs
    │   ├── SelectionTools.cs
    │   └── ShapeTool.cs
    └── Views/
        ├── SettingsPage.Binding.cs
        ├── SettingsPage.Changes.cs
        └── SettingsPage.xaml
```