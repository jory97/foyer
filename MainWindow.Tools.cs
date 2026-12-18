using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace FoyerApp
{
    /// <summary>Core agent tools: existing MainWindow abilities exposed through AgentHost (Docs/agent-design.md §6.1).</summary>
    public partial class MainWindow
    {
        private AgentHost? _agent;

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

                if (cfg.TryGetProperty("Mcp", out var mcp) && mcp.TryGetProperty("Enabled", out var en) && en.GetBoolean())
                {
                    int port = mcp.TryGetProperty("Port", out var pt) ? pt.GetInt32() : 8765;
                    string? token = mcp.TryGetProperty("Token", out var tk) ? tk.GetString() : null;
                    _agent.StartMcp(port, token);
                    Console.WriteLine($"   🤖 Agent MCP: http://localhost:{port}/mcp");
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
