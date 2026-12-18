using System;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Windows;

namespace FoyerApp
{
    public partial class App : Application
    {
        /// <summary>
        /// 最早執行：在程式載入時註冊從 lib 子資料夾載入 DLL，讓發佈根目錄只保留 exe、主程式 DLL、appsettings。
        /// </summary>
        [ModuleInitializer]
        internal static void InitLibPath()
        {
            string baseDir = AppContext.BaseDirectory;
            // 發佈 exe 與 dotnet run 行為一致：工作目錄固定為 exe 所在目錄，避免亮度/設定檔等路徑或 API 因當前目錄不同而失效
            try
            {
                Environment.CurrentDirectory = baseDir;
            }
            catch { }

            string libPath = Path.Combine(baseDir, "lib");
            if (!Directory.Exists(libPath)) return;

            try
            {
                SetDllDirectory(libPath); // 將 lib 加入原生 DLL 搜尋路徑（OpenCvSharp、NAudio 等）
            }
            catch { }

            AssemblyLoadContext.Default.Resolving += (ctx, name) =>
            {
                try
                {
                    string path = Path.Combine(libPath, name.Name + ".dll");
                    if (File.Exists(path))
                        return AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
                    // 衛星組件 (例如 zh-Hant\FoyerApp.resources.dll)
                    string resourcePath = Path.Combine(libPath, name.CultureName ?? "", name.Name + ".dll");
                    if (File.Exists(resourcePath))
                        return AssemblyLoadContext.Default.LoadFromAssemblyPath(resourcePath);
                }
                catch { }
                return null;
            };
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetDllDirectory(string lpPath);

        public App()
        {
        }
    }
}
