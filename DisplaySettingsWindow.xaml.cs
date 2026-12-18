using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace FoyerApp
{
    public partial class DisplaySettingsWindow : Window
    {
        private const string ProfilesFileName = "display_profiles.json";
        private const int ApplyDebounceMs = 250;
        private List<MonitorDisplayHelper.MonitorInfo> _monitors = new();
        private List<DisplayProfile> _profiles = new();
        private bool _updatingUi;
        private System.Windows.Threading.DispatcherTimer? _applyDebounceTimer;

        public sealed class DisplayProfile
        {
            public string Name { get; set; } = "";
            public int Brightness { get; set; } = 50;
            public int Contrast { get; set; } = 50;
            public double Gamma { get; set; } = 1.0;
            public double GammaR { get; set; } = 1.0;
            public double GammaG { get; set; } = 1.0;
            public double GammaB { get; set; } = 1.0;
        }

        private class MonitorComboItem
        {
            public string DisplayName { get; set; } = "";
            public MonitorDisplayHelper.MonitorInfo? Monitor { get; set; }
            public bool IsAll => Monitor == null;
        }

        public DisplaySettingsWindow()
        {
            InitializeComponent();
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            var items = new List<MonitorComboItem>
            {
                new MonitorComboItem { DisplayName = "全部 (筆電用 WMI / 多螢幕逐一套用)" }
            };
            MonitorComboBox.ItemsSource = items;
            MonitorComboBox.SelectedIndex = 0;
            try
            {
                LoadProfiles();
                RefreshProfileCombo();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"載入設定檔時發生錯誤：\n\n{ex.Message}", "螢幕亮度與色彩", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            SetDefaultSliderValues();
            // 先嘗試 WMI 亮度（筆電），讓 exe 與 dotnet run 都能先看到一組值
            TrySyncWmiBrightnessOnce();
            // 延遲後再列舉螢幕並同步：發佈 exe 下 COM/WMI/DDC 有時需視窗完全就緒後才穩定
            var delayMs = 150;
            var timer = new System.Windows.Threading.DispatcherTimer(
                System.Windows.Threading.DispatcherPriority.Loaded, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(delayMs)
            };
            EventHandler? tickHandler = null;
            tickHandler = (_, _) =>
            {
                timer.Stop();
                if (tickHandler != null) timer.Tick -= tickHandler;
                try
                {
                    LoadMonitors();
                    LoadCurrentValues();
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"列舉螢幕或讀取目前值時發生錯誤：\n\n{ex.Message}", "螢幕亮度與色彩", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            };
            timer.Tick += tickHandler;
            timer.Start();
        }

        /// <summary>
        /// 僅用 WMI 讀取目前亮度並更新滑桿（筆電內建），不依賴螢幕列舉。exe 環境下先跑一次可讓滑桿有值。
        /// </summary>
        private void TrySyncWmiBrightnessOnce()
        {
            try
            {
                var b = MonitorDisplayHelper.GetBrightness(null);
                if (b.HasValue && BrightnessSlider != null)
                {
                    _updatingUi = true;
                    try
                    {
                        BrightnessSlider.Value = Math.Clamp(b.Value, 0, 100);
                        if (BrightnessValueText != null) BrightnessValueText.Text = b.Value.ToString();
                    }
                    finally { _updatingUi = false; }
                }
            }
            catch { }
        }

        private void SetDefaultSliderValues()
        {
            _updatingUi = true;
            try
            {
                BrightnessSlider.Value = 50;
                ContrastSlider.Value = 50;
                GammaSlider.Value = 1.0;
                GammaRSlider.Value = 1.0;
                GammaGSlider.Value = 1.0;
                GammaBSlider.Value = 1.0;
                BrightnessValueText.Text = "50";
                ContrastValueText.Text = "50";
                GammaValueText.Text = "1.00";
                GammaRValueText.Text = "1.00";
                GammaGValueText.Text = "1.00";
                GammaBValueText.Text = "1.00";
            }
            finally
            {
                _updatingUi = false;
            }
        }

        private void LoadMonitors()
        {
            _monitors = MonitorDisplayHelper.EnumerateMonitors();
            var items = new List<MonitorComboItem>
            {
                new MonitorComboItem { DisplayName = "全部 (筆電用 WMI / 多螢幕逐一套用)" }
            };
            foreach (var m in _monitors)
                items.Add(new MonitorComboItem { DisplayName = m.DisplayName, Monitor = m });
            MonitorComboBox.ItemsSource = items;
            MonitorComboBox.SelectedIndex = 0;
            LoadCurrentValues();
        }

        private string ProfilesFilePath()
        {
            var dir = AppContext.BaseDirectory;
            return Path.Combine(dir, ProfilesFileName);
        }

        private void LoadProfiles()
        {
            _profiles = new List<DisplayProfile>();
            try
            {
                var path = ProfilesFilePath();
                if (!File.Exists(path)) return;
                var json = File.ReadAllText(path);
                var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("Profiles", out var arr))
                {
                    foreach (var e in arr.EnumerateArray())
                    {
                        var gamma = e.TryGetProperty("Gamma", out var g) ? g.GetDouble() : 1.0;
                        _profiles.Add(new DisplayProfile
                        {
                            Name = e.TryGetProperty("Name", out var n) ? n.GetString() ?? "" : "",
                            Brightness = e.TryGetProperty("Brightness", out var b) ? b.GetInt32() : 50,
                            Contrast = e.TryGetProperty("Contrast", out var c) ? c.GetInt32() : 50,
                            Gamma = gamma,
                            GammaR = e.TryGetProperty("GammaR", out var gr) ? gr.GetDouble() : gamma,
                            GammaG = e.TryGetProperty("GammaG", out var gg) ? gg.GetDouble() : gamma,
                            GammaB = e.TryGetProperty("GammaB", out var gb) ? gb.GetDouble() : gamma
                        });
                    }
                }
            }
            catch { }
        }

        private void SaveProfiles()
        {
            try
            {
                var path = ProfilesFilePath();
                var root = new Dictionary<string, object> { ["Profiles"] = _profiles };
                var json = JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(path, json);
            }
            catch { }
        }

        private void RefreshProfileCombo()
        {
            ProfileComboBox.ItemsSource = null;
            ProfileComboBox.ItemsSource = _profiles;
            ProfileComboBox.SelectedIndex = _profiles.Count > 0 ? 0 : -1;
        }

        /// <summary>
        /// 從系統讀取目前亮度／對比，同步至滑桿（開啟或切換螢幕時呼叫，使介面反映當下電腦狀態）。
        /// </summary>
        private void LoadCurrentValues()
        {
            _updatingUi = true;
            try
            {
                var item = MonitorComboBox.SelectedItem as MonitorComboItem;
                int brightness = 50;
                int contrast = 50;
                if (item != null && item.IsAll)
                {
                    try
                    {
                        var b = MonitorDisplayHelper.GetBrightness(null);
                        if (b.HasValue)
                            brightness = b.Value;
                        else if (_monitors.Count > 0)
                        {
                            foreach (var m in _monitors)
                            {
                                var bm = MonitorDisplayHelper.GetBrightness(m);
                                if (bm.HasValue) { brightness = bm.Value; break; }
                            }
                        }
                    }
                    catch { }
                    try
                    {
                        if (_monitors.Count > 0)
                        {
                            foreach (var m in _monitors)
                            {
                                var c = MonitorDisplayHelper.GetContrast(m);
                                if (c.HasValue) { contrast = c.Value; break; }
                            }
                        }
                    }
                    catch { }
                }
                else if (item?.Monitor != null)
                {
                    try { brightness = MonitorDisplayHelper.GetBrightness(item.Monitor) ?? 50; } catch { }
                    try { contrast = MonitorDisplayHelper.GetContrast(item.Monitor) ?? 50; } catch { }
                }
                BrightnessSlider.Value = brightness;
                ContrastSlider.Value = contrast;
                BrightnessValueText.Text = brightness.ToString();
                ContrastValueText.Text = contrast.ToString();
                GammaValueText.Text = GammaSlider.Value.ToString("F2");
                if (GammaRValueText != null) GammaRValueText.Text = GammaRSlider.Value.ToString("F2");
                if (GammaGValueText != null) GammaGValueText.Text = GammaGSlider.Value.ToString("F2");
                if (GammaBValueText != null) GammaBValueText.Text = GammaBSlider.Value.ToString("F2");
            }
            finally
            {
                _updatingUi = false;
            }
        }

        private void ScheduleApplyDebounce()
        {
            if (_updatingUi || !IsLoaded) return;
            _applyDebounceTimer ??= new System.Windows.Threading.DispatcherTimer(
                System.Windows.Threading.DispatcherPriority.Normal, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(ApplyDebounceMs)
            };
            _applyDebounceTimer.Tick -= ApplyDebounceTimer_Tick;
            _applyDebounceTimer.Tick += ApplyDebounceTimer_Tick;
            _applyDebounceTimer.Stop();
            _applyDebounceTimer.Start();
        }

        private void ApplyDebounceTimer_Tick(object? sender, EventArgs e)
        {
            if (_applyDebounceTimer != null)
            {
                _applyDebounceTimer.Stop();
                _applyDebounceTimer.Tick -= ApplyDebounceTimer_Tick;
            }
            ApplyCurrentValues();
        }

        private void MonitorComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            LoadCurrentValues();
        }

        private void BrightnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_updatingUi || !IsLoaded) return;
            if (BrightnessValueText != null)
                BrightnessValueText.Text = ((int)e.NewValue).ToString();
            ScheduleApplyDebounce();
        }

        private void ContrastSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_updatingUi || !IsLoaded) return;
            if (ContrastValueText != null)
                ContrastValueText.Text = ((int)e.NewValue).ToString();
            ScheduleApplyDebounce();
        }

        private void GammaSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!IsLoaded) return;
            if (GammaValueText != null)
                GammaValueText.Text = e.NewValue.ToString("F2");
            if (!_updatingUi && GammaRSlider != null && GammaGSlider != null && GammaBSlider != null)
            {
                _updatingUi = true;
                try
                {
                    GammaRSlider.Value = e.NewValue;
                    GammaGSlider.Value = e.NewValue;
                    GammaBSlider.Value = e.NewValue;
                    if (GammaRValueText != null) GammaRValueText.Text = e.NewValue.ToString("F2");
                    if (GammaGValueText != null) GammaGValueText.Text = e.NewValue.ToString("F2");
                    if (GammaBValueText != null) GammaBValueText.Text = e.NewValue.ToString("F2");
                }
                finally { _updatingUi = false; }
            }
            ScheduleApplyDebounce();
        }

        private void GammaRSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_updatingUi || !IsLoaded) return;
            if (GammaRValueText != null) GammaRValueText.Text = e.NewValue.ToString("F2");
            ScheduleApplyDebounce();
        }

        private void GammaGSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_updatingUi || !IsLoaded) return;
            if (GammaGValueText != null) GammaGValueText.Text = e.NewValue.ToString("F2");
            ScheduleApplyDebounce();
        }

        private void GammaBSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_updatingUi || !IsLoaded) return;
            if (GammaBValueText != null) GammaBValueText.Text = e.NewValue.ToString("F2");
            ScheduleApplyDebounce();
        }

        private void ApplyButton_Click(object sender, RoutedEventArgs e)
        {
            ApplyCurrentValues();
        }

        private void ResetButton_Click(object sender, RoutedEventArgs e)
        {
            SetDefaultSliderValues();
            ApplyCurrentValues();
        }

        private void ApplyCurrentValues()
        {
            int brightness = (int)BrightnessSlider.Value;
            int contrast = (int)ContrastSlider.Value;
            double gammaR = Math.Round(GammaRSlider.Value, 2);
            double gammaG = Math.Round(GammaGSlider.Value, 2);
            double gammaB = Math.Round(GammaBSlider.Value, 2);
            var item = MonitorComboBox.SelectedItem as MonitorComboItem;

            if (item?.IsAll == true)
            {
                MonitorDisplayHelper.SetBrightness(null, brightness);
                foreach (var m in _monitors)
                {
                    MonitorDisplayHelper.SetBrightness(m, brightness);
                    MonitorDisplayHelper.SetContrast(m, contrast);
                }
                MonitorDisplayHelper.SetGammaAllMonitors(gammaR, gammaG, gammaB);
            }
            else if (item?.Monitor != null)
            {
                MonitorDisplayHelper.SetBrightness(item.Monitor, brightness);
                MonitorDisplayHelper.SetContrast(item.Monitor, contrast);
                MonitorDisplayHelper.SetGamma(item.Monitor, gammaR, gammaG, gammaB);
            }
        }

        private void ApplyProfileButton_Click(object sender, RoutedEventArgs e)
        {
            var p = ProfileComboBox.SelectedItem as DisplayProfile;
            if (p == null) return;
            _updatingUi = true;
            try
            {
                BrightnessSlider.Value = p.Brightness;
                ContrastSlider.Value = p.Contrast;
                GammaSlider.Value = p.Gamma;
                GammaRSlider.Value = p.GammaR;
                GammaGSlider.Value = p.GammaG;
                GammaBSlider.Value = p.GammaB;
                BrightnessValueText.Text = p.Brightness.ToString();
                ContrastValueText.Text = p.Contrast.ToString();
                GammaValueText.Text = p.Gamma.ToString("F2");
                GammaRValueText.Text = p.GammaR.ToString("F2");
                GammaGValueText.Text = p.GammaG.ToString("F2");
                GammaBValueText.Text = p.GammaB.ToString("F2");
            }
            finally
            {
                _updatingUi = false;
            }
            ApplyCurrentValues();
        }

        private void ProfileComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // Optional: preview or enable/disable buttons
        }

        private void SaveProfileButton_Click(object sender, RoutedEventArgs e)
        {
            var name = ShowInputDialog("設定檔名稱：", "儲存設定檔", "我的設定");
            if (string.IsNullOrWhiteSpace(name)) return;
            var p = new DisplayProfile
            {
                Name = name.Trim(),
                Brightness = (int)BrightnessSlider.Value,
                Contrast = (int)ContrastSlider.Value,
                Gamma = Math.Round(GammaSlider.Value, 2),
                GammaR = Math.Round(GammaRSlider.Value, 2),
                GammaG = Math.Round(GammaGSlider.Value, 2),
                GammaB = Math.Round(GammaBSlider.Value, 2)
            };
            var existing = _profiles.FindIndex(x => string.Equals(x.Name, p.Name, StringComparison.OrdinalIgnoreCase));
            if (existing >= 0)
                _profiles[existing] = p;
            else
                _profiles.Add(p);
            SaveProfiles();
            RefreshProfileCombo();
            var idx = _profiles.FindIndex(x => string.Equals(x.Name, p.Name, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) ProfileComboBox.SelectedIndex = idx;
        }

        private void DeleteProfileButton_Click(object sender, RoutedEventArgs e)
        {
            var p = ProfileComboBox.SelectedItem as DisplayProfile;
            if (p == null) return;
            _profiles.Remove(p);
            SaveProfiles();
            RefreshProfileCombo();
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private static string? ShowInputDialog(string prompt, string title, string defaultValue = "")
        {
            var w = new Window
            {
                Title = title,
                Width = 340,
                Height = 140,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize
            };
            var stack = new StackPanel { Margin = new Thickness(16, 16, 16, 16) };
            stack.Children.Add(new TextBlock { Text = prompt, Margin = new Thickness(0, 0, 0, 8) });
            var tb = new TextBox { Text = defaultValue, Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 0, 0, 12) };
            stack.Children.Add(tb);
            var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var ok = new Button { Content = "確定", Width = 80, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0) };
            ok.Click += (_, _) => { w.DialogResult = true; w.Close(); };
            var cancel = new Button { Content = "取消", Width = 80, Padding = new Thickness(12, 6, 12, 6) };
            cancel.Click += (_, _) => { w.DialogResult = false; w.Close(); };
            panel.Children.Add(ok);
            panel.Children.Add(cancel);
            stack.Children.Add(panel);
            w.Content = stack;
            w.ShowDialog();
            return w.DialogResult == true ? tb.Text?.Trim() : null;
        }
    }
}
