# Changelog

## 1.7.6 — 2026-12-07

### Fixed

- **Costume / color rows were cut off at high UI scales.** The wrapping width was a fixed 52 / 44 px while the
  chips themselves scaled with the UI (104 / 88 px at 200%), so the rows ran past the panel edge and the last
  costumes and colors could not be reached. The wrap width now follows the UI scale (also the Recolor swatches).
## 1.7.5 — 2026-12-07

### Removed

- **The fullscreen button and all of its code.** The borderless/topmost fullscreen could leave the viewer above
  the desktop after Alt-Tab (and was suspected of interfering with the mouse), so it is gone. The 3D view is
  back to the two buttons: auto camera and hide/show panel.
## 1.7.4 — 2026-12-07

### Fixed

- **A topmost borderless fullscreen window could cover the desktop after Alt-Tab.** TopMost is now only set
  while the viewer is the focused window; switching to another window (Alt-Tab / click) drops it immediately,
  so the other window comes to the front as usual. Entering fullscreen again raises it again.
## 1.7.3 — 2026-12-07

### Fixed

- **Borderless fullscreen did not cover the taskbar.** Silk's `IMonitor.Bounds` is the *work area* (taskbar
  excluded), so the window stopped above the taskbar. The window is now sized with the monitor's video mode
  resolution, and raised as topmost afterwards, so the whole screen (taskbar included) is covered.
## 1.7.2 — 2026-12-07

### Changed

- Borderless fullscreen now keeps the window **always on top** (above the taskbar and other windows), like a
  game's borderless fullscreen mode. Leaving fullscreen restores the previous topmost state.
## 1.7.1 — 2026-12-07

### Changed

- **Fullscreen is borderless now**: an undecorated window at the monitor's size, with no display mode switch
  (like WoW / Dota 2). Alt-Tab is instant and the desktop layout is untouched. 1.7.0 used exclusive fullscreen.
## 1.7.0 — 2026-12-07

### Added

- **Fullscreen button** in the 3D view, next to "Auto camera" / "Hide panel": fills the screen with the viewer;
  the button then reads "Windowed" and clicking it goes back to a normal window. No keyboard shortcut.
## 1.6.1 — 2026-12-07

### Fixed

- **Character tab at high UI scales:** the fighter grid kept fixed 32 px chips and 40 px rows, so at 150–200%
  the labels were clipped and the rows overlapped (it looked like blurred text). The grid now scales with the
  UI scale; the motion transport buttons and a few other fixed-size widgets follow too.
## 1.6.0 — 2026-12-07

Base: same upstream v1.3.1 commit as 1.4.0 / 1.5.0.

### Added

- **UI scale** (Tools tab → Interface): Auto / 100% / 125% / 150% / 175% / 200%. The fonts are rasterised at
  the chosen size (sharp, not upscaled bitmaps), and padding, panel width, control sizes and the startup window
  size follow the same scale. Auto picks a scale from the primary screen height (4K → 150%).
- **Panel on/off button** in the 3D view: hides the side panel for a clean view of the animation, leaving a
  "Show panel" button on screen. No keyboard shortcut, as requested. The choice is remembered.
- **Auto camera button** in the 3D view: switches the follow + 360° orbit on/off without opening the panel;
  it is the same setting as "Auto camera" in the Motion tab.
- **`--uishot` now works without an input context** (new `Rendering/OffscreenUi.cs`): it renders the real ImGui
  UI with a small dedicated renderer instead of Silk's ImGuiController. `SF6_UISHOT_SIZE=2560x1440` renders a
  bigger virtual screen for UI checks at 4K.

### Changed

- `Theme` keeps a UI scale, rasterises the fonts at `18 * scale` / `23 * scale` and scales the ImGui style;
  changing the scale in the Tools tab rebuilds the font atlas immediately.
- Window size at startup is scaled with the UI scale (clamped to the screen).

### Files touched (in addition to 1.5.0)

- `src/SF6Viewer.App/Rendering/OffscreenUi.cs` (new)
- `src/SF6Viewer.App/Ui/Theme.cs`
- `src/SF6Viewer.App/ViewerApp.cs`
- `src/SF6Viewer.App/Program.cs`
- `src/SF6Viewer.App/Ui/ViewerSettings.cs`
- `src/SF6Viewer.App/Ui/Loc.cs`
- `packaging/README.txt`, `README.md`
## 1.5.0 — 2026-12-07

Base: [maxhorng/sf6-mod-viewer](https://github.com/maxhorng/sf6-mod-viewer) v1.3.1
(commit `c29b3c23911c37a193fe420277c54bb94275eca1`), same as 1.4.0.

### Added

- **Background** (Look tab → Background): solid colour, vertical gradient, or a picture behind the
  character. A picture can be any PNG/JPG/BMP (a screenshot of a stage, for example); it is scaled to
  cover the view without distortion, with brightness and a "ground fade" (blends the bottom of the
  picture into the bottom colour so the character does not look like it floats).
- **Show grid** switch, for picture backgrounds.
- The desktop pet stays transparent; the background only affects the main viewer and the editor.

### Changed

- The backdrop is drawn by the composite pass, so a picture background needs "Post effects" on
  (it is on by default). With post effects off, the viewer uses the average colour.

### Files touched (in addition to 1.4.0)

- `src/SF6Viewer.App/Rendering/Background.cs` (new)
- `src/SF6Viewer.App/Rendering/PostProcess.cs`
- `src/SF6Viewer.App/ViewerApp.cs`
- `src/SF6Viewer.App/Ui/ViewerSettings.cs`
- `src/SF6Viewer.App/Ui/Loc.cs`
- `README.md`

## 1.4.0 — 2026-12-07

Base: [maxhorng/sf6-mod-viewer](https://github.com/maxhorng/sf6-mod-viewer) v1.3.1
(commit `c29b3c23911c37a193fe420277c54bb94275eca1`, upstream `main`).

### Added

- **Auto camera** (`src/SF6Viewer.App/Rendering/AutoCamera.cs`): follows the animated character
  (midpoint of the `C_Hip` and `C_Head` bones, exponential smoothing) and turns around it.
  Motion tab → Camera: on/off, orbit on/off, orbit speed 0–90 °/s, back-and-forth sweep.
  Left-drag pauses the automatic turn; zoom is unchanged. The desktop pet and the mod color editor
  keep their own camera. Settings are stored in `viewer_settings.json`.
- No-window test commands: `--camtest <character> <costume> [motlistLabel clipIndex frames inPlace]`,
  `--motlists <character>`, `--clips <character> <motlistLabel>`.
- `SF6_AUTOCAM=<frames>` runs the auto camera before a `--snapshot` capture (render checks).

### Changed

- `--snapshot` no longer creates a Silk.NET input context / ImGui controller (it draws one offscreen
  frame and never reads input), so it also works where GLFW cannot enumerate gamepads.
- `Version` is now 1.4.0; the built-in update check points at this fork's repository.

### Files touched

- `src/SF6Viewer.App/Rendering/AutoCamera.cs` (new)
- `src/SF6Viewer.App/Rendering/Skeleton.cs`
- `src/SF6Viewer.App/ViewerApp.cs`
- `src/SF6Viewer.App/Program.cs`
- `src/SF6Viewer.App/Ui/Loc.cs`
- `src/SF6Viewer.App/Ui/ViewerSettings.cs`
- `src/SF6Viewer.App/Ui/Updater.cs`
- `README.md`

All modifications are licensed under GPL-3.0, same as the original work.
