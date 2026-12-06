SF6 Mod Viewer — Auto Camera fork
=================================

This is the unofficial "Auto Camera" fork of SF6 Mod Viewer by maxhorng.
It is a fan tool and contains no game files: the viewer reads the copy of
Street Fighter 6 installed on your own computer.

1. Unzip this folder anywhere.
2. Run SF6ModViewer.exe. The Street Fighter 6 folder is found automatically
   (or pick it in the Tools tab).
3. If Windows shows "Windows protected your PC", click "More info" ->
   "Run anyway" (the program is not code-signed).

Auto camera (new in this fork)
------------------------------
Motion tab -> Camera:
  - "Auto camera (follow and orbit)": while a motion plays, the camera follows
    the character and turns around it. On by default.
  - "Orbit speed": 18 deg/s = one full turn in 20 seconds.
  - "Back and forth": sweep left and right instead of going all the way round.
Hold the left mouse button and drag to look around by hand; the automatic turn
pauses while the button is held. The wheel still zooms.

Background (new in this fork)
-----------------------------
Look tab -> Background:
  - "Solid color": one colour behind the character
  - "Gradient": a vertical gradient (top / bottom colour)
  - "Picture": any PNG/JPG/BMP behind the character, e.g. a screenshot of a
    stage. Brightness and "Ground fade" adapt it; "Show grid" turns the floor
    grid off. The picture stays on your PC and is only uploaded to the GPU.
  The desktop pet stays transparent.

UI scale and clean view (new in this fork)
------------------------------------------
Tools tab -> Interface -> UI scale: Auto, 100%, 125%, 150%, 175%, 200%.
The fonts are drawn at that size (sharp) and the panel, controls and the
startup window follow. "Auto" picks a scale from the screen height (4K -> 150%).

The two buttons at the top right of the 3D view:
  - "Auto camera": switches the follow + 360 degree orbit on/off.
  - "Hide panel": hides the side panel for a clean view of the animation. A
    "Show panel" button stays in the same corner, so there is no shortcut to
    remember.
  - "Fullscreen": borderless fullscreen at the monitor size (no display
    mode switch, Alt-Tab friendly, stays on top while fullscreen); the button
    then reads "Windowed" and
    clicking it returns to the previous window size and position.
Mouse: left drag = orbit, right drag = pan, wheel = zoom, F5 = reload.

The rest of the program is the same as the original:
  - every fighter, costume and in-game color (1-10)
  - every motion list with the game's facial animation
  - hair / cloth / jiggle physics
  - desktop pet mode
  - recolor tab and the mod color editor

Links
-----
- This fork: see the repository this file came from
- Original: https://github.com/maxhorng/sf6-mod-viewer
- License: GNU GPL v3.0 (see LICENSE.txt)

This is an unofficial fan-made tool, not affiliated with Capcom. Street Fighter
and all related names, characters and assets are trademarks and copyrights of
Capcom Co., Ltd. Mods belong to their own authors.
