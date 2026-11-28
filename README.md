# PipSentry

[![build](https://github.com/iskshadow195563/PipSentry/actions/workflows/build.yml/badge.svg)](https://github.com/iskshadow195563/PipSentry/actions/workflows/build.yml)

Windows 視窗監控小工具。把某個視窗（或螢幕）的一塊畫面釘在最上層，掛機時不用切回去看進度。

![深色](docs/screenshot-dark-en.png)

## 能做什麼

- 抓背景視窗，被其他視窗蓋住也抓得到（Windows Graphics Capture）
- 只框畫面的一小塊，之後換解析度會自動換算
- 懸浮窗無邊框、置頂，可調透明度、滑鼠穿透、貼齊角落、尺寸預設
- 深色／淺色，繁中／簡中／英文
- 免安裝單檔 exe，或 MSI 安裝

## 需求

Windows 10 2004（19041）以上、Windows 11，x64。不用另外裝 .NET。

## 用法

1. 開程式，左邊清單選要看的視窗
2. 只看局部就切「自訂區域」，按「框選區域」，拖一個範圍後按 Enter
3. 按「開始監控」

滑鼠移到懸浮窗上會出現工具列，右鍵有貼齊、大小、穿透、截圖。

## 快捷鍵

| 按鍵 | 作用 |
| --- | --- |
| `Ctrl+Alt+M` | 顯示／隱藏監控窗 |
| `Ctrl+Alt+P` | 暫停／繼續 |
| `Ctrl+Alt+S` | 截圖（存到「圖片\PipSentry」） |
| `Ctrl+Alt+R` | 回設定 |
| `Ctrl+Alt+T` | 點擊穿透 |
| `F5` | 重新整理視窗清單 |

設定在 `%LOCALAPPDATA%\PipSentry\settings.json`。

## 限制

- **獨佔全螢幕抓不到**：這種模式遊戲直接輸出到螢幕、繞過 DWM，而擷取讀的是 DWM 合成結果，所以沒有畫面可拿。請改用無邊框視窗，或對遊戲 exe → 內容 → 相容性 → 勾「停用全螢幕最佳化」。
- **防截圖**：部分遊戲會設 `WDA_EXCLUDEFROMCAPTURE`，無邊框也一樣黑。程式偵測到連續黑畫面會提示一次，但不會去繞過它。
- 最小化的視窗抓不到
- 有些程式自己畫在子視窗上（例如部分 Android 模擬器），會是黑畫面
- 抓需要管理員權限的視窗時，PipSentry 也要用同樣權限開

## 背景不要停

掛機時遊戲切到背景常被降頻或停止更新，程式提供四個開關：

- 保持來源持續更新：監控期間讓 DWM 一直合成來源視窗
- 防止系統休眠：`SetThreadExecutionState`
- 停用視窗遊戲最佳化：對目標 exe 寫 `SwapEffectUpgradeEnable=0`，改完要重開遊戲
- 強制重繪目標：每秒送一次 `RedrawWindow`，對老式視窗有用

## 更新與版本

標題列的齒輪（或托盤的「設定」）會開設定視窗：目前版本、啟動時只提示的檢查開關、版本清單與發行說明。

- 啟動時只會跳一次提示，不會自動下載或安裝。
- 版本清單可選任一版本（含舊版）再按「下載並安裝」；選到舊版時按鈕會標示「降級」。
- 免安裝版會在下載後替換執行檔並重新啟動；安裝版交給 msiexec（會跳 UAC）。

## 效能

從 1.7.2 起，懸浮窗會直接顯示 WGC 的 GPU 紋理，截圖時才讀回當下顯示的完整畫面。圖形環境不支援共用紋理時會切換為點陣圖。GDI 相容模式會依目標幀率調整縮放品質。設定視窗的預覽和命令列基準測試使用 CPU 點陣圖。

### 先前版本的 CPU 回讀實測

實測環境：Windows 11 x64、3840×2160（150% 縮放）、32 執行緒。全部用內建的 `--bench`（每場景 10 秒）量測，數字為三次中的穩定值。

| 場景 | 修改前 | 修改後 |
| --- | --- | --- |
| 整窗監控 4K @30 | 23.6 fps / 745 MB/s / 17.0% 單核 | 26.0 fps / 17.5 MB/s / 8.9% 單核 |
| 整窗監控 4K @60 | 51.7 fps / 1,637 MB/s / 28.4% 單核 | 51.9 fps / 35.0 MB/s / 13.1% 單核 |
| 區域 640×360 @60 | 51.6 fps / 45.4 MB/s / 11.6% 單核 | 51.9 fps / 34.9 MB/s / 4.4% 單核 |
| 預覽（4K 視窗） | 550 MB/s / 13.1% 單核（20 fps、全尺寸） | 5.2 MB/s / 3.1% 單核（15 fps、429×252） |
| 懸浮窗隱藏 | 5.5% 單核（背景仍擷取） | 0 MB/s、約 1–2% 單核（停止擷取） |
| 啟動到視窗出現 | 611–673 ms | 614–671 ms |

- MB/s 表示基準測試回呼收到的像素資料量。懸浮窗的 GPU 顯示效能需另外量測。
- GPU：`GPU Engine(*)` 計數器，3D 引擎由約 6.7% 降到 0.47%。
- 記憶體：擷取 10 秒後 working set 約 123–125 MB；連續 120 秒同負載仍是 125 MB（未成長）。
- 預覽的「修改前」是用 20 fps 全尺寸擷取代替（舊版沒有輸出上限）。

### 做了什麼

1. **只回讀顯示尺寸**：監控窗與預覽各自回報實際像素大小，擷取引擎用 Direct2D 在 GPU 縮到該尺寸再回讀。4K 全窗從每幀 33 MB 降到 0.7 MB。
2. **預覽改為 15 fps**（原 20）並套用同一縮放。
3. **主視窗隱藏或最小化時停止預覽擷取**，回到前景再由 `ShowShell` 重新開始。
4. **懸浮窗隱藏時停止出幀並關掉統計計時器**；工作階段保留（維持 DWM 合成），但不做複製。
5. 修掉 i18n 資源鍵衝突：`Live` 同時是主題色與字串，會讓 LIVE 標籤丟例外、連續跳錯誤通知。

### 取捨與假設

- 縮放用 GPU 線性取樣，4K → 560 的文字邊緣比原生略軟；要看原始像素請拉大監控窗或改用區域模式。
- 擷取上限跟著監控窗的實體像素走；視窗比上限大時由 WPF 再放大，可能有一次二次縮放。
- D2D 建立失敗（舊驅動、WARP 環境）會自動退回原本的全尺寸回讀，功能不變、只是變慢。
- 整窗 4K @60 仍是約 52 fps，這是 WGC 出幀節奏加上 WPF 上傳的限制，沒有為此改架構。
- 背景「保持來源持續更新」開啟時，工作階段不會關閉，只是不出幀；所以隱藏狀態仍會看到 1–2% 的 CPU。

### 怎麼自己量

```powershell
# 10 秒，整窗 4K，上限 560x315（模擬小監控窗）
PipSentry.exe --bench report.txt --fps 60 --scale 560x315

# 區域模式
PipSentry.exe --bench report.txt --fps 60 --scale 560x315 --region 1200,600,640,360

# 暫停狀態（模擬隱藏）
PipSentry.exe --bench report.txt --fps 60 --paused

# 抓一張畫面上限後的畫面，檢查縮放品質
PipSentry.exe --grab out.png --scale 560x315 --region 1200,600,960,540
```

## 發行簽章

未簽章的 exe／MSI 會讓 Windows 顯示「不明的發行者」，因為檔案沒有受信任 CA 的 Authenticode 簽章，這跟專案名稱無關。

本專案已備好簽章流程（`sign.ps1`、`build.ps1 -Sign`、CI 的選用 secret），但憑證要自己取得：Azure Trusted Signing（約 US$9.99/月）、OV／EV 憑證，或開源專案可申請 SignPath Foundation。自簽憑證只對自己或已信任該憑證的機器有效。

完整做法與費用比較見 [docs/SIGNING.md](docs/SIGNING.md)。

## 建置

```powershell
./build.ps1
```

需要 .NET 8 SDK；打包 MSI 另外需要 WiX 5。輸出在 `dist/`。

測試：

```powershell
dotnet test tests/PipSentry.Tests/PipSentry.Tests.csproj -c Release
```

CI 在 `.github/workflows/build.yml`：push 到 main 時建置、跑測試、產出免安裝 exe 與 MSI。

## 授權

MIT。設計上參考過 OnTopReplica、WindowTop、OBS 的做法，沒有使用它們的程式碼。
