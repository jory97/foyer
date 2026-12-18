===============================================
  Foyer Desktop Application
  發布版本 - Windows IoT 專用
===============================================

版本資訊
--------
- 建置日期: 2026-01-26
- 目標平台: Windows x64 (Windows IoT)
- .NET 版本: 8.0 (Self-contained)

檔案說明
--------
- FoyerApp.exe  : 主程式 (約 180MB，包含 .NET Runtime)
- FoyerApp.pdb  : 除錯符號檔 (可選，除錯時需要)

系統需求
--------
1. Windows 10/11 或 Windows IoT (x64)
2. Microsoft Edge WebView2 Runtime
   - Windows 11 通常已內建
   - Windows 10/IoT 請從以下網址安裝:
     https://developer.microsoft.com/microsoft-edge/webview2/

執行方式
--------
1. 直接雙擊 FoyerApp.exe 執行
2. 或從命令列執行: FoyerApp.exe

Kiosk 模式設定
--------------
1. 預設網址為 Google.com (測試用)
2. 若要連接 Foyer 服務，請確保:
   - Foyer 服務運行在 localhost:9000
   - 或修改程式碼中的網址設定

控制面板功能
------------
- 麥克風: 選擇裝置、調整音量
- 喇叭: 選擇裝置、調整音量、測試音效
- 攝像頭: 選擇裝置、即時預覽
- 隱藏/顯示控制面板: 點擊按鈕切換

注意事項
--------
- 首次執行可能需要允許防火牆存取
- 攝像頭功能需要授予權限
- 若有問題，請確認 WebView2 Runtime 已安裝

===============================================
  Foyer © 2026
===============================================
