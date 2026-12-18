using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;

namespace FoyerApp
{
    /// <summary>
    /// 喇叭音量控制器
    /// </summary>
    public class SpeakerController : IDisposable
    {
        private MMDeviceEnumerator? _deviceEnumerator;
        private MMDevice? _currentSpeaker;
        private bool _disposed = false;

        public event EventHandler<float>? VolumeChanged;
        public event EventHandler<bool>? MuteChanged;

        public SpeakerController()
        {
        }

        /// <summary>
        /// 初始化喇叭控制器（建議在 UI/STA 執行緒呼叫，NAudio COM 需 STA）
        /// </summary>
        public async Task InitializeAsync()
        {
            try
            {
                if (_deviceEnumerator == null)
                    _deviceEnumerator = new MMDeviceEnumerator();
                RefreshDefaultSpeaker();
            }
            catch (Exception ex)
            {
                _deviceEnumerator = null;
                System.Diagnostics.Debug.WriteLine($"喇叭列舉器初始化失敗: {ex.Message}");
            }
            await Task.CompletedTask;
        }

        /// <summary>
        /// 重新整理並取得預設喇叭
        /// </summary>
        private void RefreshDefaultSpeaker()
        {
            if (_deviceEnumerator == null) return;
            try { SetSpeaker(null); } catch { }
        }

        /// <summary>
        /// 設定當前使用的喇叭
        /// </summary>
        private void SetSpeaker(MMDevice? device)
        {
            if (_deviceEnumerator == null) return;
            try
            {
                if (_currentSpeaker != null)
                {
                    try { _currentSpeaker.AudioEndpointVolume.OnVolumeNotification -= AudioEndpointVolume_OnVolumeNotification; } catch { }
                    _currentSpeaker.Dispose();
                    _currentSpeaker = null;
                }

                if (device == null)
                    _currentSpeaker = _deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                else
                    _currentSpeaker = device;

                if (_currentSpeaker != null)
                    _currentSpeaker.AudioEndpointVolume.OnVolumeNotification += AudioEndpointVolume_OnVolumeNotification;
            }
            catch (Exception ex)
            {
                _currentSpeaker = null;
                throw new Exception($"無法設定喇叭: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// 檢查喇叭設備是否有效
        /// </summary>
        private bool IsSpeakerValid()
        {
            try
            {
                if (_currentSpeaker == null)
                    return false;

                // 嘗試讀取設備名稱來驗證設備是否有效
                var _ = _currentSpeaker.FriendlyName;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 取得所有可用的喇叭裝置列表。必須在 STA 執行緒呼叫（例如 UI 執行緒），否則部分機台會列舉失敗。
        /// </summary>
        public Task<List<SpeakerDevice>> GetAvailableSpeakersAsync()
        {
            try
            {
                if (_deviceEnumerator == null)
                {
                    try { _deviceEnumerator = new MMDeviceEnumerator(); } catch { }
                }
                var list = EnumerateSpeakersCore(DeviceState.Active);
                if (list.Count == 0)
                    list = EnumerateSpeakersCore(DeviceState.All);
                return Task.FromResult(list);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"取得喇叭列表失敗: {ex.Message}");
                return Task.FromResult(new List<SpeakerDevice>());
            }
        }

        private List<SpeakerDevice> EnumerateSpeakersCore(DeviceState state)
        {
            var devices = new List<SpeakerDevice>();
            if (_deviceEnumerator == null) return devices;

            var renderDevices = _deviceEnumerator.EnumerateAudioEndPoints(DataFlow.Render, state);
            string? defaultSpeakerId = null;
            try
            {
                var defaultSpeaker = _deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                defaultSpeakerId = defaultSpeaker.ID;
                defaultSpeaker.Dispose();
            }
            catch { }

            foreach (var device in renderDevices)
            {
                try
                {
                    devices.Add(new SpeakerDevice
                    {
                        Name = device.FriendlyName,
                        DeviceId = device.ID,
                        IsDefault = !string.IsNullOrEmpty(defaultSpeakerId) && device.ID == defaultSpeakerId,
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
        /// 選擇並設定喇叭裝置
        /// </summary>
        public async Task SetSpeakerAsync(string deviceId)
        {
            if (_deviceEnumerator == null) return;
            await Task.Run(() =>
            {
                try
                {
                    MMDevice? targetDevice = null;
                    try
                    {
                        targetDevice = _deviceEnumerator!.GetDevice(deviceId);
                    }
                    catch
                    {
                        // 如果 GetDevice 失敗，嘗試從枚舉中查找
                        var renderDevices = _deviceEnumerator.EnumerateAudioEndPoints(
                            DataFlow.Render, 
                            DeviceState.Active);

                        foreach (var device in renderDevices)
                        {
                            if (device.ID == deviceId)
                            {
                                try
                                {
                                    targetDevice = _deviceEnumerator.GetDevice(device.ID);
                                }
                                catch
                                {
                                    targetDevice = device;
                                }
                                break;
                            }
                            else
                            {
                                device.Dispose();
                            }
                        }
                    }

                    if (targetDevice == null)
                    {
                        throw new Exception("找不到指定的喇叭裝置");
                    }

                    SetSpeaker(targetDevice);
                }
                catch (Exception ex)
                {
                    throw new Exception($"設定喇叭失敗: {ex.Message}", ex);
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
            MuteChanged?.Invoke(this, data.Muted);
        }

        /// <summary>
        /// 取得當前喇叭音量（0-100）
        /// </summary>
        public async Task<float?> GetVolumeAsync()
        {
            return await Task.Run<float?>(() =>
            {
                try
                {
                    // 檢查設備是否有效，如果無效則重新初始化
                    if (!IsSpeakerValid())
                    {
                        RefreshDefaultSpeaker();
                    }

                    if (_currentSpeaker != null && IsSpeakerValid())
                    {
                        return _currentSpeaker.AudioEndpointVolume.MasterVolumeLevelScalar * 100;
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
        /// 設定喇叭音量（0-100）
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
                        if (!IsSpeakerValid())
                        {
                            RefreshDefaultSpeaker();
                        }

                        if (_currentSpeaker == null || !IsSpeakerValid())
                        {
                            throw new Exception("無法找到有效的喇叭裝置。請確認喇叭已連接並啟用。");
                        }

                        // 設定音量
                        _currentSpeaker.AudioEndpointVolume.MasterVolumeLevelScalar = volume / 100f;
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
                                if (_currentSpeaker != null)
                                {
                                    try
                                    {
                                        _currentSpeaker.AudioEndpointVolume.OnVolumeNotification -= 
                                            AudioEndpointVolume_OnVolumeNotification;
                                    }
                                    catch { }
                                    _currentSpeaker.Dispose();
                                    _currentSpeaker = null;
                                }
                                
                                // 等待一下再重新初始化
                                System.Threading.Thread.Sleep(200);
                                RefreshDefaultSpeaker();
                                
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
        /// 取得靜音狀態
        /// </summary>
        public async Task<bool?> GetMuteAsync()
        {
            return await Task.Run<bool?>(() =>
            {
                try
                {
                    if (!IsSpeakerValid())
                    {
                        RefreshDefaultSpeaker();
                    }

                    if (_currentSpeaker != null && IsSpeakerValid())
                    {
                        return _currentSpeaker.AudioEndpointVolume.Mute;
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
        /// 設定靜音狀態
        /// </summary>
        public async Task SetMuteAsync(bool mute)
        {
            await Task.Run(() =>
            {
                try
                {
                    if (!IsSpeakerValid())
                    {
                        RefreshDefaultSpeaker();
                    }

                    if (_currentSpeaker == null || !IsSpeakerValid())
                    {
                        throw new Exception("無法找到有效的喇叭裝置");
                    }

                    _currentSpeaker.AudioEndpointVolume.Mute = mute;
                }
                catch (Exception ex)
                {
                    throw new Exception($"設定靜音失敗: {ex.Message}", ex);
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
                RefreshDefaultSpeaker();
            });
        }

        /// <summary>
        /// 取得當前使用的喇叭名稱
        /// </summary>
        public string GetCurrentSpeakerName()
        {
            try
            {
                if (_currentSpeaker != null)
                {
                    return _currentSpeaker.FriendlyName;
                }
            }
            catch
            {
                // 忽略錯誤
            }
            return "未偵測到喇叭";
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                if (_currentSpeaker != null)
                {
                    try { _currentSpeaker.AudioEndpointVolume.OnVolumeNotification -= AudioEndpointVolume_OnVolumeNotification; } catch { }
                    _currentSpeaker.Dispose();
                }
                try { _deviceEnumerator?.Dispose(); } catch { }
                _deviceEnumerator = null;
                _disposed = true;
            }
        }
    }

    /// <summary>
    /// 喇叭裝置資訊
    /// </summary>
    public class SpeakerDevice
    {
        public string Name { get; set; } = "";
        public string DeviceId { get; set; } = "";
        public bool IsDefault { get; set; }
        public MMDevice? Device { get; set; }
    }
}