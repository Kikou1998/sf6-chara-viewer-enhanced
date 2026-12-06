# SF6 Mod Viewer

A standalone 3D viewer for Street Fighter 6 costumes and mods. It reads the game's files the same way the game does, so you can see exactly what a mod will look like in game, without starting the game.

> **Unofficial fork.** This is a modified copy of [maxhorng/sf6-mod-viewer](https://github.com/maxhorng/sf6-mod-viewer)
> that adds an **auto camera** for watching motions. Fork: [Kikou1998/sf6-chara-viewer-enhanced](https://github.com/Kikou1998/sf6-chara-viewer-enhanced).
> Original work Copyright (C) 2026 maxhorng, GPL-3.0; the changes here are Copyright (C) 2026 Kikou1998, also GPL-3.0 (see [NOTICE](NOTICE) and
> [CHANGELOG.md](CHANGELOG.md)). Not affiliated with the original author or Capcom.
> Ready-to-run builds are on the [Releases](../../releases/latest) page; you need your own copy of Street Fighter 6.

**[中文說明在下面](#中文說明)**

## Features

- **Game-accurate file loading:** paks plus loose mod files. A loose file is used only when the game itself would use it (Fluffy Mod Manager invalidates pak entries; REFramework's LooseFileLoader is detected automatically).
- **Every fighter, costume and in-game color (1-10):** color presets are applied from the game's own `cmd_NNN.user.2` files.
- **PBR rendering:**
  - Shadows, ambient occlusion, bloom and filmic tone mapping.
  - Skin with subsurface scattering, plus hair and eye shaders.
- **Animations:** every motion list of the fighter, with the game's facial expressions (eyes, mouth, brows) played along.
- **Auto camera (this build):** while a motion plays, the camera follows the character and turns around it, so the move can be watched from every side. Speed, back-and-forth and on/off are in the Motion tab; left-drag pauses the automatic turn while you hold the button. The auto camera follows the locomotion of a motion too (turn "In place" off to keep the character's walking / dashing movement).
- **Background (this build):** Look tab → Background: a solid colour, a vertical gradient, or a picture (any PNG/JPG/BMP, e.g. a screenshot of a stage) behind the character, with brightness, ground fade and a floor-grid switch.
- **Physics:** hair, cloth and jiggle physics from the game's chain data, with body collisions.
- **Desktop pet mode:**
  - The fighter stands on your desktop: transparent, always on top.
  - Click elsewhere and it attacks; hold W/S to walk.
  - Side-scrolling mode: A/D walk across the screen, W jumps, S crouches. Clicks give crouching or jumping attacks to match.
  - Drag to move it, right-drag to turn it, wheel to resize it.
- **Recolor tab:** try new colors on any material (black, gold, metal, gloss...), preview only. Colors are remembered per costume and the desktop pet uses them too.
- **Mod color editor** (separate window, from the Recolor tab): import a mod .zip or folder without installing it (or use a vanilla costume), recolor it (new color, tint or hue shift), set the skin's shine and sweat (body and face, not hair), make parts see-through or hide them (opacity), and export a mod for Fluffy Mod Manager, for the same costume slot or another one (a slot swap).
- **Strict mode:** like the game, show no model when a file is broken or missing, and list why. Useful to find which mod breaks a character.
- **F5 reload:** after you install or edit a mod, only the changed files are re-read.
- **UI language:** English and Traditional Chinese.

## Changes in this fork (v1.6.0)

- **Auto camera:** while a motion plays, the camera follows the character and turns around it, so the move can be watched from every side. Speed, back-and-forth and on/off are in the Motion tab; left-drag pauses the automatic turn while you hold the button. With "In place" off the camera also follows the walking / dashing movement of a motion.
- **UI scale and clean view:** Tools tab → Interface: UI scale Auto / 100–200% (fonts rasterised at that size, panel and controls follow). The buttons at the top right of the 3D view switch the auto camera, hide/show the side panel (a "Show panel" button stays on screen; no keyboard shortcut) and toggle borderless fullscreen (the button reads "Windowed" while fullscreen; no display mode switch, Alt-Tab friendly, stays on top while fullscreen).
- **Background:** Look tab → Background: a solid colour, a vertical gradient, or a picture behind the character (any PNG/JPG/BMP, e.g. a screenshot of a stage). Brightness, ground fade and the floor grid can be adjusted; the desktop pet stays transparent.
- **Test helpers (no window):** `--camtest`, `--motlists`, `--clips`, and `SF6_AUTOCAM=<frames>` for `--snapshot`.
- **`--snapshot`** no longer creates an input context (it only draws one offscreen frame), which also makes it usable on machines where GLFW cannot enumerate gamepads.
- Everything else is unchanged from upstream v1.3.1 (see [CHANGELOG.md](CHANGELOG.md) for the exact base commit).

## Requirements

- Windows 10 or 11
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- Street Fighter 6 (Steam). The game folder is found automatically.

## Running

```
dotnet run --project src/SF6Viewer.App
```

The window has four tabs: Character, Motion, Look and Tools.

Mouse controls: left drag orbits, right drag pans, the wheel zooms.

### Command line (for testing)

```
SF6Viewer.App --snapshot out.png <character> <costume> [yaw] [full|head|face] [color]
SF6Viewer.App --pet <character> <costume> <color>
dotnet run --project src/SF6Viewer.Cli -- paks "<game folder>"
```

### Building the release package

The release zip is built from this repository with:

```
dotnet publish src/SF6Viewer.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false -o publish
```

Then `publish/SF6Viewer.App.exe` is renamed to `SF6ModViewer.exe` and zipped with `cimgui.dll`, `glfw3.dll` (native libraries from the Silk.NET / ImGui.NET NuGet packages), `LICENSE.txt` and `README.txt`. The executable is self-contained .NET and is not code-signed.

### What the program does on your system

- It only **reads** the Street Fighter 6 folder (paks and loose mod files) and never writes to it.
- It writes only its own settings files (`viewer_settings.json`, `pet_settings.json`, `color_edits.json`) next to the executable (plus a PNG when run with the `--snapshot` testing option).
- **Mod editor only:** an imported mod zip is unpacked into an `imported` folder next to the executable, and an exported recolor mod (a folder and a zip) is written to the folder you choose (`exports` next to the executable by default). An export only ever replaces a previous export of the same name, never other files or folders.
- **Update check only:** at startup it asks GitHub's public API whether a newer release of this project exists (`api.github.com/repos/maxhorng/sf6-mod-viewer/releases/latest`), sending nothing but a generic `SF6ModViewer/<version>` User-Agent. It can be turned off in the Tools tab. "Update now" downloads the release zip from GitHub, checks its SHA-256 against the one GitHub lists, and replaces only the program and its DLLs next to the executable (the old files are kept as `*.old` until the next start). It makes no other network connections.
- **Desktop pet only:** to let the pet react to clicks and A/W/S/D anywhere on the desktop, it installs Windows low-level keyboard and mouse hooks (`WH_KEYBOARD_LL` / `WH_MOUSE_LL`, see [`GlobalInput.cs`](src/SF6Viewer.App/Pet/GlobalInput.cs)). It keeps only whether a key or button is currently held, in memory; nothing is logged, stored or sent. The hooks exist only while the pet window is open, and the pet menu can turn desktop input off. "Restart as administrator" in the pet menu relaunches the pet with Windows' consent prompt, for games that run as administrator.

## Project structure

- `src/SF6Viewer.Formats`: RE Engine formats (pak, VFS, tex, mesh, mdf2, motlist, chain, RSZ user files). It has no GPU dependency.
- `src/SF6Viewer.App`: the viewer and the desktop pet (Silk.NET OpenGL and ImGui.NET).
- `src/SF6Viewer.Cli`: command-line tools for checking the parsers.

### pak_keys.json (only needed if the pak entry table is encrypted)

Put the public modulus and exponent from Ekey/REE.PAK.Tool's `PakCipher` (little-endian hex) in `pak_keys.json` next to the executable:

```json
{ "modulus": "...", "exponent": "..." }
```

## License

Copyright (C) 2026 maxhorng

This program is free software. You can redistribute it and/or modify it under the terms of the **GNU General Public License v3.0** (see [LICENSE](LICENSE)). If you distribute this program or any work based on it, you must:

- release the complete source code under the same license, and
- keep this copyright notice.

It must not be turned into a closed-source product.

## Disclaimer

This is an unofficial fan-made tool. It is not affiliated with, endorsed by or sponsored by Capcom.

- *Street Fighter* and all related names, characters and assets are trademarks and copyrights of Capcom Co., Ltd.
- This repository contains **no game files**. The viewer reads the copy of the game installed on your own computer.
- Mods belong to their own authors.

---

## 中文說明

《快打旋風 6》（Street Fighter 6）的服裝和模組 3D 檢視器。它讀取遊戲檔案的方式跟遊戲完全一樣，所以不用開遊戲，就能看到模組在遊戲裡實際的樣子。

> **非官方修改版：** 本專案是 [maxhorng/sf6-mod-viewer](https://github.com/maxhorng/sf6-mod-viewer) 的 fork，
> 加上「自動運鏡」功能（[Kikou1998/sf6-chara-viewer-enhanced](https://github.com/Kikou1998/sf6-chara-viewer-enhanced)）。
> 原作品 Copyright (C) 2026 maxhorng，GPL-3.0；本 fork 的修改同樣以 GPL-3.0 釋出
> （見 [NOTICE](NOTICE) 與 [CHANGELOG.md](CHANGELOG.md)）。與原作者及 Capcom 無關。
> 編譯好的版本請到 [Releases](../../releases/latest) 下載，使用時仍需自備《快打旋風 6》。

### 功能

- **跟遊戲一樣讀檔：** 讀遊戲封包和模組檔，只有遊戲本身會讀的模組檔才會被採用。支援 Fluffy Mod Manager，也會自動偵測 REFramework 的設定。
- **所有角色、服裝和遊戲內顏色 1 到 10：** 配色直接採用遊戲自己的配色檔。
- **擬真算圖：**
  - 陰影、環境光遮蔽、光暈、電影色調。
  - 皮膚次表面散射，以及頭髮和眼睛的著色。
- **動作：** 可播放角色所有的動作清單，並同步播放遊戲的臉部表情（眼睛、嘴巴、眉毛）。
- **自動運鏡（本版新增）：** 播放動作時，鏡頭會跟著角色，並自動繞著角色轉，從各個角度欣賞動作。開關、環繞速度和「來回轉動」都在「動作」分頁；按住左鍵拖曳時會暫停自動環繞，改成手動旋轉。把「原地」關掉時，鏡頭也會跟著角色的走位／衝刺移動。
- **介面縮放與乾淨畫面（本版新增）：** 「工具」分頁 →「介面」可選介面縮放（自動／100–200%），字體會用該尺寸重新描繪，面板與控制項一起放大。3D 畫面右上角三個按鈕：切換自動運鏡、隱藏／顯示側邊面板（收起後畫面上仍留一個「顯示面板」按鈕，沒有快捷鍵）、無邊框全螢幕／視窗模式切換（不切換顯示模式，Alt-Tab 不會黑屏，全螢幕時置頂）。
- **背景（本版新增）：** 「畫面」分頁 →「背景」：純色、垂直漸變，或一張圖片（PNG／JPG／BMP，例如遊戲場景截圖）放在角色後面；可調亮度、地面漸隱，也可以關掉地面網格。桌寵模式仍然透明。
- **物理：** 頭髮、衣服、晃動物理採用遊戲的物理資料，並會跟身體碰撞。
- **桌寵模式：**
  - 角色站在桌面上，背景透明、永遠在最上層。
  - 點其他地方它會出招，按住 W／S 可以前進、後退。
  - 橫向移動模式：A／D 在螢幕上左右走，W 跳、S 蹲。蹲下或跳起時點擊，會出蹲下攻擊或跳躍攻擊。
  - 可以拖曳移動、右鍵拖曳旋轉、滾輪調大小。
- **調色分頁：** 替任何材質試新顏色（黑、金、金屬感、光澤…），只是預覽，不會改動遊戲或模組。顏色依服裝記住，桌寵也會套用。
- **模組調色編輯器**（另開視窗，從調色分頁開啟）：不用安裝就能匯入模組 .zip 或資料夾（原版服裝也可以），換色（新顏色、染色或色相調整）、調整肌膚油光和汗水（身體和臉，不含頭髮），把部位變半透明或隱形（不透明度），再匯出成 Fluffy Mod Manager 用的模組，可以取代原本的服裝槽，也可以搬到別的服裝槽。
- **嚴格模式：** 像遊戲一樣，檔案壞掉或缺檔時不顯示模型，並列出原因，方便找出是哪個模組讓角色壞掉。
- **F5 重新載入：** 裝好或改了模組，按一下就更新。
- **介面語言：** 繁體中文和英文。

### 執行

需要 Windows 10/11、[.NET 10 SDK](https://dotnet.microsoft.com/download)，以及 Steam 版快打旋風 6（遊戲資料夾會自動找到）。

```
dotnet run --project src/SF6Viewer.App
```

### 授權

Copyright (C) 2026 maxhorng

本程式以 **GNU 通用公共授權條款第 3 版（GPL-3.0）** 發佈，詳見 [LICENSE](LICENSE)。任何人散布本程式或以本程式為基礎的作品時，都必須：

- 以相同授權公開完整原始碼；
- 保留本版權聲明。

不得把本程式改成閉源產品。

### 免責聲明

本工具是非官方的玩家自製工具，與 Capcom 沒有任何關係，也未獲 Capcom 認可或贊助。

- 《快打旋風》及所有相關名稱、角色與素材，都是 Capcom 的商標和著作。
- 本倉庫**不含任何遊戲檔案**，程式只讀取你自己電腦上安裝的遊戲。
- 模組的著作權屬於各模組作者。
