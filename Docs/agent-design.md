# Foyer Agent 設計文件

| 項目 | 內容 |
|---|---|
| 狀態 | 草案（討論用） |
| 版本 | 0.6（第 1–4 階段已實作） |
| 日期 | 2026-12-18 |
| 適用版本 | Foyer 3.1.11 之後 |

## 1. 背景

Foyer 目前是一個 Windows kiosk 外殼：以 WebView2 顯示網頁內容，可把外部程式（目前是 UE）疊在視窗後方並同步位置，並提供攝像頭、麥克風、喇叭、螢幕亮度等硬體控制。網頁透過 `nativeHost`（`javascript_bridge.cs`）呼叫部分硬體能力。

Foyer 不限定用於數位人。同一套程式可以用在導覽、報到、零售看板、工廠 HMI、自助服務等場景。本文件定義如何讓 AI agent 操作 Foyer，同時服務兩種使用者：

- **訪客**：在機台前互動的人，透過對話或觸控完成任務。
- **維運人員**：負責機台運作的人，從遠端或現場診斷、調整、管理一台或多台機台。

## 2. 目標與非目標

**目標**

1. 把 Foyer 的能力整理成一份統一的「工具」清單，任何 agent 都能用標準協定呼叫。
2. 讓每個案場的網頁內容與外部程式可以登記自己的業務工具，Foyer 不需要為每個案場改程式。
3. 用設定檔控制訪客與維運各自能用哪些工具，權限檢查由 Foyer 執行，不依賴 agent 自律。
4. 每次工具呼叫都有稽核紀錄。
5. 訪客 agent 的「大腦」可插拔：不接、用網頁自己的、用 Foyer 內建的、或外部 agent。

**非目標**

- 不在 Foyer 內實作特定產業的業務邏輯（例如商品資料、報到流程），這些由案場內容自己提供。
- 第一版不做多機台排程、內容派送、OTA 更新。
- 不訓練或微調模型。

## 3. 名詞

| 名詞 | 定義 |
|---|---|
| 工具（Tool） | 一個可被 agent 呼叫的能力，有名稱、說明、輸入格式、權限範圍。 |
| 工具來源 | 工具由誰提供：Foyer 核心、網頁內容、外部程式。 |
| 呼叫者（Principal） | 發出工具呼叫的身分：`visitor`、`operator`、`local-admin`。 |
| 權限設定（Policy） | 每個案場的設定，決定每種呼叫者能用哪些工具、參數上限、是否需要人確認。 |
| 外部程式（Overlay app） | 疊在 WebView 後方的外部 exe，例如 UE、Unity、影片播放器。 |
| 大腦（Brain） | 負責理解使用者意圖並決定呼叫哪些工具的 agent／LLM。 |

## 4. 使用情境

| 案場 | 訪客 agent | 維運 agent |
|---|---|---|
| 數位人接待 | 對話、讓角色做動作、切換介紹頁 | 角色程式當掉時重啟、調音量 |
| 零售看板 | 「幫我找黑色外套」→ 呼叫網頁的 `showProduct` | 遠端截圖確認畫面、調亮度 |
| 報到機 | 引導報到、印出識別證 | 查看今日錯誤、重新偵測攝像頭 |
| 工廠 HMI | 關閉 | 讀裝置狀態、重啟外部程式、多台批次調整 |

## 5. 架構

```
   訪客大腦（可插拔）                         維運 agent（管理台）
 網頁內建 / Foyer 內建 / 外部                 可同時管理多台機台
          │ principal = visitor                        │ principal = operator
          ▼                                            ▼
 ┌──────────────────────────── Foyer ─────────────────────────────┐
 │  介面層   JS bridge      本機 MCP（localhost HTTP）     遠端連線（機台主動往外連）│
 │              └──────────────┬──────────────┬──────────────┘          │
 │  工具層   工具登記表  →  權限檢查  →  人工確認（需要時） →  執行  →  稽核 log │
 │              ▲               ▲               ▲                          │
 │  工具來源 核心工具       內容工具         外部程式工具                    │
 │          （C# 內建）    （網頁宣告）      （named pipe 登記）              │
 └──────────────────────────────────────────────────────────────────┘
          ▼
 攝像頭 / 麥克風 / 喇叭 / 螢幕 / WebView / 外部程式視窗
```

設計原則：

- **只有一個工具層**。訪客與維運呼叫的是同一份工具清單，差別只在權限設定。
- **權限在 Foyer 裡檢查**。任何介面進來的呼叫，都先帶著呼叫者身分經過權限檢查才執行。訪客就算對 agent 說出誘導指令（prompt injection），也只能拿到訪客權限。
- **機台不開對外 port**。遠端維運由機台主動連到管理伺服器。

## 6. 工具模型

每個工具以下列結構登記：

```json
{
  "name": "audio_set_volume",
  "description": "設定喇叭音量（0–100）",
  "inputSchema": {
    "type": "object",
    "properties": { "volume": { "type": "integer", "minimum": 0, "maximum": 100 } },
    "required": ["volume"]
  },
  "source": "core",
  "risk": "low"
}
```

- `name`：`<群組>_<動作>`，只用英數與底線（Claude 等模型的工具名稱不接受點號）。內容工具一律以 `content_` 開頭，外部程式工具以 `app_<程式名>_` 開頭，避免與核心工具撞名。
- `inputSchema`：JSON Schema，與 MCP 的工具格式一致，可直接對外開放。
- `risk`：`low`（可逆、無隱私影響）、`medium`（影響畫面或服務）、`high`（重啟、改設定、涉及攝像頭影像）。權限設定可依 risk 統一要求確認。

### 6.1 核心工具（第一版，已實作）

由現有程式包裝而成，實作在 `MainWindow.Tools.cs`。

| 工具 | 說明 | 來源（現有程式） | risk |
|---|---|---|---|
| `system_status` | 裝置連線、目前網址、外部程式是否執行、音量、版本 | `MainWindow` 狀態欄位、各 controller | low |
| `system_diagnose` | 自我診斷：網頁、麥克風、喇叭、攝像頭、外部程式、本機模型、管理伺服器、攝像頭畫面、磁碟空間，逐項回報 ok 與說明 | 各狀態欄位、`Agent.Assistant.LlmUrl` 的 `/models` | low |
| `system_logs` | 今日稽核紀錄最後 N 筆（預設 50，上限 500） | `AgentHost.ReadAudit` | medium |
| `system_screenshot` | 擷取網頁畫面（PNG，不含外部程式視窗） | `CoreWebView2.CapturePreviewAsync` | high |
| `device_rescan` | 重新偵測麥克風、喇叭、攝像頭 | `RescanDevicesAsync`（與「重新整理」按鈕共用） | low |
| `audio_list_devices` / `audio_select_device` | 喇叭清單與切換 | `SpeakerController` | low |
| `audio_set_volume` / `audio_set_mute` | 喇叭音量（0–100）、靜音 | `SpeakerController` | low |
| `mic_list_devices` / `mic_select_device` / `mic_set_volume` | 麥克風清單、切換、音量 | `MicrophoneController` | low |
| `camera_list` | 攝像頭清單與啟用狀態 | `CameraControllerV2` | low |
| `camera_set_enabled` | 啟用／停用攝像頭（可能需要系統管理員權限） | `CameraControllerV2` | medium |
| `display_list` / `display_set_brightness` / `display_set_contrast` | 螢幕清單、亮度、對比；未指定 `monitorId` 時套用全部 | `MonitorDisplayHelper` | low |
| `web_navigate` / `web_reload` | 開啟網址或本機 .html、重新載入（目前網址在 `system_status`） | `NavigateToUrl`、`RefreshWebView` | medium / low |
| `app_launch` / `app_stop` | 啟動、關閉 `LaunchApp` 設定的外部程式 | `LaunchExternalApp`、`KillExternalApp` | high |
| `app_sync_window` / `app_set_passthrough` | 外部程式視窗同步、滑鼠穿透 | 視窗控制面板的按鈕邏輯 | medium |

所有參數在 Foyer 端驗證型別與範圍，不合格直接回傳錯誤，不會自動修正。

**事件（不是工具，已實作）**：Foyer 主動送出，同時送到網頁（`window.onCSharpMessage({event, ...})`）與稽核紀錄（`principal: "system"`、`decision: "event"`），稽核紀錄會同步到管理伺服器的管理台。攝像頭只送事件，不送原始畫面（見第 10 節）。

| 事件 | 內容 | 來源 |
|---|---|---|
| `presence.changed` | `present`、`faces` | `Agent/Presence.cs`：從 Foyer 已在擷取的攝像頭畫面，每 `SampleMs`（預設 500 毫秒）取一張，用 Windows 內建臉部偵測（`Windows.Media.FaceAnalysis`）在本機判斷。臉寬小於畫面 `MinFaceRatio`（預設 0.08）視為遠處路人不計；連續 `AbsentSeconds`（預設 5 秒）沒看到臉才算離開。設定 `Agent.Presence`，預設關閉 |
| `app.exited` | `app`、`exitCode` | 外部程式非 Foyer 關閉而結束 |
| `app.restarted` | `app`、`attempt` | `LaunchApp.AutoRestart: true` 時 3 秒後自動重啟 |
| `app.restart_gave_up` | `app` | 10 分鐘內已重啟 3 次，不再重啟，等人處理 |

`device.changed`（裝置插拔）尚未實作；需要時可呼叫 `device_rescan` 或 `system_diagnose`。

### 6.2 內容工具（網頁宣告，已實作）

完整可執行的範例：`samples/content-tools.html`。

網頁在載入後透過 JS bridge 登記自己的工具：

```js
const host = chrome.webview.hostObjects.nativeHost;

await host.RegisterTools(JSON.stringify([
  {
    name: "content_show_product",
    description: "在畫面上顯示指定商品",
    inputSchema: { type: "object", properties: { id: { type: "string" } }, required: ["id"] },
    risk: "low"
  }
]));

// Foyer 透過 postMessage 呼叫，網頁回傳結果
chrome.webview.addEventListener("message", async (e) => {
  const msg = e.data;
  if (msg?.type !== "tool_call") return;
  try {
    const result = await handlers[msg.name](msg.args);
    chrome.webview.postMessage({ type: "tool_result", id: msg.id, ok: true, result });
  } catch (err) {
    chrome.webview.postMessage({ type: "tool_result", id: msg.id, ok: false, error: String(err) });
  }
});
```

規則：

- 只有網址符合 `Agent.Content.AllowRegisterFrom`（萬用字元）的頁面可以登記，預設為空，也就是預設不開放。`RegisterTools` 回傳 `{ok, registered}` 或 `{ok:false, error}`。
- 網頁換頁或重新載入時，該頁登記的工具全部失效，尚未回應的呼叫也會失敗；新頁需重新登記。
- 網頁只能宣告 `content_*` 工具，不能覆寫核心工具。
- 網頁宣告的 `risk` 只是建議值；實際能否呼叫、是否需要確認，以權限設定為準。
- 每次呼叫有逾時（預設 10 秒），逾時回傳錯誤。

### 6.3 外部程式工具

已實作（`Agent/AppToolPipe.cs`，設定 `Agent.AppTools.Enabled`，預設關閉）。外部程式（UE、Unity、播放器、自家程式）連到本機 named pipe `\\.\pipe\foyer-tools`，每行一則 JSON-RPC 2.0 訊息：

```
程式 → Foyer  {"jsonrpc":"2.0","id":1,"method":"tools/register","params":{"app":"avatar","tools":[{"name":"wave","description":"...","risk":"low","inputSchema":{...}}]}}
Foyer → 程式  {"jsonrpc":"2.0","id":"f1","method":"tools/call","params":{"name":"wave","arguments":{...}}}
程式 → Foyer  {"jsonrpc":"2.0","id":"f1","result":...}   或   {"jsonrpc":"2.0","id":"f1","error":{"message":"..."}}
```

- 工具名稱為 `app_<app>_<name>`，例如 `app_avatar_wave`；`app` 只能是 1–24 個小寫英數。與核心工具撞名的 `app`（例如 `sync` 會撞到 `app_sync_window`）會被拒絕。
- 這些工具跟其他工具一樣經過權限檢查、確認與稽核；程式斷線後工具立即移除；每次呼叫 10 秒逾時。
- pipe 只接受與 Foyer 相同的 Windows 使用者連線（`PipeOptions.CurrentUserOnly`）。

## 7. 權限模型

### 7.1 呼叫者

| 呼叫者 | 從哪裡進來 | 典型用途 |
|---|---|---|
| `visitor` | JS bridge、內建 agent | 訪客對話、觸控流程 |
| `operator` | 遠端連線 | 維運人員、維運 agent |
| `local-admin` | 本機 MCP、機台上的管理面板 | 現場工程師、開發測試 |

呼叫者身分由**介面**決定，不由請求內容決定。從 JS bridge 進來的一律是 `visitor`，不能自稱 `operator`。

### 7.2 設定檔

權限放在 `appsettings.json` 的 `Agent` 區段：

```json
{
  "Agent": {
    "Policy": {
      "local-admin": { "allow": ["*"], "confirm": [] },
      "visitor": {
        "allow": ["content_*", "audio_set_volume", "web_navigate"],
        "confirm": ["risk:high"],
        "limits": {
          "audio_set_volume": { "volume": { "max": 70 } },
          "web_navigate": { "url": { "allow": ["https://kiosk.example.com/*"] } }
        },
        "rateLimitPerMinute": 30
      }
    },
    "Content": { "AllowRegisterFrom": ["https://kiosk.example.com/*"] },
    "Mcp": { "Enabled": false, "Port": 8765, "Token": "" }
  }
}
```

- `allow`：工具名稱，支援 `*` 萬用字元；沒列到的一律拒絕，也不會出現在 `tools/list` / `ListTools()`。
- `confirm`：需要人確認的工具，可寫工具名稱或 `risk:high` 這類等級。機台連上管理伺服器時，確認請求會送到管理台由人同意或拒絕（90 秒沒回應視為拒絕）；沒連上時一律拒絕，這些工具也不會出現在工具清單裡。
- `limits`：對參數設 `min`、`max`（數字）或 `allow`（字串，萬用字元）。超出時拒絕，不會自動夾到上限，避免 agent 誤以為成功。參數沒給時交給工具本身驗證。
- `rateLimitPerMinute`：該身分一分鐘內最多幾次呼叫，0 或不設表示不限。
- `Content.AllowRegisterFrom`：哪些頁面可以登記內容工具（見 §6.2）。
- 沒有 `Agent` 區段時，整個 agent 功能關閉，Foyer 行為與現在相同。

repo 內的預設設定：`local-admin` 全開；`operator` 全開但 `risk:high` 需確認；`visitor` 只能用 `content_*`；沒有頁面可以登記工具；MCP 與遠端連線都關閉。

### 7.3 執行順序

1. 介面收到呼叫，標上呼叫者身分。
2. 查工具登記表，找不到就拒絕。
3. 依權限設定檢查 `allow`、`confirm`、`limits`，再檢查速率限制。
4. 需要確認的，送出確認請求並等待。
5. 執行工具，套用逾時。
6. 寫入稽核紀錄（不論成功、失敗、拒絕）。

## 8. 對外介面

| 介面 | 呼叫者 | 協定 | 階段 |
|---|---|---|---|
| JS bridge | `visitor` | 現有 `nativeHost` 加上 `RegisterTools(json)`、`ListTools()`、`CallTool(name, argsJson)`，皆回傳 JSON 字串 | 第 2 階段（已實作） |
| 本機 MCP | `local-admin` | MCP Streamable HTTP，`http://localhost:8765/mcp`，只回 JSON、不開 SSE | 第 1 階段（已實作） |
| 遠端連線 | `operator` | 機台主動以 WebSocket 連到管理伺服器 `/kiosk`，雙向 JSON-RPC | 第 3 階段（已實作） |

本機 MCP 用 .NET 內建的 `HttpListener` 實作（`Agent/AgentHost.cs`），只支援 `initialize`、`ping`、`tools/list`、`tools/call`，沒有加新套件。需要伺服器主動推播（第 4 階段的事件）時，再評估換成官方 C# SDK（NuGet `ModelContextProtocol`）。

本機 MCP 的防護：只綁 `localhost`；帶有非本機 `Origin` 標頭的請求一律 403（防止網頁透過 DNS rebinding 呼叫）；設定 `Token` 後須帶 `Authorization: Bearer <Token>`。

連線方式（以 Claude Code 為例，先把 `Agent.Mcp.Enabled` 設為 `true` 並啟動 Foyer）：

```powershell
claude mcp add --transport http foyer http://localhost:8765/mcp
```

遠端連線（`Agent/RemoteLink.cs`）與管理伺服器（`server/FoyerHub`）：

- 機台設定 `Agent.Remote`：`ServerUrl`（正式環境用 `wss://`）、`KioskId`、`Token`。機台帶 `Authorization: Bearer <Token>` 與 `X-Kiosk-Id` 連線，伺服器比對自己設定檔中的 `Kiosks` 對照表，不符就拒絕。之後可升級為 mTLS。
- 同一條連線上雙向 JSON-RPC：伺服器 → 機台是 `tools/list`、`tools/call`（機台以 `operator` 身分執行，權限仍由機台自己檢查）；機台 → 伺服器是 `confirm`（請人確認）與 `audit`（稽核紀錄同步）。
- 斷線自動重連，指數退避（1 秒起，最長 60 秒）。斷線期間需要確認的工具一律拒絕。
- 伺服器的 `/mcp` 給維運 agent 用（需 `Authorization: Bearer <OperatorToken>`，帶 `Origin` 的瀏覽器請求一律拒絕）。工具清單是 `list_kiosks` 加上所有在線機台開放給 `operator` 的工具，每個工具多一個必填的 `kioskId`；要操作多台就逐台呼叫。
- 伺服器的 `/console` 是給人用的管理台（HTTP Basic 登入）：機台在線狀態、待確認清單（同意／拒絕）、最近 100 筆稽核紀錄。同意／拒絕的 API 另外要求 `X-Foyer-Console: 1` 標頭，防止跨站表單偽造。維運 agent 只有 `OperatorToken`，沒有管理台帳密，所以無法自己批准自己的請求。
- 伺服器啟動時若 `OperatorToken` 少於 16 字或 `Console:Password` 少於 8 字，直接拒絕啟動。
- 目前稽核紀錄只存在伺服器記憶體（最近 500 筆），重啟即消失；機台本機的稽核檔不受影響。

## 9. 稽核紀錄

- 格式：JSON Lines，存放於 exe 目錄下 `logs/agent-audit-YYYYMMDD.jsonl`，保留 30 天。
- 欄位：`time`、`principal`、`session`、`tool`、`args`（敏感欄位遮罩）、`decision`（allowed / denied / confirmed / timeout）、`ok`、`error`、`durationMs`。
- 遠端連線啟用時，同步上傳到管理伺服器。
- 稽核紀錄本身不提供刪除工具。

## 10. 隱私

- 攝像頭原始畫面預設**不離開機台**。對外只提供 `presence.changed` 這類事件，偵測在本機以 OpenCV 完成。
- `system_screenshot` 屬於 `risk: high`，預設只開放給 `operator` 且需要確認。
- 若案場需要把影像送到雲端模型，須在權限設定中明確開啟，並由案場負責告知訪客。
- 麥克風錄音只在內建 agent 對話期間存在記憶體中，不寫入磁碟。

## 11. 內建 agent（選用）

給沒有自己大腦的案場使用。預設關閉。

```
喚醒（presence 事件 / 按鈕 / 喚醒詞）
  → 麥克風收音 → 語音轉文字
  → LLM（tool use，工具清單 = visitor 權限可用的工具）
  → 執行工具 → 文字轉語音 → 喇叭播放
  → 若有外部程式工具（例如角色動作），同步呼叫
```

實作（`Agent/Assistant.cs`，設定 `Agent.Assistant`，預設關閉）：

- 只用本機模型，透過 OpenAI 相容 API 串接，換模型或推論引擎只改設定：
  - LLM：`LlmUrl` + `Model`，`/chat/completions` 含 tool calling。Ollama（`http://localhost:11434/v1`）、llama.cpp `llama-server`、LM Studio 都可以。模型要支援 tool calling，例如 Qwen 2.5 / Qwen 3、Llama 3.1 以上。
  - 語音轉文字：`SttUrl`，`/audio/transcriptions`。whisper.cpp server、faster-whisper-server 等都可以。沒設定時只能用文字（`Ask`）。
  - 文字轉語音：Windows 內建語音合成，`Voice` 填語音名稱或語系（如 `zh-TW`）。機台要先在 Windows 設定安裝中文語音。
- 工具清單 = `visitor` 權限可用的工具，執行時以 `visitor` 身分走同一套權限檢查、速率限制與稽核。模型再怎麼被誘導，也做不到訪客權限外的事。
- 網頁介面（`nativeHost`）：`Ask(text)` 送一句文字；`Listen()` 用預設麥克風聽一句話（音量超過 `SpeechLevel` 開始、安靜 `SilenceMs` 結束）再回答。狀態以 `window.onCSharpMessage({event:"assistant", state})` 推給網頁，`state` 為 `listening`、`thinking`、`speaking`、`idle`，可用來驅動角色動畫。
- 啟動時先送一句話預熱模型；`KeepAlive: -1`（Ollama）讓模型常駐，訪客不會碰到冷啟動。
- 小模型偶爾混入簡體字，`ToTraditional`（預設開）用 Windows 內建的 `LCMapStringEx` 逐字轉繁體，回答與工具參數都會轉。多義字（么、里、后）不轉，「台」會變成「臺」。
- `SystemPrompt` 必須寫入案場的真實資訊（地點、服務、營業時間）。實測 7B 模型即使被要求「不知道就說不知道」，仍會編造洗手間位置等細節。
- 一輪最多 `MaxToolRounds` 次工具呼叫；距上一句超過 `IdleSeconds` 秒就清掉對話記憶。錄音只在記憶體中，不寫入磁碟。
- 模型跑在本機，斷網不影響內建 agent。
- 實測（RTX 5060 Laptop 8 GB、Ollama 0.40、`qwen2.5:7b`）：模型常駐時，每輪對話含工具呼叫約 0.5 秒；開機冷啟動時，第一個問題約 10 秒；該模型第一次從磁碟載入約 2 分鐘。
- 訪客靠近自動喚醒：`Agent.Presence.Enabled` 且 `Assistant.WakeOnPresence: true` 時，`presence.changed` 變成有人就先說 `Greeting`（有設定才說），再聽一句話（需要 `SttUrl`）；訪客離開就清掉對話記憶。
- 尚未實作：喚醒詞。

## 12. 失敗與降級

| 狀況 | 行為 |
|---|---|
| 斷網 | 本機工具與內建 agent（本機模型）照常；遠端連線排隊重連 |
| 網頁未登記工具 | `content_*` 呼叫回傳「工具不存在」 |
| 工具逾時 | 回傳錯誤並寫入稽核，不重試（由大腦決定） |
| 外部程式當掉 | 推送 `app.exited`；`LaunchApp.AutoRestart: true` 時自動重啟並推送 `app.restarted`，10 分鐘內超過 3 次就推送 `app.restart_gave_up` 並停止重啟 |
| 確認請求無人回應 | 逾時視為拒絕 |

## 13. 現有程式需要的調整

| 項目 | 調整 |
|---|---|
| `UEWindowManager` | 改名為 `OverlayAppManager`，移除 UE 專屬預設值（例如預設視窗標題）。 |
| `javascript_bridge.cs` | 保留現有方法以維持相容；新增 `RegisterTools`、`CallTool`、`ListTools`，內部改走工具層。 |
| `MainWindow.xaml.cs` | 狀態收集、網頁導覽、外部程式啟動等邏輯抽出成工具可呼叫的方法。 |
| 新增 `Agent/AgentHost.cs`、`MainWindow.Tools.cs` | 第 1 階段已完成：工具登記、權限檢查、稽核 log、本機 MCP 都在 `AgentHost`；核心工具在 `MainWindow.Tools.cs`（partial class，直接使用 `MainWindow` 現有方法）。 |
| Log | 目前多數只寫 Console 或吞掉例外，需導向檔案，`system_logs` 才有內容可讀。 |

## 14. 分階段計畫

| 階段 | 內容 | 完成條件 |
|---|---|---|
| 1 | 工具登記表、權限檢查、稽核 log、核心工具、本機 MCP | 用 Claude Code 等 MCP client 連上本機 Foyer，能列出工具、調音量、讀狀態；被拒的呼叫有稽核紀錄。**已完成**，驗證腳本：`scripts/mcp-smoke.ps1` |
| 2 | JS bridge 的 `RegisterTools` / `CallTool`，內容工具 | 範例網頁登記 `content_*` 工具，經由 MCP 呼叫後網頁正確回應；換頁後工具失效。**已完成**，同一支 `scripts/mcp-smoke.ps1` 驗證 |
| 3 | 遠端連線、管理伺服器原型、人工確認流程 | 從管理台對兩台機台下指令；`risk: high` 工具需確認才執行。**已完成**，驗證腳本：`scripts/hub-smoke.ps1`（一台伺服器加兩台機台） |
| 4 | 內建 agent、外部程式工具、presence 偵測、自我診斷 | 訪客靠近自動喚醒並完成一輪語音對話；外部程式當掉後自動重啟並通知。**已完成**，`scripts/mcp-smoke.ps1` 驗證內建 agent 工具迴圈（模擬模型）、外部程式工具、當掉重啟、`system_diagnose`；presence 只能在現場實測 |

## 15. 待決問題

1. ~~管理伺服器要自己做，還是接既有平台~~ 已決定：自己做，原型為 `server/FoyerHub`（ASP.NET Core，無額外套件）。
2. 維運人員的操作介面放在哪裡：網頁管理台、Slack / Teams，或兩者都要？（目前已有網頁管理台 `/console`；Slack / Teams 尚未決定）
3. ~~內建 agent 的模型供應商與部署方式~~ 已決定：本機模型，經 OpenAI 相容 API 串接（Ollama 等）。
4. 是否需要 `local-admin` 以外的現場身分（例如店員），權限介於訪客與維運之間？
5. 多螢幕機台的工具是否需要指定螢幕參數？
6. ~~內容工具是否需要來源驗證~~ 已決定：只接受 `Agent.Content.AllowRegisterFrom` 內的頁面登記，預設為空。是否再加簽章，等有第三方內容時再評估。
