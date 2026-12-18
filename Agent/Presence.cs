using System;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.FaceAnalysis;

namespace FoyerApp
{
    /// <summary>
    /// Visitor presence from the camera frames Foyer already captures (Docs/agent-design.md §6.1 events, §10 privacy):
    /// Windows' built-in face detector, run on the machine. Frames are never stored or sent; only present / absent leaves.
    /// </summary>
    public sealed class Presence
    {
        private const int SampleWidth = 320;
        private FaceDetector? _detector;
        private int _busy;
        private DateTime _lastSample = DateTime.MinValue;
        private DateTime _lastSeen = DateTime.MinValue;

        // Rooms, lenses and mounting heights differ: keep these in config.
        private readonly int _sampleMs, _absentMs;
        private readonly double _minFaceRatio;

        public bool Present { get; private set; }
        public DateTime LastFrame { get; private set; } = DateTime.MinValue;

        /// <summary>(present, faces) on every change; raised on a worker thread.</summary>
        public event Action<bool, int>? Changed;

        public Presence(JsonElement c)
        {
            int I(string k, int d) => c.TryGetProperty(k, out var v) && v.TryGetInt32(out var i) ? i : d;
            _sampleMs = I("SampleMs", 500);
            _absentMs = I("AbsentSeconds", 5) * 1000;
            // A face narrower than this share of the frame is someone passing far away, not a visitor at the kiosk.
            _minFaceRatio = c.TryGetProperty("MinFaceRatio", out var r) && r.TryGetDouble(out var d) ? d : 0.08;
        }

        /// <summary>Feed every camera frame; most are skipped. Frame must be frozen.</summary>
        public void OnFrame(BitmapSource frame)
        {
            LastFrame = DateTime.Now;
            if ((DateTime.Now - _lastSample).TotalMilliseconds < _sampleMs) return;
            if (Interlocked.Exchange(ref _busy, 1) == 1) return;
            _lastSample = DateTime.Now;
            _ = Task.Run(async () =>
            {
                try { Update(await CountFacesAsync(frame)); }
                catch (Exception ex) { Console.WriteLine($"   ⚠️ 人員偵測失敗：{ex.Message}"); }
                finally { Volatile.Write(ref _busy, 0); }
            });
        }

        private void Update(int faces)
        {
            if (faces > 0) _lastSeen = DateTime.Now;
            bool present = faces > 0 || (Present && (DateTime.Now - _lastSeen).TotalMilliseconds < _absentMs);
            if (present == Present) return;
            Present = present;
            Changed?.Invoke(present, faces);
        }

        private async Task<int> CountFacesAsync(BitmapSource frame)
        {
            _detector ??= await FaceDetector.CreateAsync();
            double scale = (double)SampleWidth / frame.PixelWidth;
            BitmapSource small = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
            var gray = new FormatConvertedBitmap(small, PixelFormats.Gray8, null, 0);
            int w = gray.PixelWidth, h = gray.PixelHeight;
            var pixels = new byte[w * h];
            gray.CopyPixels(pixels, w, 0);

            using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(pixels.AsBuffer(), BitmapPixelFormat.Gray8, w, h);
            var faces = await _detector.DetectFacesAsync(bitmap);
            return faces.Count(f => f.FaceBox.Width >= _minFaceRatio * w);
        }
    }
}
