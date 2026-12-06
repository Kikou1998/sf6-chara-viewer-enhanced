# Changelog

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
