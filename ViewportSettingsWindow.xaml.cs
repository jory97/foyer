using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace FoyerApp
{
    public partial class ViewportSettingsWindow : Window
    {
        private readonly MainWindow _mainWindow;
        private const string PresetsFileName = "viewport_presets.json";
        private List<ViewportPresetItem> _allPresets = new List<ViewportPresetItem>();

        public ViewportSettingsWindow(MainWindow owner)
        {
            InitializeComponent();
            Owner = owner;
            _mainWindow = owner;
            LoadPresets();
            ViewportPresetComboBox.SelectedIndex = 0;
        }

        private void LoadPresets()
        {
            var builtIn = new List<ViewportPresetItem>
            {
                new ViewportPresetItem("實際大小", null, null),
                new ViewportPresetItem("1920 × 1080 (Full HD)", 1920, 1080),
                new ViewportPresetItem("2560 × 1440 (2K)", 2560, 1440),
                new ViewportPresetItem("3840 × 2160 (4K)", 3840, 2160),
                new ViewportPresetItem("7680 × 4320 (8K)", 7680, 4320),
            };
            var userPresets = LoadUserPresetsFromFile();
            _allPresets = new List<ViewportPresetItem>(builtIn);
            foreach (var p in userPresets)
                _allPresets.Add(new ViewportPresetItem($"{p.Name} ({p.Width} × {p.Height})", p.Width, p.Height, p.Name, isUserPreset: true));
            _allPresets.Add(new ViewportPresetItem("自訂...", -1, -1));
            ViewportPresetComboBox.ItemsSource = _allPresets;
        }

        private static List<(string Name, int Width, int Height)> LoadUserPresetsFromFile()
        {
            try
            {
                var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, PresetsFileName);
                if (!File.Exists(path)) return new List<(string, int, int)>();
                var json = File.ReadAllText(path);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("Presets", out var arr)) return new List<(string, int, int)>();
                var list = new List<(string Name, int Width, int Height)>();
                foreach (var el in arr.EnumerateArray())
                {
                    var name = el.TryGetProperty("Name", out var n) ? n.GetString() ?? "" : "";
                    var w = el.TryGetProperty("Width", out var wEl) ? wEl.GetInt32() : 0;
                    var h = el.TryGetProperty("Height", out var hEl) ? hEl.GetInt32() : 0;
                    if (!string.IsNullOrWhiteSpace(name) && w > 0 && h > 0)
                        list.Add((name.Trim(), w, h));
                }
                return list;
            }
            catch { return new List<(string, int, int)>(); }
        }

        private void SaveUserPresetsToFile()
        {
            try
            {
                var userOnly = _allPresets.Where(p => p.IsUserPreset && p.Width > 0 && p.Height > 0 && !string.IsNullOrWhiteSpace(p.Name)).ToList();
                var list = userOnly.Select(p => new { Name = p.Name!, Width = p.Width!.Value, Height = p.Height!.Value }).ToList();
                var json = JsonSerializer.Serialize(new { Presets = list }, new JsonSerializerOptions { WriteIndented = true });
                var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, PresetsFileName);
                File.WriteAllText(path, json);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"儲存預設失敗：{ex.Message}", "螢幕模擬", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void ViewportPresetComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ViewportPresetComboBox.SelectedItem is not ViewportPresetItem item) return;
            if (item.Width == -1 && item.Height == -1)
            {
                ViewportCustomRow.Visibility = Visibility.Visible;
                ViewportNameAndSaveRow.Visibility = Visibility.Visible;
                ViewportDeleteRow.Visibility = Visibility.Collapsed;
                ViewportNameTextBox.Text = "";
                return;
            }
            ViewportCustomRow.Visibility = Visibility.Collapsed;
            ViewportNameAndSaveRow.Visibility = Visibility.Collapsed;
            ViewportDeleteRow.Visibility = item.IsUserPreset ? Visibility.Visible : Visibility.Collapsed;
            if (item.Width == null && item.Height == null)
            {
                _ = _mainWindow.ApplyViewportAsync(null, null);
                return;
            }
            if (item.Width > 0 && item.Height > 0)
                _ = _mainWindow.ApplyViewportAsync(item.Width, item.Height);
        }

        private async void ApplyViewportButton_Click(object sender, RoutedEventArgs e)
        {
            if (ViewportPresetComboBox.SelectedItem is ViewportPresetItem item && item.Width == -1 && item.Height == -1)
            {
                if (int.TryParse(ViewportWidthTextBox.Text, out int w) && int.TryParse(ViewportHeightTextBox.Text, out int h) && w > 0 && h > 0)
                {
                    await _mainWindow.ApplyViewportAsync(w, h);
                    MessageBox.Show($"已套用：{w} × {h}", "螢幕模擬", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                    MessageBox.Show("請輸入有效的寬、高（正整數）。", "螢幕模擬", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (ViewportPresetComboBox.SelectedItem is ViewportPresetItem preset)
            {
                await _mainWindow.ApplyViewportAsync(preset.Width, preset.Height);
                if (preset.Width != null && preset.Height != null)
                    MessageBox.Show($"已套用：{preset.Width} × {preset.Height}", "螢幕模擬", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void SavePresetButton_Click(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(ViewportWidthTextBox.Text, out int w) || !int.TryParse(ViewportHeightTextBox.Text, out int h) || w <= 0 || h <= 0)
            {
                MessageBox.Show("請先輸入有效的寬、高（正整數）再儲存。", "螢幕模擬", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var name = ViewportNameTextBox.Text?.Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                MessageBox.Show("請在「名稱」欄位輸入此尺寸的名稱（例如：Kiosk 1080p）後再按儲存。", "螢幕模擬", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var display = $"{name} ({w} × {h})";
            var newItem = new ViewportPresetItem(display, w, h, name, isUserPreset: true);
            var insertIndex = _allPresets.Count - 1;
            _allPresets.Insert(insertIndex, newItem);
            ViewportPresetComboBox.ItemsSource = null;
            ViewportPresetComboBox.ItemsSource = _allPresets;
            ViewportPresetComboBox.SelectedItem = newItem;
            SaveUserPresetsToFile();
            MessageBox.Show($"已儲存「{name}」：{w} × {h}，之後可在清單中選用。", "螢幕模擬", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void DeletePresetButton_Click(object sender, RoutedEventArgs e)
        {
            if (ViewportPresetComboBox.SelectedItem is not ViewportPresetItem item || !item.IsUserPreset)
                return;
            var result = MessageBox.Show($"確定要刪除預設「{item.Display}」嗎？", "螢幕模擬", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (result != MessageBoxResult.Yes) return;
            _allPresets.Remove(item);
            ViewportPresetComboBox.ItemsSource = null;
            ViewportPresetComboBox.ItemsSource = _allPresets;
            ViewportPresetComboBox.SelectedIndex = 0;
            SaveUserPresetsToFile();
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
