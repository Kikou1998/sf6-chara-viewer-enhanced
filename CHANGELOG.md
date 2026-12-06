# Changelog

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
