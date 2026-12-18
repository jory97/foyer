using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace FoyerApp
{
    /// <summary>
    /// UE 視窗管理器 - 負責管理 UE 視窗的位置、層級、滑鼠穿透等
    /// </summary>
    public class UEWindowManager : IDisposable
    {
        #region Win32 API

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern IntPtr SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

        [DllImport("dwmapi.dll")]
        private static extern int DwmIsCompositionEnabled(out bool pfEnabled);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        // Window Styles
        private const int GWL_EXSTYLE = -20;
        private const int GWL_STYLE = -16;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_LAYERED = 0x80000;
        private const int WS_POPUP = unchecked((int)0x80000000);
        private const int WS_VISIBLE = 0x10000000;

        // SetWindowPos flags
        private static readonly IntPtr HWND_TOP = new IntPtr(0);
        private static readonly IntPtr HWND_BOTTOM = new IntPtr(1);
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const uint SWP_FRAMECHANGED = 0x0020;

        private const int WS_CAPTION = 0x00C00000;   // WS_BORDER | WS_DLGFRAME
        private const int WS_THICKFRAME = 0x00040000;

        // ShowWindow commands
        private const int SW_MAXIMIZE = 3;
        private const int SW_RESTORE = 9;

        #endregion

        private IntPtr _ueWindowHandle = IntPtr.Zero;
        private IntPtr _wpfWindowHandle = IntPtr.Zero;
        private Window _wpfWindow;
        private int? _savedExternalWindowStyle;  // 全螢幕去邊框前儲存，還原時使用
        private bool _isEnabled = false;
        private bool _isMousePassthroughEnabled = false;

        /// <summary>
        /// 取得滑鼠穿透是否啟用
        /// </summary>
        public bool IsMousePassthroughEnabled => _isMousePassthroughEnabled;

        // 列舉視窗時傳入的關鍵字與找到的 handle（用於部分標題比對）
        private string[]? _enumSearchKeywords;
        private IntPtr _enumFoundHandle = IntPtr.Zero;
        private readonly StringBuilder _windowTitleBuffer = new StringBuilder(512);

        // 透明區域定義（相對於 WPF 視窗）
        private Rect _transparentRegion = new Rect(0, 0, 800, 600);

        public event EventHandler<string>? StatusChanged;

        public UEWindowManager(Window wpfWindow)
        {
            _wpfWindow = wpfWindow;
            _wpfWindow.Loaded += WpfWindow_Loaded;
            _wpfWindow.LocationChanged += WpfWindow_LocationChanged;
            _wpfWindow.SizeChanged += WpfWindow_SizeChanged;
            // 若在 Loaded 之後才建立（例如 MainWindow 在 Loaded 裡建立本物件），Loaded 已觸發過，需立即取得 handle
            EnsureWpfWindowHandle();
        }

        private void WpfWindow_Loaded(object sender, RoutedEventArgs e)
        {
            EnsureWpfWindowHandle();
        }

        /// <summary>
        /// 確保已取得 WPF 主視窗的 Win32 handle；若視窗已載入但 handle 尚未設定則立即設定。
        /// </summary>
        private void EnsureWpfWindowHandle()
        {
            if (_wpfWindowHandle != IntPtr.Zero) return;
            if (!_wpfWindow.IsLoaded) return;
            try
            {
                var helper = new System.Windows.Interop.WindowInteropHelper(_wpfWindow);
                _wpfWindowHandle = helper.Handle;
                if (_wpfWindowHandle != IntPtr.Zero)
                    Console.WriteLine("✅ UEWindowManager: WPF 視窗 Handle 已取得");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"⚠️ UEWindowManager: 取得 WPF Handle 失敗: {ex.Message}");
            }
        }

        private void WpfWindow_LocationChanged(object? sender, EventArgs e)
        {
            if (_isEnabled)
            {
                SyncUEWindowPosition();
            }
        }

        private void WpfWindow_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_isEnabled)
            {
                SyncUEWindowPosition();
            }
        }

        /// <summary>
        /// 檢查系統是否支援透明視窗
        /// </summary>
        public bool CheckSystemCompatibility()
        {
            try
            {
                // 檢查 DWM 是否啟用
                int result = DwmIsCompositionEnabled(out bool isEnabled);
                if (result == 0) // S_OK
                {
                    if (!isEnabled)
                    {
                        RaiseStatus("❌ 桌面視窗管理員 (DWM) 未啟用");
                        return false;
                    }
                }

                // 檢查 Windows 版本
                var osVersion = Environment.OSVersion.Version;
                if (osVersion.Major < 10)
                {
                    RaiseStatus("❌ 需要 Windows 10 或更高版本");
                    return false;
                }

                RaiseStatus("✅ 系統相容性檢查通過");
                return true;
            }
            catch (Exception ex)
            {
                RaiseStatus($"❌ 系統檢查失敗: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 尋找 UE 視窗：先精確比對標題，若無則列舉所有視窗以「標題包含關鍵字」方式比對。
        /// </summary>
        public bool FindUEWindow(string windowTitle = "UEProject_5_6 (64-bit Development PCD3D_SM6)")
        {
            try
            {
                // 1. 先嘗試精確比對多個常見標題
                string[] possibleTitles =
                {
                    windowTitle,
                    "UEProject_5_6 (64-bit Development PCD3D_SM6)",
                    "UEProject_5_6",
                    "UEProject_5_6 (64-bit)",
                    "Unreal Engine"
                };

                foreach (var title in possibleTitles)
                {
                    _ueWindowHandle = FindWindow(null, title);
                    if (_ueWindowHandle != IntPtr.Zero)
                    {
                        RaiseStatus($"✅ 找到 UE 視窗: {title}");
                        return true;
                    }
                }

                // 2. 精確比對失敗時，列舉視窗並以「標題包含關鍵字」比對（相容不同專案名、建置類型）
                string[] keywords = { "UEProject", "Unreal Engine" };
                _enumFoundHandle = IntPtr.Zero;
                _enumSearchKeywords = keywords;
                try
                {
                    EnumWindows(EnumWindowsCallback, IntPtr.Zero);
                }
                finally
                {
                    _enumSearchKeywords = null;
                }

                if (_enumFoundHandle != IntPtr.Zero)
                {
                    _ueWindowHandle = _enumFoundHandle;
                    _windowTitleBuffer.Clear();
                    GetWindowText(_ueWindowHandle, _windowTitleBuffer, _windowTitleBuffer.Capacity);
                    string foundTitle = _windowTitleBuffer.ToString();
                    if (string.IsNullOrEmpty(foundTitle)) foundTitle = "(無標題)";
                    RaiseStatus($"✅ 找到 UE 視窗（部分比對）: {foundTitle}");
                    return true;
                }

                RaiseStatus("❌ 未找到 UE 視窗（可確認 UE 視窗標題是否含「UEProject」或「Unreal Engine」）");
                return false;
            }
            catch (Exception ex)
            {
                RaiseStatus($"❌ 尋找 UE 視窗失敗: {ex.Message}");
                return false;
            }
        }

        private bool EnumWindowsCallback(IntPtr hWnd, IntPtr lParam)
        {
            if (_enumSearchKeywords == null) return true;
            if (!IsWindowVisible(hWnd)) return true;
            _windowTitleBuffer.Clear();
            if (GetWindowText(hWnd, _windowTitleBuffer, _windowTitleBuffer.Capacity) <= 0) return true;
            string title = _windowTitleBuffer.ToString();
            if (string.IsNullOrWhiteSpace(title)) return true;
            foreach (var keyword in _enumSearchKeywords)
            {
                if (title.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    _enumFoundHandle = hWnd;
                    return false; // 停止列舉
                }
            }
            return true;
        }

        // 供按程序名稱搜尋視窗用的暫存欄位
        private string? _enumSearchProcessName;
        private readonly System.Collections.Generic.List<uint> _enumTargetProcessIds = new System.Collections.Generic.List<uint>();

        /// <summary>
        /// 依程序名稱尋找視窗（如 "chrome"、"notepad"）。
        /// 會先取得所有同名程序的 PID，再列舉視窗尋找屬於該程序的主視窗。
        /// </summary>
        public bool FindWindowByProcessName(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName))
            {
                RaiseStatus("❌ 程序名稱為空");
                return false;
            }

            try
            {
                // 取得所有同名程序的 PID
                var processes = Process.GetProcessesByName(processName);
                if (processes.Length == 0)
                {
                    RaiseStatus($"❌ 未找到名為 {processName} 的程序（請確認應用程式已啟動）");
                    return false;
                }

                _enumTargetProcessIds.Clear();
                foreach (var proc in processes)
                {
                    _enumTargetProcessIds.Add((uint)proc.Id);
                }

                _enumSearchProcessName = processName;
                _enumFoundHandle = IntPtr.Zero;

                try
                {
                    EnumWindows(EnumWindowsByProcessCallback, IntPtr.Zero);
                }
                finally
                {
                    _enumSearchProcessName = null;
                    _enumTargetProcessIds.Clear();
                }

                if (_enumFoundHandle != IntPtr.Zero)
                {
                    _ueWindowHandle = _enumFoundHandle;
                    _windowTitleBuffer.Clear();
                    GetWindowText(_ueWindowHandle, _windowTitleBuffer, _windowTitleBuffer.Capacity);
                    string foundTitle = _windowTitleBuffer.ToString();
                    if (string.IsNullOrEmpty(foundTitle)) foundTitle = "(無標題)";
                    RaiseStatus($"✅ 找到 {processName} 的視窗: {foundTitle}");
                    return true;
                }

                RaiseStatus($"❌ 未找到 {processName} 的可見視窗（程序已執行但無主視窗）");
                return false;
            }
            catch (Exception ex)
            {
                RaiseStatus($"❌ 搜尋視窗失敗: {ex.Message}");
                return false;
            }
        }

        private bool EnumWindowsByProcessCallback(IntPtr hWnd, IntPtr lParam)
        {
            if (_enumTargetProcessIds.Count == 0) return true;
            if (!IsWindowVisible(hWnd)) return true;

            // 取得此視窗的程序 ID
            GetWindowThreadProcessId(hWnd, out uint windowPid);
            if (!_enumTargetProcessIds.Contains(windowPid)) return true;

            // 確認視窗有標題（過濾子視窗/工具視窗）
            _windowTitleBuffer.Clear();
            if (GetWindowText(hWnd, _windowTitleBuffer, _windowTitleBuffer.Capacity) <= 0) return true;
            string title = _windowTitleBuffer.ToString();
            if (string.IsNullOrWhiteSpace(title)) return true;

            // 找到主視窗
            _enumFoundHandle = hWnd;
            return false; // 停止列舉
        }

        /// <summary>
        /// 啟動 UE 程式
        /// </summary>
        public bool StartUEApplication(string uePath)
        {
            try
            {
                if (!System.IO.File.Exists(uePath))
                {
                    RaiseStatus($"❌ UE 執行檔不存在: {uePath}");
                    return false;
                }

                var processInfo = new ProcessStartInfo
                {
                    FileName = uePath,
                    UseShellExecute = true,
                    WorkingDirectory = System.IO.Path.GetDirectoryName(uePath)
                };

                Process.Start(processInfo);
                RaiseStatus("🚀 正在啟動 UE...");

                // 先等待數秒讓 UE 有時間建立視窗（部分機台較慢）
                System.Threading.Thread.Sleep(2000);

                // 再輪詢等待視窗出現（每 500ms 檢查一次，最多約 20 秒）
                for (int i = 0; i < 40; i++)
                {
                    System.Threading.Thread.Sleep(500);
                    if (FindUEWindow())
                    {
                        return true;
                    }
                }

                RaiseStatus("⚠️ UE 已啟動但未找到視窗（可稍後在「Debug 工具」中手動「尋找 UE 視窗」）");
                return false;
            }
            catch (Exception ex)
            {
                RaiseStatus($"❌ 啟動 UE 失敗: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 啟用透明視窗模式
        /// </summary>
        public bool Enable()
        {
            try
            {
                EnsureWpfWindowHandle();
                if (_ueWindowHandle == IntPtr.Zero)
                {
                    RaiseStatus("❌ UE 視窗未初始化");
                    return false;
                }

                if (_wpfWindowHandle == IntPtr.Zero)
                {
                    RaiseStatus("❌ WPF 視窗未初始化（請確認主視窗已顯示）");
                    return false;
                }

                // 將外部視窗移動到與主視窗完全重疊，置於底層
                SyncUEWindowPosition();

                _isEnabled = true;
                RaiseStatus("✅ 外部視窗已同步（位置與大小已對齊主視窗）");
                return true;
            }
            catch (Exception ex)
            {
                RaiseStatus($"❌ 啟用失敗: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 停用透明視窗模式（對齊）
        /// </summary>
        public void Disable()
        {
            _isEnabled = false;
            RaiseStatus("⏹️ UE 視窗對齊已停用");
        }

        /// <summary>
        /// 設定透明區域（相對於 WPF 視窗的座標）
        /// </summary>
        public void SetTransparentRegion(Rect region)
        {
            _transparentRegion = region;
            if (_isEnabled)
            {
                SyncUEWindowPosition();
            }
        }

        /// <summary>
        /// 強制立即同步外部視窗位置與大小至與主視窗一致（供隱藏/顯示面板時呼叫，無需已啟用對齊）。
        /// 若 makeBorderless 為 true，會移除外部視窗標題列與邊框，使全螢幕時無邊框。
        /// </summary>
        public void SyncExternalWindowNow(bool makeBorderless = false)
        {
            if (_ueWindowHandle == IntPtr.Zero || _wpfWindowHandle == IntPtr.Zero) return;
            SyncUEWindowPosition();
            if (makeBorderless)
                MakeExternalWindowBorderless();
        }

        /// <summary>
        /// 移除外部視窗的標題列與邊框（WS_CAPTION、WS_THICKFRAME），使全螢幕時無邊框。
        /// 會儲存原始 style 供 RestoreExternalWindowBorder 還原。
        /// </summary>
        private void MakeExternalWindowBorderless()
        {
            if (_ueWindowHandle == IntPtr.Zero) return;
            try
            {
                int style = GetWindowLong(_ueWindowHandle, GWL_STYLE);
                _savedExternalWindowStyle = style;
                int newStyle = style & ~(WS_CAPTION | WS_THICKFRAME);
                if (newStyle != style)
                {
                    SetWindowLong(_ueWindowHandle, GWL_STYLE, newStyle);
                    SetWindowPos(_ueWindowHandle, IntPtr.Zero, 0, 0, 0, 0,
                        SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);
                    Console.WriteLine("✅ 已移除外部視窗邊框（無標題列）");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"⚠️ 移除外部視窗邊框失敗: {ex.Message}");
            }
        }

        /// <summary>
        /// 還原外部視窗的標題列與邊框（顯示面板、離開全螢幕時呼叫）。
        /// </summary>
        public void RestoreExternalWindowBorder()
        {
            if (_ueWindowHandle == IntPtr.Zero || !_savedExternalWindowStyle.HasValue) return;
            try
            {
                SetWindowLong(_ueWindowHandle, GWL_STYLE, _savedExternalWindowStyle.Value);
                SetWindowPos(_ueWindowHandle, IntPtr.Zero, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);
                _savedExternalWindowStyle = null;
                Console.WriteLine("✅ 已還原外部視窗邊框");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"⚠️ 還原外部視窗邊框失敗: {ex.Message}");
            }
        }

        /// <summary>
        /// 同步外部視窗位置和大小（與 WPF 視窗完全重疊）。不改變 Z-order，視窗維持可見。
        /// 若需要將外部視窗置於底層（例如 UE 透明透出），請另按「視窗層級」。
        /// </summary>
        private void SyncUEWindowPosition()
        {
            if (_ueWindowHandle == IntPtr.Zero || _wpfWindowHandle == IntPtr.Zero)
                return;

            try
            {
                if (!GetWindowRect(_wpfWindowHandle, out RECT wpfRect))
                {
                    Console.WriteLine("⚠️ 無法取得主視窗位置");
                    return;
                }

                int left = wpfRect.Left;
                int top = wpfRect.Top;
                int width = wpfRect.Right - wpfRect.Left;
                int height = wpfRect.Bottom - wpfRect.Top;

                Console.WriteLine($"📐 主視窗位置: ({left}, {top}) 大小: {width}x{height}");

                // 只對齊位置與大小，不送到底層（使用 HWND_NOTOPMOST 維持一般層級，視窗仍可見）
                bool result = SetWindowPos(_ueWindowHandle,
                            HWND_NOTOPMOST,
                            left,
                            top,
                            width,
                            height,
                            SWP_NOACTIVATE | SWP_SHOWWINDOW);

                if (result)
                {
                    Console.WriteLine($"✅ 已同步外部視窗: 位置({left}, {top}) 大小({width}x{height})");
                }
                else
                {
                    Console.WriteLine($"⚠️ SetWindowPos 失敗");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"⚠️ 同步外部視窗失敗: {ex.Message}");
            }
        }

        /// <summary>
        /// 取得透明區域的螢幕座標
        /// </summary>
        private RECT GetTransparentRegionScreenCoords()
        {
            // 取得 DPI 縮放比例
            var dpiScale = VisualTreeHelper.GetDpi(_wpfWindow);

            // WPF 視窗的螢幕位置
            var wpfLeft = _wpfWindow.Left;
            var wpfTop = _wpfWindow.Top;

            // 透明區域的螢幕座標
            var screenLeft = (int)(wpfLeft + _transparentRegion.Left * dpiScale.DpiScaleX);
            var screenTop = (int)(wpfTop + _transparentRegion.Top * dpiScale.DpiScaleY);
            var screenRight = (int)(wpfLeft + (_transparentRegion.Left + _transparentRegion.Width) * dpiScale.DpiScaleX);
            var screenBottom = (int)(wpfTop + (_transparentRegion.Top + _transparentRegion.Height) * dpiScale.DpiScaleY);

            return new RECT
            {
                Left = screenLeft,
                Top = screenTop,
                Right = screenRight,
                Bottom = screenBottom
            };
        }

        /// <summary>
        /// 確保視窗層級正確（內部用）
        /// </summary>
        private void EnsureWindowOrder()
        {
            if (_ueWindowHandle == IntPtr.Zero || _wpfWindowHandle == IntPtr.Zero)
                return;

            try
            {
                SetWindowPos(_ueWindowHandle, HWND_BOTTOM, 0, 0, 0, 0,
                            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                SetWindowPos(_wpfWindowHandle, HWND_TOPMOST, 0, 0, 0, 0,
                            SWP_NOMOVE | SWP_NOSIZE);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"⚠️ 設定視窗層級失敗: {ex.Message}");
            }
        }

        /// <summary>
        /// 將外部視窗置於主視窗後方（主視窗會蓋住它）。
        /// 做法：將主視窗暫時設為 TOPMOST 帶到最前，再將主視窗改為 NOTOPMOST（維持在外部視窗前方）。
        /// </summary>
        public bool PutExternalWindowBehind()
        {
            if (_ueWindowHandle == IntPtr.Zero || _wpfWindowHandle == IntPtr.Zero) return false;
            try
            {
                // 1. 先將主視窗設為 TOPMOST（帶到所有視窗最前）
                SetWindowPos(_wpfWindowHandle, HWND_TOPMOST, 0, 0, 0, 0,
                            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);

                // 2. 將外部視窗設為 NOTOPMOST（確保在一般層級）
                SetWindowPos(_ueWindowHandle, HWND_NOTOPMOST, 0, 0, 0, 0,
                            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);

                // 3. 將主視窗改回 NOTOPMOST（但因為剛才是 TOPMOST，Z-order 仍在外部視窗之上）
                SetWindowPos(_wpfWindowHandle, HWND_NOTOPMOST, 0, 0, 0, 0,
                            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);

                Console.WriteLine("✅ 已調整視窗層級：主視窗在前，外部視窗在後");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"⚠️ 調整視窗層級失敗: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 啟用滑鼠穿透（讓滑鼠事件穿透到 UE）
        /// </summary>
        public void EnableMousePassthrough()
        {
            if (_wpfWindowHandle == IntPtr.Zero) return;

            try
            {
                int exStyle = GetWindowLong(_wpfWindowHandle, GWL_EXSTYLE);
                SetWindowLong(_wpfWindowHandle, GWL_EXSTYLE, exStyle | WS_EX_TRANSPARENT);
                _isMousePassthroughEnabled = true;
                Console.WriteLine("🖱️ 滑鼠穿透已啟用");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"⚠️ 啟用滑鼠穿透失敗: {ex.Message}");
            }
        }

        /// <summary>
        /// 停用滑鼠穿透（讓 WPF 接收滑鼠事件）
        /// </summary>
        public void DisableMousePassthrough()
        {
            if (_wpfWindowHandle == IntPtr.Zero) return;

            try
            {
                int exStyle = GetWindowLong(_wpfWindowHandle, GWL_EXSTYLE);
                SetWindowLong(_wpfWindowHandle, GWL_EXSTYLE, exStyle & ~WS_EX_TRANSPARENT);
                _isMousePassthroughEnabled = false;
                Console.WriteLine("🖱️ 滑鼠穿透已停用");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"⚠️ 停用滑鼠穿透失敗: {ex.Message}");
            }
        }

        /// <summary>
        /// 檢查滑鼠是否在透明區域內
        /// </summary>
        public bool IsMouseInTransparentRegion(Point mousePosition)
        {
            return _transparentRegion.Contains(mousePosition);
        }

        /// <summary>
        /// 動態切換滑鼠穿透（根據滑鼠位置）
        /// </summary>
        public void UpdateMousePassthrough(Point mousePosition)
        {
            bool shouldPassthrough = IsMouseInTransparentRegion(mousePosition);

            if (shouldPassthrough && !_isMousePassthroughEnabled)
            {
                EnableMousePassthrough();
            }
            else if (!shouldPassthrough && _isMousePassthroughEnabled)
            {
                DisableMousePassthrough();
            }
        }

        /// <summary>
        /// 將焦點轉移到 UE 視窗
        /// </summary>
        public void FocusUEWindow()
        {
            if (_ueWindowHandle != IntPtr.Zero)
            {
                SetForegroundWindow(_ueWindowHandle);
            }
        }

        /// <summary>
        /// 取得 UE 視窗資訊
        /// </summary>
        public string GetUEWindowInfo()
        {
            if (_ueWindowHandle == IntPtr.Zero)
                return "UE 視窗未初始化";

            if (GetWindowRect(_ueWindowHandle, out RECT rect))
            {
                return $"UE 視窗: ({rect.Left}, {rect.Top}) - ({rect.Right}, {rect.Bottom}) | 大小: {rect.Right - rect.Left}x{rect.Bottom - rect.Top}";
            }

            return "無法取得視窗資訊";
        }

        private void RaiseStatus(string message)
        {
            Console.WriteLine(message);
            StatusChanged?.Invoke(this, message);
        }

        public void Dispose()
        {
            Disable();
        }
    }
}
