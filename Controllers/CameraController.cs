using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Threading.Tasks;

namespace FoyerApp
{
    /// <summary>
    /// 攝像頭控制器 V2 - 使用 PowerShell 命令（無需管理員權限）
    /// </summary>
    public class CameraControllerV2 : IDisposable
    {
        private bool _disposed = false;

        /// <summary>
        /// 取得所有可用的攝像頭裝置列表
        /// </summary>
        public async Task<List<CameraDevice>> GetAvailableCamerasAsync()
        {
            return await Task.Run(() =>
            {
                var cameras = new List<CameraDevice>();
                var seenDeviceIds = new HashSet<string>();
                
                try
                {
                    using (var searcher = new ManagementObjectSearcher(
                        "SELECT * FROM Win32_PnPEntity WHERE (Name LIKE '%Camera%' OR Name LIKE '%Webcam%' OR Name LIKE '%Video%' OR Name LIKE '%成像裝置%' OR Name LIKE '%Imaging Device%') AND (PNPClass = 'Camera' OR PNPClass = 'Image' OR PNPClass = 'USB')"))
                    {
                        foreach (ManagementObject device in searcher.Get())
                        {
                            try
                            {
                                var name = device["Name"]?.ToString();
                                var pnpDeviceId = device["PNPDeviceID"]?.ToString();
                                var deviceId = device["DeviceID"]?.ToString();
                                var instanceId = pnpDeviceId ?? deviceId;
                                var status = device["Status"]?.ToString();

                                if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(instanceId))
                                {
                                    var uniqueId = pnpDeviceId ?? instanceId;
                                    if (seenDeviceIds.Contains(uniqueId))
                                    {
                                        continue;
                                    }
                                    seenDeviceIds.Add(uniqueId);

                                    var nameLower = name.ToLower();
                                    var classLower = device["PNPClass"]?.ToString()?.ToLower() ?? "";
                                    
                                    if (nameLower.Contains("camera") || 
                                        nameLower.Contains("webcam") || 
                                        nameLower.Contains("video") ||
                                        nameLower.Contains("imaging") ||
                                        nameLower.Contains("成像") ||
                                        classLower == "camera" ||
                                        classLower == "image" ||
                                        (nameLower.Contains("usb") && (nameLower.Contains("video") || nameLower.Contains("camera"))))
                                    {
                                        cameras.Add(new CameraDevice
                                        {
                                            Name = name,
                                            DeviceId = instanceId,
                                            IsEnabled = status == "OK",
                                            Status = status ?? "Unknown"
                                        });
                                    }
                                }
                            }
                            catch
                            {
                                // 忽略個別裝置的錯誤
                            }
                            finally
                            {
                                device.Dispose();
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    throw new Exception($"取得攝像頭列表失敗: {ex.Message}", ex);
                }
                
                return cameras;
            });
        }

        /// <summary>
        /// 啟用或停用攝像頭（使用 PowerShell，無需管理員權限）
        /// </summary>
        public async Task<bool> SetCameraEnabledAsync(string deviceId, bool enabled)
        {
            return await Task.Run(() =>
            {
                try
                {
                    if (string.IsNullOrEmpty(deviceId))
                    {
                        throw new Exception("裝置 ID 無效");
                    }

                    // 使用 PowerShell 命令
                    var action = enabled ? "Enable" : "Disable";
                    var escapedDeviceId = deviceId.Replace("\\", "\\\\").Replace("'", "''");
                    
                    // PowerShell 腳本（不需要管理員權限）
                    var script = $@"
                        $device = Get-PnpDevice | Where-Object {{ $_.InstanceId -eq '{escapedDeviceId}' }}
                        if ($device) {{
                            {action}-PnpDevice -InstanceId $device.InstanceId -Confirm:$false
                            exit 0
                        }} else {{
                            exit 1
                        }}
                    ";

                    var processInfo = new ProcessStartInfo
                    {
                        FileName = "powershell.exe",
                        Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"{script}\"",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };

                    using (var process = Process.Start(processInfo))
                    {
                        if (process == null)
                        {
                            throw new Exception("無法啟動 PowerShell 程序");
                        }

                        process.WaitForExit(10000); // 等待最多 10 秒

                        if (process.ExitCode == 0)
                        {
                            // 等待系統更新狀態
                            System.Threading.Thread.Sleep(1000);
                            return true;
                        }
                        else
                        {
                            var error = process.StandardError.ReadToEnd();
                            throw new Exception($"PowerShell 執行失敗: {error}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"攝像頭操作失敗: {ex.Message}");
                    // 靜默失敗，返回 false
                    return false;
                }
            });
        }

        /// <summary>
        /// 檢查攝像頭是否可用
        /// </summary>
        public async Task<bool> IsCameraAvailableAsync()
        {
            try
            {
                var cameras = await GetAvailableCamerasAsync();
                return cameras.Any(c => c.IsEnabled);
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
            }
        }
    }

    /// <summary>
    /// 攝像頭裝置資訊
    /// </summary>
    public class CameraDevice
    {
        public string Name { get; set; } = "";
        public string DeviceId { get; set; } = "";
        public bool IsEnabled { get; set; }
        public string Status { get; set; } = "";
    }
}