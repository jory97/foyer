using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace FoyerApp
{
    public partial class MainWindow : Window
    {
        private MicrophoneController? _microphoneController;
        private CameraControllerV2? _cameraController;
        private CameraControllerOpenCV? _cameraControllerOpenCV;  // OpenCV 攝像頭控制器
        private SpeakerController? _speakerController;
        private JavaScriptBridge? _jsBridge;
        private UEWindowManager? _ueWindowManager;  // 🎯 UE 視窗管理器
        private bool _isInitialized = false;
        
        private System.Threading.Timer? _micVolumeTimer;
        private System.Threading.Timer? _speakerVolumeTimer;
        private float _pendingMicVolume = 0;
        private float _pendingSpeakerVolume = 0;
        private bool _isUpdatingMicVolume = false;
        private bool _isUpdatingSpeakerVolume = false;
        
        // 🎯 控制面板滑動動畫相關
        private bool _isPanelVisible = true;
        private double _panelOriginalHeight = 530;
        private bool _isAnimating = false;
        
        // 🎯 全螢幕前儲存的視窗位置、大小與狀態
        private double _savedLeft, _savedTop, _savedWidth, _savedHeight;
        private WindowState _savedWindowState = WindowState.Normal;
        
        // 🎯 連線狀態追蹤
        private bool _isMicrophoneConnected = false;
        private bool _isSpeakerConnected = false;
        private bool _isCameraConnected = false;
        private bool _isWebViewReady = false;
        private bool _isFoyerPlayerRunning = false;

        // 🎯 重新整理裝置提示計時器（關閉視窗時停止，避免計時器觸發導致閃退）
        private System.Windows.Threading.DispatcherTimer? _refreshStatusTimer;

        // 🎯 目前選中的書籤（null = 無選中，點同一書籤再點一次會清空）
        private string? _selectedBookmarkKey = null;

        // 🎯 自動啟動的外部應用程式名稱（關閉時依此名稱找到並結束程式）
        private string? _launchedExternalProcessName = null;

        // 🎯 滑鼠穿透控制浮動視窗（Kiosk 無鍵盤時點擊停用穿透）
        private PassthroughControlWindow? _passthroughControlWindow = null;

        // 🎯 滑鼠穿透啟用前的視窗位置（專用，避免被其他功能覆蓋）
        private double _passthroughSavedLeft, _passthroughSavedTop, _passthroughSavedWidth, _passthroughSavedHeight;
        private WindowState _passthroughSavedWindowState = WindowState.Normal;

        public MainWindow()
        {
            InitializeComponent();
            
            // 隱藏面板時若視窗被縮小，自動還原（避免 Kiosk 誤觸縮小）
            StateChanged += MainWindow_StateChanged;
            
            Loaded += (s, e) =>
            {
                Console.WriteLine("✅ 視窗已載入");
                _savedLeft = Left;
                _savedTop = Top;
                _savedWidth = Width;
                _savedHeight = Height;

                // 🎯 初始化 UE 視窗管理器
                InitializeUEWindowManager();

                // 🎯 啟動時自動將主視窗帶到最上層（延遲執行，避免被其他視窗蓋住）
                _ = Dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        await Task.Delay(500);
                        if (IsLoaded)
                        {
                            Activate();
                            Topmost = true;
                            Topmost = false;
                        }
                    }
                    catch { }
                });

                // 書籤列預設不選中，不顯示任何內容
                _selectedBookmarkKey = null;
                ShowPanelForBookmark(null);
                SetBookmarkSelected(null);
            };
            
            InitializeAsync();
        }

        /// <summary>
        /// 初始化 UE 視窗管理器
        /// </summary>
        private void InitializeUEWindowManager()
        {
            try
            {
                _ueWindowManager = new UEWindowManager(this);

                // 訂閱狀態變化事件（輸出到 Console）
                _ueWindowManager.StatusChanged += (s, status) =>
                {
                    Console.WriteLine($"📺 UE 視窗管理器: {status}");
                };

                // 檢查系統相容性
                if (_ueWindowManager.CheckSystemCompatibility())
                {
                    Console.WriteLine("✅ UE 視窗管理器已初始化");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ 初始化 UE 視窗管理器失敗: {ex.Message}");
            }
        }

        private async void InitializeAsync()
        {
            try
            {
                Console.WriteLine("━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━");
                Console.WriteLine("🚀 Foyer 初始化開始");
                Console.WriteLine("━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━");
                
                // 1. WebView2 初始化（允許 localhost:9000 等頁面自動播放音訊，與 YouTube 行為一致）
                Console.WriteLine("\n📱 [1/5] 初始化 WebView2...");
                var envOptions = new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = "--autoplay-policy=no-user-gesture-required" };
                var env = await CoreWebView2Environment.CreateAsync(null, null, envOptions);
                await WebView.EnsureCoreWebView2Async(env);
                ConfigureWebView2();
                _isWebViewReady = true;
                Console.WriteLine("   ✅ WebView2 就緒 (Chromium 核心)");

                // 2. 麥克風初始化與測試
                Console.WriteLine("\n🎤 [2/5] 初始化麥克風...");
                _microphoneController = new MicrophoneController();
                _microphoneController.Initialize(); // 同步初始化
                // await _microphoneController.InitializeAsync(); // 移除這行
                _isMicrophoneConnected = await TestMicrophoneConnectionAsync();
                await LoadMicrophonesAsync();
                
                _microphoneController.VolumeChanged += (sender, volume) =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        if (!_isUpdatingMicVolume)
                        {
                            MicrophoneVolumeSlider.Value = volume;
                            VolumeLabel.Content = $"{volume:F0}%";
                        }
                    });
                };

                // 3. 喇叭初始化與測試
                Console.WriteLine("\n🔊 [3/5] 初始化喇叭...");
                _speakerController = new SpeakerController();
                // await _speakerController.InitializeAsync(); // 假設 SpeakerController 也需要類似修改
                await _speakerController.InitializeAsync(); // Speaker暫時保持
                _isSpeakerConnected = await TestSpeakerConnectionAsync();
                await LoadSpeakersAsync();

                _speakerController.VolumeChanged += (sender, volume) =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        if (!_isUpdatingSpeakerVolume && SpeakerVolumeSlider != null)
                        {
                            SpeakerVolumeSlider.Value = volume;
                            SpeakerVolumeLabel.Content = $"{volume:F0}%";
                        }
                    });
                };

                // 4. 攝像頭初始化與測試 (使用 OpenCV)
                Console.WriteLine("\n📷 [4/5] 初始化攝像頭 (OpenCV)...");
                
                // 初始化 OpenCV 攝像頭控制器
                try
                {
                    _cameraControllerOpenCV = new CameraControllerOpenCV();
                    
                    // 訂閱視訊幀事件
                    _cameraControllerOpenCV.FrameReceived += (s, frame) =>
                    {
                        CameraPreviewImage.Source = frame;
                        if (NoCameraText.Visibility == Visibility.Visible)
                        {
                            NoCameraText.Visibility = Visibility.Collapsed;
                        }
                    };
                    
                    // 訂閱狀態變化事件
                    _cameraControllerOpenCV.StatusChanged += (s, status) =>
                    {
                        Dispatcher.Invoke(() =>
                        {
                            CameraStatusText.Text = status;
                            if (status.Contains("✅"))
                            {
                                CameraStatusText.Foreground = new SolidColorBrush(Colors.Green);
                            }
                            else if (status.Contains("❌"))
                            {
                                CameraStatusText.Foreground = new SolidColorBrush(Colors.Red);
                            }
                            else
                            {
                                CameraStatusText.Foreground = new SolidColorBrush(Colors.Orange);
                            }
                        });
                    };
                    
                    Console.WriteLine("   ✅ OpenCV 攝像頭控制器已初始化");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"   ❌ OpenCV 攝像頭控制器初始化失敗: {ex.Message}");
                }

                _cameraController = new CameraControllerV2();
                _isCameraConnected = await TestCameraConnectionAsync();
                await LoadCamerasAsync();
                await AutoEnableFirstCameraAsync();
                
                // 攝像頭可用時預設自動開啟預覽（按鈕保留，預設為已開啟狀態）
                if (_cameraControllerOpenCV != null && CameraComboBox.Items.Count > 0)
                {
                    var cameraIndex = CameraComboBox.SelectedIndex >= 0 ? CameraComboBox.SelectedIndex : 0;
                    var started = await _cameraControllerOpenCV.StartCameraAsync(cameraIndex);
                    if (started)
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            NoCameraText.Visibility = Visibility.Collapsed;
                            CameraStatusText.Text = "✅ 攝像頭已開啟（預設）";
                            CameraStatusText.Foreground = new SolidColorBrush(Colors.Green);
                        });
                        Console.WriteLine("   📷 攝像頭預設已自動開啟");
                    }
                }
                
                // 5. JavaScript Bridge 初始化
                Console.WriteLine("\n🌉 [5/5] 初始化 JavaScript Bridge...");
                InitializeJavaScriptBridge();
                
                // 6. 自動啟動外部應用程式（依 appsettings.json 的 LaunchApp 設定）
                Console.WriteLine("\n🚀 [6] 檢查外部應用程式啟動設定...");
                LaunchExternalApp();
                
                // 7. 導航：若有命令列參數（指定 HTML 或 URL）則開啟該頁，否則用 localhost:9000
                string startUrl = GetStartUrlFromCommandLine();
                Console.WriteLine($"\n🌐 導航到: {startUrl}");
                WebView.CoreWebView2.Navigate(startUrl);
                UrlTextBox.Text = startUrl;
                
                _isInitialized = true;
                
                // 8. 顯示連線狀態報告
                Console.WriteLine("\n━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━");
                Console.WriteLine("📊 系統狀態報告");
                Console.WriteLine("━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━");
                PrintConnectionStatus();
                Console.WriteLine("━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━");
                Console.WriteLine("🎉 所有初始化完成！");
                Console.WriteLine("━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━\n");
                
                // 9. 若任一裝置為 0，延遲 2.5 秒再重試一次（部分機台驅動較晚就緒）
                var micCount = MicrophoneComboBox?.Items?.Count ?? 0;
                var spkCount = SpeakerComboBox?.Items?.Count ?? 0;
                var camCount = CameraComboBox?.Items?.Count ?? 0;
                if (micCount == 0 || spkCount == 0 || camCount == 0)
                {
                    Console.WriteLine("⚠️ 部分裝置未偵測到，將於 2.5 秒後自動重試一次...");
                    var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
                    timer.Tick += async (s, _) =>
                    {
                        timer.Stop();
                        try
                        {
                            Console.WriteLine("🔄 延遲重試：重新載入裝置...");
                            await LoadMicrophonesAsync();
                            await LoadSpeakersAsync();
                            await LoadCamerasAsync();
                            await AutoEnableFirstCameraAsync();
                            PrintConnectionStatus();
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"❌ 延遲重試失敗: {ex.Message}");
                        }
                    };
                    timer.Start();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"\n❌ 初始化錯誤: {ex.Message}");
                MessageBox.Show($"初始化錯誤: {ex.Message}", "錯誤", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        #region 連線測試方法

        /// <summary>
        /// 測試麥克風連線
        /// </summary>
        private async Task<bool> TestMicrophoneConnectionAsync()
        {
            try
            {
                if (_microphoneController == null)
                {
                    Console.WriteLine("   ❌ 麥克風控制器未初始化");
                    return false;
                }

                var microphones = await _microphoneController.GetAvailableMicrophonesAsync();
                
                if (!microphones.Any())
                {
                    Console.WriteLine("   ❌ 未找到麥克風裝置");
                    return false;
                }

                Console.WriteLine($"   ✅ 找到 {microphones.Count} 個麥克風");
                foreach (var mic in microphones)
                {
                    Console.WriteLine($"      • {mic.Name} {(mic.IsDefault ? "(預設)" : "")}");
                }

                // 測試讀取音量
                var volume = await _microphoneController.GetVolumeAsync();
                if (volume.HasValue)
                {
                    Console.WriteLine($"   ✅ 當前音量: {volume.Value:F0}%");
                    return true;
                }
                else
                {
                    Console.WriteLine("   ⚠️ 無法讀取音量");
                    return false;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"   ❌ 測試失敗: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 測試喇叭連線
        /// </summary>
        private async Task<bool> TestSpeakerConnectionAsync()
        {
            try
            {
                if (_speakerController == null)
                {
                    Console.WriteLine("   ❌ 喇叭控制器未初始化");
                    return false;
                }

                var speakers = await _speakerController.GetAvailableSpeakersAsync();
                
                if (!speakers.Any())
                {
                    Console.WriteLine("   ❌ 未找到喇叭裝置");
                    return false;
                }

                Console.WriteLine($"   ✅ 找到 {speakers.Count} 個喇叭");
                foreach (var speaker in speakers)
                {
                    Console.WriteLine($"      • {speaker.Name} {(speaker.IsDefault ? "(預設)" : "")}");
                }

                // 測試讀取音量
                var volume = await _speakerController.GetVolumeAsync();
                if (volume.HasValue)
                {
                    Console.WriteLine($"   ✅ 當前音量: {volume.Value:F0}%");
                    return true;
                }
                else
                {
                    Console.WriteLine("   ⚠️ 無法讀取音量");
                    return false;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"   ❌ 測試失敗: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 測試攝像頭連線
        /// </summary>
        private async Task<bool> TestCameraConnectionAsync()
        {
            try
            {
                if (_cameraController == null)
                {
                    Console.WriteLine("   ❌ 攝像頭控制器未初始化");
                    return false;
                }

                var cameras = await _cameraController.GetAvailableCamerasAsync();
                
                if (!cameras.Any())
                {
                    Console.WriteLine("   ❌ 未找到攝像頭裝置");
                    return false;
                }

                Console.WriteLine($"   ✅ 找到 {cameras.Count} 個攝像頭");
                foreach (var camera in cameras)
                {
                    Console.WriteLine($"      • {camera.Name}");
                    Console.WriteLine($"        狀態: {(camera.IsEnabled ? "已啟用" : "未啟用")}");
                }

                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"   ❌ 測試失敗: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 顯示連線狀態
        /// </summary>
        private void PrintConnectionStatus()
        {
            Console.WriteLine($"WebView2 (Chrome):  {GetStatusIcon(_isWebViewReady)} {(_isWebViewReady ? "就緒" : "未就緒")}");
            Console.WriteLine($"麥克風連線:        {GetStatusIcon(_isMicrophoneConnected)} {(_isMicrophoneConnected ? "已連接" : "未連接")}");
            Console.WriteLine($"喇叭連線:          {GetStatusIcon(_isSpeakerConnected)} {(_isSpeakerConnected ? "已連接" : "未連接")}");
            Console.WriteLine($"攝像頭連線:        {GetStatusIcon(_isCameraConnected)} {(_isCameraConnected ? "已連接" : "未連接")}");
            Console.WriteLine($"Foyer Player:       {GetStatusIcon(_isFoyerPlayerRunning)} {(_isFoyerPlayerRunning ? "運行中" : "手動模式")}");
            
            int connectedCount = 0;
            if (_isWebViewReady) connectedCount++;
            if (_isMicrophoneConnected) connectedCount++;
            if (_isSpeakerConnected) connectedCount++;
            if (_isCameraConnected) connectedCount++;
            if (_isFoyerPlayerRunning) connectedCount++;
            
            Console.WriteLine($"\n總計: {connectedCount}/5 個組件就緒");
        }

        private string GetStatusIcon(bool status)
        {
            return status ? "✅" : "❌";
        }

        /// <summary>
        /// 取得啟動 URL：先看命令列參數，若無則讀取 appsettings.json 的 AppSettings.DefaultUrl，再無則 localhost:9000。
        /// DefaultUrl 可為 http(s) URL 或本機 HTML 路徑（如 C:\Users\...\file.html）。
        /// </summary>
        private static string GetStartUrlFromCommandLine()
        {
            const string fallbackUrl = "http://www.google.com";
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 1; i < args.Length; i++)
            {
                string arg = TrimSurroundingQuotes(args[i].Trim());
                if (string.IsNullOrEmpty(arg)) continue;
                if (arg.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    arg.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    return arg;
                if (arg.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                    arg.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
                {
                    string fullPath = Path.GetFullPath(arg);
                    if (File.Exists(fullPath))
                        return new Uri(fullPath).AbsoluteUri;
                }
            }
            // 無命令列參數時，讀取 appsettings.json（與 exe 同目錄）的 AppSettings.DefaultUrl
            try
            {
                string configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "appsettings.json");
                if (File.Exists(configPath))
                {
                    string json = File.ReadAllText(configPath);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("AppSettings", out var appSettings) &&
                        appSettings.TryGetProperty("DefaultUrl", out var defaultUrlProp))
                    {
                        string? url = defaultUrlProp.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(url))
                        {
                            url = TrimSurroundingQuotes(url);
                            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                                return url;
                            if (url.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                                url.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
                            {
                                string fullPath = Path.GetFullPath(url);
                                if (File.Exists(fullPath))
                                    return new Uri(fullPath).AbsoluteUri;
                            }
                        }
                    }
                }
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"GetStartUrl DefaultUrl read: {ex.Message}"); }
            return fallbackUrl;
        }

        /// <summary>
        /// 顯示連線狀態對話框
        /// </summary>
        private void ShowConnectionStatusDialog()
        {
            var message = "系統狀態報告\n\n";
            message += $"WebView2 (Chrome):  {(_isWebViewReady ? "✅ 就緒" : "❌ 未就緒")}\n";
            message += $"麥克風連線:        {(_isMicrophoneConnected ? "✅ 已連接" : "❌ 未連接")}\n";
            message += $"喇叭連線:          {(_isSpeakerConnected ? "✅ 已連接" : "❌ 未連接")}\n";
            message += $"攝像頭連線:        {(_isCameraConnected ? "✅ 已連接" : "❌ 未連接")}\n";
            message += $"Foyer Player:       {(_isFoyerPlayerRunning ? "✅ 運行中" : "⚠️ 手動模式")}\n";
            
            int connectedCount = 0;
            if (_isWebViewReady) connectedCount++;
            if (_isMicrophoneConnected) connectedCount++;
            if (_isSpeakerConnected) connectedCount++;
            if (_isCameraConnected) connectedCount++;
            if (_isFoyerPlayerRunning) connectedCount++;
            
            message += $"\n總計: {connectedCount}/5 個組件就緒";
            
            var icon = connectedCount == 5 ? MessageBoxImage.Information : MessageBoxImage.Warning;
            MessageBox.Show(message, "Foyer 狀態", MessageBoxButton.OK, icon);
        }

        #endregion

        /// <summary>
        /// 自動啟用第一個攝像頭
        /// </summary>
        private async Task AutoEnableFirstCameraAsync()
        {
            try
            {
                Console.WriteLine("   🔧 正在自動啟用攝像頭...");
                
                if (_cameraController == null)
                {
                    Console.WriteLine("   ❌ 攝像頭控制器未初始化");
                    return;
                }

                var cameras = await _cameraController.GetAvailableCamerasAsync();
                
                if (cameras.Any())
                {
                    var firstCamera = cameras.First();
                    
                    if (!firstCamera.IsEnabled)
                    {
                        Console.WriteLine($"   📹 正在啟用: {firstCamera.Name}");
                        var result = await _cameraController.SetCameraEnabledAsync(firstCamera.DeviceId, true);
                        
                        if (result)
                        {
                            Console.WriteLine($"   ✅ 攝像頭已啟用");
                            await Dispatcher.InvokeAsync(() =>
                            {
                                try
                                {
                                    if (!IsLoaded || CameraStatusText == null) return;
                                CameraStatusText.Text = $"✅ 攝像頭已啟用: {firstCamera.Name}";
                                CameraStatusText.Foreground = new SolidColorBrush(Colors.Green);
                                if (NoCameraText != null)
                                    NoCameraText.Visibility = Visibility.Collapsed;
                                }
                                catch (Exception ex) { Console.WriteLine($"   ⚠️ 更新攝像頭狀態 UI 失敗: {ex.Message}"); }
                            });
                        }
                        else
                        {
                            Console.WriteLine($"   ⚠️ 無法啟用攝像頭");
                            Dispatcher.Invoke(() =>
                            {
                                CameraStatusText.Text = $"⚠️ 無法啟用攝像頭";
                                CameraStatusText.Foreground = new SolidColorBrush(Colors.Orange);
                            });
                        }
                    }
                    else
                    {
                        Console.WriteLine($"   ✅ 攝像頭已啟用: {firstCamera.Name}");
                        
                        Dispatcher.Invoke(() =>
                        {
                            CameraStatusText.Text = $"✅ 攝像頭已啟用: {firstCamera.Name}";
                            CameraStatusText.Foreground = new SolidColorBrush(Colors.Green);
                            if (NoCameraText != null)
                            {
                                NoCameraText.Visibility = Visibility.Collapsed;
                            }
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"   ❌ 自動啟用攝像頭失敗: {ex.Message}");
            }
        }

        /// <summary>
        /// 從 appsettings.json 讀取 LaunchApp 設定，自動啟動指定的外部應用程式。
        /// 若該程式已在執行中則跳過，不會重複啟動。
        /// </summary>
        private void LaunchExternalApp()
            {
                try
                {
                string configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "appsettings.json");
                if (!File.Exists(configPath))
                {
                    Console.WriteLine("   ⚠️ 未找到 appsettings.json，跳過外部應用程式啟動");
                    return;
                }

                string jsonText = File.ReadAllText(configPath);
                using var doc = JsonDocument.Parse(jsonText);

                if (!doc.RootElement.TryGetProperty("LaunchApp", out var launchApp))
                {
                    Console.WriteLine("   ⚠️ appsettings.json 中未找到 LaunchApp 設定，跳過");
                    return;
                }

                bool enabled = launchApp.TryGetProperty("Enabled", out var enabledProp) && enabledProp.GetBoolean();
                if (!enabled)
                {
                    Console.WriteLine("   ℹ️ LaunchApp.Enabled = false，跳過外部應用程式啟動");
                    return;
                }

                string exePath = launchApp.TryGetProperty("ExePath", out var exePathProp) ? exePathProp.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    Console.WriteLine("   ⚠️ LaunchApp.ExePath 為空，跳過");
                    return;
                }

                if (!File.Exists(exePath))
                {
                    Console.WriteLine($"   ❌ 指定的執行檔不存在: {exePath}");
                    return;
                }

                string processName = Path.GetFileNameWithoutExtension(exePath);
                // 不論是否由本程式啟動，關閉主程式時都會一併結束此名稱的程序（同步開關）
                _launchedExternalProcessName = processName;

                var existing = Process.GetProcessesByName(processName);
                if (existing.Length > 0)
                {
                    Console.WriteLine($"   ℹ️ {processName} 已在執行中 (PID: {existing[0].Id})，跳過啟動；關閉主程式時將一併結束");
                    // 程序已在執行中，自動尋找視窗並推到底層（避免覆蓋 WebView）
                    _ = Dispatcher.InvokeAsync(async () =>
                    {
                        foreach (int delayMs in new[] { 500, 1500, 3000 })
                        {
                            try
                            {
                                await Task.Delay(delayMs);
                                if (!IsLoaded) return;
                                Activate();
                                Topmost = true;
                                Topmost = false;
                                if (_ueWindowManager != null)
                                {
                                    if (_ueWindowManager.FindWindowByProcessName(processName))
                                    {
                                        _ueWindowManager.PutExternalWindowBehind();
                                        Console.WriteLine($"   ✅ 已自動將 {processName} 視窗推到底層");
                                    }
                                }
                            }
                            catch { }
                        }
                    });
                    return;
                }

                string arguments = launchApp.TryGetProperty("Arguments", out var argsProp) ? argsProp.GetString() ?? "" : "";

                var startInfo = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = arguments,
                            UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(exePath) ?? ""
                };

                Process.Start(startInfo);
                Console.WriteLine($"   ✅ 已啟動外部應用程式: {exePath} (程序名稱: {processName})");

                // 外部程式後開會搶到最上層，多次延遲將主視窗帶回最前，同時自動將外部視窗推到底層
                _ = Dispatcher.InvokeAsync(async () =>
                {
                    foreach (int delayMs in new[] { 1000, 2000, 3500, 5000 })
                    {
                        try
                        {
                            await Task.Delay(delayMs);
                            if (!IsLoaded) return;
                            Activate();
                            Topmost = true;
                            Topmost = false;
                            // 自動尋找外部視窗並推到底層（避免覆蓋 WebView）
                            if (_ueWindowManager != null && !string.IsNullOrEmpty(_launchedExternalProcessName))
                            {
                                if (_ueWindowManager.FindWindowByProcessName(_launchedExternalProcessName))
                                {
                                    _ueWindowManager.PutExternalWindowBehind();
                                    Console.WriteLine($"   ✅ 已自動將 {_launchedExternalProcessName} 視窗推到底層");
                                }
                            }
                        }
                        catch { }
                    }
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"   ❌ 啟動外部應用程式失敗: {ex.Message}");
            }
        }

        /// <summary>
        /// 同步關閉自動啟動的外部應用程式。以程序名稱搜尋並結束所有同名程序（含子程序），
        /// 等待每個程序確實結束後才繼續，確保主程式關閉前外部程式已完全終止。
        /// </summary>
        private void KillExternalApp()
        {
            if (string.IsNullOrEmpty(_launchedExternalProcessName)) return;

            try
            {
                var processes = Process.GetProcessesByName(_launchedExternalProcessName);
                if (processes.Length == 0)
                {
                    Console.WriteLine($"   ℹ️ 外部應用程式 {_launchedExternalProcessName} 已不在執行中");
                    return;
                }

                Console.WriteLine($"   🔄 正在同步關閉外部應用程式 {_launchedExternalProcessName} ({processes.Length} 個程序)...");

                foreach (var proc in processes)
                {
                    try
                    {
                        if (!proc.HasExited)
                        {
                            int pid = proc.Id;
                            proc.Kill(true);       // true = 同時結束所有子程序（.NET 5+）
                            proc.WaitForExit(5000); // 最多等 5 秒確認程序已結束
                            Console.WriteLine($"   ✅ 已關閉外部應用程式: {_launchedExternalProcessName} (PID: {pid})");
                    }
                }
                catch (Exception ex)
                {
                        Console.WriteLine($"   ⚠️ 關閉 PID {proc.Id} 失敗: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"   ⚠️ 關閉外部應用程式失敗: {ex.Message}");
            }
        }

        private void ConfigureWebView2()
        {
            WebView.DefaultBackgroundColor = System.Drawing.Color.Transparent;
            WebView.CoreWebView2.Settings.AreDevToolsEnabled = true;
            WebView.CoreWebView2.Settings.IsScriptEnabled = true;
            WebView.CoreWebView2.Settings.IsWebMessageEnabled = true;
            
            // 🎯 自動允許攝像頭和麥克風權限
            WebView.CoreWebView2.PermissionRequested += CoreWebView2_PermissionRequested;

            // 🎯 攔截導航到 DevTools inspector 頁面（防止誤觸）
            WebView.CoreWebView2.NavigationStarting += CoreWebView2_NavigationStarting;
            
            WebView.CoreWebView2.WebMessageReceived += CoreWebView2_WebMessageReceived;
            WebView.CoreWebView2.NavigationCompleted += CoreWebView2_NavigationCompleted;
        }

        private void CoreWebView2_NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
        {
            // 阻止導航到 DevTools inspector 頁面（通常是誤觸造成）
            if (e.Uri.Contains("/devtools/") || e.Uri.Contains("devtools/inspector"))
            {
                e.Cancel = true;
                Console.WriteLine($"   🚫 已阻止導航到 DevTools 頁面: {e.Uri}");
            }
        }

        private void CoreWebView2_PermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs e)
        {
            if (e.PermissionKind == CoreWebView2PermissionKind.Camera ||
                e.PermissionKind == CoreWebView2PermissionKind.Microphone)
            {
                Console.WriteLine($"🔐 自動允許權限: {e.PermissionKind}");
                e.State = CoreWebView2PermissionState.Allow;
            }
        }

        private void InitializeJavaScriptBridge()
        {
            _jsBridge = new JavaScriptBridge(Application.Current.Dispatcher, _microphoneController, null, _speakerController, OnMessageFromJavaScript);
            _jsBridge.MessageFromCSharp += async (sender, message) =>
            {
                try
                {
                    await Dispatcher.InvokeAsync(async () =>
                    {
                        var script = $"if (window.onCSharpMessage) {{ window.onCSharpMessage({message}); }}";
                        await WebView.CoreWebView2.ExecuteScriptAsync(script);
                    });
                }
                catch { }
            };
            WebView.CoreWebView2.AddHostObjectToScript("nativeHost", _jsBridge);
        }

        private void OnMessageFromJavaScript(string message)
        {
            Console.WriteLine($"📨 JavaScript → C#: {message}");
        }

        private void CoreWebView2_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            OnMessageFromJavaScript(e.TryGetWebMessageAsString());
        }

        private async void CoreWebView2_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (e.IsSuccess)
            {
                Console.WriteLine("🌐 網頁載入成功");
                await InjectInitializationScript();
            }
            else
            {
                Console.WriteLine($"❌ 網頁載入失敗: {e.WebErrorStatus}");
            }
            UpdateNavigationButtons();
            try
            {
                if (WebView?.CoreWebView2 != null && !string.IsNullOrEmpty(WebView.CoreWebView2.Source))
                    UrlTextBox.Text = WebView.CoreWebView2.Source;
            }
            catch { }
        }

        private void UpdateNavigationButtons()
        {
            try
            {
                if (WebView?.CoreWebView2 == null) return;
                BackButton.IsEnabled = WebView.CoreWebView2.CanGoBack;
                ForwardButton.IsEnabled = WebView.CoreWebView2.CanGoForward;
            }
            catch { }
        }

        private void BackButton_Click(object sender, RoutedEventArgs e)
        {
            try { WebView?.CoreWebView2?.GoBack(); } catch { }
        }

        private void ForwardButton_Click(object sender, RoutedEventArgs e)
        {
            try { WebView?.CoreWebView2?.GoForward(); } catch { }
        }

        private void SetBookmarkSelected(string? key)
        {
            var selectedStyle = (Style)FindResource("BookmarkButtonSelected");
            var normalStyle = (Style)FindResource("BookmarkButton");
            BookmarkWindowControl.Style = key == "windowcontrol" ? selectedStyle : normalStyle;
            BookmarkMousePassthrough.Style = key == "mousepassthrough" ? selectedStyle : normalStyle;
            BookmarkMic.Style = key == "mic" ? selectedStyle : normalStyle;
            BookmarkSpeaker.Style = key == "speaker" ? selectedStyle : normalStyle;
            BookmarkCamera.Style = key == "camera" ? selectedStyle : normalStyle;
        }

        private void ShowPanelForBookmark(string? key)
        {
            WindowControlPanel.Visibility = key == "windowcontrol" ? Visibility.Visible : Visibility.Collapsed;
            MousePassthroughPanel.Visibility = key == "mousepassthrough" ? Visibility.Visible : Visibility.Collapsed;
            MicrophonePanel.Visibility = key == "mic" ? Visibility.Visible : Visibility.Collapsed;
            SpeakerPanel.Visibility = key == "speaker" ? Visibility.Visible : Visibility.Collapsed;
            CameraPanel.Visibility = key == "camera" ? Visibility.Visible : Visibility.Collapsed;
            UpdatePanelHeightForBookmark(key);
        }

        /// <summary>
        /// 依所選書籤設定控制面板高度（下方手動大小調節已隱藏，改由此處自動變化）
        /// </summary>
        private void UpdatePanelHeightForBookmark(string? key)
        {
            if (SplitterRow == null || ControlPanelRow == null) return;
            SplitterRow.Height = new GridLength(0);
            double height;
            if (key == null)
                height = 260; // 未選書籤時仍保留足夠高度，讓底部「▲」隱藏按鈕可見、不需捲動
            else if (key == "camera")
                height = 600;
            else if (key == "speaker")
                height = 360;
            else if (key == "windowcontrol")
                height = 320; // 視窗控制：四顆按鈕＋狀態列完整顯示，不需捲動
            else if (key == "mousepassthrough")
                height = 320; // 滑鼠穿透：兩顆按鈕＋狀態列
            else
                height = 360; // 麥克風面板
            ControlPanelRow.Height = new GridLength(height);
        }

        private void BookmarkWindowControl_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedBookmarkKey == "windowcontrol") { _selectedBookmarkKey = null; ShowPanelForBookmark(null); SetBookmarkSelected(null); return; }
            _selectedBookmarkKey = "windowcontrol"; ShowPanelForBookmark("windowcontrol"); SetBookmarkSelected("windowcontrol");
        }

        private void BookmarkMousePassthrough_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedBookmarkKey == "mousepassthrough") { _selectedBookmarkKey = null; ShowPanelForBookmark(null); SetBookmarkSelected(null); return; }
            _selectedBookmarkKey = "mousepassthrough"; ShowPanelForBookmark("mousepassthrough"); SetBookmarkSelected("mousepassthrough");
        }

        private void BookmarkMic_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedBookmarkKey == "mic") { _selectedBookmarkKey = null; ShowPanelForBookmark(null); SetBookmarkSelected(null); return; }
            _selectedBookmarkKey = "mic"; ShowPanelForBookmark("mic"); SetBookmarkSelected("mic");
        }

        private void BookmarkSpeaker_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedBookmarkKey == "speaker") { _selectedBookmarkKey = null; ShowPanelForBookmark(null); SetBookmarkSelected(null); return; }
            _selectedBookmarkKey = "speaker"; ShowPanelForBookmark("speaker"); SetBookmarkSelected("speaker");
        }

        private void BookmarkCamera_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedBookmarkKey == "camera") { _selectedBookmarkKey = null; ShowPanelForBookmark(null); SetBookmarkSelected(null); return; }
            _selectedBookmarkKey = "camera"; ShowPanelForBookmark("camera"); SetBookmarkSelected("camera");
        }

        private async Task InjectInitializationScript()
        {
            var script = @"
                window.csharp = {
                    setMicVolume: async (v) => await window.chrome.webview.hostObjects.nativeHost.SetMicrophoneVolume(v),
                    getMicVolume: async () => await window.chrome.webview.hostObjects.nativeHost.GetMicrophoneVolume(),
                    setSpeakerVolume: async (v) => await window.chrome.webview.hostObjects.nativeHost.SetSpeakerVolume(v),
                    getSpeakerVolume: async () => await window.chrome.webview.hostObjects.nativeHost.GetSpeakerVolume()
                };
                window.dispatchEvent(new CustomEvent('csharpReady'));
                console.log('✅ C# Bridge Ready');
            ";
            try { await WebView.CoreWebView2.ExecuteScriptAsync(script); } catch { }
        }

        private async Task LoadMicrophonesAsync()
        {
            try
            {
                if (_microphoneController == null) return;
                var microphones = await _microphoneController.GetAvailableMicrophonesAsync();
                await Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        if (!IsLoaded || MicrophoneComboBox == null) return;
                if (microphones.Any())
                {
                    MicrophoneComboBox.ItemsSource = microphones;
                    MicrophoneComboBox.SelectedItem = microphones.FirstOrDefault(m => m.IsDefault) ?? microphones.First();
                        }
                        else
                            MicrophoneComboBox.ItemsSource = null;
                    }
                    catch (Exception ex) { Console.WriteLine($"   ⚠️ 更新麥克風 UI 失敗: {ex.Message}"); }
                });
                if (microphones.Any())
                {
                    var vol = await _microphoneController.GetVolumeAsync();
                    if (vol.HasValue)
                        await Dispatcher.InvokeAsync(() =>
                    {
                            try
                            {
                                if (!IsLoaded || MicrophoneVolumeSlider == null || VolumeLabel == null) return;
                        MicrophoneVolumeSlider.Value = vol.Value;
                        VolumeLabel.Content = $"{vol.Value:F0}%";
                    }
                            catch (Exception ex) { Console.WriteLine($"   ⚠️ 更新麥克風音量 UI 失敗: {ex.Message}"); }
                        });
                }
                else
                    Console.WriteLine("   ⚠️ 未偵測到麥克風（請檢查驅動或點擊「重新整理裝置」）");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ 載入麥克風失敗: {ex.Message}");
                await Dispatcher.InvokeAsync(() =>
                {
                    try { if (IsLoaded && MicrophoneComboBox != null) MicrophoneComboBox.ItemsSource = null; }
                    catch { }
                });
            }
        }

        private async Task LoadSpeakersAsync()
        {
            try
            {
                if (_speakerController == null) return;
                var speakers = await _speakerController.GetAvailableSpeakersAsync();
                await Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        if (!IsLoaded || SpeakerComboBox == null) return;
                if (speakers.Any())
                {
                    SpeakerComboBox.ItemsSource = speakers;
                    SpeakerComboBox.SelectedItem = speakers.FirstOrDefault(s => s.IsDefault) ?? speakers.First();
                        }
                        else
                            SpeakerComboBox.ItemsSource = null;
                    }
                    catch (Exception ex) { Console.WriteLine($"   ⚠️ 更新喇叭 UI 失敗: {ex.Message}"); }
                });
                if (speakers.Any())
                {
                    var vol = await _speakerController.GetVolumeAsync();
                    if (vol.HasValue)
                        await Dispatcher.InvokeAsync(() =>
                    {
                            try
                            {
                                if (!IsLoaded || SpeakerVolumeSlider == null || SpeakerVolumeLabel == null) return;
                        SpeakerVolumeSlider.Value = vol.Value;
                        SpeakerVolumeLabel.Content = $"{vol.Value:F0}%";
                    }
                            catch (Exception ex) { Console.WriteLine($"   ⚠️ 更新喇叭音量 UI 失敗: {ex.Message}"); }
                        });
                }
                else
                    Console.WriteLine("   ⚠️ 未偵測到喇叭（請檢查驅動或點擊「重新整理裝置」）");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ 載入喇叭失敗: {ex.Message}");
                await Dispatcher.InvokeAsync(() =>
                {
                    try { if (IsLoaded && SpeakerComboBox != null) SpeakerComboBox.ItemsSource = null; }
                    catch { }
                });
            }
        }

        private async Task LoadCamerasAsync()
        {
            try
            {
                if (_cameraControllerOpenCV == null) return;
                var cameras = await _cameraControllerOpenCV.GetAvailableCamerasAsync();
                await Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        if (!IsLoaded || CameraComboBox == null || CameraStatusText == null) return;
                if (cameras.Any())
                {
                    CameraComboBox.ItemsSource = cameras;
                    CameraComboBox.SelectedIndex = 0;
                            CameraStatusText.Text = $"✅ 找到 {cameras.Count} 個攝像頭 (OpenCV)";
                    CameraStatusText.Foreground = new SolidColorBrush(Colors.Green);
                }
                else
                {
                            CameraComboBox.ItemsSource = null;
                            CameraStatusText.Text = "⚠️ 未找到攝像頭（請檢查驅動或點擊「重新整理裝置」）";
                    CameraStatusText.Foreground = new SolidColorBrush(Colors.Orange);
                }
                    }
                    catch (Exception ex) { Console.WriteLine($"   ⚠️ 更新攝像頭 UI 失敗: {ex.Message}"); }
                });
                if (!cameras.Any())
                    Console.WriteLine("   ⚠️ 未偵測到攝像頭（請檢查驅動或點擊「重新整理裝置」）");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ 載入攝像頭失敗: {ex.Message}");
                await Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        if (!IsLoaded || CameraComboBox == null || CameraStatusText == null) return;
                        CameraComboBox.ItemsSource = null;
                        CameraStatusText.Text = "⚠️ 載入失敗，請點擊「重新整理裝置」";
                        CameraStatusText.Foreground = new SolidColorBrush(Colors.Orange);
                    }
                    catch { }
                });
            }
        }


        private void NavigateButton_Click(object sender, RoutedEventArgs e) => NavigateToUrl();
        private void RefreshButton_Click(object sender, RoutedEventArgs e) => RefreshWebView();
        private void UrlTextBox_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) NavigateToUrl(); }

        private void NavigateToUrl()
        {
            try
            {
                var url = TrimSurroundingQuotes(UrlTextBox.Text.Trim());
                if (string.IsNullOrEmpty(url)) return;
                UrlTextBox.Text = url;

                if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    // 已是完整 URL，直接導航
                }
                else if (url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
                {
                    // 已是 file://，直接導航
                }
                else if (IsLocalFilePath(url, out string? fileUrl))
                {
                    url = fileUrl;
                    UrlTextBox.Text = url;
                }
                else
                {
                    url = "http://" + url;
                    UrlTextBox.Text = url;
                }

                WebView.CoreWebView2?.Navigate(url);
            }
            catch { }
        }

        /// <summary>
        /// 移除字串前後成對的雙引號（貼上路徑時常會帶入）。
        /// </summary>
        private static string TrimSurroundingQuotes(string value)
        {
            if (string.IsNullOrEmpty(value)) return value;
            value = value.Trim();
            while (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
            {
                value = value.Substring(1, value.Length - 2).Trim();
            }
            return value;
        }

        /// <summary>
        /// 判斷是否為本機檔案路徑（含 .html/.htm 或已有磁碟代號），若是則轉成 file:// URL。
        /// </summary>
        private static bool IsLocalFilePath(string input, out string? fileUrl)
        {
            fileUrl = null;
            if (string.IsNullOrWhiteSpace(input)) return false;
            input = TrimSurroundingQuotes(input.Trim());
            bool looksLikePath = input.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                                input.EndsWith(".htm", StringComparison.OrdinalIgnoreCase) ||
                                input.Contains('\\') ||
                                (input.Length >= 2 && input[1] == ':' && char.IsLetter(input[0]));
            if (!looksLikePath) return false;
            try
            {
                string fullPath = Path.GetFullPath(input);
                if (File.Exists(fullPath))
                {
                    fileUrl = new Uri(fullPath).AbsoluteUri;
                    return true;
                }
            }
            catch { }
            return false;
        }

        private void RefreshWebView()
        {
            try
            {
                WebView.CoreWebView2?.Reload();
                Console.WriteLine("🔄 網頁已刷新");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ 刷新失敗: {ex.Message}");
            }
        }

        private void MicrophoneVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!_isInitialized || _microphoneController == null) return;

            _isUpdatingMicVolume = true;
            VolumeLabel.Content = $"{e.NewValue:F0}%";
            _pendingMicVolume = (float)e.NewValue;

            _micVolumeTimer?.Dispose();
            _micVolumeTimer = new System.Threading.Timer(async _ =>
            {
                try { await _microphoneController.SetVolumeAsync(_pendingMicVolume); } catch { }
                finally
                {
                    await Task.Delay(100);
                    _isUpdatingMicVolume = false;
                }
            }, null, 300, System.Threading.Timeout.Infinite);
        }

        private void SpeakerVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!_isInitialized || _speakerController == null) return;

            _isUpdatingSpeakerVolume = true;
            SpeakerVolumeLabel.Content = $"{e.NewValue:F0}%";
            _pendingSpeakerVolume = (float)e.NewValue;

            _speakerVolumeTimer?.Dispose();
            _speakerVolumeTimer = new System.Threading.Timer(async _ =>
            {
                try { await _speakerController.SetVolumeAsync(_pendingSpeakerVolume); } catch { }
                finally
                {
                    await Task.Delay(100);
                    _isUpdatingSpeakerVolume = false;
                }
            }, null, 300, System.Threading.Timeout.Infinite);
        }

        private async void RefreshDevicesButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Console.WriteLine("🔄 重新整理裝置...");
                if (!IsLoaded) return;
                
                _isMicrophoneConnected = await TestMicrophoneConnectionAsync();
                _isSpeakerConnected = await TestSpeakerConnectionAsync();
                _isCameraConnected = await TestCameraConnectionAsync();
                
                if (!IsLoaded) return;
                await LoadMicrophonesAsync();
                if (!IsLoaded) return;
                await LoadSpeakersAsync();
                if (!IsLoaded) return;
                await LoadCamerasAsync();
                if (!IsLoaded) return;
                await AutoEnableFirstCameraAsync();
                
                if (!IsLoaded) return;
                Console.WriteLine("\n📊 更新後的狀態:");
                PrintConnectionStatus();
                ShowRefreshStatus("裝置已重新整理");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"❌ 重新整理裝置失敗: {ex.Message}");
                try
                {
                    if (IsLoaded && !Dispatcher.HasShutdownStarted)
                        ShowRefreshStatus("重新整理失敗");
                }
                catch { /* 避免閃退 */ }
            }
        }

        /// <summary>
        /// 顯示重新整理結果提示，約 2.5 秒後自動隱藏。回調內防禦性處理，避免計時器觸發時視窗已關閉導致閃退。
        /// </summary>
        private void ShowRefreshStatus(string message)
        {
            try
            {
                if (RefreshStatusText == null) return;
                if (Dispatcher.HasShutdownStarted) return;
                RefreshStatusText.Text = message;
                RefreshStatusText.Visibility = Visibility.Visible;
            }
            catch { return; }

            _refreshStatusTimer?.Stop();
            _refreshStatusTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
            _refreshStatusTimer.Tick += (s, _) =>
            {
                try
                {
                    _refreshStatusTimer?.Stop();
                    _refreshStatusTimer = null;
                    if (Dispatcher.HasShutdownStarted) return;
                    if (!IsLoaded) return;
                    if (RefreshStatusText == null) return;
                    RefreshStatusText.Visibility = Visibility.Collapsed;
                }
                catch { /* 視窗可能已關閉，忽略避免閃退 */ }
            };
            _refreshStatusTimer.Start();
        }

        private void CameraComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) { }

        /// <summary>
        /// 開啟攝像頭預覽 (OpenCV)
        /// </summary>
        private async void StartCameraButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_cameraControllerOpenCV == null) return;
                
                var selectedCamera = CameraComboBox.SelectedItem as OpenCVCameraDevice;
                int cameraIndex = selectedCamera?.Index ?? 0;
                
                Console.WriteLine($"📷 開啟攝像頭預覽 (OpenCV, 索引 {cameraIndex})...");
                StartCameraButton.IsEnabled = false;
                
                var success = await _cameraControllerOpenCV.StartCameraAsync(cameraIndex);
                
                if (success)
                {
                    CameraStatusText.Text = "✅ 攝像頭預覽已開啟 (OpenCV)";
                    CameraStatusText.Foreground = new SolidColorBrush(Colors.Green);
                    NoCameraText.Visibility = Visibility.Collapsed;
                    Console.WriteLine("   ✅ 攝像頭預覽已開啟");
                }
                else
                {
                    CameraStatusText.Text = "❌ 無法開啟攝像頭";
                    CameraStatusText.Foreground = new SolidColorBrush(Colors.Red);
                    NoCameraText.Visibility = Visibility.Visible;
                    NoCameraText.Text = "📷 攝像頭開啟失敗";
                }
                
                StartCameraButton.IsEnabled = true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"   ❌ 開啟攝像頭預覽失敗: {ex.Message}");
                CameraStatusText.Text = $"❌ 開啟失敗: {ex.Message}";
                CameraStatusText.Foreground = new SolidColorBrush(Colors.Red);
                StartCameraButton.IsEnabled = true;
            }
        }

        /// <summary>
        /// 關閉攝像頭預覽 (OpenCV)
        /// </summary>
        private async void StopCameraButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_cameraControllerOpenCV == null) return;
                
                Console.WriteLine("📷 關閉攝像頭預覽...");
                
                await _cameraControllerOpenCV.StopCameraAsync();
                
                CameraPreviewImage.Source = null;
                CameraStatusText.Text = "⏹️ 攝像頭預覽已關閉（已釋放）";
                CameraStatusText.Foreground = new SolidColorBrush(Colors.Orange);
                NoCameraText.Visibility = Visibility.Visible;
                NoCameraText.Text = "📷 攝像頭已關閉";
                
                Console.WriteLine("   ✅ 攝像頭預覽已關閉，攝像頭已釋放");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"   ❌ 關閉攝像頭預覽失敗: {ex.Message}");
            }
        }

        private async void MicrophoneComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isInitialized || _microphoneController == null) return;

            var sel = MicrophoneComboBox.SelectedItem as MicrophoneDevice;
            if (sel == null) return;

            try
            {
                await _microphoneController.SetMicrophoneAsync(sel.DeviceId);
                var vol = await _microphoneController.GetVolumeAsync();
                if (vol.HasValue)
                {
                    MicrophoneVolumeSlider.Value = vol.Value;
                    VolumeLabel.Content = $"{vol.Value:F0}%";
                }
            }
            catch { }
        }

        private async void SpeakerComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isInitialized || _speakerController == null) return;

            var sel = SpeakerComboBox.SelectedItem as SpeakerDevice;
            if (sel == null) return;

            try
            {
                await _speakerController.SetSpeakerAsync(sel.DeviceId);
                var vol = await _speakerController.GetVolumeAsync();
                if (vol.HasValue)
                {
                    SpeakerVolumeSlider.Value = vol.Value;
                    SpeakerVolumeLabel.Content = $"{vol.Value:F0}%";
                }
            }
            catch { }
        }

        private void TestSpeakerButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // 使用 NAudio 播放音效到指定的裝置
                if (_speakerController != null && SpeakerComboBox.SelectedItem is SpeakerDevice selectedSpeaker)
                {
                    Task.Run(() => 
                    {
                        try 
                        {
                            using (var mmDevice = new NAudio.CoreAudioApi.MMDeviceEnumerator().GetDevice(selectedSpeaker.DeviceId))
                            using (var output = new NAudio.Wave.WasapiOut(mmDevice, NAudio.CoreAudioApi.AudioClientShareMode.Shared, true, 0))
                            {
                                // 產生簡單的正弦波，不使用 SignalGenerator
                                var sampleRate = 44100;
                                var durationSeconds = 1;
                                var samples = new float[sampleRate * durationSeconds];
                                var frequency = 440.0;
                                for (int i = 0; i < samples.Length; i++)
                                {
                                    samples[i] = (float)(0.5 * Math.Sin(2 * Math.PI * frequency * i / sampleRate));
                                }
                                
                                // 建立 WaveProvider
                                var waveFormat = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
                                var bufferedWaveProvider = new NAudio.Wave.BufferedWaveProvider(waveFormat)
                                {
                                    BufferDuration = TimeSpan.FromSeconds(durationSeconds * 2)
                                };
                                
                                var bytes = new byte[samples.Length * 4];
                                Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
                                bufferedWaveProvider.AddSamples(bytes, 0, bytes.Length);

                                output.Init(bufferedWaveProvider);
                                output.Play();
                                while (output.PlaybackState == NAudio.Wave.PlaybackState.Playing)
                                {
                                    System.Threading.Thread.Sleep(100);
                                    if (bufferedWaveProvider.BufferedBytes == 0) break;
                                }
                                System.Threading.Thread.Sleep(200); // 等待播放完畢
                                output.Stop();
                            }
                        }
                        catch (Exception ex)
                        {
                             Dispatcher.Invoke(() => MessageBox.Show($"播放失敗: {ex.Message}"));
                        }
                    });
                }
                else
                {
                    // Fallback to system sound
                    System.Media.SystemSounds.Exclamation.Play();
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"播放測試音效失敗: {ex.Message}");
            }
        }

        #region 控制面板滑動動畫

        /// <summary>
        /// 隱藏控制面板（點擊 ▲）
        /// </summary>
        private void HidePanelButton_Click(object sender, MouseButtonEventArgs e)
        {
            if (_isAnimating || !_isPanelVisible) return;
            HideControlPanel();
        }

        /// <summary>
        /// 鍵盤事件 - Escape / F11 顯示/隱藏控制面板（全螢幕），F5 刷新，Ctrl+Shift+P 切換滑鼠穿透
        /// </summary>
        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                if (_isPanelVisible)
                    HideControlPanel();
                else
                    ShowControlPanel();
                e.Handled = true;
            }
            else if (e.Key == Key.F11)
            {
                // F11 全螢幕切換：與點擊 ▲ 隱藏按鈕相同，隱藏控制面板進入全螢幕；再按 F11 則顯示面板
                if (_isPanelVisible)
                    HideControlPanel();
                else
                    ShowControlPanel();
                e.Handled = true;
            }
            else if (e.Key == Key.F5)
            {
                // F5 刷新網頁
                RefreshWebView();
                e.Handled = true;
            }
            else if (e.Key == Key.P && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
            {
                // Ctrl+Shift+P 切換滑鼠穿透（因啟用後無法點擊，故以快捷鍵切換）
                ToggleMousePassthrough();
                e.Handled = true;
            }
        }

        /// <summary>
        /// 切換滑鼠穿透狀態
        /// </summary>
        private void ToggleMousePassthrough()
        {
            if (_ueWindowManager == null) return;

            if (_ueWindowManager.IsMousePassthroughEnabled)
            {
                // 停用穿透並還原視窗位置
                RestoreWindowAfterPassthrough();
                _ueWindowManager.DisableMousePassthrough();
                ClosePassthroughControlWindow();
                Console.WriteLine("🖱️ [Ctrl+Shift+P] 滑鼠穿透已停用");
            }
            else
            {
                // 啟用穿透前儲存視窗位置（使用專用欄位）
                _passthroughSavedLeft = Left;
                _passthroughSavedTop = Top;
                _passthroughSavedWidth = Width;
                _passthroughSavedHeight = Height;
                _passthroughSavedWindowState = WindowState;
                Console.WriteLine($"📐 [穿透] 儲存視窗位置: ({Left}, {Top}) 大小: {Width}x{Height}");
                _ueWindowManager.EnableMousePassthrough();
                ShowPassthroughControlWindow();
                Console.WriteLine("🖱️ [Ctrl+Shift+P] 滑鼠穿透已啟用");
            }
        }

        /// <summary>
        /// 還原穿透前的視窗位置與大小
        /// </summary>
        private void RestoreWindowAfterPassthrough()
        {
            try
            {
                Left = _passthroughSavedLeft;
                Top = _passthroughSavedTop;
                Width = _passthroughSavedWidth;
                Height = _passthroughSavedHeight;
                WindowState = _passthroughSavedWindowState;
                Console.WriteLine($"📐 [穿透] 還原視窗位置: ({Left}, {Top}) 大小: {Width}x{Height}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"⚠️ 還原視窗位置失敗: {ex.Message}");
            }
        }

        /// <summary>
        /// 滑鼠移動 - 移到視窗最頂部時顯示控制面板
        /// </summary>
        private void Window_MouseMove(object sender, MouseEventArgs e)
        {
            if (_isAnimating || _isPanelVisible) return;
            
            var pos = e.GetPosition(this);
            // 當滑鼠在視窗最頂部 5 像素內時顯示控制面板
            if (pos.Y <= 5)
            {
                ShowControlPanel();
            }
        }

        /// <summary>
        /// 右下角浮動按鈕 - 顯示控制面板（Kiosk 無鍵盤用）
        /// </summary>
        private void FloatingShowPanelButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isAnimating || _isPanelVisible) return;
            ShowControlPanel();
        }

        /// <summary>
        /// 隱藏面板時若視窗被縮小，自動還原（Kiosk 機台避免誤觸）
        /// </summary>
        private void MainWindow_StateChanged(object? sender, EventArgs e)
        {
            if (!_isPanelVisible && WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }
        }

        /// <summary>
        /// 隱藏控制面板（上滑動畫）- 同時隱藏標題列
        /// </summary>
        private void HideControlPanel()
        {
            if (_isAnimating) return;
            _isAnimating = true;

            // 記住當前高度
            _panelOriginalHeight = ControlPanelRow.Height.Value;

            // 建立動畫
            var duration = TimeSpan.FromMilliseconds(300);

            // 使用輔助方法來動畫化 RowDefinition Height
            var startTime = DateTime.Now;
            var timer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(16) // ~60fps
            };

            timer.Tick += (s, e) =>
            {
                var elapsed = (DateTime.Now - startTime).TotalMilliseconds;
                var progress = Math.Min(elapsed / duration.TotalMilliseconds, 1.0);
                
                // Cubic ease in-out
                progress = progress < 0.5
                    ? 4 * progress * progress * progress
                    : 1 - Math.Pow(-2 * progress + 2, 3) / 2;

                var currentHeight = _panelOriginalHeight * (1 - progress);
                var titleBarHeight = 32 * (1 - progress);  // 標題列同步縮小
                
                ControlPanelRow.Height = new GridLength(Math.Max(0, currentHeight));
                TitleBarRow.Height = new GridLength(Math.Max(0, titleBarHeight));

                if (elapsed >= duration.TotalMilliseconds)
                {
                    timer.Stop();
                    ControlPanelRow.Height = new GridLength(0);
                    TitleBarRow.Height = new GridLength(0);  // 隱藏標題列
                    SplitterRow.Height = new GridLength(0);
                    ControlPanel.Visibility = Visibility.Collapsed;
                    TitleBar.Visibility = Visibility.Collapsed;  // 隱藏標題列
                    PanelSplitter.Visibility = Visibility.Collapsed;
                    _isPanelVisible = false;
                    _isAnimating = false;
                    
                    // 進入真正全螢幕（覆蓋工作列，與網頁全螢幕一致）
                    _savedWindowState = WindowState;  // 記住隱藏前的視窗狀態，顯示時還原
                    _savedLeft = Left;
                    _savedTop = Top;
                    _savedWidth = Width;
                    _savedHeight = Height;
                    Left = 0;
                    Top = 0;
                    Width = SystemParameters.PrimaryScreenWidth;
                    Height = SystemParameters.PrimaryScreenHeight;
                    WindowState = WindowState.Normal;
                    Topmost = true;
                    
                    // 左下角浮動按鈕（僅按鈕大小，不擋住 WebView 點擊與鍵盤）
                    FloatingButtonPopup.CustomPopupPlacementCallback = (popupSize, targetSize, offset) =>
                    {
                        var margin = 20;
                        var x = margin;
                        var y = targetSize.Height - popupSize.Height - margin;
                        return new[] { new System.Windows.Controls.Primitives.CustomPopupPlacement(new Point(x, y), System.Windows.Controls.Primitives.PopupPrimaryAxis.None) };
                    };
                    FloatingButtonPopup.IsOpen = true;

                    // 已同步過的外部視窗一併全螢幕並去邊框（延遲以等主視窗完成佈局）
                    _ = Dispatcher.InvokeAsync(async () =>
                    {
                        try
                        {
                            await Task.Delay(150);
                            if (!IsLoaded) return;
                            _ueWindowManager?.SyncExternalWindowNow(makeBorderless: true);
                        }
                        catch { }
                    });
                }
            };

            timer.Start();
        }

        /// <summary>
        /// 顯示控制面板（下滑動畫）- 同時顯示標題列
        /// </summary>
        private void ShowControlPanel()
        {
            if (_isAnimating) return;
            _isAnimating = true;

            // 關閉浮動按鈕 Popup，還原視窗大小與狀態，顯示面板和標題列
            FloatingButtonPopup.IsOpen = false;
            Left = _savedLeft;
            Top = _savedTop;
            Width = _savedWidth;
            Height = _savedHeight;
            WindowState = _savedWindowState;  // 還原隱藏前的狀態：最大化→顯示時最大化，最小化→顯示時最小化
            ShowPanelBarRow.Height = new GridLength(0);
            ControlPanel.Visibility = Visibility.Visible;
            TitleBar.Visibility = Visibility.Visible;  // 顯示標題列
            PanelSplitter.Visibility = Visibility.Visible;
            Topmost = false;  // 顯示面板時取消最上層

            var duration = TimeSpan.FromMilliseconds(300);
            var startTime = DateTime.Now;
            var timer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(16)
            };

            timer.Tick += (s, e) =>
            {
                var elapsed = (DateTime.Now - startTime).TotalMilliseconds;
                var progress = Math.Min(elapsed / duration.TotalMilliseconds, 1.0);

                // Cubic ease in-out
                progress = progress < 0.5
                    ? 4 * progress * progress * progress
                    : 1 - Math.Pow(-2 * progress + 2, 3) / 2;

                var currentHeight = _panelOriginalHeight * progress;
                var titleBarHeight = 32 * progress;  // 標題列同步展開
                
                ControlPanelRow.Height = new GridLength(currentHeight);
                TitleBarRow.Height = new GridLength(titleBarHeight);

                if (elapsed >= duration.TotalMilliseconds)
                {
                    timer.Stop();
                    ControlPanelRow.Height = new GridLength(_panelOriginalHeight);
                    TitleBarRow.Height = new GridLength(32);  // 恢復標題列高度
                    SplitterRow.Height = new GridLength(5);
                    _isPanelVisible = true;
                    _isAnimating = false;

                    // 還原外部視窗邊框並同步至目前主視窗位置與大小
                    _ = Dispatcher.InvokeAsync(async () =>
                    {
                        try
                        {
                            await Task.Delay(100);
                            if (!IsLoaded) return;
                            _ueWindowManager?.RestoreExternalWindowBorder();
                            _ueWindowManager?.SyncExternalWindowNow(makeBorderless: false);
                        }
                        catch { }
                    });
                }
            };

            timer.Start();
        }

        #endregion

        protected override void OnClosed(EventArgs e)
        {
            // 僅做不阻塞的快速釋放；攝像頭/WebView2 的 Dispose 可能卡住，改由關閉按鈕直接 Exit(0) 結束程序
            try { _micVolumeTimer?.Dispose(); } catch { }
            try { _speakerVolumeTimer?.Dispose(); } catch { }
            try
            {
                _refreshStatusTimer?.Stop();
                _refreshStatusTimer = null;
            }
            catch { }
            ClosePassthroughControlWindow();
            KillExternalApp();
            base.OnClosed(e);
        }

        #region 自訂標題列事件

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
            {
                // 雙擊切換最大化
                MaximizeButton_Click(sender, e);
            }
            else
            {
                DragMove();
            }
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void MaximizeButton_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState == WindowState.Maximized 
                ? WindowState.Normal 
                : WindowState.Maximized;
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            // 攝像頭 Dispose 會 Wait() 阻塞、WebView2 Dispose 可能卡住，故不依賴 OnClosed，直接強制結束程序
            KillExternalApp();
            try { this.Hide(); } catch { }
            try { Application.Current.Shutdown(); } catch { }
            Environment.Exit(0);
        }

        #endregion

        #region 螢幕模擬 (Viewport / Device Toolbar)

        private void OpenViewportSettingsButton_Click(object sender, RoutedEventArgs e)
        {
            var win = new ViewportSettingsWindow(this);
            win.ShowDialog();
        }

        private void OpenDisplaySettingsButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var win = new DisplaySettingsWindow();
                // 不設定 Owner，避免主視窗透明（AllowsTransparency）導致子視窗閃退
                win.ShowDialog();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "無法開啟螢幕亮度與色彩視窗：\n\n" + ex.ToString(), "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// 透過 CDP 設定或清除 Viewport 模擬（類似 DevTools Toggle device toolbar），供 ViewportSettingsWindow 呼叫
        /// </summary>
        public async Task ApplyViewportAsync(int? width, int? height)
        {
            try
            {
                if (WebView?.CoreWebView2 == null) return;
                if (width == null || height == null || width <= 0 || height <= 0)
                {
                    await WebView.CoreWebView2.CallDevToolsProtocolMethodAsync("Emulation.clearDeviceMetricsOverride", "{}");
                    Console.WriteLine("   📐 螢幕模擬已清除（實際大小）");
                    return;
                }
                var param = $"{{\"width\":{width},\"height\":{height},\"deviceScaleFactor\":1,\"mobile\":false}}";
                await WebView.CoreWebView2.CallDevToolsProtocolMethodAsync("Emulation.setDeviceMetricsOverride", param);
                Console.WriteLine($"   📐 螢幕模擬已套用：{width} × {height}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"   📐 螢幕模擬失敗: {ex.Message}");
                MessageBox.Show($"套用螢幕模擬失敗：{ex.Message}", "螢幕模擬", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        #endregion

        #region 🎯 UE 視窗控制

        // F12 Debug 切換已移除（避免與 WebView2 DevTools 快捷鍵衝突）

        #endregion

        #region 視窗控制與滑鼠穿透

        /// <summary>
        /// 尋找外部應用程式視窗（優先以 LaunchApp 設定的程序名稱搜尋，否則搜尋 UE 視窗）
        /// </summary>
        private void FindWindowButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_ueWindowManager == null)
                {
                    WindowControlStatusText.Text = "❌ 視窗管理器未初始化";
                    WindowControlStatusText.Foreground = new SolidColorBrush(Colors.Red);
                    return;
                }

                bool found = false;

                // 優先以 LaunchApp 設定的程序名稱搜尋
                if (!string.IsNullOrEmpty(_launchedExternalProcessName))
                {
                    found = _ueWindowManager.FindWindowByProcessName(_launchedExternalProcessName);
                }

                // 若無 LaunchApp 設定或搜尋失敗，嘗試搜尋 UE 視窗
                if (!found)
                {
                    found = _ueWindowManager.FindUEWindow();
                }

                if (found)
                {
                    WindowControlStatusText.Text = "✅ 已找到外部應用程式視窗";
                    WindowControlStatusText.Foreground = new SolidColorBrush(Colors.Green);
                }
                else
                {
                    WindowControlStatusText.Text = "❌ 未找到外部應用程式視窗（請確認應用程式已啟動）";
                    WindowControlStatusText.Foreground = new SolidColorBrush(Colors.Red);
                }
            }
            catch (Exception ex)
            {
                WindowControlStatusText.Text = $"❌ 搜尋失敗: {ex.Message}";
                WindowControlStatusText.Foreground = new SolidColorBrush(Colors.Red);
            }
        }

        /// <summary>
        /// 同步視窗位置
        /// </summary>
        private void SyncPositionButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_ueWindowManager == null)
                {
                    WindowControlStatusText.Text = "❌ 視窗管理器未初始化";
                    WindowControlStatusText.Foreground = new SolidColorBrush(Colors.Red);
                    return;
                }

                if (_ueWindowManager.Enable())
                {
                    WindowControlStatusText.Text = "✅ 已同步視窗位置";
                    WindowControlStatusText.Foreground = new SolidColorBrush(Colors.Green);
                }
                else
                {
                    WindowControlStatusText.Text = "❌ 同步失敗（請先尋找視窗）";
                    WindowControlStatusText.Foreground = new SolidColorBrush(Colors.Orange);
                }
            }
            catch (Exception ex)
            {
                WindowControlStatusText.Text = $"❌ 同步失敗: {ex.Message}";
                WindowControlStatusText.Foreground = new SolidColorBrush(Colors.Red);
            }
        }

        /// <summary>
        /// 確保視窗層級：將已同步的外部視窗送到底層，主程式會蓋住它（例如 UE 從透明區透出時使用）。
        /// </summary>
        private void EnsureWindowOrderButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_ueWindowManager != null && _ueWindowManager.PutExternalWindowBehind())
                {
                    WindowControlStatusText.Text = "✅ 外部視窗已置於底層（主程式在上層）";
                    WindowControlStatusText.Foreground = new SolidColorBrush(Colors.Green);
                }
                else
                {
                    WindowControlStatusText.Text = "ℹ️ 請先「尋找視窗」並「同步位置」後再使用視窗層級";
                    WindowControlStatusText.Foreground = new SolidColorBrush(Colors.Blue);
                }
            }
            catch (Exception ex)
            {
                WindowControlStatusText.Text = $"❌ 調整失敗: {ex.Message}";
                WindowControlStatusText.Foreground = new SolidColorBrush(Colors.Red);
            }
        }

        /// <summary>
        /// 將焦點轉移到外部視窗
        /// </summary>
        private void FocusUEButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_ueWindowManager == null)
                {
                    WindowControlStatusText.Text = "❌ 視窗管理器未初始化";
                    WindowControlStatusText.Foreground = new SolidColorBrush(Colors.Red);
                    return;
                }

                _ueWindowManager.FocusUEWindow();
                WindowControlStatusText.Text = "✅ 已將焦點轉移到外部視窗";
                WindowControlStatusText.Foreground = new SolidColorBrush(Colors.Green);
            }
            catch (Exception ex)
            {
                WindowControlStatusText.Text = $"❌ 焦點轉移失敗: {ex.Message}";
                WindowControlStatusText.Foreground = new SolidColorBrush(Colors.Red);
            }
        }

        /// <summary>
        /// 啟用滑鼠穿透
        /// </summary>
        private void EnablePassthroughButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_ueWindowManager == null)
                {
                    MousePassthroughStatusText.Text = "❌ 視窗管理器未初始化";
                    MousePassthroughStatusText.Foreground = new SolidColorBrush(Colors.Red);
                    return;
                }

                // 啟用穿透前儲存視窗位置與大小（使用專用欄位，避免被其他功能覆蓋）
                _passthroughSavedLeft = Left;
                _passthroughSavedTop = Top;
                _passthroughSavedWidth = Width;
                _passthroughSavedHeight = Height;
                _passthroughSavedWindowState = WindowState;
                Console.WriteLine($"📐 [穿透] 儲存視窗位置: ({Left}, {Top}) 大小: {Width}x{Height}");
                _ueWindowManager.EnableMousePassthrough();
                ShowPassthroughControlWindow();
                MousePassthroughStatusText.Text = "✅ 滑鼠穿透已啟用（點擊右下角浮動視窗停用）";
                MousePassthroughStatusText.Foreground = new SolidColorBrush(Colors.Green);
            }
            catch (Exception ex)
            {
                MousePassthroughStatusText.Text = $"❌ 啟用失敗: {ex.Message}";
                MousePassthroughStatusText.Foreground = new SolidColorBrush(Colors.Red);
            }
        }

        /// <summary>
        /// 停用滑鼠穿透
        /// </summary>
        private void DisablePassthroughButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_ueWindowManager == null)
                {
                    MousePassthroughStatusText.Text = "❌ 視窗管理器未初始化";
                    MousePassthroughStatusText.Foreground = new SolidColorBrush(Colors.Red);
                    return;
                }

                _ueWindowManager.DisableMousePassthrough();
                ClosePassthroughControlWindow();
                MousePassthroughStatusText.Text = "✅ 滑鼠穿透已停用（點擊由本程式接收）";
                MousePassthroughStatusText.Foreground = new SolidColorBrush(Colors.Orange);
            }
            catch (Exception ex)
            {
                MousePassthroughStatusText.Text = $"❌ 停用失敗: {ex.Message}";
                MousePassthroughStatusText.Foreground = new SolidColorBrush(Colors.Red);
            }
        }

        /// <summary>
        /// 顯示滑鼠穿透控制浮動視窗
        /// </summary>
        private void ShowPassthroughControlWindow()
        {
            // 若已存在則先關閉
            ClosePassthroughControlWindow();

            _passthroughControlWindow = new PassthroughControlWindow();
            _passthroughControlWindow.DisableRequested += (s, _) =>
            {
                // 浮動視窗被點擊：先還原主視窗位置與大小（使用專用欄位避免被其他功能覆蓋），再停用穿透、關閉浮動視窗，並顯示控制面板（若為隱藏）
                Dispatcher.InvokeAsync(() =>
                {
                    // 先將穿透專用欄位複製到 _saved* 欄位，因為 ShowControlPanel() 會使用 _saved* 還原視窗
                    // 這樣即使面板是隱藏狀態，ShowControlPanel() 也會還原到正確的穿透前位置
                    _savedLeft = _passthroughSavedLeft;
                    _savedTop = _passthroughSavedTop;
                    _savedWidth = _passthroughSavedWidth;
                    _savedHeight = _passthroughSavedHeight;
                    _savedWindowState = _passthroughSavedWindowState;

                    Topmost = false;
                    _ueWindowManager?.DisableMousePassthrough();
                    ClosePassthroughControlWindow();

                    if (!_isPanelVisible)
                    {
                        // 面板隱藏時，ShowControlPanel() 會還原視窗位置（使用上面已更新的 _saved* 欄位）
                        ShowControlPanel();
                    }
                    else
                    {
                        // 面板已顯示時，直接還原視窗位置
                        RestoreWindowAfterPassthrough();
                    }
                    Console.WriteLine("🖱️ [浮動視窗] 滑鼠穿透已停用，視窗已還原");
                });
            };
            _passthroughControlWindow.Show();
            Console.WriteLine("🖱️ 滑鼠穿透控制浮動視窗已顯示");
        }

        /// <summary>
        /// 關閉滑鼠穿透控制浮動視窗
        /// </summary>
        private void ClosePassthroughControlWindow()
        {
            if (_passthroughControlWindow != null)
            {
                try
                {
                    _passthroughControlWindow.Close();
                }
                catch { }
                _passthroughControlWindow = null;
            }
        }

        #endregion
    }

    /// <summary>
    /// 螢幕模擬預設項目（Width/Height 為 null 表示實際大小，-1 表示自訂）
    /// </summary>
    public class ViewportPresetItem
    {
        public string Display { get; }
        public int? Width { get; }
        public int? Height { get; }
        public string? Name { get; }
        public bool IsUserPreset { get; }
        public ViewportPresetItem(string display, int? width, int? height, string? name = null, bool isUserPreset = false)
        {
            Display = display;
            Width = width;
            Height = height;
            Name = name;
            IsUserPreset = isUserPreset;
        }
    }
}