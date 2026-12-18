using System;
using System.Collections.Generic;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;

namespace FoyerApp
{
    /// <summary>
    /// 螢幕亮度、對比、Gamma 調整：支援筆電（WMI）與 Kiosk/外接螢幕（DDC/CI + Gamma Ramp）。
    /// </summary>
    public static class MonitorDisplayHelper
    {
        #region Win32 - Monitor enumeration and DDC/CI

        [DllImport("user32.dll")]
        private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, EnumMonitorsDelegate lpfnEnum, IntPtr dwData);

        private delegate bool EnumMonitorsDelegate(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MONITORINFOEX
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szDevice;
        }

        [DllImport("dxva2.dll", SetLastError = true)]
        private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint pdwNumberOfPhysicalMonitors);

        [DllImport("dxva2.dll", SetLastError = true)]
        private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint dwPhysicalMonitorArraySize, [Out] PHYSICAL_MONITOR[] pPhysicalMonitorArray);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PHYSICAL_MONITOR
        {
            public IntPtr hPhysicalMonitor;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szPhysicalMonitorDescription;
        }

        [DllImport("dxva2.dll", SetLastError = true)]
        private static extern bool GetMonitorBrightness(IntPtr hMonitor, out uint pdwMinimumBrightness, out uint pdwCurrentBrightness, out uint pdwMaximumBrightness);

        [DllImport("dxva2.dll", SetLastError = true)]
        private static extern bool SetMonitorBrightness(IntPtr hMonitor, uint dwNewBrightness);

        [DllImport("dxva2.dll", SetLastError = true)]
        private static extern bool GetMonitorContrast(IntPtr hMonitor, out uint pdwMinimumContrast, out uint pdwCurrentContrast, out uint pdwMaximumContrast);

        [DllImport("dxva2.dll", SetLastError = true)]
        private static extern bool SetMonitorContrast(IntPtr hMonitor, uint dwNewContrast);

        [DllImport("dxva2.dll", SetLastError = true)]
        private static extern bool DestroyPhysicalMonitor(IntPtr hMonitor);

        #endregion

        #region Win32 - Gamma Ramp (GDI32)

        [DllImport("gdi32.dll")]
        private static extern bool SetDeviceGammaRamp(IntPtr hdc, ref GAMMA_RAMP lpRamp);

        [DllImport("gdi32.dll")]
        private static extern bool GetDeviceGammaRamp(IntPtr hdc, ref GAMMA_RAMP lpRamp);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
        private struct GAMMA_RAMP
        {
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
            public ushort[] Red;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
            public ushort[] Green;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
            public ushort[] Blue;
        }

        [DllImport("gdi32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr CreateDC(string lpszDriver, string? lpszDevice, string? lpszOutput, IntPtr lpInitData);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);

        #endregion

        public class MonitorInfo
        {
            public string Id { get; set; } = "";
            public string DisplayName { get; set; } = "";
            public IntPtr HMonitor { get; set; }
            public IntPtr PhysicalHandle { get; set; }  // for DDC/CI
            public string DeviceName { get; set; } = ""; // for Gamma CreateDC
            public bool SupportsBrightness { get; set; }
            public bool SupportsContrast { get; set; }
        }

        private sealed class EnumMonitorsState
        {
            public readonly List<MonitorInfo> List = new();
            public int Index;
        }

        // 發佈 exe 時須保持 delegate 參考，避免被 GC 回收導致 EnumDisplayMonitors callback 失效
        private static readonly EnumMonitorsDelegate MonitorEnumProcDelegate = MonitorEnumProc;

        /// <summary>
        /// 列舉所有螢幕，取得 DDC/CI handle 與裝置名稱（供 Gamma 用）。發生錯誤時回傳空清單，不拋出例外。
        /// </summary>
        public static List<MonitorInfo> EnumerateMonitors()
        {
            var state = new EnumMonitorsState();
            var gch = GCHandle.Alloc(state);
            try
            {
                EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, MonitorEnumProcDelegate, GCHandle.ToIntPtr(gch));
                return state.List;
            }
            catch
            {
                return new List<MonitorInfo>();
            }
            finally
            {
                gch.Free();
            }
        }

        private static bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData)
        {
            try
            {
                var state = (EnumMonitorsState?)GCHandle.FromIntPtr(dwData).Target;
                if (state == null) return true;
                int index = state.Index;

                var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                if (!GetMonitorInfo(hMonitor, ref mi))
                {
                    state.List.Add(new MonitorInfo
                    {
                        Id = $"monitor_{index}",
                        DisplayName = $"螢幕 {index + 1}",
                        HMonitor = hMonitor,
                        DeviceName = "",
                        SupportsBrightness = false,
                        SupportsContrast = false
                    });
                    state.Index++;
                    return true;
                }

                uint count = 0;
                GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out count);
                IntPtr physicalHandle = IntPtr.Zero;
                bool supportsBrightness = false;
                bool supportsContrast = false;

                if (count > 0)
                {
                    var phys = new PHYSICAL_MONITOR[count];
                    if (GetPhysicalMonitorsFromHMONITOR(hMonitor, count, phys))
                    {
                        physicalHandle = phys[0].hPhysicalMonitor;
                        try { supportsBrightness = GetMonitorBrightness(phys[0].hPhysicalMonitor, out _, out _, out _); } catch { }
                        try { supportsContrast = GetMonitorContrast(phys[0].hPhysicalMonitor, out _, out _, out _); } catch { }
                    }
                }

                var deviceName = (mi.szDevice ?? "").Trim();
                state.List.Add(new MonitorInfo
                {
                    Id = $"monitor_{index}",
                    DisplayName = string.IsNullOrEmpty(deviceName) ? $"螢幕 {index + 1}" : $"螢幕 {index + 1} ({deviceName})",
                    HMonitor = hMonitor,
                    PhysicalHandle = physicalHandle,
                    DeviceName = mi.szDevice ?? "",
                    SupportsBrightness = supportsBrightness,
                    SupportsContrast = supportsContrast
                });
                state.Index++;
            }
            catch
            {
                // 單一螢幕列舉失敗時不中斷，繼續列舉其他螢幕
            }
            return true;
        }

        /// <summary>
        /// 使用 DDC/CI 設定亮度 (0-100)。有實體 handle 就先嘗試 DDC/CI（部分螢幕 Set 成功但 Get 失敗），失敗再試 WMI（筆電內建）。
        /// </summary>
        public static bool SetBrightness(MonitorInfo? monitor, int percent)
        {
            uint v = (uint)Math.Clamp(percent, 0, 100);
            if (monitor != null && monitor.PhysicalHandle != IntPtr.Zero)
            {
                if (SetMonitorBrightness(monitor.PhysicalHandle, v))
                    return true;
            }
            return SetBrightnessWmi(v);
        }

        /// <summary>
        /// WMI 亮度（筆電內建螢幕常用）。全系統一組值。
        /// </summary>
        public static bool SetBrightnessWmi(uint percent)
        {
            try
            {
                var scope = new ManagementScope(@"\\.\root\wmi");
                using var brightnessMethods = new ManagementClass(scope, new ManagementPath("WmiMonitorBrightnessMethods"), null);
                var instances = brightnessMethods.GetInstances();
                foreach (ManagementObject inst in instances)
                {
                    inst.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, (byte)Math.Clamp(percent, 0u, 100u) });
                    return true;
                }
            }
            catch { }
            return false;
        }

        /// <summary>
        /// 取得亮度。有 handle 就先試 DDC/CI 讀取，再試 WMI（與 Set 邏輯一致，便於同步當下電腦亮度）。
        /// </summary>
        public static int? GetBrightness(MonitorInfo? monitor)
        {
            if (monitor != null && monitor.PhysicalHandle != IntPtr.Zero &&
                GetMonitorBrightness(monitor.PhysicalHandle, out _, out uint current, out _))
                return (int)current;

            try
            {
                var scope = new ManagementScope(@"\\.\root\wmi");
                using var cls = new ManagementClass(scope, new ManagementPath("WmiMonitorBrightness"), null);
                foreach (ManagementObject o in cls.GetInstances())
                {
                    return (int)(byte)o["CurrentBrightness"];
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// 使用 DDC/CI 設定對比 (0-100)。
        /// </summary>
        public static bool SetContrast(MonitorInfo? monitor, int percent)
        {
            if (monitor == null || monitor.PhysicalHandle == IntPtr.Zero || !monitor.SupportsContrast)
                return false;
            uint v = (uint)Math.Clamp(percent, 0, 100);
            return SetMonitorContrast(monitor.PhysicalHandle, v);
        }

        public static int? GetContrast(MonitorInfo? monitor)
        {
            if (monitor == null || monitor.PhysicalHandle == IntPtr.Zero || !monitor.SupportsContrast)
                return null;
            if (GetMonitorContrast(monitor.PhysicalHandle, out _, out uint current, out _))
                return (int)current;
            return null;
        }

        /// <summary>
        /// 設定 Gamma（全螢幕或指定螢幕）。gamma 通常 0.5~2.5，1.0 為線性。
        /// </summary>
        public static bool SetGamma(MonitorInfo? monitor, double gammaR, double gammaG, double gammaB)
        {
            IntPtr hdc;
            if (monitor != null && !string.IsNullOrEmpty(monitor.DeviceName))
            {
                hdc = CreateDC("DISPLAY", monitor.DeviceName, null!, IntPtr.Zero);
                if (hdc == IntPtr.Zero)
                    hdc = CreateDC(null!, null!, null!, IntPtr.Zero);
            }
            else
            {
                hdc = CreateDC(null!, null!, null!, IntPtr.Zero);
            }

            if (hdc == IntPtr.Zero) return false;
            try
            {
                var ramp = new GAMMA_RAMP
                {
                    Red = new ushort[256],
                    Green = new ushort[256],
                    Blue = new ushort[256]
                };
                for (int i = 0; i < 256; i++)
                {
                    double t = i / 255.0;
                    ramp.Red[i] = (ushort)Math.Clamp((int)(Math.Pow(t, 1.0 / gammaR) * 65535), 0, 65535);
                    ramp.Green[i] = (ushort)Math.Clamp((int)(Math.Pow(t, 1.0 / gammaG) * 65535), 0, 65535);
                    ramp.Blue[i] = (ushort)Math.Clamp((int)(Math.Pow(t, 1.0 / gammaB) * 65535), 0, 65535);
                }
                return SetDeviceGammaRamp(hdc, ref ramp);
            }
            finally
            {
                DeleteDC(hdc);
            }
        }

        /// <summary>
        /// 對所有列舉到的螢幕套用 Gamma（依裝置名稱逐個 CreateDC 套用）。
        /// </summary>
        public static void SetGammaAllMonitors(double gammaR, double gammaG, double gammaB)
        {
            var monitors = EnumerateMonitors();
            foreach (var m in monitors)
            {
                if (!string.IsNullOrEmpty(m.DeviceName))
                    SetGamma(m, gammaR, gammaG, gammaB);
            }
            if (monitors.Count == 0)
                SetGamma(null, gammaR, gammaG, gammaB);
        }
    }
}
