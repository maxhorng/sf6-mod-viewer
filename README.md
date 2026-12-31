# SF6 Mod Viewer

A standalone 3D viewer for Street Fighter 6 costumes and mods. It reads the game's files the same way the game does, so you can see exactly what a mod will look like in game, without starting the game.

**[中文說明在下面](#中文說明)**

## Features

- **In-Game View:** one button shows the character in Street Fighter 6's own engine, right inside the viewer's window: the game's real models, lighting and physics, no stage and no menus. Turn, move and zoom as usual; costume, color, move and your edits follow by themselves. It takes about 12 seconds to start (or let the game start together with the viewer: Tools tab). It needs [REFramework](https://github.com/praydog/REFramework-nightly), which is downloaded once after asking; a REFramework you already have is used as it is. Everything the viewer puts in the game folder is removed again when the game closes. The game stays on the title screen and never goes online.
- **Game-accurate file loading:** paks plus loose mod files. A loose file is used only when the game itself would use it (Fluffy Mod Manager invalidates pak entries; REFramework's LooseFileLoader is detected automatically).
- **Every fighter, costume and in-game color (1-10):** color presets are applied from the game's own `cmd_NNN.user.2` files.
- **PBR rendering:**
  - Shadows, ambient occlusion, bloom and filmic tone mapping.
  - Skin with subsurface scattering, plus hair and eye shaders.
- **Animations:** every motion list of the fighter, with the game's facial expressions (eyes, mouth, brows) played along.
- **Physics:** hair, cloth and jiggle physics from the game's chain data, with body collisions.
- **Desktop pet mode:**
  - The fighter stands on your desktop: transparent, always on top.
  - Click elsewhere and it attacks; hold W/S to walk.
  - Side-scrolling mode: A/D walk across the screen, W jumps, S crouches. Clicks give crouching or jumping attacks to match.
  - Drag to move it, right-drag to turn it, wheel to resize it.
  - "Other fighters' moves...": play another fighter's special moves, supers, taunts and win poses on it (Zangief throwing a Hadouken).
- **Edit tab:** try new colors on any material (black, gold, metal, gloss...), preview only. Colors are remembered per costume and the desktop pet uses them too.
- **Mod editor** (standalone launcher button in the main viewer, opens in a separate window): import a mod (.zip, .rar, .7z) or folder without installing it (with part filters for Body/Clothes, Hair, Head, and Color presets), recolor it (new color, tint or hue shift), set the skin's shine and sweat (body and face, not hair), make parts see-through or hide them (opacity), per material or per color region (opacity, metal and gloss), **erase** unwanted parts of the clothes with a mouse brush (lock a material to keep it), **paint** color onto the clothes or skin with an airbrush, **fuse outfits** (combine body and clothing meshes from different mods, costumes or even fighters with seam-safe inflate, XYZ offset, per-bone fit, Auto Anti-Clipping, color preset baking, and chain/Havok cloth physics preservation; "add pieces" takes only a mod's new pieces such as a beard; with the target part set to Hair (or Head) it swaps only the hair from another costume, mod or fighter, kept in the costume being edited; another fighter's body can take this fighter's skin tone), and export a mod for Fluffy Mod Manager (to one slot or several at once). While editing, the model can stand in a T-pose.
- **Per color number**: the Recolor tab's "Color N only" section changes the colors the game gives each part for one color number (its color preset); the other color numbers keep theirs. Exported into that color's preset file. Texture recolors still show in every color.
- **Body shape** (mod editor): bust, waist, hips, thighs, calves, arms and shoulders; the clothes follow the body, and cloth physics still works.
- **Mods after a game update (Tools tab):** a game update or Steam's "Verify integrity" puts the game's own pak back, and mods installed with Fluffy Mod Manager stop working. One button puts Fluffy's installed mods (and, if you tick them, mods from its Mods folder) into one extra patch pak the game reads over its own files. Nothing of the game is changed; "Remove" takes the pak away again.
- **Game file fingerprint (Tools tab):** each time the viewer opens the game it records a fingerprint of every game file (from the checksums the game's paks already hold, so nothing is read and it takes under a second). After the next SF6 update it shows which files Capcom changed, and "Which mods does it affect?" lists the mods (Fluffy's installed ones, or every mod in its Mods folder) that replace those files, so you know which mods may need an update.
- **Repair an older export (Tools tab):** a mod made with Outfit Fusion before the Havok cloth fix can leave the costume's cloth on over the rebuilt mesh, so in game the character may not show up or the cloth stretches. Pick the mod (zip or folder): when a part needs it, the viewer makes a copy named "(fixed)" (folder and zip for Fluffy Mod Manager) with the cloth switched off and the cloth-only pieces following the body, as a new export does. The mod you pick is not changed, and mods built on another author's body (recolors, erasing) are left alone. "Repair every mod in a folder" (or in Fluffy's Mods folder) checks many mods in one go; mods already repaired earlier are skipped. It also repairs mods that black-screen at character select after an SF6 update: their scene / user / prefab files carry class versions from before the update, and when a file matches the game's but for those, the repaired copy gets the current ones (files whose layout really changed are left as they are and listed). A bubble under the Tools tab points here once.
- **Strict mode:** like the game, show no model when a file is broken or missing, and list why. Useful to find which mod breaks a character.
- **F5 reload:** after you install or edit a mod, only the changed files are re-read.
- **UI language:** English and Traditional Chinese.
- **Interface size:** drag the left panel's right edge to widen it; the View tab's Interface section sets the text size (75% to 300%). By default it follows Windows' display scaling, so 4K screens get a readable interface.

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

The release zip is built from this repository with `tools/package_release.ps1` (which runs):

```
dotnet publish src/SF6Viewer.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -o publish
```

Then `publish/SF6Viewer.App.exe` is renamed to `SF6ModViewer.exe` (with `cimgui.dll` and `glfw3.dll` from Silk.NET embedded for self-extraction) and zipped with `README.txt` (including the verbatim GPL-3.0 license text). The executable is self-contained .NET and is not code-signed.

### What the program does on your system

- It only **reads** the Street Fighter 6 folder (paks and loose mod files) and never changes the game's files.
- **"Put the mods in" (Tools tab) only:** it writes one new pak, `re_chunk_000.pak.patch_NNN.pak`, and `sf6modviewer_modpak.json` (which pak it wrote) into the game folder. It reads Fluffy Mod Manager's `installed.ini` and `Mods` folder but never changes them; a mod archive from the `Mods` folder is unpacked into `mod_cache` next to the executable. "Remove" deletes that pak (or empties it, if the game has a later patch pak) and the json.
- It writes only its own settings files (`viewer_settings.json`, `pet_settings.json`, `color_edits.json`) and the game file fingerprint (`game_fingerprint.bin`, `game_fingerprint_prev.bin`) next to the executable (plus a PNG when run with the `--snapshot` testing option).
- **Mod editor only:** an imported mod zip is unpacked into an `imported` folder next to the executable, and an exported recolor mod (a folder and a zip) is written to the folder you choose (`exports` next to the executable by default). An export only ever replaces a previous export of the same name, never other files or folders.
- **"Repair an older export" only:** the chosen mod is read and never changed; an archive is unpacked into a temporary folder that is deleted afterwards. The repaired copy (a folder and a zip named "... (fixed)") goes into the export folder, next to earlier results rather than over them.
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

### 功能

- **遊戲實機畫面：** 按一個按鈕，就能在檢視器視窗裡用快打旋風 6 自己的引擎顯示角色：遊戲真正的模型、光影和物理，沒有場地也沒有選單。旋轉、平移、縮放和平常一樣，服裝、顏色、動作和你的編輯都會自動跟上。啟動約需 12 秒（也可以在「工具」分頁設定跟檢視器一起啟動）。需要 [REFramework](https://github.com/praydog/REFramework-nightly)，第一次會先詢問再自動下載；如果你本來就有裝，會直接使用你的版本。關閉遊戲後，放進遊戲資料夾的檔案會全部移除。遊戲只停在標題畫面，不會連線。
- **跟遊戲一樣讀檔：** 讀遊戲封包和模組檔，只有遊戲本身會讀的模組檔才會被採用。支援 Fluffy Mod Manager，也會自動偵測 REFramework 的設定。
- **所有角色、服裝和遊戲內顏色 1 到 10：** 配色直接採用遊戲自己的配色檔。
- **擬真算圖：**
  - 陰影、環境光遮蔽、光暈、電影色調。
  - 皮膚次表面散射，以及頭髮和眼睛的著色。
- **動作：** 可播放角色所有的動作清單，並同步播放遊戲的臉部表情（眼睛、嘴巴、眉毛）。
- **物理：** 頭髮、衣服、晃動物理採用遊戲的物理資料，並會跟身體碰撞。
- **桌寵模式：**
  - 角色站在桌面上，背景透明、永遠在最上層。
  - 點其他地方它會出招，按住 W／S 可以前進、後退。
  - 橫向移動模式：A／D 在螢幕上左右走，W 跳、S 蹲。蹲下或跳起時點擊，會出蹲下攻擊或跳躍攻擊。
  - 可以拖曳移動、右鍵拖曳旋轉、滾輪調大小。
  - 「其他角色的招式…」：讓桌寵做其他角色的必殺技、超必殺技、挑釁和勝利姿勢（例如桑吉爾夫發波動拳）。
- **編輯分頁：** 替任何材質試新顏色（黑、金、金屬感、光澤…），只是預覽，不會改動遊戲或模組。顏色依服裝記住，桌寵也會套用。
- **模組編輯器**（主視窗左下獨立啟動按鈕，另開視窗）：不用安裝就能匯入模組（.zip、.rar、.7z）或資料夾（支援身體／衣服、頭髮、頭部、配色預設分件篩選），換色、調整肌膚油光與汗水、設定半透明／隱形（可整個材質或分顏色區域調整透明度、金屬度與光澤），用滑鼠**擦除**不要的衣服部分（可鎖定材質不被擦到），用**噴槍**直接在衣服或皮膚上上色，並支援**服裝融合**（將不同服裝、模組甚至不同角色的身體與衣服合併，提供無縫膨脹、XYZ 位移、逐骨頭微調、一鍵防破圖、自動烘焙配色與保留 chain／Havok 布料物理；「加入部件」只取模組新增的部件，例如鬍子；目標部位選「02 頭髮」（或頭部）時可以只換別的服裝、模組或角色的頭髮，匯出後仍在你正在編輯的服裝槽位；其他角色的身體可以改成這個角色的膚色），再匯出成 Fluffy Mod Manager 模組（可一次匯出到多個槽位）。編輯時模型可以擺成 T 字姿勢。
- **身材調整**（模組編輯器）：胸部、腰、臀部、大腿、小腿、手臂和肩膀；衣服會跟著身體變，布料物理照常運作。
- **遊戲更新後的模組（「工具」分頁）：** 遊戲更新或 Steam 的「驗證檔案完整性」會把遊戲自己的 pak 還原，用 Fluffy Mod Manager 裝的模組就會失效。按一個按鈕就能把 Fluffy 已安裝的模組（也可以勾選 Mods 資料夾裡的模組）放進一個額外的 patch pak，遊戲會優先讀它。不會修改遊戲本身的檔案；按「移除」就會拿掉。
- **遊戲檔案指紋（「工具」分頁）：** 每次開啟遊戲時，自動記錄所有遊戲檔案的指紋（直接用遊戲 pak 本來就有的校驗碼，不用讀檔，不到一秒）。下次快打更新後，會顯示 Capcom 改了哪些檔案；按「影響了哪些模組？」會列出蓋掉這些檔案的模組（Fluffy 已安裝的，或 Mods 資料夾裡全部的模組），讓你知道哪些模組可能需要更新。
- **修復舊匯出檔案（「工具」分頁）：** 在 Havok 布料修正之前用「服裝融合」做的模組，重建的模型上可能還開著服裝原本的布料，在遊戲裡會讓角色出不來或布料亂拉。選擇模組（zip 或資料夾）後，如果有部位需要修復，檢視器會做一份名為「(fixed)」的複本（資料夾和給 Fluffy Mod Manager 用的 zip），關掉布料並讓只靠布料帶動的部件跟著身體動，跟新匯出的結果一樣。你選的原模組不會被修改；以其他作者身體為底的模組（換色、擦除）不會被動到。「修復資料夾裡的所有模組」（或 Fluffy Mods 資料夾裡的所有模組）可以一次檢查很多個模組，之前已經修復過的會跳過。也能修復 SF6 更新後在選角畫面黑屏的模組：這些模組的場景 / user / prefab 檔還是更新前的類別版本，只要檔案除此之外跟遊戲的一樣，修復版就會換成目前的版本（格式真的改變的檔案維持原樣並列出來）。「工具」分頁下方會跳出一次小氣泡提示這個功能。
- **嚴格模式：** 像遊戲一樣，檔案壞掉或缺檔時不顯示模型，並列出原因，方便找出是哪個模組讓角色壞掉。
- **F5 重新載入：** 裝好或改了模組，按一下就更新。
- **介面語言：** 繁體中文和英文。
- **介面大小：** 拖曳左邊面板的右邊緣可以拉寬；「畫面」分頁的「介面」區可以調整文字大小（75% 到 300%）。預設跟隨 Windows 的顯示縮放比例，4K 螢幕也看得清楚。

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
