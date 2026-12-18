using System;
using System.Windows;
using System.Windows.Input;

namespace FoyerApp
{
    /// <summary>
    /// 滑鼠穿透控制浮動視窗 - 獨立視窗不受主視窗穿透影響，點擊可停用穿透
    /// </summary>
    public partial class PassthroughControlWindow : Window
    {
        /// <summary>
        /// 點擊停用按鈕時觸發
        /// </summary>
        public event EventHandler? DisableRequested;

        public PassthroughControlWindow()
        {
            InitializeComponent();
            PositionWindow();
        }

        /// <summary>
        /// 將視窗定位到螢幕右下角
        /// </summary>
        private void PositionWindow()
        {
            var screenWidth = SystemParameters.PrimaryScreenWidth;
            var screenHeight = SystemParameters.PrimaryScreenHeight;

            // 右下角，留出邊距
            Left = screenWidth - Width - 20;
            Top = screenHeight - Height - 100; // 留出工作列空間
        }

        /// <summary>
        /// 點擊視窗時觸發停用
        /// </summary>
        private void Border_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            DisableRequested?.Invoke(this, EventArgs.Empty);
            Close();
        }
    }
}
