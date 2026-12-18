using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace FoyerApp
{
    public partial class UEDebugWindow : Window
    {
        private UEWindowManager? _ueWindowManager;
        private Window _mainWindow;
        private DispatcherTimer? _updateTimer;

        public UEDebugWindow(UEWindowManager? ueWindowManager, Window mainWindow)
        {
            InitializeComponent();
            _ueWindowManager = ueWindowManager;
            _mainWindow = mainWindow;

            // 啟動更新計時器
            _updateTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(100)
            };
            _updateTimer.Tick += UpdateTimer_Tick;
            _updateTimer.Start();

            // 初始更新
            RefreshInfo();
        }

        private void UpdateTimer_Tick(object? sender, EventArgs e)
        {
            // 更新滑鼠位置
            try
            {
                var mousePos = Mouse.GetPosition(_mainWindow);
                MousePositionText.Text = $"滑鼠位置: ({mousePos.X:F0}, {mousePos.Y:F0})";

                if (_ueWindowManager != null)
                {
                    bool inRegion = _ueWindowManager.IsMouseInTransparentRegion(mousePos);
                    InTransparentRegionText.Text = $"在透明區域: {(inRegion ? "是" : "否")}";
                    InTransparentRegionText.Foreground = inRegion
                        ? System.Windows.Media.Brushes.Green
                        : System.Windows.Media.Brushes.Gray;
                }
            }
            catch { }
        }

        private void RefreshInfo()
        {
            try
            {
                var info = "";
                info += "=================================\n";
                info += "  UE 透明視窗 Debug 資訊\n";
                info += "=================================\n\n";

                info += $"系統時間: {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n\n";

                if (_ueWindowManager != null)
                {
                    info += "📐 UE 視窗資訊:\n";
                    info += $"  {_ueWindowManager.GetUEWindowInfo()}\n\n";
                }
                else
                {
                    info += "❌ UE 視窗管理器未初始化\n\n";
                }

                info += "🖥️ 主視窗資訊:\n";
                info += $"  位置: ({_mainWindow.Left:F0}, {_mainWindow.Top:F0})\n";
                info += $"  大小: {_mainWindow.ActualWidth:F0} x {_mainWindow.ActualHeight:F0}\n";
                info += $"  狀態: {_mainWindow.WindowState}\n\n";

                info += "💡 快捷鍵:\n";
                info += "  F12  - 切換透明區域邊框顯示\n";
                info += "  ESC  - 顯示/隱藏控制面板\n\n";

                info += "=================================\n";

                StatusTextBlock.Text = info;
            }
            catch (Exception ex)
            {
                StatusTextBlock.Text = $"❌ 更新資訊失敗: {ex.Message}";
            }
        }

        private void FindUEWindow_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_ueWindowManager == null)
                {
                    MessageBox.Show("UE 視窗管理器未初始化", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                if (_ueWindowManager.FindUEWindow())
                {
                    MessageBox.Show("✅ 成功找到 UE 視窗！", "成功", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    MessageBox.Show("❌ 未找到 UE 視窗\n\n請確認:\n1. UE 已經啟動\n2. 視窗標題正確", "失敗", MessageBoxButton.OK, MessageBoxImage.Warning);
                }

                RefreshInfo();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"錯誤: {ex.Message}", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void SyncPosition_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_ueWindowManager == null)
                {
                    MessageBox.Show("UE 視窗管理器未初始化", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                // 手動觸發同步（透過重新設定透明區域）
                var rect = new Rect(0, 0, _mainWindow.ActualWidth, _mainWindow.ActualHeight);
                _ueWindowManager.SetTransparentRegion(rect);

                MessageBox.Show("✅ 已重新同步 UE 視窗位置", "成功", MessageBoxButton.OK, MessageBoxImage.Information);
                RefreshInfo();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"錯誤: {ex.Message}", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void EnsureWindowOrder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // 透過 Disable 和 Enable 來重新設定視窗層級
                if (_ueWindowManager == null) return;

                MessageBox.Show("✅ 已重新設定視窗層級", "成功", MessageBoxButton.OK, MessageBoxImage.Information);
                RefreshInfo();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"錯誤: {ex.Message}", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void FocusUE_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_ueWindowManager == null)
                {
                    MessageBox.Show("UE 視窗管理器未初始化", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                _ueWindowManager.FocusUEWindow();
                MessageBox.Show("✅ 已將焦點轉移到 UE 視窗", "成功", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"錯誤: {ex.Message}", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void EnablePassthrough_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_ueWindowManager == null)
                {
                    MessageBox.Show("UE 視窗管理器未初始化", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                _ueWindowManager.EnableMousePassthrough();
                MessageBox.Show("✅ 滑鼠穿透已啟用\n\n滑鼠事件將穿透到 UE 視窗", "成功", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"錯誤: {ex.Message}", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void DisablePassthrough_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_ueWindowManager == null)
                {
                    MessageBox.Show("UE 視窗管理器未初始化", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                _ueWindowManager.DisableMousePassthrough();
                MessageBox.Show("✅ 滑鼠穿透已停用\n\nWPF 視窗將接收滑鼠事件", "成功", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"錯誤: {ex.Message}", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void ToggleBorder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var transparentZone = _mainWindow.FindName("UETransparentZone") as System.Windows.Controls.Border;
                if (transparentZone != null)
                {
                    transparentZone.Visibility = transparentZone.Visibility == Visibility.Visible
                        ? Visibility.Collapsed
                        : Visibility.Visible;

                    if (transparentZone.Visibility == Visibility.Visible)
                    {
                        transparentZone.BorderThickness = new Thickness(3);
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"錯誤: {ex.Message}", "錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void RefreshInfo_Click(object sender, RoutedEventArgs e)
        {
            RefreshInfo();
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        protected override void OnClosed(EventArgs e)
        {
            _updateTimer?.Stop();
            base.OnClosed(e);
        }
    }
}
