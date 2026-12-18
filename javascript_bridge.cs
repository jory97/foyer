using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace FoyerApp
{
    /// <summary>
    /// JavaScript 與 C# 之間的橋接類別
    /// 這個類別會被註冊到 WebView2，讓 JavaScript 可以呼叫
    /// </summary>
    [ClassInterface(ClassInterfaceType.AutoDual)]
    [ComVisible(true)]
    public class JavaScriptBridge
    {
        private readonly Dispatcher? _uiDispatcher;
        private readonly MicrophoneController? _microphoneController;
        private readonly CameraControllerV2? _cameraController;
        private readonly SpeakerController? _speakerController;
        private readonly Action<string>? _onMessageReceived;

        public event EventHandler<string>? MessageFromCSharp;

        /// <param name="uiDispatcher">UI 執行緒 Dispatcher，網頁呼叫 getMicVolume 等時需在 STA 執行，否則部分機台會回傳 0</param>
        public JavaScriptBridge(
            Dispatcher? uiDispatcher,
            MicrophoneController? microphoneController,
            CameraControllerV2? cameraController,
            SpeakerController? speakerController,
            Action<string>? onMessageReceived = null)
        {
            _uiDispatcher = uiDispatcher;
            _microphoneController = microphoneController;
            _cameraController = cameraController;
            _speakerController = speakerController;
            _onMessageReceived = onMessageReceived;
        }

        #region 麥克風控制

        /// <summary>
        /// 設定麥克風音量 (0-100)。在 UI 線程執行以確保 NAudio COM 正確，網頁才能讀到音量。
        /// </summary>
        public async Task<bool> SetMicrophoneVolume(int volume)
        {
            try
            {
                if (_microphoneController == null) return false;
                if (_uiDispatcher != null)
                    await await _uiDispatcher.InvokeAsync(() => _microphoneController.SetVolumeAsync(volume));
                else
                    await _microphoneController.SetVolumeAsync(volume);
                SendMessageToJavaScript($"{{\"event\":\"micVolumeChanged\",\"volume\":{volume}}}");
                return true;
            }
            catch (Exception ex)
            {
                SendMessageToJavaScript($"{{\"event\":\"error\",\"message\":\"設定麥克風音量失敗: {ex.Message}\"}}");
                return false;
            }
        }

        /// <summary>
        /// 取得麥克風音量。在 UI 線程執行，否則網頁（localhost:9000）會讀到 0。
        /// </summary>
        public async Task<float> GetMicrophoneVolume()
        {
            try
            {
                if (_microphoneController == null) return 0;
                float? volume;
                if (_uiDispatcher != null)
                {
                    var outer = _uiDispatcher.InvokeAsync(() => _microphoneController.GetVolumeAsync());
                    volume = await await outer;
                }
                else
                    volume = await _microphoneController.GetVolumeAsync();
                return volume ?? 0f;
            }
            catch { return 0; }
        }

        /// <summary>
        /// 取得可用麥克風列表（JSON 字串）
        /// </summary>
        public async Task<string> GetAvailableMicrophones()
        {
            try
            {
                if (_microphoneController == null) return "[]";
                System.Collections.Generic.List<MicrophoneDevice> mics;
                if (_uiDispatcher != null)
                    mics = await await _uiDispatcher.InvokeAsync(() => _microphoneController.GetAvailableMicrophonesAsync());
                else
                    mics = await _microphoneController.GetAvailableMicrophonesAsync();
                var json = System.Text.Json.JsonSerializer.Serialize(mics.Select(m => new { name = m.Name, deviceId = m.DeviceId, isDefault = m.IsDefault }));
                return json;
            }
            catch (Exception ex) { return $"{{\"error\":\"{ex.Message}\"}}"; }
        }

        /// <summary>
        /// 切換麥克風
        /// </summary>
        public async Task<bool> SetMicrophone(string deviceId)
        {
            try
            {
                if (_microphoneController == null) return false;
                if (_uiDispatcher != null)
                    await await _uiDispatcher.InvokeAsync(() => _microphoneController.SetMicrophoneAsync(deviceId));
                else
                    await _microphoneController.SetMicrophoneAsync(deviceId);
                SendMessageToJavaScript($"{{\"event\":\"microphoneChanged\",\"deviceId\":\"{deviceId}\"}}");
                return true;
            }
            catch (Exception ex)
            {
                SendMessageToJavaScript($"{{\"event\":\"error\",\"message\":\"切換麥克風失敗: {ex.Message}\"}}");
                return false;
            }
        }

        #endregion

        #region 喇叭控制

        /// <summary>
        /// 設定喇叭音量 (0-100)。在 UI 線程執行，否則網頁會讀到/設定失敗（顯示 0）。
        /// </summary>
        public async Task<bool> SetSpeakerVolume(int volume)
        {
            try
            {
                if (_speakerController == null) return false;
                if (_uiDispatcher != null)
                    await await _uiDispatcher.InvokeAsync(() => _speakerController.SetVolumeAsync(volume));
                else
                    await _speakerController.SetVolumeAsync(volume);
                SendMessageToJavaScript($"{{\"event\":\"speakerVolumeChanged\",\"volume\":{volume}}}");
                return true;
            }
            catch (Exception ex)
            {
                SendMessageToJavaScript($"{{\"event\":\"error\",\"message\":\"設定喇叭音量失敗: {ex.Message}\"}}");
                return false;
            }
        }

        /// <summary>
        /// 取得喇叭音量。在 UI 線程執行，否則網頁會讀到 0。
        /// </summary>
        public async Task<float> GetSpeakerVolume()
        {
            try
            {
                if (_speakerController == null) return 0;
                float? volume;
                if (_uiDispatcher != null)
                {
                    var outer = _uiDispatcher.InvokeAsync(() => _speakerController.GetVolumeAsync());
                    volume = await await outer;
                }
                else
                    volume = await _speakerController.GetVolumeAsync();
                return volume ?? 0f;
            }
            catch { return 0; }
        }

        /// <summary>
        /// 設定喇叭靜音。在 UI 線程執行。
        /// </summary>
        public async Task<bool> SetSpeakerMute(bool mute)
        {
            try
            {
                if (_speakerController == null) return false;
                if (_uiDispatcher != null)
                    await await _uiDispatcher.InvokeAsync(() => _speakerController.SetMuteAsync(mute));
                else
                    await _speakerController.SetMuteAsync(mute);
                SendMessageToJavaScript($"{{\"event\":\"speakerMuteChanged\",\"muted\":{mute.ToString().ToLower()}}}");
                return true;
            }
            catch (Exception ex)
            {
                SendMessageToJavaScript($"{{\"event\":\"error\",\"message\":\"設定靜音失敗: {ex.Message}\"}}");
                return false;
            }
        }

        /// <summary>
        /// 取得喇叭靜音狀態。在 UI 線程執行。
        /// </summary>
        public async Task<bool> GetSpeakerMute()
        {
            try
            {
                if (_speakerController == null) return false;
                bool? muted;
                if (_uiDispatcher != null)
                {
                    var outer = _uiDispatcher.InvokeAsync(() => _speakerController.GetMuteAsync());
                    muted = await await outer;
                }
                else
                    muted = await _speakerController.GetMuteAsync();
                return muted ?? false;
            }
            catch { return false; }
        }

        #endregion

        #region 攝影機控制

        /// <summary>
        /// 取得可用攝影機列表（JSON 字串）
        /// </summary>
        public async Task<string> GetAvailableCameras()
        {
            try
            {
                if (_cameraController == null)
                    return "[]";

                var cameras = await _cameraController.GetAvailableCamerasAsync();
                var json = System.Text.Json.JsonSerializer.Serialize(cameras.Select(c => new
                {
                    name = c.Name,
                    deviceId = c.DeviceId,
                    isEnabled = c.IsEnabled,
                    status = c.Status
                }));
                return json;
            }
            catch (Exception ex)
            {
                return $"{{\"error\":\"{ex.Message}\"}}";
            }
        }

        /// <summary>
        /// 啟用攝影機
        /// </summary>
        public async Task<bool> EnableCamera(string deviceId)
        {
            try
            {
                if (_cameraController == null)
                    return false;

                var result = await _cameraController.SetCameraEnabledAsync(deviceId, true);
                if (result)
                {
                    SendMessageToJavaScript($"{{\"event\":\"cameraEnabled\",\"deviceId\":\"{deviceId}\"}}");
                }
                return result;
            }
            catch (Exception ex)
            {
                SendMessageToJavaScript($"{{\"event\":\"error\",\"message\":\"啟用攝影機失敗: {ex.Message}\"}}");
                return false;
            }
        }

        /// <summary>
        /// 停用攝影機
        /// </summary>
        public async Task<bool> DisableCamera(string deviceId)
        {
            try
            {
                if (_cameraController == null)
                    return false;

                var result = await _cameraController.SetCameraEnabledAsync(deviceId, false);
                if (result)
                {
                    SendMessageToJavaScript($"{{\"event\":\"cameraDisabled\",\"deviceId\":\"{deviceId}\"}}");
                }
                return result;
            }
            catch (Exception ex)
            {
                SendMessageToJavaScript($"{{\"event\":\"error\",\"message\":\"停用攝影機失敗: {ex.Message}\"}}");
                return false;
            }
        }

        #endregion

        #region 🎯 UE 透明視窗控制

        /// <summary>
        /// 通知 C# 更新透明區域位置（從 JavaScript）
        /// </summary>
        public void UpdateTransparentRegion(int x, int y, int width, int height)
        {
            try
            {
                SendMessageToJavaScript($"{{\"event\":\"transparentRegionUpdated\",\"x\":{x},\"y\":{y},\"width\":{width},\"height\":{height}}}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"⚠️ 更新透明區域失敗: {ex.Message}");
            }
        }

        /// <summary>
        /// 通知 C# 滑鼠進入透明區域
        /// </summary>
        public void OnMouseEnterTransparentRegion()
        {
            SendMessageToJavaScript("{\"event\":\"mouseEnterTransparentRegion\"}");
        }

        /// <summary>
        /// 通知 C# 滑鼠離開透明區域
        /// </summary>
        public void OnMouseLeaveTransparentRegion()
        {
            SendMessageToJavaScript("{\"event\":\"mouseLeaveTransparentRegion\"}");
        }

        #endregion

        #region Agent 工具（Docs/agent-design.md 第 2 階段）

        // internal: set by MainWindow when the agent layer is on; not exposed to script.
        internal Func<string, string>? RegisterToolsHandler;
        internal Func<string>? ListToolsHandler;
        internal Func<string, string, Task<string>>? CallToolHandler;

        private const string AgentOff = "{\"ok\":false,\"error\":\"agent disabled\"}";

        /// <summary>網頁宣告 content_* 工具。toolsJson: [{name, description, inputSchema, risk}]。回傳 JSON。</summary>
        public string RegisterTools(string toolsJson) => RegisterToolsHandler?.Invoke(toolsJson) ?? AgentOff;

        /// <summary>訪客權限可用的工具清單（MCP tools/list 格式的 JSON 陣列）。</summary>
        public string ListTools() => ListToolsHandler?.Invoke() ?? "[]";

        /// <summary>以訪客身分呼叫工具。argsJson 為 JSON 物件字串。回傳 {ok, result} 或 {ok:false, error}。</summary>
        public Task<string> CallTool(string name, string argsJson) => CallToolHandler?.Invoke(name, argsJson) ?? Task.FromResult(AgentOff);

        internal Func<string, Task<string>>? AskHandler;
        internal Func<Task<(string? Heard, string? Reply)>>? ListenHandler;

        /// <summary>內建 agent：送出一句文字，回傳 {ok, reply}（並依設定唸出來）。</summary>
        public async Task<string> Ask(string text)
        {
            if (AskHandler == null) return "{\"ok\":false,\"error\":\"assistant disabled\"}";
            try { return System.Text.Json.JsonSerializer.Serialize(new { ok = true, reply = await AskHandler(text) }, AgentHost.Json); }
            catch (Exception ex) { return System.Text.Json.JsonSerializer.Serialize(new { ok = false, error = ex.Message }, AgentHost.Json); }
        }

        /// <summary>內建 agent：用麥克風聽一句話並回答。回傳 {ok, heard, reply}；沒人說話時 heard 為 null。</summary>
        public async Task<string> Listen()
        {
            if (ListenHandler == null) return "{\"ok\":false,\"error\":\"assistant disabled\"}";
            try
            {
                var (heard, reply) = await ListenHandler();
                return System.Text.Json.JsonSerializer.Serialize(new { ok = true, heard, reply }, AgentHost.Json);
            }
            catch (Exception ex) { return System.Text.Json.JsonSerializer.Serialize(new { ok = false, error = ex.Message }, AgentHost.Json); }
        }

        /// <summary>推送事件給網頁（window.onCSharpMessage）。</summary>
        internal void Emit(string json) => SendMessageToJavaScript(json);

        #endregion

        #region 訊息通訊

        /// <summary>
        /// 從 JavaScript 接收訊息
        /// </summary>
        public void ReceiveMessage(string message)
        {
            _onMessageReceived?.Invoke(message);
        }

        /// <summary>
        /// 發送訊息到 JavaScript
        /// </summary>
        private void SendMessageToJavaScript(string message)
        {
            MessageFromCSharp?.Invoke(this, message);
        }

        /// <summary>
        /// 通用的同步方法（用於測試）
        /// </summary>
        public string Echo(string message)
        {
            return $"Echo from C#: {message}";
        }

        /// <summary>
        /// 取得系統資訊
        /// </summary>
        public string GetSystemInfo()
        {
            var info = new
            {
                os = Environment.OSVersion.ToString(),
                machineName = Environment.MachineName,
                userName = Environment.UserName,
                version = Environment.Version.ToString()
            };
            return System.Text.Json.JsonSerializer.Serialize(info);
        }

        #endregion
    }
}