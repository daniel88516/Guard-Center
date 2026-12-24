# Guard Center

## 快速開始：直接執行 exe，或用 build.bat 建置

**Guard Center 可打包成單一 `Guard Center.exe`，在 Windows x64 上直接啟動；也可以下載原始碼，雙擊 `build.bat` 自行產生這個 exe，不必安裝或開啟 Visual Studio。**

### 已取得建置完成的 exe

直接雙擊單檔版本的 `Guard Center.exe` 即可使用，不需要另外安裝 .NET Desktop Runtime 或 SDK。
首次啟動會自動把內含的必要元件展開至使用者的 `%LOCALAPPDATA%\Guard Center\Portable`，再開啟主程式。

### 從原始碼產生 exe

1. 下載此 Repository 的 ZIP 並完整解壓縮，或使用 Git clone。
2. 如果電腦尚未安裝 SDK，從 [Microsoft 官方下載頁](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) 安裝 **.NET 10 SDK 的 Windows x64 版本**。
3. 雙擊專案根目錄的 [`build.bat`](build.bat)，等待建置完成；也可以在 PowerShell 執行：

   ```powershell
   .\build.bat
   ```

4. 開啟 `dist`，執行裡面的 **`Guard Center.exe`**。`dist` 只有這一個檔案，可以單獨複製給其他 Windows x64 使用者；建置也會同步更新根目錄的同名 exe。

建置需要的 NuGet 套件與發布用執行元件會由 .NET 自動下載，第一次建置請保持網路連線。
訊息中的 `restore` 是取得專案相依套件的正常步驟。
建置訊息使用英文，結束後視窗會保留結果，按任意鍵才關閉。

### 如果提示缺少元件

| 提示或情況 | 處理方式 |
| --- | --- |
| 找不到 `dotnet`，或顯示未安裝 .NET SDK | 安裝上方官方連結中的 .NET 10 SDK，完成後重新開啟 `build.bat`。 |
| 套件下載失敗或無法連線至 NuGet | 確認網路連線與 NuGet 來源可用，再執行 `build.bat`；相依套件會自動重新取得。 |
| 使用 UAC Guard 等功能時提示需要額外元件 | 依該模組的設定／安裝提示補齊必要元件，並在需要時完成 Windows UAC 授權。硬體功能亦需相容的裝置與驅動。 |

上述單檔使用方式適用於 `build.bat` 產生的 `dist\Guard Center.exe`。
一般 `dotnet build` 的輸出仍需搭配其附檔與 .NET Desktop Runtime。
目前 GitHub 的 Download ZIP 提供原始碼，尚無公開 Releases 成品；可依上方步驟自行建置。

---

## 專案介紹

Guard Center 是一套專為 Windows 設計的桌面系統工具，將日常使用電腦時分散在 Windows、驅動程式、控制台與不同應用程式中的功能集中到同一個介面。

它目前包含：

- Audio Guard
- Device Guard
- Keyboard Guard
- Game Helper
- App Guard
- Link Guard
- Display Guard
- Power Guard
- UAC Guard
- VSR Guard
- GPU Guard
- Health Guard

Guard Center 採用 **C# / .NET 10 / WPF** 開發。

---

# 給 AI 的接手說明

這份 README 同時是專案的進度報告。接手時先讀這一節與下面的「更新進度」，各功能的行為寫在「主要功能」之後。
改完程式後，請同時更新「更新進度」與對應的功能說明。

## 原則

- **常駐、輕量**：Guard Center 整天在背景執行，不能佔用太多資源。能由 Windows 通知的就不要輪詢；必須定時檢查時，間隔要拉長。加入新功能前後都要量閒置 CPU 與記憶體。
- **不阻塞介面**：硬體命令、關閉程序、掃描 App 都在背景執行。
- **只回報，不擅自修改**：GPU Guard 與 Health Guard 只讀取與提醒；會改動系統的功能，必須由使用者自己開啟。
- **版本交給 Git**：不在本機另外保留 v1、v2 或舊的 exe。

## 程式碼地圖

啟動流程：`src\App.xaml.cs` → `GuardCenterController`（建立所有模組、設定與系統匣）→ `MainWindow`（畫面）。

| 位置（`src\` 底下） | 內容 |
| --- | --- |
| `Shared\GUI.cs` | 控制器、系統匣選單與大部分頁面，約 11,000 行。`SelectModule` 決定每個頁面編號對應的畫面 |
| `Shared\GpuGuardUI.cs`、`HealthGuardUI.cs`、`LinkGuardUI.cs`、`DeviceGuardWindows.cs` | 各自獨立的頁面與視窗 |
| `Shared\Settings.cs` | 所有設定的讀寫（`settings.ini`） |
| `Shared\SystemEventSource.cs`、`RegistryKeyWatcher.cs` | 訂閱系統記錄事件、登錄檔變更；新功能優先使用這兩個，不要自己輪詢 |
| `Shared\MemoryTrimmer.cs`、`CrashGuard.cs`、`AppLog.cs` | 歸還記憶體、閃退後重新啟動、記錄檔 |
| `Shared\Applications\` | App 清單、辨識與操作，App Guard、Game Helper 與 Link Guard 共用 |
| `Modules\<名稱>\` | 每個 Guard 的邏輯，不含設定頁面 |
| `Modules\PowerGuard\PowerModeProfiles.cs`、`PowerModeRemote.cs` | 性能模式與 `power-mode.ps1` 的 Named Pipe |
| `Tools\PortableLauncher\`、`Tools\UacGuardHost\` | 單檔啟動器、UAC Guard 的受保護監護程式 |
| `GuardCenter.Tests\` | 自製測試程式，不使用測試框架 |

執行中的設定、記錄檔與狀態在 `%LOCALAPPDATA%\Guard Center\Portable\State\Shared`。

## 測試與部署

```powershell
dotnet build "src\GuardCenter.Tests\GuardCenter.Tests.csproj" -c Release
& "src\GuardCenter.Tests\bin\Release\net10.0-windows\GuardCenter.Tests.exe"
```

- 不加參數是完整測試，約 10 秒。加上名稱只跑一部分，例如 `resident-cost-test`、`main-window-page-test`；完整清單在 `GuardCenter.Tests\Program.cs`。
- `main-window-page-test` 不在完整測試內，修改頁面程式後要另外執行。
- 名稱含 `live` 的測試與 `write-current` 會讀取或操作真正的系統與硬體，需要時才執行。
- `health-guard-page-snapshot <png>` 與 `gpu-guard-page-snapshot <png>` 可以把頁面畫成圖片檢查。
- 版本由 `src\Directory.Build.props` 在建置時自動產生，不用手動修改。先提交再建置，設定頁面顯示的提交編號才會正確。
- 部署：測試通過後執行 `build.bat --no-pause`，關閉執行中的 Guard Center，再開啟新的 `Guard Center.exe`。
- 重新啟動 Guard Center 時，Audio Guard 可能依設定把音量歸零，性能模式會回到開機預設。先確認沒有正在播放的聲音，並避免不必要的重新啟動。

## 容易出錯的地方

- 測試不能建立真正的 `App`：它會叫出執行中的 Guard Center，或啟動所有模組。
- 頁面程式在 `await` 之後，要先確認使用者還在同一頁、視窗還沒關閉，並處理例外；`async void` 漏掉的例外會讓整個程式結束。
- 有些桌面 App 會讓子程序看到自己專用的登錄檔與 AppData。從這類 App 部署時，請透過 `explorer.exe` 啟動 Guard Center。
- 修改檔案時保留原本的換行格式與 BOM。
- `AGENTS.md`、`settings.ini` 與 exe 不放進 Git。這個 repo 是公開的，不要寫入個人資料或密碼。

## 評估過但沒有做

- 真的關閉主視窗來節省記憶體：實測 146 MB → 145 MB，沒有效果。
- 快速切換預設音訊裝置、管理系統匣圖示：已有專門的工具，目前沒有需求。

---

# 更新進度

## 2026-12-24

- GPU Guard 的驅動事件與 Health Guard 的問題列表有高度上限，內容較多時在框內捲動，不再把頁面一直拉長。
- 滑鼠停在可以捲動的文字框或清單裡時，滾輪只捲動那個框，捲到頂或底也不會帶動外面的頁面。內容短到不需要捲動的框，滾輪仍會捲動頁面。

## 2026-12-22

**資源用量**（閒置在系統匣、尚未開過主視窗，於開發機實測）

| 項目 | 更新前 | 更新後 |
| --- | --- | --- |
| CPU（單一核心） | 2.62% | 0.24% |
| 記憶體（Private） | 173 MB | 24 MB |

做法是把固定間隔的輪詢改成由 Windows 主動通知，並把啟動掃描用掉的記憶體還給系統。

**新增**

- GPU Guard：記錄 NVIDIA 驅動重置與錯誤，並在虛擬記憶體快用完時提醒。
- Health Guard：列出只寫在系統記錄裡的問題，包括電腦剛睡著就被喚醒。
- Power Guard 性能模式與 `power-mode.ps1`。
- 系統匣的螢幕亮度滑桿。
- 單檔版內建 gsudo 安裝檔，新電腦初始化不需要網路。
- 閃退後自動重新啟動；記錄檔跨版本保留。
- 設定頁面的 About 顯示版本：建置日期與 Git 提交編號。
- GPU Guard 的驅動事件與 Health Guard 的問題改用彩色文字列出，可以直接選取複製。

**修正**

- App Guard 重新啟動 App 時，會等舊的程序關閉後才啟動新的；過程中視窗仍可操作，並會先要求確認。
- UAC Guard 的 Codex 模式不再每 5 秒啟動一次 PowerShell（約占單一核心 8%）。
- UAC Guard 操作後若狀態查詢逾時，不再造成整個程式結束。
- 切換授權模式時，如果原本的管理員工作階段沒有終止，會明確告知。
- VSR Guard 或 UAC Guard 的結果較晚回來時，不再蓋掉目前開啟的頁面或狀態列。
- Display Guard 會重試短暫的 DDC/CI 傳輸錯誤，每台螢幕一次只送一個命令。
- 一個無法存取的資料夾不再讓整個 App 清單變成空白。
- 設定檔先寫入暫存檔再取代，避免寫到一半時損壞。

**其他**

- 從 .NET 8 升級到 .NET 10。
- 移除 21 個沒有使用的方法。

**已知限制**

- 開過主視窗後，記憶體會停在約 96 MB。實測關閉視窗與隱藏視窗幾乎沒有差別，因此維持隱藏。
- 滑桿的滑鼠滾輪測試需要測試視窗沒有被遮住；開始功能表開著時會失敗。

---

# 主要功能

## Audio Guard

Audio Guard 用來管理 Windows 音訊 Session，以及在音訊裝置切換時執行保護動作。

### App Mixer

App Mixer 會列出目前存在的 Core Audio Session。

你可以針對不同應用程式：

- 調整音量
- 靜音 / 取消靜音
- 查看目前正在使用音訊的程式

如果某個程式沒有出現在列表中，先讓該程式播放一次音訊，再回到 Audio Guard。

Guard Center 只會在需要時更新音訊 Session，避免單純瀏覽介面時持續執行不必要的重型操作。

---

## Audio Zero Guard

Audio Zero Guard 是裝置切換保護功能。

例如：

1. 原本使用耳機。
2. 耳機突然拔除。
3. Windows 自動切換到喇叭。
4. 新的輸出裝置可能保留原本的高音量。
5. Audio Zero Guard 偵測到音訊拓樸改變後，立即執行設定的保護。

可選功能：

### Set mute

音訊裝置切換後，將目前播放裝置設為靜音。

### Set volume to 0

音訊裝置切換後，將播放裝置 Master Volume 設成 `0`。

### Zero audio when enabled

開啟 Audio Guard 時立即執行一次目前設定的保護。

### React to property changes

除了裝置增加、移除與切換之外，也將驅動程式或 Audio Endpoint 的屬性變化視為需要重新套用保護的事件。

### Safety check

裝置變化由 Windows 即時通知 Audio Guard，不需要持續輪詢。這裡設定的是通知遺漏時的備援檢查間隔。

單位為秒。

### Retry delays

設定裝置切換後的補充檢查時間。

部分 Windows 音訊驅動不會在裝置切換瞬間立即完成所有狀態更新，因此 Guard Center 可以稍後再次執行保護。

---

# Device Guard

Device Guard 用來檢查 Windows 硬體與 PnP 裝置狀態。

它分成三個部分：

1. 目前可偵測裝置
2. 電腦核心硬體
3. 輸入裝置堆疊

---

## 目前可偵測裝置

列出 Windows 現在仍能辨識到的 PnP 裝置，例如：

- Bluetooth Adapter
- USB Camera
- USB Audio
- 其他可重新啟動的 PnP Device

Guard Center 可以對指定裝置執行重新啟動，用來處理某些：

- 裝置卡死
- 驅動短暫異常
- USB 裝置沒有正常工作
- Bluetooth / Camera / Audio 裝置需要重新初始化

的情況。

---

## 電腦核心硬體

Guard Center 會從整個 Windows 裝置樹判斷主要硬體能力，例如：

- Bluetooth
- Graphics
- Network
- Audio
- Camera
- USB

並區分：

- 正常
- 異常
- Disabled
- Missing
- Driver required
- Restart required
- Unsupported
- Ambiguous identity

等狀態。

修復操作具有風險等級：

- Low
- Medium
- High
- Critical

較高風險的修復不會在沒有明確授權的情況下直接執行。

部分裝置修復可能需要系統管理員權限、重新啟動 Windows，或重新安裝驅動程式。

---

## 輸入裝置堆疊

這個區域主要用來檢查特殊 Keyboard / Mouse Input Stack。

目前包含對：

- Interception
- HuaJuan 相容層
- Windows Input Device
- Device Namespace

等項目的檢查。

Guard Center 會盡量依照硬體身分辨識輸入裝置，而不是依賴可能隨重新插拔而改變的 Windows Device Number。

---

# Keyboard Guard

Keyboard Guard 將幾個 Windows 中很分散、但經常影響實際使用體驗的鍵盤功能集中管理。

## Disable Shift + Space width toggle

Microsoft 注音等中文輸入法中：

`Shift + Space`

可能會切換：

- 全形
- 半形

開啟此功能後，Guard Center 會阻止這個「全形 / 半形切換行為」。

Shift 與 Space 本身仍然會正常傳給目前程式，因此不會直接把這兩個按鍵封鎖。

支援 Microsoft 與 ASUS 的中文輸入法。設定被改動時由 Windows 通知 Guard Center 改回來，另外每 10 秒備援檢查一次。

## 停用連按五次 Shift 啟動相黏鍵

停用 Windows 的：

**連續按五次 Shift → Sticky Keys**

快捷鍵。

這不會停用 Shift 本身，也不會影響：

- Shift + 字母
- Ctrl + Shift
- 遊戲中的 Shift 操作

Guard Center 只修改 Sticky Keys 的快捷鍵行為。

## Windows keyboard settings

可以直接開啟 Windows：

- Typing Settings
- Language Settings

不用自己在 Windows Settings 裡尋找。

---

# Game Helper

Game Helper 提供一些與遊戲操作相關的系統功能。

## Screen Crosshair

可以在螢幕中央顯示 FPS 準心。

Crosshair：

- 永遠置頂
- 背景透明
- 滑鼠穿透
- 不攔截遊戲滑鼠操作

可以從 Guard Center 主介面控制，也可以直接從系統匣切換：

`Screen crosshair: On / Off`

## Only show in selected apps

Crosshair 可以限制為：

**只有指定程式位於前景時才顯示。**

例如只加入：

`game.exe`

之後，在桌面、瀏覽器或其他程式中就不會出現 Crosshair。

## Keep Enhance pointer precision off

Windows 的：

**Enhance pointer precision**

就是 Windows Mouse Acceleration。

開啟這個 Guard 後：

1. Guard Center 會立即將 Enhance pointer precision 關閉。
2. 之後每 30 秒重新檢查。
3. 如果其他程式重新打開 Mouse Acceleration，Guard Center 會再次關閉。

這是一個全域設定，不綁定單一遊戲。

---

# Game Protection Settings

Game Helper 可以針對個別遊戲建立 Protection Profile。

每個 App 可以獨立設定。

目前包含：

### Windows Key Protection

遊戲執行時封鎖 Windows Key，避免誤觸跳回桌面。

### Right Ctrl + D

提供遊戲期間的特殊 Show Desktop 行為。

### Input Method Protection

針對遊戲控制 Microsoft ENG / Windows Input Method 行為，避免遊戲期間輸入法突然切換。

## Manage apps

Game Helper 的 App 管理分成：

### Protected apps

已經加入 Game Protection 的 App。

### All apps

Guard Center 會從 Windows 已安裝程式、Start Menu 等來源建立 Application Catalog。

第一次切換到 All apps 時才進行背景載入，不會因為單純開啟 Game Helper 就掃描整台電腦。

新增 App 後，即可設定各項 Game Protection。

---

# App Guard

App Guard 是 Guard Center 的應用程式管理中心。

它會整合不同來源建立 Application Catalog，例如：

- Windows Registry
- Start Menu
- Installed Apps
- Steam
- Executable information

Guard Center 會盡量將實際上屬於同一個應用程式的不同來源資料合併，而不是直接顯示大量重複項目。

## App 資訊

展開 App 後，可以查看例如：

- App Name
- Publisher
- Executable Path
- Install Location
- Source
- Running State
- Uninstall information

## App 操作

依照該 App 可以取得的資訊不同，可以執行：

- Open、Run as admin
- Restart
- Terminate
- Location、Copy path
- Modify/repair
- Uninstall

### Restart

關閉該 App，等它的程序結束後再重新啟動。

App 內未儲存的內容會遺失，因此執行前會要求確認。

### Terminate

只會針對符合該 Executable Path 的 Process 執行終止。

執行前會再次要求確認。

Guard Center 不允許從 App Guard 終止 Guard Center 自己。

### Uninstall

如果 Windows Application Catalog 中存在有效 Uninstall Command，就可以從 App Guard 啟動該解除安裝流程。

執行前同樣會要求確認。

---

# Explorer Integration

App Guard 可以加入 Windows Explorer 右鍵選單。

開啟：

**Shortcut right-click entry**

後，Guard Center 會為：

- `.exe`
- `.lnk`

加入 Guard Center 入口。

之後可以直接在 Explorer 中選擇程式並交給 App Guard 處理。

關閉後會移除這個整合。

---

# Link Guard

Link Guard 用來建立應用程式之間的啟動與存活關係。

適合兩個需要一起執行的程式。

例如：

```text
Game.exe → Helper.exe
```

當 Game 啟動後，自動啟動 Helper。

## One-way

```text
A → B
```

意思是：

> A 執行時，B 必須一起執行。

但是：

> 單獨執行 B 不會啟動 A。

例如：

```text
Game.exe → MonitoringTool.exe
```

## Bidirectional

```text
A ↔ B
```

雙向連結。

啟動任何一邊，都會自動啟動另一邊。

## 每條 Rule 可獨立設定

每個 Link Rule 可以獨立控制：

- Enabled
- One-way / Bidirectional
- 是否透過 gsudo 啟動
- Linked App 的結束行為
- 是否持續維持 Linked App 執行
- Launch Delay

因此不同應用程式組可以使用完全不同的行為。

## Manage linked apps

選擇：

**Manage apps**

後有兩個頁籤：

### All apps

列出 Application Catalog 中的 App。

選擇 Trigger App 後，再選擇要和它連動的 App。

### Linked apps

顯示目前已經建立的 Link Rule，可以查看與修改現有關係。

---

# Display Guard

Display Guard 用來控制支援的實體螢幕。

依照顯示器與驅動程式能力不同，Guard Center 可能透過例如：

- DDC/CI
- WMI
- Windows Display APIs

取得硬體控制能力。

並不是所有顯示器都支援所有功能。

## Brightness

如果螢幕支援 Hardware Brightness，可以直接從 Guard Center 調整亮度。

支援：

- Slider
- `+`
- `−`

按鈕可以以 1% 為單位調整。

## Contrast

如果顯示器提供 Contrast Control，也可以從 Guard Center 調整。

沒有提供 Contrast Control 的螢幕不會強行顯示這項功能。

# Multi-monitor Sync

如果同時有多台支援的螢幕，可以使用：

- Sync Brightness
- Sync Contrast

一次調整所有支援該功能的螢幕。

不支援的顯示器會被跳過。

# Display Modes

Display Guard 內建：

- Standard
- Reading
- Scenery
- Movie
- Game
- Custom
- Live

Profile 會依照每台實體 Display 儲存。

因此多螢幕系統中，每台螢幕可以保存不同的 Brightness / Contrast。

如果某個 Profile 中的螢幕目前沒有連線，套用 Profile 時會直接跳過，不會因此阻止其他螢幕套用。

## Live Mode

Live Mode 會保存目前實際調整。

適合直接將 Guard Center 當作螢幕硬體控制面板使用。

## Custom Mode

可以把目前所有支援螢幕的狀態保存成自己的 Custom Profile。

## 顯示器控制注意事項

實體顯示器不是記憶體中的普通數值。

DDC / WMI Command 可能需要數十到數百毫秒才會真正完成，因此 Guard Center 會：

- 將硬體操作序列化
- 避免 Slider 拖曳產生大量硬體 Command
- 防止舊的 Hardware Readback 覆蓋使用者剛設定的新值

如果顯示器剛：

- 開機
- 睡眠恢復
- 重新插拔
- 切換 Display Configuration

可以使用 Refresh 重新偵測。

---

# Power Guard

Power Guard 用來暫時阻止 Windows 因為閒置而自動睡眠。

它使用 Windows Power Request API。

**「暫時保持清醒」不會修改 Windows 電源配置；新的「性能模式」則會複製原生配置，建立 Guard Center 專用電源計畫，保留 Windows 原本的配置供還原。**

## 性能模式（Performance Modes）

三種模式皆支援「系統推薦」與個別自訂：

| 模式 | 顯示器關閉 | 閒置睡眠 | 休眠 | CPU / GPU |
| --- | --- | --- | --- | --- |
| Always-on Server | 3 分鐘 | 永不 | 永不 | 動態省電，負載時維持完整運算能力 |
| 平衡模式 | 10 分鐘 | 60 分鐘 | 繼承原 Windows 設定 | 正常動態管理 |
| 效能模式 | 15 分鐘 | 60 分鐘 | 繼承原 Windows 設定 | EPP 偏效能，CPU 最高狀態仍為 100% |

新功能預設未啟用，直到使用者首次按「套用模式」才建立獨立電源計畫。
可以設定開機時的預設模式；Guard Center 在已啟用設定下啟動時重新套用預設模式。
若要遠端持續使用 OpenChatX，離家前請先選 Always-on Server，並將它設成需要的開機預設。

每個模式可調整螢幕關閉、睡眠、休眠、CPU 最低／最高狀態、EPP、PCIe ASPM。
- 休眠、CPU 最低狀態、EPP、PCIe ASPM 填 `-1` 表示繼承原始配置。
- GPU 會依 Windows／顯卡驅動自行調整功耗，不會刻意鎖低效能。
- 修改的是「接電 AC」配置；筆電使用電池 DC 的設定保留來源配置，且 Modern Standby 可能有額外限制。
- 原 Windows 配置不會被覆蓋，使用「還原原本 Windows 電源計畫」可以重新啟用它。
- 系統不會因為訓練工作自動切換性能模式。

### 遠端命令介面

Guard Center 必須保持執行中（可縮到系統匣），才能透過 Named Pipe 控制。
`power-mode.ps1` 是同步的 CLI，用於 OpenChatX、Codex 與終端機：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File "C:\D\Guard Center\power-mode.ps1" status
powershell -NoProfile -ExecutionPolicy Bypass -File "C:\D\Guard Center\power-mode.ps1" set server
powershell -NoProfile -ExecutionPolicy Bypass -File "C:\D\Guard Center\power-mode.ps1" default server
powershell -NoProfile -ExecutionPolicy Bypass -File "C:\D\Guard Center\power-mode.ps1" set balanced
powershell -NoProfile -ExecutionPolicy Bypass -File "C:\D\Guard Center\power-mode.ps1" set performance
powershell -NoProfile -ExecutionPolicy Bypass -File "C:\D\Guard Center\power-mode.ps1" restore
```

打包版的 Guard Center.exe 也接受 `--power-mode status`、`--power-mode set server` 等命令，
但由於它是 GUI 程式且可攜 launcher 會另外啟動子程序，**需同步回應時建議使用 power-mode.ps1**。

### 由 LLM / Agent 管理工作期間的模式

Guard Center **只提供三種性能模式**。不追蹤訓練 PID、不依賴 CPU / GPU 使用率、不判斷 MCP 是否「正在做事」，也不使用專用的工作啟動器。

- Agent 開始任何需要這台電腦持續運作的工作前，先呼叫 `status` 保存 **當前模式**（不是啟動預設），然後 `set server`。
- 工作完成且確定沒有其他仍需要保持清醒的工作後，才恢復原模式：
  - 原本 `server` → 繼續維持 `server`。
  - 原本 `balanced` → `set balanced`。
  - 原本 `performance` → `set performance`。
  - 原本沒有啟用 Guard Center 模式（`windows`） → `restore` 還原 Windows 原電源計畫。
- 例外處理可以用腳本的 `try / finally`；但工作異常中斷、Agent 斷線、仍有 Durable Job 或多個 Agent 同時工作時，**不確定就保持 Server 模式**，避免遠端失聯。
- 任務完成必須指真實工作完成。ChatGPT 回覆、MCP 呼叫結束、啟動器程序退出，**不一定等於**背景訓練或其他子工作已完成。
- 多個 Agent 同時工作時，由任務發動方協調恢復時機；不可由其中一個 Agent 提前切回平衡模式。
- 開機預設（`default`）是獨立設定，Agent 不要因為臨時工作修改它。
- 遠端人在外面時，必須在離開前就進入 Server 模式，否則電腦可能睡眠後無法接收新的 Agent 指令。

### 單一腳本的例外還原範例

以下 PowerShell 範例會保存**實際當前模式**、切換 Server、執行工作，並在成功或例外後恢復。這適合由同一個腳本全程等待工作完成的情況；**不可**在子工作仍於背景執行時提前還原。

```powershell
$cli = 'C:\D\Guard Center\power-mode.ps1'
$previous = (powershell -NoProfile -ExecutionPolicy Bypass -File $cli status | ConvertFrom-Json).Mode
$entered = $false
try {
    $server = powershell -NoProfile -ExecutionPolicy Bypass -File $cli set server | ConvertFrom-Json
    if (-not $server.Success) { throw 'Cannot enter Server mode' }
    $entered = $true

    python train.py
    if ($LASTEXITCODE -ne 0) { throw 'Training failed' }
}
finally {
    if ($entered) {
        # 只在所有需要此電腦保持清醒的工作都已結束，而且沒有其他 Agent 工作時還原。
        $target = if ($previous -eq 'windows') { 'restore' } else { 'set' }
        if ($target -eq 'restore') {
            powershell -NoProfile -ExecutionPolicy Bypass -File $cli restore
        } else {
            powershell -NoProfile -ExecutionPolicy Bypass -File $cli set $previous
        }
    }
}
```

若 Agent 本身被意外終止，`finally` 不保證執行；此時維持 Server 是安全優先選擇，恢復模式可在重新連線後依已保存的初始模式處理。

Power Guard 原本的「暫時保持清醒」功能仍可手動使用；它與性能模式彼此獨立。

OpenChatX 已建立一條 Always 類型的 Agent Rule：`guard-center-agent-work-modes`，
提醒代理在工作前後使用上述步驟。其他不使用 OpenChatX 規則的 Agent，需要套用同一份規範。

技術參考：[Windows powercfg](https://learn.microsoft.com/en-us/windows-hardware/design/device-experiences/powercfg-command-line-options) 與 [Power Request](https://learn.microsoft.com/en-us/windows/win32/power/power-requests)。

## 舊有的暫時保持清醒功能

## 保持清醒

開啟：

**保持清醒**

後，Windows 不會因為 Idle Timer 而自動進入 Sleep。

手動：

- Sleep
- Shutdown
- Restart

仍然可以正常使用。

## 螢幕恆亮

可以額外開啟：

**螢幕恆亮**

此時：

- 系統保持清醒
- Display 也保持開啟

如果關閉這個選項：

- 系統仍然保持清醒
- 螢幕則照原本 Windows 設定自動熄滅

# 保持時間

可以設定 Power Guard 的有效時間。

包含有限時間以及：

### Until Manual

Power Guard 一直保持作用，直到使用者自己關閉。

### Custom

自訂：

**1 分鐘 ～ 30 天**

## 倒數時間軸

有限時間模式下會顯示剩餘時間。

可以直接拖動 Timeline 修改剩餘時間。

變更 Duration 時，倒數會從目前時間重新開始。

## Power Guard 限制

Power Guard 使用標準 Windows Power Request。

實際效果仍可能受到：

- Windows Policy
- Modern Standby
- Battery Policy
- Lock Screen
- OEM Power Management

影響。

---

# VSR Guard

VSR Guard 用來設定：

**NVIDIA RTX Video Super Resolution**

目前主要針對 Google Chrome。

## 必要條件

完整 VSR 功能需要：

- NVIDIA RTX GPU
- 正常 NVIDIA Driver
- Google Chrome
- Chrome Graphics Acceleration
- Windows 將 Chrome 指派給 High Performance GPU
- NVIDIA RTX Video Super Resolution 開啟

Guard Center 會逐項檢查。

## Readiness

VSR Guard 會顯示：

### NVIDIA RTX GPU

確認：

- NVIDIA GPU 是否存在
- 是否屬於支援 RTX VSR 的 GPU
- Driver 是否正常

### Google Chrome

確認：

- Chrome 是否存在
- Chrome Version
- Chrome Executable Path

### Power source

Notebook 使用 Battery Power 時，瀏覽器可能優先採用低功耗處理方式。

因此建議需要 RTX Video Enhancement 時使用 AC Power。

## Required Settings

Guard Center 依序檢查：

### 1. Chrome High performance GPU

確認 Windows Graphics Preference 是否將 Chrome 指派給 High Performance GPU。

Optimus Notebook 特別需要注意這個設定。

### 2. Chrome graphics acceleration

確認 Chrome：

**Use graphics acceleration when available**

已開啟。

修改這個設定後通常需要重新啟動 Chrome。

### 3. NVIDIA RTX Video Super Resolution

確認 NVIDIA Display Driver 中的 VSR Flag 是否已啟用。

## Set up all

如果硬體條件符合，可以使用：

**Set up all**

讓 Guard Center 協助完成可自動完成的設定。

部分操作可能需要：

- 關閉 Chrome
- 系統管理員權限
- 重新啟動 Chrome

## NVIDIA Control Panel

VSR Guard 也可以直接開啟 NVIDIA Control Panel。

可進一步管理：

- Super Resolution
- Quality
- HDR
- Deinterlacing
- Inverse Telecine

等 NVIDIA 原生設定。

---

# GPU Guard

GPU Guard 記錄 NVIDIA 顯示卡驅動的重置與錯誤，並在記憶體快用完時提醒。

- **驅動事件**：讀取 Windows 系統事件記錄最近 60 天的內容，把同一次事故的事件合併；驅動重置（TDR）與其他驅動錯誤分開標示。
- **新事故的現場資料**：前景程式、稍早使用的程式、VRAM、溫度、功耗、虛擬記憶體用量，以及 VRAM 用量最高的程式，存於 `Shared\gpu-incidents.json`。GPU Guard 開始執行前的事故只有事件文字。
- **事件列表**：以彩色文字顯示，可以選取任意一段複製；「複製紀錄」會複製全部，內容與畫面相同。列表高度最多約為視窗的 70%，超過就在框內捲動；畫面最多列出最近 100 次事故。
- **通知**：同一次事故只通知一次；如果錯誤後來變成重置，會再通知一次。
- **虛擬記憶體警告**：認可用量持續達到上限的 95% 時提醒，預設開啟。
- **顯示卡記憶體警告**：VRAM 持續達到 95% 時提醒。遊戲和訓練常會刻意用滿，預設關閉。

GPU Guard 只負責記錄與提醒，不會修改驅動設定，也不會修復驅動。
各程式的 VRAM 用量取自 Windows 的 `Local Usage` 計數器，因為 `Dedicated Usage` 的各程式數值[可能不正確](https://learn.microsoft.com/en-us/troubleshoot/windows-client/performance/gpu-process-memory-counters-report-wrong-value)。

---

# Health Guard

Windows 會把許多問題只寫進系統記錄，平常不會有人看到。Health Guard 用白話列出這些問題，發生嚴重問題時主動通知。

- **近 60 天的問題**：不正常重新啟動與藍畫面、硬體錯誤、磁碟錯誤、網路連接埠不足、剛睡著就被喚醒、虛擬記憶體不足、還原點被刪除、裝置記憶體存取錯誤，以及韌體造成的處理器降速。列表高度最多約為視窗的 70%，超過就在框內捲動。
- **通知**：只通知重新啟動、硬體、磁碟、連接埠與睡眠問題，同一種問題 12 小時內最多一次。Guard Center 沒有執行時發生的當機，會在下次啟動時通知。
- **網路連接埠**：Windows 回報連接埠不足時，記下當時的用量與用量最多的程式；用量達到一半以上才通知。
- **睡眠**：列出電腦睡不到兩分鐘就醒來的紀錄，以及喚醒它的裝置或程式。一天內第三次才通知，因為這代表電腦一直沒有真的睡著；自己按電源鍵喚醒不計入。
- **不輪詢**：有符合的事件時由 Windows 主動通知，其餘時間不執行任何工作。

Health Guard 只負責讀取與回報，不會修復任何東西。上次執行時間與連接埠用量存於 `Shared\health-guard.json`。

---

# UAC Guard

UAC Guard 是 Guard Center 中權限最高、也最需要理解後再使用的功能。

它主要提供給使用 **OpenAI Codex Windows App** 的使用者，讓 Codex 在需要執行系統管理員命令時，可以透過受控制的 `gsudo` Session 執行，而不是反覆跳出 Windows UAC。

**ChatGPT / Codex GUI 本身仍然以一般使用者權限執行。**

UAC Guard 不會關閉 Windows UAC。

# UAC Guard 組成

UAC Guard 會檢查：

- OpenAI.Codex AppX Package
- gsudo
- Guard Center UAC Host
- Windows Scheduled Task
- Program Files 中的 Protected Host
- ACL
- 目前 gsudo Session

## 新電腦一鍵初始化／修復

第一次使用 UAC Guard 時：

選擇：

**一鍵初始化這台電腦**（已設定的電腦顯示「一鍵檢查／修復」）

完整單檔可攜版已內建 .NET 執行環境與官方 gsudo 2.6.1 x64 安裝檔，不必先安裝 WinGet、更新套件來源或另外下載 gsudo。

Guard Center 會驗證內建安裝檔的 SHA-256，安裝 gsudo、建立受保護的監護程式、設定檔案權限及自動授權排程，然後啟用所選模式並驗證授權是否生效。管理操作中的「初始化並建立 gsudo」也使用同一流程。

換電腦時只需帶走 `Guard Center.exe`，並在新電腦初始化一次。這些 Windows 本機元件無法隨舊電腦的 exe 自動搬移。Codex 桌面版需先安裝；如果已安裝但尚未開啟，初始化後會等待 Codex 啟動並自動授權。

這個步驟會要求一次 Windows UAC 授權。

# 授權模式

目前有兩種模式。

## Codex 行程週期

**建議模式。**

Guard Center 偵測：

`Codex app-server`

的 PID。

授權只提供給：

- 該 Codex Process
- 它建立的 Child Processes

Codex 結束後，授權 Session 會被撤銷。

下一次 Codex 啟動後，Guard Center 會重新綁定新的 PID。

只有在 Codex 或 ChatGPT 的程序啟動或結束時才會重新偵測。授權失敗時 10 秒後重試，之後逐漸拉長到最多 5 分鐘一次。

這是隔離程度較高的模式。

## Guard Center 生命週期

高風險模式。

Guard Center 開啟後建立 gsudo Session。

直到：

**Guard Center 完全退出**

才撤銷。

這樣即使 Codex 本身重新啟動，也不需要重新建立授權。

代價是：

> 在這段期間，同一個 Windows 使用者執行的其他程式也可能利用目前的 gsudo Cache。

只有確實需要這種工作流程時才建議使用。

## 立即重新偵測／授權

手動重新建立目前選擇的授權 Session。

## 立即終止工作階段

立即執行：

```text
gsudo -k
```

撤銷目前 Administrator Session。

不需要關閉 Guard Center。

## 檢查實際設定

UAC Guard 提供：

### 工作排程器

直接打開 Windows Task Scheduler。

### 受保護目錄

直接查看安裝在 Program Files 中的 UAC Guard Host。

因此 UAC Guard 的授權機制不需要依賴不可見的背景狀態。

## 解除安裝 UAC Guard

只會移除：

- UAC Guard Scheduled Task
- Protected Host
- UAC Guard 自動授權元件
- 舊版 Codex Administrator Launcher 遺留檔案

不會刪除：

- Codex
- ChatGPT
- 對話
- Guard Center 其他設定

也不會修改 Windows UAC Policy。

---

# 系統匣

Guard Center 啟動後會建立 System Tray Icon。

系統匣可以快速操作：

- Open Guard Center
- Power Guard：開啟頁面、保持清醒、螢幕恆亮、保持時間
- Screen crosshair
- 螢幕亮度滑桿：一次調整所有支援的螢幕
- Exit

雙擊 Tray Icon 可以重新打開主視窗。

---

# Windows 開機啟動

在：

**Settings → Startup**

可以開啟：

**Launch at Windows startup**

登入 Windows 後 Guard Center 會：

1. 自動啟動
2. 縮到 System Tray

不會強制把主視窗留在桌面上。

---

# Application Icon

Settings 中可以更換 Guard Center 圖示。

支援：

- PNG
- JPG / JPEG
- BMP
- ICO

自訂圖示會套用到：

- Guard Center Window
- Taskbar
- System Tray
- Startup Shortcut
- Explorer Integration
- App Guard

選擇：

**Reset to default**

即可恢復內建圖示。

---

# 介面操作

左側 Sidebar 可以切換各個 Module。

Module 順序可以拖曳調整，設定會自動保存。

Guard Center 也支援 UI Scale。

可以使用：

`Ctrl + Mouse Wheel`

調整介面比例。

目前允許範圍：

```text
85% ～ 135%
```

---

# 設定保存

Guard Center 會自動保存使用者設定，包括：

- Audio Guard
- Game Helper
- App Protection
- Link Guard Rules
- Display Profiles
- Power Guard
- UAC Guard Mode
- Sidebar Order
- UI Scale
- Custom Icon

因此正常關閉並重新啟動後，不需要重新設定。

---

## 記錄檔與閃退處理

記錄檔是 `Shared\Guard Center.log`，和 `settings.ini` 放在一起，更新 exe 後仍會保留。滿 2 MB 時改名為 `Guard Center.previous.log`；重複的訊息只計次數，不會每次都寫入。

顯示卡驅動重置時，Windows 可能回報桌面合成無法使用，Guard Center 遇到這種情況會繼續執行。
發生其他未處理的 .NET 例外時，會先把詳情寫入記錄檔，再自動重新啟動並縮到系統匣，10 分鐘內最多 3 次。原生程式碼內的當機不在處理範圍內。

---

# 系統需求

## 作業系統

Guard Center 是 Windows 專用程式。

建議：

- Windows 10
- Windows 11

部分功能依賴現代 Windows API，因此 Windows 11 是主要使用環境。

## Runtime / 開發環境

專案 Target Framework：

```text
net10.0-windows
```

使用：

- .NET 10
- WPF
- Windows Forms interoperability
- System.Management
- WPF-UI

---

# 從原始碼執行

目前 GitHub Repository 尚未提供正式 Releases，因此可以直接從原始碼建置。

需要先安裝：

**.NET 10 SDK**

然後 Clone：

```powershell
git clone https://github.com/daniel88516/Guard-Center.git
cd Guard-Center
```

Restore：

```powershell
dotnet restore "src/Guard Center.csproj"
```

Build：

```powershell
dotnet build "src/Guard Center.csproj"
```

執行：

```powershell
dotnet run --project "src/Guard Center.csproj"
```

或直接執行：

```text
src\bin\Debug\net10.0-windows\Guard Center.exe
```

# 建置可交付版本

建置者在 Windows x64 電腦安裝 .NET 10 SDK 後，於專案根目錄執行：

```powershell
.\build.bat
```

腳本會發布主程式及 UAC Guard Host，封裝成 `dist\Guard Center.exe`。
**`dist` 最終只有這一個檔案**；交付時可以單獨複製此 exe，不必附上原始碼或 `bin` 目錄。
建置訊息使用英文；成功或失敗時視窗會停留，按任意鍵才關閉。在腳本中可用 `.\build.bat --no-pause`。

使用者在 Windows x64 上首次啟動時，單檔啟動器會自動將內含的程式檔及
.NET 10 執行環境展開至 `%LOCALAPPDATA%\Guard Center\Portable`，再啟動主程式。
因此使用者不需安裝 .NET Desktop Runtime、開啟 IDE 或自行編譯。
一般設定存於 `%LOCALAPPDATA%\Guard Center\Portable\State\Shared\settings.ini`；
更新或移動 exe 時仍可沿用設定。正常啟動後只保留目前版本的展開檔，舊版會自動刪除，使用中的除外。

UAC Guard 等特殊功能仍可能需要相應硬體、驅動、額外元件與使用者授權。
目前尚未提供公開的 GitHub Release 或安裝程式。

---

# 哪些功能需要 Administrator？

Guard Center 本身**不需要整個程式永遠以 Administrator 身分執行**。

一般功能會維持 Standard User 權限。

但下列操作可能需要提升權限：

- Device Guard 部分 Repair
- UAC Guard 安裝 / 修復
- UAC Guard Protected Host 管理
- VSR Driver-level 設定
- 部分 PnP Device 操作
- Link Guard 使用 gsudo 啟動 App

需要時 Guard Center 才會要求 Windows UAC。

---

# 使用上的重要觀念

Guard Center 的設計原則不是「啟動後一直掃描整台電腦」。

大部分昂貴操作只在有需要時執行。

例如：

- App Catalog 使用背景載入
- Display topology 使用事件式刷新
- 音訊裝置、輸入法設定與系統記錄的變化由 Windows 主動通知，不需要持續輪詢
- Audio Session 只在相關頁面需要時更新
- Display DDC 操作不阻塞 UI
- Game Helper 的 All Apps 第一次開啟才掃描
- Link Guard 的 Application Catalog 需要時才載入，且只有啟用規則時才檢查執行中的 App
- 啟動掃描與開啟視窗用掉的記憶體，會在稍後還給 Windows

因此單純把 Guard Center 留在 System Tray，不代表它會不停執行所有 Hardware Scan。

---

# Troubleshooting

## 找不到 App Audio Session

先讓該 App 播放音訊，再回到 Audio Guard。

## Display Guard 看不到 Brightness / Contrast

可能原因：

- 顯示器不支援 DDC/CI
- 顯示器 OSD 中關閉 DDC/CI
- Driver 不提供該功能
- Display 剛從 Sleep 恢復
- Dock / Adapter 阻擋 DDC Command

先嘗試：

**Refresh**

並確認螢幕 OSD 中 DDC/CI 已啟用。

## VSR Guard 顯示 NVIDIA GPU Unsupported

確認：

- 使用的是 NVIDIA RTX GPU
- NVIDIA Driver 正常
- GPU 目前處於啟用狀態

## Chrome Graphics Acceleration 無法修改

如果 Chrome 正在執行，Chrome 可能會重新寫回自己的 Local State。

先：

1. 關閉所有 Chrome 視窗
2. 確認 Chrome Process 已完全退出
3. 再重新設定

## UAC Guard 找不到 Codex

UAC Guard 的 Codex Process Mode 需要找到：

**OpenAI Codex Windows App**

以及它的：

`app-server`

Process。

如果 Codex 尚未啟動，UAC Guard 會保持等待狀態。

## Device Guard 修復後仍異常

部分 Driver / PnP 問題不能單靠 Restart Device 解決。

可能仍需要：

- Windows Restart
- 重新插拔裝置
- 更新 Driver
- 重新安裝 Driver
- OEM Utility

Device Guard 會盡量顯示對應狀態，例如：

`Restart required`

或：

`Driver required`

---

# 技術架構

主要結構：

```text
Guard-Center
│
├─ README.md、build.bat、Guard Center.exe（本機建置檔，Git 不追蹤）
├─ src
│  ├─ Guard Center.csproj、App.xaml、App.xaml.cs
│  ├─ Modules
│  ├─ Shared
│  ├─ Tools
│  │  ├─ UacGuardHost
│  │  └─ PortableLauncher
│  ├─ GuardCenter.Tests
│  └─ Assets
└─ dist（建置輸出，Git 不追蹤）
```

主要程式與 UI 維持 Standard User Context。

只有需要系統管理員權限的特定操作才透過獨立的 Elevated Host 或 gsudo 執行。

---

# Project

Repository:

https://github.com/daniel88516/Guard-Center

Guard Center 的目標不是取代 Windows Settings，而是將實際日常會需要反覆調整、監控或修復的 Windows 功能集中到一個介面，減少在不同控制台、設定頁面與第三方工具之間切換。
