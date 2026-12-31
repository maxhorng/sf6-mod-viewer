param(
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$Csproj = Join-Path $RepoRoot "src\SF6Viewer.App\SF6Viewer.App.csproj"

if (-not $Version) {
    [xml]$proj = Get-Content $Csproj -Raw
    $Version = $proj.Project.PropertyGroup.Version | Select-Object -First 1
}
if (-not $Version) { throw "Could not determine version from $Csproj" }

$PublishDir = Join-Path $RepoRoot "publish"
$ReleaseDir = Join-Path $RepoRoot "release\SF6ModViewer-v$Version-win-x64"
$ZipPath    = Join-Path $RepoRoot "release\SF6ModViewer-v$Version-win-x64.zip"

if (Test-Path $PublishDir) { Remove-Item $PublishDir -Recurse -Force }

Write-Host "Publishing single-file Release build (v$Version)..."
dotnet publish $Csproj `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $PublishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

$PublishedExe = Join-Path $PublishDir "SF6Viewer.App.exe"
if (-not (Test-Path $PublishedExe)) { throw "Expected $PublishedExe not found" }

# Verify no loose native DLLs were left beside the exe
$LooseDlls = Get-ChildItem $PublishDir -Filter "*.dll"
if ($LooseDlls.Count -gt 0) {
    throw "Unexpected loose DLLs in publish output: $($LooseDlls.Name -join ', ')"
}

if (Test-Path $ReleaseDir) { Remove-Item $ReleaseDir -Recurse -Force }
New-Item -ItemType Directory -Path $ReleaseDir | Out-Null

Copy-Item $PublishedExe (Join-Path $ReleaseDir "SF6ModViewer.exe")

# Build README.txt with verbatim GPL-3.0 license appended so we comply with GPLv3
# without shipping a standalone generic-hash LICENSE.txt that trips VirusTotal on Nexus.
$ReadmeBody = @"
SF6 Mod Viewer v$Version  -  https://github.com/maxhorng/sf6-mod-viewer
=====================================================================

[English]
1. Unzip this folder anywhere (outside your Street Fighter 6 game folder).
2. Run SF6ModViewer.exe (self-contained single-file portable executable; no .NET install needed).
   The Street Fighter 6 folder is found automatically (or pick it in the Tools tab).
3. If Windows shows "Windows protected your PC", click "More info" ->
   "Run anyway" (the program is not code-signed; full source code is public on GitHub).

Mouse: left drag = orbit, right drag = pan, wheel = zoom, F5 = reload.
Interface size: drag the left panel's right edge to widen it. View tab >
Interface sets the text size (default: follows Windows' display scaling, for 4K).
Desktop pet: the big blue button at the bottom left. Right-click the pet for
its menu. "Side-scrolling mode" there: A/D walk left/right, W jump, S crouch,
click anywhere else to attack. "Choose a motion / pose..." in the menu
lists every motion: play one in a loop, or hold one frame as a fixed pose.
"Other fighters' moves..." plays another fighter's special moves, supers,
taunts and win poses on this one.

In-Game View (green button at the bottom left): shows the character in Street Fighter 6's
own engine, inside the viewer's window. Costume, color, move and edits follow by themselves.
It needs REFramework, downloaded once after asking (yours is used if you have it). Everything
it puts in the game folder is removed when the game closes. Close the game before starting it.

Mod Editor (standalone button above Desktop Pet, or Edit tab):
- Import a mod (.zip, .rar, .7z) or folder without installing it (with part filters for
  Body/Clothes, Hair, Head, and Color presets), or edit a vanilla costume.
- Edit colors, metal, gloss, skin shine and sweat, and opacity (see-through or 0% hidden),
  for a whole material or for each of its color regions.
- Erase mode (Edit tab): rub out unwanted parts of the clothes with the mouse.
  "Lock" next to a material keeps the eraser off it.
- Body shape: bust, waist, hips, thighs, calves, arms and shoulders; the clothes follow.
- Paint mode (Edit tab): airbrush color onto the clothes or skin.
- Outfit Fusion (Fusion tab): combine body and clothing meshes from different
  mods, costumes or fighters, with seam-safe inflate, XYZ offset, one-click Auto Anti-Clipping,
  color preset baking, and chain / Havok cloth physics preservation.
  "Add pieces" adds only a mod's new pieces (a beard, pubic hair...) to the current costume.
- Export for Fluffy Mod Manager ("Complete mod" or "Recolor only", folder or .pak).
  "Color N only" changes only one color number's preset.
  Export to several slots at once; each mod's name ends in " C<n>".

Mods stopped working after a game update (or Steam's "Verify integrity")?
Tools tab > "Mods after a game update": "Put the mods in" puts Fluffy's installed
mods into one extra pak the game reads first (close the game first; do it again
after changing mods in Fluffy). "Remove" takes it away; game files are not changed.

After an SF6 update, Tools tab > "Game file fingerprint" shows which game files
Capcom changed, and "Which mods does it affect?" lists the mods that replace them.

Tools tab > "Repair an older export": a mod made with Outfit Fusion before the
Havok cloth fix (the character doesn't show up, or the cloth stretches in game).
Pick it, and a repaired "(fixed)" copy for Fluffy goes into the export folder.
"Repair every mod in a folder" (or in Fluffy's Mods folder) checks many at once.
It also repairs mods that black-screen at character select after an SF6 update
(scene / user / prefab files with class versions from before the update).

Updates: at startup the program asks GitHub whether a newer version exists
(turn it off in the Tools tab). "Update now" downloads it from GitHub, checks
its SHA-256, replaces the program and restarts; your settings are kept.

Links:
- GitHub: https://github.com/maxhorng/sf6-mod-viewer
- Discord: https://discord.gg/wFMcB7zFwX
- Ko-fi: https://ko-fi.com/92liang
- Frame Beat Trainer (SF6 rhythm combo trainer): https://github.com/maxhorng/Frame-Beat-Trainer

This is an unofficial fan-made tool, not affiliated with Capcom.
It contains no game files. Licensed under GPL-3.0 (see full license text below);
source code: https://github.com/maxhorng/sf6-mod-viewer

[中文]
1. 把這個資料夾解壓到任何地方（請勿放在遊戲目錄內）。
2. 執行 SF6ModViewer.exe（獨立單檔免安裝版，無需額外安裝 .NET）。
   程式會自動找到快打旋風 6 的資料夾，找不到的話可以在「工具」分頁手動選擇。
3. 如果 Windows 顯示「Windows 已保護您的電腦」，請按「其他資訊」→「仍要執行」。
   出現這個訊息是因為程式沒有數位簽章，完整原始碼皆公開於 GitHub。

滑鼠：左鍵拖曳旋轉、右鍵拖曳平移、滾輪縮放、F5 重新載入。
介面大小：拖曳左邊面板的右邊緣可以拉寬；「畫面」分頁的「介面」區可以調整文字大小
（預設跟隨 Windows 的顯示縮放比例，4K 螢幕也適用）。
桌寵模式：左下角的藍色大按鈕。在桌寵身上按右鍵可以打開選單，
選單裡的「橫向移動模式」：A／D 左右走、W 跳、S 蹲，點其他地方攻擊。
選單裡的「選擇動作／姿勢…」列出所有動作：可以重複播放，或停在一格當成固定姿勢。
選單裡的「其他角色的招式…」可以讓桌寵做其他角色的必殺技、超必殺技、挑釁和勝利姿勢。

遊戲實機畫面（左下角的綠色按鈕）：在檢視器視窗裡，用快打旋風 6 自己的引擎顯示角色，
服裝、顏色、動作和你的編輯都會自動跟上。需要 REFramework，第一次會先詢問再自動下載
（本來就有裝的話會直接使用你的）。關閉遊戲後，放進遊戲資料夾的檔案會全部移除。
使用前請先關閉遊戲。

模組編輯器（左下獨立「模組編輯器」按鈕，或「編輯」分頁）：
- 不用安裝就能匯入模組（.zip、.rar、.7z）或資料夾（支援身體／衣服、頭髮、頭部、配色預設分件篩選），
  也可以直接編輯原版服裝。
- 調整顏色、金屬感、光澤、肌膚油光和汗水，以及不透明度（半透明，0% 隱形），
  可以整個材質一起改，也可以分顏色區域個別改。
- 擦除模式（「編輯」分頁）：用滑鼠像橡皮擦一樣擦掉不要的衣服部分。
  材質旁的「鎖定」按鈕可以讓它不被擦掉。
- 身材調整：胸部、腰、臀部、大腿、小腿、手臂和肩膀，衣服會跟著變。
- 噴槍上色（「編輯」分頁）：用噴槍直接在衣服或皮膚上上色。
- 服裝融合（「服裝融合」分頁）：將不同模組、服裝或角色的身體與衣服合併，
  支援無縫膨脹、XYZ 位移、一鍵防破圖、自動烘焙配色與保留 chain／Havok 布料物理。
  「加入部件」只把模組新增的部件（鬍子、陰毛……）加到目前的服裝。
- 匯出成 Fluffy Mod Manager 模組（「完整模組」或「只有調色」，支援資料夾與 .pak）。
  「只改顏色 N」只會修改該顏色編號的預設檔。
  可以一次匯出到多個槽位，模組名稱後面會加上「 C<n>」。

遊戲更新（或 Steam「驗證檔案完整性」）後模組失效？
「工具」分頁 →「遊戲更新後的模組」：按「放入模組」就會把 Fluffy 已安裝的模組放進一個
遊戲會優先讀取的額外 pak（請先關閉遊戲；在 Fluffy 改過模組後要再按一次）。
按「移除」就會拿掉，不會修改遊戲本身的檔案。

快打更新後，「工具」分頁 →「遊戲檔案指紋」會顯示 Capcom 改了哪些遊戲檔案，
按「影響了哪些模組？」會列出蓋掉這些檔案的模組。

「工具」分頁 →「修復舊匯出檔案」：修正 Havok 布料修正之前用「服裝融合」做的模組
（遊戲裡角色出不來或布料亂拉）。選擇模組後，會在匯出資料夾做一份給 Fluffy 用的「(fixed)」修復版。
「修復資料夾裡的所有模組」（或 Fluffy Mods 資料夾）可以一次修復很多個。
也能修復 SF6 更新後在選角畫面黑屏的模組（更新前做的場景 / user / prefab 檔）。

更新：程式啟動時會到 GitHub 檢查有沒有新版本（可以在「工具」分頁關掉）。
按「立即更新」會從 GitHub 下載、核對 SHA-256 後替換程式並重新啟動，設定都會保留。

相關連結：
- GitHub：https://github.com/maxhorng/sf6-mod-viewer
- Discord 社群：https://discord.gg/wFMcB7zFwX
- Ko-fi 贊助：https://ko-fi.com/92liang
- Frame Beat Trainer（SF6 節奏連段練習器）：https://github.com/maxhorng/Frame-Beat-Trainer

本工具是非官方的玩家自製工具，與 Capcom 無關，也不含任何遊戲檔案。
以 GPL-3.0 授權（見下方完整授權條文），原始碼：https://github.com/maxhorng/sf6-mod-viewer
"@
$LicenseText = (Get-Content (Join-Path $RepoRoot "LICENSE") -Raw -Encoding UTF8).TrimEnd()

$CombinedReadme = $ReadmeBody + "`r`n`r`n=====================================================================`r`nLICENSE (GNU GENERAL PUBLIC LICENSE Version 3)`r`n=====================================================================`r`n`r`n" + $LicenseText + "`r`n"
[System.IO.File]::WriteAllText((Join-Path $ReleaseDir "README.txt"), $CombinedReadme, [System.Text.UTF8Encoding]::new($false))

if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }
Compress-Archive -Path $ReleaseDir -DestinationPath $ZipPath -CompressionLevel Optimal

Write-Host "Packaged: $ZipPath"
Get-ChildItem $ReleaseDir | Select-Object Name, Length | Format-Table -AutoSize
