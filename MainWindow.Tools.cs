using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace FoyerApp
{
    /// <summary>Core agent tools: existing MainWindow abilities exposed through AgentHost (Docs/agent-design.md §6.1).</summary>
    public partial class MainWindow
    {
        private AgentHost? _agent;
        private RemoteLink? _remote;
        private Assistant? _assistant;
        private AppToolPipe? _appTools;
        private Presence? _presence;
        private string? _llmUrl;
        private string[] _contentToolOrigins = Array.Empty<string>();
        private readonly Dictionary<int, TaskCompletionSource<JsonElement>> _pendingContentCalls = new(); // UI thread only
        private int _contentCallSeq;

        /// <summary>
        /// Foyer events (presence.changed, app.exited, app.restarted...): to the page as window.onCSharpMessage({event, ...}),
        /// and to the audit log, which also reaches the management server console.
        /// </summary>
        private void EmitEvent(string name, JsonObject data)
        {
            Console.WriteLine($"   📣 {name} {data.ToJsonString(AgentHost.Json)}");
            _agent?.Event(name, data);
            var msg = (JsonObject)data.DeepClone();
            msg["event"] = name;
            _jsBridge?.Emit(msg.ToJsonString(AgentHost.Json));
        }

        /// <summary>Starts the agent layer when appsettings.json has an "Agent" section; otherwise does nothing.</summary>
        private void InitializeAgent()
        {
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string configPath = Path.Combine(baseDir, "appsettings.json");
                if (!File.Exists(configPath)) return;
                using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
                if (!doc.RootElement.TryGetProperty("Agent", out var cfg)) return;

                _agent = new AgentHost(Dispatcher, cfg, baseDir);
                RegisterCoreTools(_agent);
                if (cfg.TryGetProperty("Content", out var content) && content.TryGetProperty("AllowRegisterFrom", out var from))
                    _contentToolOrigins = from.EnumerateArray().Select(e => e.GetString() ?? "").ToArray();
                if (_jsBridge != null)
                {
                    _jsBridge.RegisterToolsHandler = RegisterContentTools;
                    _jsBridge.ListToolsHandler = () => _agent.ToolsFor("visitor").ToJsonString(AgentHost.Json);
                    _jsBridge.CallToolHandler = CallToolAsVisitorAsync;
                }

                if (cfg.TryGetProperty("Mcp", out var mcp) && mcp.TryGetProperty("Enabled", out var en) && en.GetBoolean())
                {
                    int port = mcp.TryGetProperty("Port", out var pt) ? pt.GetInt32() : 8765;
                    string? token = mcp.TryGetProperty("Token", out var tk) ? tk.GetString() : null;
                    _agent.StartMcp(port, token);
                    Console.WriteLine($"   🤖 Agent MCP: http://localhost:{port}/mcp");
                }

                if (cfg.TryGetProperty("Assistant", out var asst) && asst.TryGetProperty("Enabled", out var aen) && aen.GetBoolean() && _jsBridge != null)
                {
                    var bridge = _jsBridge;
                    _assistant = new Assistant(_agent, asst);
                    _llmUrl = asst.TryGetProperty("LlmUrl", out var lu) ? lu.GetString() : "http://localhost:11434/v1";
                    // Tell the page (e.g. an avatar) what the assistant is doing: window.onCSharpMessage({event:"assistant", state, ...}).
                    _assistant.StateChanged += (state, details) =>
                    {
                        details["event"] = "assistant";
                        details["state"] = state;
                        bridge.Emit(details.ToJsonString(AgentHost.Json));
                    };
                    bridge.AskHandler = async text => await _assistant.AskAsync(text);
                    bridge.ListenHandler = _assistant.ListenAsync;
                    Console.WriteLine("   🗣️ 內建 agent 已啟用");
                    _ = Task.Run(_assistant.WarmUpAsync); // off the UI thread: first HTTP call can stall on proxy detection
                }

                if (cfg.TryGetProperty("AppTools", out var apps) && apps.TryGetProperty("Enabled", out var apen) && apen.GetBoolean())
                {
                    _appTools = new AppToolPipe(_agent);
                    _appTools.Start();
                    Console.WriteLine($"   🔌 外部程式工具：\\\\.\\pipe\\{AppToolPipe.PipeName}");
                }

                if (cfg.TryGetProperty("Presence", out var pres) && pres.TryGetProperty("Enabled", out var pen) && pen.GetBoolean())
                {
                    _presence = new Presence(pres); // fed by the camera preview (MainWindow.xaml.cs FrameReceived)
                    _presence.Changed += (present, faces) => Dispatcher.InvokeAsync(() =>
                    {
                        EmitEvent("presence.changed", new JsonObject { ["present"] = present, ["faces"] = faces });
                        if (_assistant == null) return;
                        if (!present) _assistant.Forget();
                        else if (_assistant.WakeOnPresence) _ = _assistant.WakeAsync();
                    });
                    Console.WriteLine("   👀 人員偵測已啟用（本機處理，不保存畫面）");
                }

                if (cfg.TryGetProperty("Remote", out var remote) && remote.TryGetProperty("Enabled", out var ren) && ren.GetBoolean())
                {
                    _remote = new RemoteLink(_agent,
                        remote.GetProperty("ServerUrl").GetString() ?? "",
                        remote.GetProperty("KioskId").GetString() ?? "",
                        remote.GetProperty("Token").GetString() ?? "");
                    _remote.Start();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"   ❌ Agent 初始化失敗: {ex.Message}");
            }
        }

        private void RegisterCoreTools(AgentHost agent)
        {
            void Tool(string name, string risk, string description, string schema, Func<JsonElement, Task<object?>> run) =>
                agent.Register(new AgentTool(name, description, risk, Schema(schema), run));

            Tool("system_status", "low", "Foyer status: device connections, current URL, overlay app, volumes, version.", "", async _ => new
            {
                version = typeof(MainWindow).Assembly.GetName().Version?.ToString(3),
                webViewReady = _isWebViewReady,
                microphone = _isMicrophoneConnected,
                speaker = _isSpeakerConnected,
                camera = _isCameraConnected,
                url = WebView.CoreWebView2?.Source,
                overlayApp = _launchedExternalProcessName,
                overlayAppRunning = _launchedExternalProcessName != null && Process.GetProcessesByName(_launchedExternalProcessName).Length > 0,
                speakerVolume = _speakerController == null ? null : await _speakerController.GetVolumeAsync(),
                speakerMuted = _speakerController == null ? null : await _speakerController.GetMuteAsync(),
                micVolume = _microphoneController == null ? null : await _microphoneController.GetVolumeAsync(),
            });
            Tool("system_diagnose", "low", "Self-check: web content, devices, overlay app, local model, management server, camera frames, disk space. Each check has ok and detail.", "", async _ =>
            {
                var checks = new List<(string Name, bool Ok, string Detail)>();
                void Check(string name, bool ok, string detail) => checks.Add((name, ok, detail));

                Check("webview", _isWebViewReady, WebView.CoreWebView2?.Source ?? "not ready");
                Check("microphone", _isMicrophoneConnected, _isMicrophoneConnected ? "connected" : "not found");
                Check("speaker", _isSpeakerConnected, _isSpeakerConnected ? "connected" : "not found");
                Check("camera", _isCameraConnected, _isCameraConnected ? "connected" : "not found");
                if (_launchedExternalProcessName != null)
                {
                    bool running = Process.GetProcessesByName(_launchedExternalProcessName).Length > 0;
                    Check("overlay_app", running, running ? $"{_launchedExternalProcessName} running" : $"{_launchedExternalProcessName} not running");
                }
                if (_llmUrl != null)
                {
                    try
                    {
                        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(3) };
                        using var res = await http.GetAsync(_llmUrl.TrimEnd('/') + "/models");
                        Check("local_model", res.IsSuccessStatusCode, $"{_llmUrl} → HTTP {(int)res.StatusCode}");
                    }
                    catch (Exception ex) { Check("local_model", false, $"{_llmUrl} unreachable: {ex.Message}"); }
                }
                if (_remote != null) Check("management_server", _remote.Connected, _remote.Connected ? "connected" : "not connected (retrying)");
                if (_presence != null)
                {
                    double age = (DateTime.Now - _presence.LastFrame).TotalSeconds;
                    Check("camera_frames", age < 5, _presence.LastFrame == DateTime.MinValue ? "no frames yet" : $"last frame {age:0.0}s ago");
                }
                if (_appTools != null) Check("app_tools", true, "connected: " + (string.Join(", ", _appTools.ConnectedApps) is { Length: > 0 } a ? a : "none"));
                var drive = new DriveInfo(Path.GetPathRoot(AppDomain.CurrentDomain.BaseDirectory)!);
                double freeGb = drive.AvailableFreeSpace / 1024d / 1024 / 1024;
                Check("disk", freeGb >= 1, $"{freeGb:0.0} GB free");

                return new { ok = checks.All(c => c.Ok), checks = checks.Select(c => new { name = c.Name, ok = c.Ok, detail = c.Detail }) };
            });
            Tool("system_logs", "medium", "Last N lines of today's agent audit log.", "lines:integer?", a =>
                Task.FromResult<object?>(agent.ReadAudit(OptInt(a, "lines", 50, 1, 500))));
            Tool("system_screenshot", "high", "PNG screenshot of the web content (not the overlay app).", "", async _ =>
            {
                var web = WebView.CoreWebView2 ?? throw new InvalidOperationException("WebView2 not ready");
                using var png = new MemoryStream();
                await web.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, png);
                return new PngImage(Convert.ToBase64String(png.ToArray()));
            });
            Tool("device_rescan", "low", "Re-detect microphones, speakers and cameras.", "", async _ =>
            {
                await RescanDevicesAsync();
                return new { microphone = _isMicrophoneConnected, speaker = _isSpeakerConnected, camera = _isCameraConnected };
            });

            Tool("audio_list_devices", "low", "List speakers.", "", async _ =>
                (await Need(_speakerController, "speaker").GetAvailableSpeakersAsync()).Select(d => new { d.Name, d.DeviceId, d.IsDefault }));
            Tool("audio_select_device", "low", "Switch the speaker by deviceId.", "deviceId:string", async a =>
            { await Need(_speakerController, "speaker").SetSpeakerAsync(Str(a, "deviceId")); return "ok"; });
            Tool("audio_set_volume", "low", "Set speaker volume, 0-100.", "volume:integer", async a =>
            { await Need(_speakerController, "speaker").SetVolumeAsync(Int(a, "volume", 0, 100)); return "ok"; });
            Tool("audio_set_mute", "low", "Mute or unmute the speaker.", "mute:boolean", async a =>
            { await Need(_speakerController, "speaker").SetMuteAsync(Bool(a, "mute")); return "ok"; });

            Tool("mic_list_devices", "low", "List microphones.", "", async _ =>
                (await Need(_microphoneController, "microphone").GetAvailableMicrophonesAsync()).Select(d => new { d.Name, d.DeviceId, d.IsDefault }));
            Tool("mic_select_device", "low", "Switch the microphone by deviceId.", "deviceId:string", async a =>
            { await Need(_microphoneController, "microphone").SetMicrophoneAsync(Str(a, "deviceId")); return "ok"; });
            Tool("mic_set_volume", "low", "Set microphone volume, 0-100.", "volume:integer", async a =>
            { await Need(_microphoneController, "microphone").SetVolumeAsync(Int(a, "volume", 0, 100)); return "ok"; });

            Tool("camera_list", "low", "List cameras and whether each is enabled.", "", async _ =>
                (await Need(_cameraController, "camera").GetAvailableCamerasAsync()).Select(c => new { c.Name, c.DeviceId, c.IsEnabled, c.Status }));
            Tool("camera_set_enabled", "medium", "Enable or disable a camera device (may need admin rights).", "deviceId:string enabled:boolean", async a =>
                await Need(_cameraController, "camera").SetCameraEnabledAsync(Str(a, "deviceId"), Bool(a, "enabled")));

            Tool("display_list", "low", "List monitors with brightness support and current brightness.", "", _ =>
                Task.FromResult<object?>(MonitorDisplayHelper.EnumerateMonitors()
                    .Select(m => new { m.Id, m.DisplayName, m.SupportsBrightness, m.SupportsContrast, brightness = MonitorDisplayHelper.GetBrightness(m) }).ToList()));
            Tool("display_set_brightness", "low", "Set brightness 0-100 on one monitor, or all monitors when monitorId is omitted.", "percent:integer monitorId:string?", a =>
                Task.FromResult<object?>(MonitorDisplayHelper.SetBrightness(Monitor(a), Int(a, "percent", 0, 100))));
            Tool("display_set_contrast", "low", "Set contrast 0-100 on one monitor, or all monitors when monitorId is omitted.", "percent:integer monitorId:string?", a =>
                Task.FromResult<object?>(MonitorDisplayHelper.SetContrast(Monitor(a), Int(a, "percent", 0, 100))));

            Tool("web_navigate", "medium", "Open a URL or local .html path in the web view.", "url:string", a =>
            {
                UrlTextBox.Text = Str(a, "url");
                NavigateToUrl(); // same normalization as the address bar
                return Task.FromResult<object?>(UrlTextBox.Text);
            });
            Tool("web_reload", "low", "Reload the current page.", "", _ => { RefreshWebView(); return Task.FromResult<object?>("ok"); });

            Tool("app_launch", "high", "Start the overlay app configured in appsettings LaunchApp.", "", _ =>
            {
                LaunchExternalApp();
                return Task.FromResult<object?>(_launchedExternalProcessName ?? "LaunchApp is disabled or misconfigured");
            });
            Tool("app_stop", "high", "Stop the overlay app.", "", _ => { KillExternalApp(); return Task.FromResult<object?>("ok"); });
            Tool("app_sync_window", "medium", "Re-sync the overlay app window to Foyer's position and size.", "", _ =>
            {
                SyncPositionButton_Click(this, new RoutedEventArgs());
                return Task.FromResult<object?>(WindowControlStatusText.Text);
            });
            Tool("app_set_passthrough", "medium", "Let mouse clicks pass through Foyer to the overlay app.", "enabled:boolean", a =>
            {
                if (Bool(a, "enabled")) EnablePassthroughButton_Click(this, new RoutedEventArgs());
                else DisablePassthroughButton_Click(this, new RoutedEventArgs());
                return Task.FromResult<object?>(MousePassthroughStatusText.Text);
            });
        }

        // ── content tools: declared by the web page (Docs/agent-design.md §6.2) ──

        /// <summary>nativeHost.RegisterTools(json): the current page declares content_* tools. Returns a JSON result.</summary>
        private string RegisterContentTools(string toolsJson)
        {
            try
            {
                var agent = _agent ?? throw new InvalidOperationException("agent disabled");
                string page = WebView.CoreWebView2?.Source ?? "";
                if (!_contentToolOrigins.Any(o => AgentHost.Glob(o, page)))
                    throw new InvalidOperationException($"page may not register tools (Agent.Content.AllowRegisterFrom): {page}");

                using var doc = JsonDocument.Parse(toolsJson);
                var names = new List<string>();
                foreach (var t in doc.RootElement.EnumerateArray())
                {
                    string name = Str(t, "name");
                    if (!Regex.IsMatch(name, "^content_[A-Za-z0-9_]{1,56}$"))
                        throw new ArgumentException($"tool name must match content_[A-Za-z0-9_]: {name}");
                    string risk = Has(t, "risk", JsonValueKind.String, out var r) && r.GetString() is "low" or "medium" or "high" ? r.GetString()! : "medium";
                    var schema = Has(t, "inputSchema", JsonValueKind.Object, out var sc) ? JsonNode.Parse(sc.GetRawText())!.AsObject() : Schema("");
                    string description = Has(t, "description", JsonValueKind.String, out var d) ? d.GetString()! : "";
                    agent.Register(new AgentTool(name, description, risk, schema, a => CallContentToolAsync(name, a)));
                    names.Add(name);
                }
                Console.WriteLine($"🧩 網頁登記內容工具: {string.Join(", ", names)}");
                return JsonSerializer.Serialize(new { ok = true, registered = names }, AgentHost.Json);
            }
            catch (Exception ex)
            {
                return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, AgentHost.Json);
            }
        }

        /// <summary>Runs a content tool by posting {type:"tool_call"} to the page and waiting for its {type:"tool_result"}.</summary>
        private async Task<object?> CallContentToolAsync(string name, JsonElement args)
        {
            var web = WebView.CoreWebView2 ?? throw new InvalidOperationException("WebView2 not ready");
            int id = ++_contentCallSeq;
            var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingContentCalls[id] = reply;
            try
            {
                web.PostWebMessageAsJson(new JsonObject
                {
                    ["type"] = "tool_call",
                    ["id"] = id,
                    ["name"] = name,
                    ["args"] = JsonNode.Parse(args.ValueKind == JsonValueKind.Undefined ? "{}" : args.GetRawText()),
                }.ToJsonString());
                var r = await reply.Task.WaitAsync(TimeSpan.FromSeconds(10));
                if (r.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
                    return r.TryGetProperty("result", out var result) ? result.Clone() : null;
                throw new InvalidOperationException(Has(r, "error", JsonValueKind.String, out var err) ? err.GetString() : "page reported failure");
            }
            catch (TimeoutException) { throw new TimeoutException($"page did not answer '{name}' within 10s"); }
            finally { _pendingContentCalls.Remove(id); }
        }

        /// <summary>Handles {type:"tool_result"} messages; returns false for any other message.</summary>
        private bool TryCompleteContentCall(string messageJson)
        {
            try
            {
                using var doc = JsonDocument.Parse(messageJson);
                var m = doc.RootElement;
                if (!Has(m, "type", JsonValueKind.String, out var type) || type.GetString() != "tool_result") return false;
                if (Has(m, "id", JsonValueKind.Number, out var id) && _pendingContentCalls.TryGetValue(id.GetInt32(), out var pending))
                    pending.TrySetResult(m.Clone());
                return true;
            }
            catch (JsonException) { return false; }
        }

        /// <summary>A new document drops the old page's tools and fails its unanswered calls.</summary>
        private void DropContentTools()
        {
            _agent?.Unregister(n => n.StartsWith("content_"));
            foreach (var pending in _pendingContentCalls.Values)
                pending.TrySetException(new InvalidOperationException("page navigated away"));
        }

        /// <summary>nativeHost.CallTool(name, argsJson): the page (visitor brain) calls any tool the visitor policy allows.</summary>
        private async Task<string> CallToolAsVisitorAsync(string name, string argsJson)
        {
            if (_agent == null) return JsonSerializer.Serialize(new { ok = false, error = "agent disabled" });
            JsonElement args;
            try { args = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson).RootElement.Clone(); }
            catch (JsonException ex) { return JsonSerializer.Serialize(new { ok = false, error = "args is not JSON: " + ex.Message }, AgentHost.Json); }
            var (ok, result) = await _agent.CallAsync("visitor", name, args);
            return ok
                ? JsonSerializer.Serialize(new { ok, result = result is PngImage ? "(image)" : result }, AgentHost.Json)
                : JsonSerializer.Serialize(new { ok, error = result?.ToString() }, AgentHost.Json);
        }

        // ── argument helpers: tool input is untrusted, reject anything malformed ──

        /// <summary>"name:type name2:type?" → JSON Schema object; "?" marks an optional property.</summary>
        private static JsonObject Schema(string spec)
        {
            var props = new JsonObject();
            var required = new JsonArray();
            foreach (var part in spec.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var (name, type) = (part.Split(':')[0], part.Split(':')[1]);
                props[name] = new JsonObject { ["type"] = type.TrimEnd('?') };
                if (!type.EndsWith('?')) required.Add(name);
            }
            return new JsonObject { ["type"] = "object", ["properties"] = props, ["required"] = required };
        }

        private static T Need<T>(T? controller, string what) where T : class =>
            controller ?? throw new InvalidOperationException($"{what} controller not available");

        private static bool Has(JsonElement a, string key, JsonValueKind kind, out JsonElement v)
        {
            v = default;
            return a.ValueKind == JsonValueKind.Object && a.TryGetProperty(key, out v) && v.ValueKind == kind;
        }

        private static string Str(JsonElement a, string key) =>
            Has(a, key, JsonValueKind.String, out var v) ? v.GetString()! : throw new ArgumentException($"'{key}' must be a string");

        private static bool Bool(JsonElement a, string key) =>
            a.ValueKind == JsonValueKind.Object && a.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? v.GetBoolean() : throw new ArgumentException($"'{key}' must be true or false");

        private static int Int(JsonElement a, string key, int min, int max) =>
            Has(a, key, JsonValueKind.Number, out var v) && v.TryGetInt32(out var i) && i >= min && i <= max
                ? i : throw new ArgumentException($"'{key}' must be an integer {min}-{max}");

        private static int OptInt(JsonElement a, string key, int fallback, int min, int max) =>
            a.ValueKind == JsonValueKind.Object && a.TryGetProperty(key, out _) ? Int(a, key, min, max) : fallback;

        private static MonitorDisplayHelper.MonitorInfo? Monitor(JsonElement a) =>
            !Has(a, "monitorId", JsonValueKind.String, out var v) ? null
                : MonitorDisplayHelper.EnumerateMonitors().FirstOrDefault(m => m.Id == v.GetString())
                  ?? throw new ArgumentException($"unknown monitorId '{v.GetString()}'");
    }
}
