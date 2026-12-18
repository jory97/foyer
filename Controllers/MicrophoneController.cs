using System;
using System.Linq;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using System.Collections.Generic;

namespace FoyerApp
{
    /// <summary>
    /// USB 麥克風音量控制器
    /// </summary>
    public class MicrophoneController : IDisposable
    {
        private MMDeviceEnumerator? _deviceEnumerator; // 修改這裡，允許為 null
        private MMDevice? _currentMicrophone;
        private bool _disposed = false;

        public event EventHandler<float>? VolumeChanged;

        public MicrophoneController()
        {
             // _deviceEnumerator 會在 Initialize 中建立
        }

        /// <summary>
        /// 初始化麥克風控制器 (建議在 UI/STA 執行緒呼叫，NAudio COM 需 STA)
        /// </summary>
        public void Initialize()
        {
            if (_deviceEnumerator != null) return;
            try
            {
                _deviceEnumerator = new MMDeviceEnumerator();
                RefreshDefaultMicrophone();
            }
            catch (Exception ex)
            {
                _deviceEnumerator = null;
                System.Diagnostics.Debug.WriteLine($"麥克風列舉器初始化失敗: {ex.Message}");
            }
        }

        // 移除 Async 後綴的 Initialize
        public Task InitializeAsync() 
        {
            // 為了相容性保留，但建議直接使用 Initialize
            // 注意：這裡假設還是在 UI 執行緒上呼叫
            Initialize();
            return Task.CompletedTask;
        }

        // private MMDeviceEnumerator? _deviceEnumerator; // 移除這個重複的定義 (line 46)

        /// <summary>
        /// 重新整理並取得預設麥克風
        /// </summary>
        private void RefreshDefaultMicrophone()
        {
             if (_deviceEnumerator == null) return;
             try {
                SetMicrophone(null); // 使用預設麥克風
             } catch { }
        }

        /// <summary>
        /// 設定當前使用的麥克風
        /// </summary>
        private void SetMicrophone(MMDevice? device)
        {
            try
            {
                // 先移除舊的事件監聽器
                if (_currentMicrophone != null)
                {
                    try
                    {
                        _currentMicrophone.AudioEndpointVolume.OnVolumeNotification -= 
                            AudioEndpointVolume_OnVolumeNotification;
                    }
                    catch
                    {
                        // 忽略移除事件時的錯誤
                    }
                    _currentMicrophone.Dispose();
                    _currentMicrophone = null;
                }

                // 如果 device 為 null，使用預設麥克風
                if (device == null)
                {
                    if (_deviceEnumerator != null)
                    {
                        _currentMicrophone = _deviceEnumerator.GetDefaultAudioEndpoint(
                            DataFlow.Capture, 
                            Role.Communications);
                    }
                }
                else
                {
                    _currentMicrophone = device;
                }
                
                // 監聽音量變化
                if (_currentMicrophone != null)
                {
                    _currentMicrophone.AudioEndpointVolume.OnVolumeNotification += 
                        AudioEndpointVolume_OnVolumeNotification;
                }
            }
            catch (Exception ex)
            {
                _currentMicrophone = null;
                throw new Exception($"無法設定麥克風: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// 檢查麥克風設備是否有效
        /// </summary>
        private bool IsMicrophoneValid()
        {
            try
            {
                if (_currentMicrophone == null)
                    return false;

                // 嘗試讀取設備名稱來驗證設備是否有效
                var _ = _currentMicrophone.FriendlyName;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 取得所有可用的麥克風裝置列表。必須在 STA 執行緒呼叫（例如 UI 執行緒），否則部分機台會列舉失敗。
        /// </summary>
        public Task<List<MicrophoneDevice>> GetAvailableMicrophonesAsync()
        {
            try
            {
                if (_deviceEnumerator == null)
                    Initialize();
                var list = EnumerateMicrophonesCore(DeviceState.Active);
                if (list.Count == 0)
                    list = EnumerateMicrophonesCore(DeviceState.All);
                return Task.FromResult(list);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"取得麥克風列表失敗: {ex.Message}");
                return Task.FromResult(new List<MicrophoneDevice>());
            }
        }

        private List<MicrophoneDevice> EnumerateMicrophonesCore(DeviceState state)
        {
            var devices = new List<MicrophoneDevice>();
            if (_deviceEnumerator == null) return devices;

            var captureDevices = _deviceEnumerator.EnumerateAudioEndPoints(DataFlow.Capture, state);
            string? defaultMicId = null;
            try
            {
                var defaultMic = _deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
                defaultMicId = defaultMic.ID;
                defaultMic.Dispose();
            }
            catch { }

            foreach (var device in captureDevices)
            {
                try
                {
                    devices.Add(new MicrophoneDevice
                    {
                        Name = device.FriendlyName,
                        DeviceId = device.ID,
                        IsDefault = !string.IsNullOrEmpty(defaultMicId) && device.ID == defaultMicId,
                        Device = device
                    });
                }
                catch
                {
                    try { device.Dispose(); } catch { }
                }
            }
            return devices;
        }

        /// <summary>
        /// 選擇並設定麥克風裝置
        /// </summary>
        public async Task SetMicrophoneAsync(string deviceId)
        {
            await Task.Run(() =>
            {
                try
                {
                    // 直接使用 GetDevice 方法獲取設備（更可靠）
                    MMDevice? targetDevice = null;
                    try
                    {
                        targetDevice = _deviceEnumerator!.GetDevice(deviceId);
                    }
                    catch
                    {
                        // 如果 GetDevice 失敗，嘗試從枚舉中查找
                        var captureDevices = _deviceEnumerator!.EnumerateAudioEndPoints(
                            DataFlow.Capture, 
                            DeviceState.Active);

                        foreach (var device in captureDevices)
                        {
                            if (device.ID == deviceId)
                            {
                                // 使用 GetDevice 獲取持久引用
                                try
                                {
                                    targetDevice = _deviceEnumerator.GetDevice(device.ID);
                                }
                                catch
                                {
                                    // 如果 GetDevice 失敗，直接使用枚舉的設備（不推薦，但作為備選）
                                    targetDevice = device;
                                }
                                break;
                            }
                            else
                            {
                                // 釋放不需要的設備
                                // device.Dispose(); // 不要在這裡 Dispose，因為 EnumerateAudioEndPoints 返回的集合管理這些物件
                            }
                        }
                    }

                    if (targetDevice == null)
                    {
                        throw new Exception("找不到指定的麥克風裝置");
                    }

                    SetMicrophone(targetDevice);
                }
                catch (Exception ex)
                {
                    throw new Exception($"設定麥克風失敗: {ex.Message}", ex);
                }
            });
        }

        /// <summary>
        /// 音量變化事件處理
        /// </summary>
        private void AudioEndpointVolume_OnVolumeNotification(AudioVolumeNotificationData data)
        {
            var volumePercent = data.MasterVolume * 100;
            VolumeChanged?.Invoke(this, volumePercent);
        }

        /// <summary>
        /// 取得當前麥克風音量（0-100）
        /// </summary>
        public async Task<float?> GetVolumeAsync()
        {
            return await Task.Run<float?>(() =>
            {
                try
                {
                    // 檢查設備是否有效，如果無效則重新初始化
                    if (!IsMicrophoneValid())
                    {
                        RefreshDefaultMicrophone();
                    }

                    if (_currentMicrophone != null && IsMicrophoneValid())
                    {
                        return _currentMicrophone.AudioEndpointVolume.MasterVolumeLevelScalar * 100;
                    }
                    return null;
                }
                catch
                {
                    return null;
                }
            });
        }

        /// <summary>
        /// 設定麥克風音量（0-100）
        /// </summary>
        public async Task SetVolumeAsync(float volume)
        {
            await Task.Run(() =>
            {
                // 限制音量範圍在 0-100
                volume = Math.Max(0, Math.Min(100, volume));
                
                int retryCount = 0;
                const int maxRetries = 2;
                
                while (retryCount <= maxRetries)
                {
                    try
                    {
                    // 檢查設備是否有效，如果無效則重新初始化
                    if (!IsMicrophoneValid())
                    {
                        RefreshDefaultMicrophone();
                    }

                    if (_currentMicrophone == null || !IsMicrophoneValid())
                    {
                        throw new Exception("無法找到有效的麥克風裝置。請確認麥克風已連接並啟用。");
                    }

                    // 設定音量
                    _currentMicrophone.AudioEndpointVolume.MasterVolumeLevelScalar = volume / 100f;
                        return; // 成功，直接返回
                    }
                    catch (Exception ex)
                    {
                        // 檢查是否是句柄無效錯誤
                        bool isHandleError = ex.Message.Contains("handle") || 
                                           ex.Message.Contains("E_HANDLE") || 
                                           ex.Message.Contains("0x80070006") ||
                                           ex.HResult == unchecked((int)0x80070006);
                        
                        if (isHandleError && retryCount < maxRetries)
                        {
                            // 句柄無效，嘗試重新初始化
                            retryCount++;
                            try
                            {
                                // 釋放舊的設備
                                if (_currentMicrophone != null)
                                {
                                    try
                                    {
                                        _currentMicrophone.AudioEndpointVolume.OnVolumeNotification -= 
                                            AudioEndpointVolume_OnVolumeNotification;
                                    }
                                    catch { }
                                    _currentMicrophone.Dispose();
                                    _currentMicrophone = null;
                                }
                                
                                // 等待一下再重新初始化
                                System.Threading.Thread.Sleep(200);
                                RefreshDefaultMicrophone();
                                
                                // 繼續重試
                                continue;
                            }
                            catch
                            {
                                // 重試失敗，繼續拋出錯誤
                            }
                        }
                        
                        // 如果重試次數用完或不是句柄錯誤，拋出異常
                        throw new Exception($"設定音量失敗: {ex.Message}", ex);
                    }
                }
            });
        }


        /// <summary>
        /// 重新整理裝置
        /// </summary>
        public async Task RefreshDevicesAsync()
        {
            await Task.Run(() =>
            {
                RefreshDefaultMicrophone();
            });
        }

        /// <summary>
        /// 取得當前使用的麥克風名稱
        /// </summary>
        public string GetCurrentMicrophoneName()
        {
            try
            {
                if (_currentMicrophone != null)
                {
                    return _currentMicrophone.FriendlyName;
                }
            }
            catch
            {
                // 忽略錯誤
            }
            return "未偵測到麥克風";
        }

        /// <summary>
        /// 取得當前麥克風的峰值音量（0-100），用於顯示音量跳動
        /// </summary>
        public float GetPeakValue()
        {
            try
            {
                if (_currentMicrophone != null)
                {
                    // var _ = _currentMicrophone.State; // 移除這行，可能導致 COM 異常
                    return _currentMicrophone.AudioMeterInformation.MasterPeakValue * 100;
                }
            }
            catch (Exception)
            {
                // GetPeakValue 失敗時忽略（裝置可能未就緒）
            }
            return 0;
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                if (_currentMicrophone != null)
                {
                    try {
                        _currentMicrophone.AudioEndpointVolume.OnVolumeNotification -= AudioEndpointVolume_OnVolumeNotification;
                        _currentMicrophone.Dispose();
                    } catch {}
                }
                if (_deviceEnumerator != null)
                {
                     try { _deviceEnumerator.Dispose(); } catch {}
                }
                _disposed = true;
            }
        }
    }

    /// <summary>
    /// 麥克風裝置資訊
    /// </summary>
    public class MicrophoneDevice
    {
        public string Name { get; set; } = "";
        public string DeviceId { get; set; } = "";
        public bool IsDefault { get; set; }
        public MMDevice? Device { get; set; }
    }
}
