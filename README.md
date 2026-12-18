<p align="center"><img src="Docs/assets/wordmark.png" alt="Foyer" width="420"></p>

## 介面

![Foyer 主畫面](Docs/assets/ui-main.png)

![控制中心](Docs/assets/ui-control-center.png)

![管理伺服器管理台：多台機台、待確認的高風險操作、稽核與事件](Docs/assets/ui-hub-console.png)


# Foyer - 桌面應用程式

這是一個使用 C# WPF 開發的桌面應用程式，主要功能包括：

1. **WebView2 網頁顯示** - 使用 Microsoft Edge WebView2 顯示網頁內容（預設為 Google.com，可更改為 Foyer 的網址）
2. **USB 麥克風音量控制** - 直接控制系統預設 USB 麥克風的音量
3. **攝像頭控制** - 啟用/停用系統中的攝像頭裝置

## 系統需求

- Windows 10 或更高版本
- .NET 8.0 SDK
- Microsoft Edge WebView2 Runtime（通常已內建於 Windows 11，Windows 10 可能需要安裝）

## 安裝步驟

### 1. 安裝 .NET 8.0 SDK
- 下載並安裝：https://dotnet.microsoft.com/download/dotnet/8.0
- 確認安裝成功：在命令提示字元執行 `dotnet --version`，應該顯示 8.0.x 版本

### 2. 確認 WebView2 Runtime
- Windows 11 通常已內建 WebView2 Runtime
- Windows 10 請確認已安裝 Edge 瀏覽器（包含 WebView2）
- 如果沒有，可從以下網址下載：https://developer.microsoft.com/microsoft-edge/webview2/

### 3. 還原 NuGet 套件
開啟命令提示字元或 PowerShell，切換到專案目錄，執行：
```bash
cd "<專案目錄>"
dotnet restore
```

### 4. 建置專案
```bash
dotnet build
```

### 5. 執行應用程式
```bash
dotnet run
```

或者直接執行編譯後的執行檔：
```bash
dotnet run --configuration Release
```

執行檔位置：`bin\Release\net8.0-windows\FoyerApp.exe`

## 功能說明

### 1. WebView2 網頁顯示

- **預設網址**：應用程式啟動時會顯示 `https://www.google.com`（用於測試）
- **更改網址**：
  - 在頂部輸入框輸入網址
  - 點擊「前往」按鈕或按 Enter 鍵
  - 如果輸入的網址沒有 `http://` 或 `https://`，會自動添加 `https://`
- **切換到 Foyer 網址**：
  - 測試穩定後，可以將預設網址改為 Foyer 的前端網址（例如：`http://localhost:9000`）
  - 修改 `MainWindow.xaml.cs` 中的 `InitializeAsync()` 方法，將 `"https://www.google.com"` 改為目標網址

### 2. USB 麥克風音量控制

- **音量滑桿**：使用滑桿控制系統預設麥克風的音量（0-100%）
- **即時顯示**：滑桿右側會即時顯示當前音量百分比
- **自動同步**：如果系統音量被其他程式改變，應用程式會自動更新顯示
- **重新整理裝置**：點擊「重新整理裝置」按鈕可以重新偵測麥克風裝置

**技術說明**：
- 使用 NAudio 套件控制 Windows 音訊裝置
- 控制的是系統預設通訊用麥克風（Role.Communications）
- 音量範圍為 0-100%，對應 Windows 音量設定的 0-100%

### 3. 攝像頭控制

- **攝像頭列表**：下拉選單顯示所有可用的攝像頭裝置
- **啟用攝像頭**：選擇攝像頭後，點擊「啟用」按鈕
- **停用攝像頭**：選擇攝像頭後，點擊「停用」按鈕（會顯示確認對話框）
- **狀態顯示**：攝像頭列表會顯示每個裝置的啟用/停用狀態

**注意事項**：
- 啟用/停用攝像頭可能需要管理員權限
- 如果操作失敗，請嘗試以管理員身份執行應用程式
- 停用攝像頭後，其他使用該攝像頭的應用程式可能會無法使用

## 專案結構

```
FoyerApp/
├── MainWindow.xaml          # 主視窗 UI 定義（XAML）
├── MainWindow.xaml.cs       # 主視窗邏輯（C#）
├── MicrophoneController.cs  # 麥克風控制類別
├── CameraController.cs      # 攝像頭控制類別
├── App.xaml                 # 應用程式定義
├── App.xaml.cs             # 應用程式邏輯
├── FoyerApp.csproj # 專案檔（包含套件引用）
└── README.md               # 說明文件
```

## 使用的套件

- **Microsoft.Web.WebView2** (v1.0.2210.55)
  - 用於顯示網頁內容，基於 Microsoft Edge Chromium 核心
  - 支援現代網頁技術（HTML5, CSS3, JavaScript ES6+）

- **NAudio** (v2.2.1)
  - 用於控制 Windows 音訊裝置
  - 提供麥克風音量讀取和設定功能

- **System.Management**
  - .NET Framework 內建套件
  - 用於透過 WMI（Windows Management Instrumentation）控制硬體裝置

## 開發指南

### 修改預設網址

在 `MainWindow.xaml.cs` 的 `InitializeAsync()` 方法中：

```csharp
// 將這行：
WebView.CoreWebView2.Navigate("https://www.google.com");

// 改為：
WebView.CoreWebView2.Navigate("http://localhost:9000"); // 或您的 Foyer 網址
```

### 與網頁進行雙向通訊

WebView2 支援 JavaScript 與 C# 之間的互調：

**從 C# 呼叫 JavaScript**：
```csharp
await WebView.CoreWebView2.ExecuteScriptAsync("console.log('Hello from C#');");
```

**從 JavaScript 呼叫 C#**：
1. 在 C# 中註冊物件：
```csharp
WebView.CoreWebView2.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
WebView.CoreWebView2.AddHostObjectToScript("nativeHost", new NativeHost());
```

2. 在 JavaScript 中使用：
```javascript
window.chrome.webview.hostObjects.nativeHost.SetMicrophoneVolume(50);
```

### 擴充功能建議

根據需求，可以進一步擴充以下功能：

1. **與 Foyer 網頁的深度整合**
   - 透過 JavaScript 互調，讓網頁可以控制 C# 功能
   - 讓 C# 可以接收網頁的事件通知

2. **更多硬體控制**
   - 螢幕亮度調整
   - 音訊輸出裝置切換
   - 其他 USB 裝置控制

3. **設定儲存**
   - 儲存使用者偏好的網址
   - 儲存音量設定
   - 儲存攝像頭偏好設定

4. **系統托盤整合**
   - 最小化到系統托盤
   - 快速存取選單

## 疑難排解

### WebView2 無法載入

**問題**：應用程式啟動時顯示錯誤，無法載入網頁

**解決方案**：
1. 確認已安裝 WebView2 Runtime
2. 檢查網路連線
3. 確認網址格式正確（包含 `http://` 或 `https://`）

### 麥克風音量無法控制

**問題**：滑桿無法改變麥克風音量

**解決方案**：
1. 確認系統中有連接麥克風裝置
2. 檢查 Windows 隱私權設定，確認應用程式有麥克風存取權限
3. 嘗試點擊「重新整理裝置」按鈕
4. 確認麥克風沒有被其他應用程式獨佔使用

### 攝像頭無法啟用/停用

**問題**：點擊啟用/停用按鈕沒有反應或顯示錯誤

**解決方案**：
1. 以管理員身份執行應用程式
2. 確認選擇了正確的攝像頭裝置
3. 檢查是否有其他應用程式正在使用該攝像頭
4. 確認 Windows 裝置管理員中可以看到該攝像頭

### 編譯錯誤

**問題**：執行 `dotnet build` 時出現錯誤

**解決方案**：
1. 確認已安裝 .NET 8.0 SDK
2. 執行 `dotnet restore` 重新下載套件
3. 檢查專案檔中的套件版本是否正確
4. 確認所有必要的檔案都存在

## 授權與版權

本專案為內部使用。

## 聯絡資訊

如有問題或建議，請聯絡開發團隊。

---

**最後更新**：2026年

## AI agent（MCP）

Foyer 可以把裝置與視窗控制開放給 AI agent 呼叫，設計見 [Docs/agent-design.md](Docs/agent-design.md)。

1. 在 `appsettings.json` 把 `Agent.Mcp.Enabled` 設為 `true`（預設關閉），可另設 `Token`。
2. 啟動 Foyer，MCP 位址為 `http://localhost:8765/mcp`。
3. 連上 MCP client，例如 Claude Code：`claude mcp add --transport http foyer http://localhost:8765/mcp`

網頁也可以登記自己的 `content_*` 工具，並以訪客身分呼叫工具，範例見 [samples/content-tools.html](samples/content-tools.html)（頁面網址須列在 `Agent.Content.AllowRegisterFrom`）。

權限由 `Agent.Policy` 控制，所有呼叫記錄在 exe 目錄下的 `logs/agent-audit-YYYYMMDD.jsonl`。
驗證：`powershell -ExecutionPolicy Bypass -File scripts\mcp-smoke.ps1`

### 管理伺服器（FoyerHub）

`server/FoyerHub` 讓多台 Foyer 機台連回同一台伺服器，維運 agent 從伺服器的 MCP 操作任一台，高風險操作由人在管理台同意。

1. 設定 `server/FoyerHub/appsettings.json`：`OperatorToken`（16 字以上）、`Console:Password`（8 字以上）、`Kiosks`（`機台 ID: 機台 Token`）。也可用環境變數或命令列，例如 `--Kiosks:lobby-1=<token>`。
2. 啟動：`dotnet run --project server/FoyerHub`，管理台在 `http://localhost:8080/console`。正式環境請放在 HTTPS 後面，機台改用 `wss://`。
3. 每台機台在 `appsettings.json` 設定 `Agent.Remote`：`Enabled: true`、`ServerUrl`、`KioskId`、`Token`。
4. 維運 agent 連 `http://<伺服器>/mcp`，標頭帶 `Authorization: Bearer <OperatorToken>`，例如：
   `claude mcp add --transport http foyer-hub http://localhost:8080/mcp --header "Authorization: Bearer <OperatorToken>"`

驗證：`powershell -ExecutionPolicy Bypass -File scripts\hub-smoke.ps1`（會啟動伺服器與兩台機台）

### 內建 agent（本機模型）

給沒有自己 AI 的網頁用：訪客說話或打字，Foyer 用本機模型回答，並可呼叫訪客權限內的工具。

1. 安裝本機模型，例如 [Ollama](https://ollama.com) 後執行 `ollama pull qwen2.5:7b`。語音輸入另需 OpenAI 相容的語音轉文字服務（如 whisper.cpp server），填入 `SttUrl`。
2. Windows 設定 → 時間與語言 → 語音，安裝中文語音（朗讀用）。
3. `appsettings.json` 設定 `Agent.Assistant.Enabled: true`、`LlmUrl`、`Model`，並在 `SystemPrompt` 寫入案場的真實資訊（地點、服務、時間），否則小模型會自己編。`KeepAlive: -1` 讓模型常駐 GPU；`ToTraditional` 把混入的簡體字轉成繁體。
4. 網頁呼叫 `await chrome.webview.hostObjects.nativeHost.Ask("你好")` 或 `Listen()`，狀態由 `window.onCSharpMessage` 收到 `{event:"assistant", state}`。

### 第 4 階段其餘功能

- 外部程式工具：`Agent.AppTools.Enabled`，程式連 `\\.\pipe\foyer-tools` 登記 `app_<app>_<name>` 工具（格式見 `Docs/agent-design.md` §6.3）。
- 人員偵測：`Agent.Presence.Enabled`，用 Windows 內建臉部偵測在本機判斷，推送 `presence.changed`；`Assistant.WakeOnPresence` 可在訪客靠近時打招呼並聆聽。
- 自我診斷：`system_diagnose` 工具；`LaunchApp.AutoRestart` 讓外部程式當掉後自動重啟（10 分鐘內最多 3 次），並推送 `app.exited` / `app.restarted` 事件到網頁與管理台。
