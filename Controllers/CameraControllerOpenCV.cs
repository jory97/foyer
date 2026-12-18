using System;
using System.Collections.Generic;
using System.Management;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenCvSharp;

namespace FoyerApp
{
    /// <summary>
    /// 攝像頭控制器 - OpenCV 版本
    /// 使用 OpenCvSharp 直接存取攝像頭，不依賴 WMI 或 WebView2
    /// </summary>
    public class CameraControllerOpenCV : IDisposable
    {
        private VideoCapture? _capture;
        private CancellationTokenSource? _cancellationTokenSource;
        private bool _isRunning = false;
        private bool _disposed = false;
        private int _currentCameraIndex = 0;

        /// <summary>
        /// 當有新的視訊幀時觸發
        /// </summary>
        public event EventHandler<BitmapSource>? FrameReceived;

        /// <summary>
        /// 當攝像頭狀態變化時觸發
        /// </summary>
        public event EventHandler<string>? StatusChanged;

        /// <summary>
        /// 列舉所有可用的攝像頭（結合 WMI 取名稱 + OpenCV 開啟）
        /// </summary>
        public async Task<List<OpenCVCameraDevice>> GetAvailableCamerasAsync()
        {
            return await Task.Run(() =>
            {
                var cameras = new List<OpenCVCameraDevice>();
                
                // 先用 WMI 取得攝像頭名稱列表
                var wmiCameraNames = GetCameraNamesByWMI();
                Console.WriteLine($"   📋 WMI 找到 {wmiCameraNames.Count} 個攝像頭名稱");
                
                // 先試 DirectShow (DSHOW)，部分機台僅支援 MSMF (Media Foundation)
                var apisToTry = new[] { VideoCaptureAPIs.DSHOW, VideoCaptureAPIs.MSMF };
                foreach (var api in apisToTry)
                {
                    if (cameras.Count > 0) break;
                    var apiName = api == VideoCaptureAPIs.DSHOW ? "DirectShow" : "Media Foundation";
                    Console.WriteLine($"   🔍 使用 OpenCV {apiName} 後端驗證攝像頭...");
                    for (int i = 0; i < 10; i++)
                    {
                        try
                        {
                            using (var testCapture = new VideoCapture(i, api))
                            {
                                if (!testCapture.IsOpened()) continue;
                                using (var testFrame = new Mat())
                                {
                                    testCapture.Read(testFrame);
                                    var width = testCapture.Get(VideoCaptureProperties.FrameWidth);
                                    var height = testCapture.Get(VideoCaptureProperties.FrameHeight);
                                    if (width <= 0 || height <= 0) continue;
                                    string deviceName = i < wmiCameraNames.Count ? wmiCameraNames[i] : $"攝像頭 {i}";
                                    cameras.Add(new OpenCVCameraDevice
                                    {
                                        Index = i,
                                        Name = deviceName,
                                        Width = (int)width,
                                        Height = (int)height,
                                        IsAvailable = true
                                    });
                                    Console.WriteLine($"   ✅ 找到攝像頭 {i}: {deviceName} ({width}x{height}) [{apiName}]");
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"   檢查攝像頭 {i} ({apiName}): {ex.Message}");
                        }
                    }
                }
                if (cameras.Count == 0)
                    Console.WriteLine("   ⚠️ 未找到任何可用的攝像頭（請確認驅動已安裝或點擊「重新整理裝置」）");
                
                return cameras;
            });
        }

        /// <summary>
        /// 使用 WMI 取得攝像頭名稱列表
        /// </summary>
        private List<string> GetCameraNamesByWMI()
        {
            var names = new List<string>();
            
            try
            {
                // 查詢 Win32_PnPEntity 中的攝像頭裝置
                using (var searcher = new ManagementObjectSearcher(
                    "SELECT * FROM Win32_PnPEntity WHERE (PNPClass = 'Camera' OR PNPClass = 'Image') AND Status = 'OK'"))
                {
                    foreach (ManagementObject device in searcher.Get())
                    {
                        var name = device["Name"]?.ToString();
                        if (!string.IsNullOrEmpty(name))
                        {
                            names.Add(name);
                            Console.WriteLine($"   📷 WMI: {name}");
                        }
                    }
                }
                
                // 如果上面沒找到，嘗試另一個查詢
                if (names.Count == 0)
                {
                    using (var searcher = new ManagementObjectSearcher(
                        "SELECT * FROM Win32_PnPEntity WHERE (Name LIKE '%Camera%' OR Name LIKE '%Webcam%' OR Name LIKE '%攝像%') AND Status = 'OK'"))
                    {
                        foreach (ManagementObject device in searcher.Get())
                        {
                            var name = device["Name"]?.ToString();
                            if (!string.IsNullOrEmpty(name) && !names.Contains(name))
                            {
                                names.Add(name);
                                Console.WriteLine($"   📷 WMI (備用): {name}");
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"   ⚠️ WMI 查詢失敗: {ex.Message}");
            }
            
            return names;
        }

        /// <summary>
        /// 開啟指定的攝像頭並開始擷取視訊
        /// </summary>
        public async Task<bool> StartCameraAsync(int cameraIndex = 0)
        {
            try
            {
                // 先停止現有的擷取
                await StopCameraAsync();

                Console.WriteLine($"📷 [OpenCV] 正在開啟攝像頭 {cameraIndex}...");
                StatusChanged?.Invoke(this, $"正在開啟攝像頭 {cameraIndex}...");

                _currentCameraIndex = cameraIndex;
                
                // 嘗試多種後端
                var backends = new[]
                {
                    (VideoCaptureAPIs.DSHOW, "DirectShow"),
                    (VideoCaptureAPIs.MSMF, "Media Foundation"),
                    (VideoCaptureAPIs.ANY, "自動選擇")
                };

                foreach (var (api, name) in backends)
                {
                    try
                    {
                        Console.WriteLine($"   🔄 嘗試 {name} 後端...");
                        _capture = new VideoCapture(cameraIndex, api);
                        
                        if (_capture.IsOpened())
                        {
                            // 嘗試讀取一幀確認真的可用
                            using (var testFrame = new Mat())
                            {
                                if (_capture.Read(testFrame) && !testFrame.Empty())
                                {
                                    Console.WriteLine($"   ✅ {name} 後端成功！");
                                    break;
                                }
                            }
                        }
                        
                        _capture.Dispose();
                        _capture = null;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"   ⚠️ {name} 後端失敗: {ex.Message}");
                        _capture?.Dispose();
                        _capture = null;
                    }
                }

                if (_capture == null || !_capture.IsOpened())
                {
                    Console.WriteLine($"   ❌ 所有後端都無法開啟攝像頭 {cameraIndex}");
                    Console.WriteLine($"   💡 提示: 請確認攝像頭沒有被其他程式佔用");
                    StatusChanged?.Invoke(this, $"❌ 無法開啟攝像頭（可能被其他程式佔用）");
                    return false;
                }

                // 設定攝像頭參數
                _capture.Set(VideoCaptureProperties.FrameWidth, 1280);
                _capture.Set(VideoCaptureProperties.FrameHeight, 720);
                _capture.Set(VideoCaptureProperties.Fps, 30);

                var actualWidth = _capture.Get(VideoCaptureProperties.FrameWidth);
                var actualHeight = _capture.Get(VideoCaptureProperties.FrameHeight);
                Console.WriteLine($"   ✅ 攝像頭已開啟: {actualWidth}x{actualHeight}");
                StatusChanged?.Invoke(this, $"✅ 攝像頭已開啟: {actualWidth}x{actualHeight}");

                // 開始擷取執行緒
                _cancellationTokenSource = new CancellationTokenSource();
                _isRunning = true;

                _ = Task.Run(() => CaptureLoop(_cancellationTokenSource.Token));

                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"   ❌ 開啟攝像頭失敗: {ex.Message}");
                StatusChanged?.Invoke(this, $"❌ 開啟攝像頭失敗: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 視訊擷取迴圈
        /// </summary>
        private void CaptureLoop(CancellationToken cancellationToken)
        {
            using (var frame = new Mat())
            {
                while (!cancellationToken.IsCancellationRequested && _isRunning && _capture != null)
                {
                    try
                    {
                        if (_capture.Read(frame) && !frame.Empty())
                        {
                            // 將 OpenCV Mat 轉換為 WPF BitmapSource
                            var bitmapSource = MatToBitmapSource(frame);
                            
                            if (bitmapSource != null)
                            {
                                // 凍結 BitmapSource 以便跨執行緒使用
                                bitmapSource.Freeze();
                                
                                // 在 UI 執行緒觸發事件
                                Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                                {
                                    FrameReceived?.Invoke(this, bitmapSource);
                                }));
                            }
                        }
                        
                        // 控制幀率（約 30fps）
                        Thread.Sleep(33);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"   擷取幀錯誤: {ex.Message}");
                        Thread.Sleep(100);
                    }
                }
            }
            
            Console.WriteLine("   📷 擷取迴圈已結束");
        }

        /// <summary>
        /// 將 OpenCV Mat 轉換為 WPF BitmapSource
        /// </summary>
        private BitmapSource? MatToBitmapSource(Mat mat)
        {
            try
            {
                // 確保是 BGR 格式
                Mat bgrMat = mat;
                if (mat.Channels() == 1)
                {
                    bgrMat = new Mat();
                    Cv2.CvtColor(mat, bgrMat, ColorConversionCodes.GRAY2BGR);
                }
                else if (mat.Channels() == 4)
                {
                    bgrMat = new Mat();
                    Cv2.CvtColor(mat, bgrMat, ColorConversionCodes.BGRA2BGR);
                }

                // 建立 BitmapSource
                var width = bgrMat.Width;
                var height = bgrMat.Height;
                var stride = width * 3; // BGR = 3 bytes per pixel

                var bitmap = BitmapSource.Create(
                    width, height,
                    96, 96, // DPI
                    PixelFormats.Bgr24,
                    null,
                    bgrMat.Data,
                    height * stride,
                    stride
                );

                return bitmap;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"   Mat 轉換錯誤: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 停止攝像頭擷取
        /// </summary>
        public async Task StopCameraAsync()
        {
            try
            {
                _isRunning = false;
                
                if (_cancellationTokenSource != null)
                {
                    _cancellationTokenSource.Cancel();
                    await Task.Delay(100); // 等待擷取迴圈結束
                    _cancellationTokenSource.Dispose();
                    _cancellationTokenSource = null;
                }

                if (_capture != null)
                {
                    _capture.Release();
                    _capture.Dispose();
                    _capture = null;
                    Console.WriteLine("   📷 攝像頭已關閉");
                    StatusChanged?.Invoke(this, "攝像頭已關閉");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"   停止攝像頭錯誤: {ex.Message}");
            }
        }

        /// <summary>
        /// 切換到指定攝像頭
        /// </summary>
        public async Task<bool> SwitchCameraAsync(int cameraIndex)
        {
            return await StartCameraAsync(cameraIndex);
        }

        /// <summary>
        /// 拍攝一張照片
        /// </summary>
        public async Task<BitmapSource?> CapturePhotoAsync()
        {
            if (_capture == null || !_capture.IsOpened())
            {
                return null;
            }

            return await Task.Run(() =>
            {
                try
                {
                    using (var frame = new Mat())
                    {
                        if (_capture.Read(frame) && !frame.Empty())
                        {
                            var bitmap = MatToBitmapSource(frame);
                            bitmap?.Freeze();
                            return bitmap;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"   拍照錯誤: {ex.Message}");
                }
                return null;
            });
        }

        /// <summary>
        /// 檢查攝像頭是否正在運行
        /// </summary>
        public bool IsRunning => _isRunning && _capture != null && _capture.IsOpened();

        /// <summary>
        /// 取得當前攝像頭索引
        /// </summary>
        public int CurrentCameraIndex => _currentCameraIndex;

        public void Dispose()
        {
            if (!_disposed)
            {
                Task.Run(() => StopCameraAsync()).Wait(); // run off the UI context: StopCameraAsync awaits, plain .Wait() on the UI thread deadlocks
                _disposed = true;
            }
        }
    }

    /// <summary>
    /// OpenCV 攝像頭裝置資訊
    /// </summary>
    public class OpenCVCameraDevice
    {
        public int Index { get; set; }
        public string Name { get; set; } = "";
        public int Width { get; set; }
        public int Height { get; set; }
        public bool IsAvailable { get; set; }
        
        public override string ToString() => Name;
    }
}
