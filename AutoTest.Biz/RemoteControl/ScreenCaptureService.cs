using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace AutoTest.Biz.RemoteControl
{
    /// <summary>
    /// 当前进程主窗口截图服务（单例）
    /// </summary>
    public sealed class ScreenCaptureService
    {
        private static readonly ScreenCaptureService _instance = new ScreenCaptureService();
        public static ScreenCaptureService Instance => _instance;

        private Rectangle? _windowRelativeRegion;
        private readonly object _captureLock = new object();
        private Bitmap _fullBuffer;
        private Bitmap _cropBuffer;

        private ScreenCaptureService() { }

        public sealed class CaptureFrameMetrics
        {
            public long CaptureMs { get; set; }
            public long OverlayMs { get; set; }
            public long EncodeMs { get; set; }
            public long TotalMs { get; set; }
            public int Width { get; set; }
            public int Height { get; set; }
            public int ByteSize { get; set; }
            public DateTime CapturedAtUtc { get; set; }
        }

        public sealed class CaptureFrameResult
        {
            public byte[] Bytes { get; set; }
            public CaptureFrameMetrics Metrics { get; set; }
        }

        /// <summary>
        /// 当前捕获区域（屏幕坐标）
        /// </summary>
        public Rectangle CaptureRegion { get; private set; } = Rectangle.Empty;

        /// <summary>
        /// 当前配置的截图区域（相对主窗口坐标），未配置时为空
        /// </summary>
        public Rectangle ConfiguredRegion
        {
            get
            {
                lock (_captureLock)
                {
                    return _windowRelativeRegion ?? Rectangle.Empty;
                }
            }
        }

        /// <summary>
        /// 当前捕获使用的主窗口句柄
        /// </summary>
        public IntPtr CurrentWindowHandle { get; private set; } = IntPtr.Zero;

        /// <summary>
        /// JPEG压缩质量 1-100
        /// </summary>
        public long JpegQuality { get; set; } = 70;

        /// <summary>
        /// CEF截图覆盖层绘制器（参数为画布和屏幕坐标捕获区域）
        /// </summary>
        public Action<Graphics, Rectangle> CefOverlayPainter { get; set; }

        /// <summary>
        /// 切换到后一个Tab命令（由UI层注入）
        /// </summary>
        public Func<bool> SwitchToNextTabCommand { get; set; }

        /// <summary>
        /// 设定截图区域（相对主窗口坐标）
        /// </summary>
        public void SetRegion(int x, int y, int width, int height)
        {
            if (width <= 0 || height <= 0)
                throw new ArgumentException("宽度和高度必须大于0");
            lock (_captureLock)
            {
                _windowRelativeRegion = new Rectangle(x, y, width, height);
            }
        }

        /// <summary>
        /// 截取主窗口并返回JPEG字节
        /// </summary>
        public byte[] CaptureJpegBytes()
        {
            return CaptureJpegFrame().Bytes;
        }

        /// <summary>
        /// 截取主窗口并返回JPEG，quality不为空时本帧使用指定压缩质量(不改变全局JpegQuality)
        /// </summary>
        public CaptureFrameResult CaptureJpegFrame(long? quality)
        {
            lock (_captureLock)
            {
                if (!quality.HasValue)
                {
                    return CaptureJpegFrameCore();
                }

                var oldQuality = JpegQuality;
                JpegQuality = Math.Max(1, Math.Min(100, quality.Value));
                try
                {
                    return CaptureJpegFrameCore();
                }
                finally
                {
                    JpegQuality = oldQuality;
                }
            }
        }

        public bool SwitchToNextTab()
        {
            var cmd = SwitchToNextTabCommand;
            if (cmd == null)
            {
                return false;
            }

            try
            {
                return cmd();
            }
            catch
            {
                return false;
            }
        }

        public CaptureFrameResult CaptureJpegFrame()
        {
            lock (_captureLock)
            {
                return CaptureJpegFrameCore();
            }
        }

        private CaptureFrameResult CaptureJpegFrameCore()
        {
            var totalSw = Stopwatch.StartNew();
            var captureSw = Stopwatch.StartNew();
            var hwnd = CurrentWindowHandle;
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
            {
                using (var currentProcess = Process.GetCurrentProcess())
                {
                    hwnd = currentProcess.MainWindowHandle;
                }
                if (hwnd == IntPtr.Zero)
                    throw new InvalidOperationException("未找到主窗口句柄");
                CurrentWindowHandle = hwnd;
            }

            RECT windowRect;
            if (!GetWindowRect(hwnd, out windowRect))
                throw new InvalidOperationException("获取主窗口坐标失败");

            var fullRect = new Rectangle(windowRect.Left, windowRect.Top, Math.Max(1, windowRect.Right - windowRect.Left), Math.Max(1, windowRect.Bottom - windowRect.Top));
            var localRect = _windowRelativeRegion ?? new Rectangle(0, 0, fullRect.Width, fullRect.Height);
            var localClipped = Rectangle.Intersect(new Rectangle(0, 0, fullRect.Width, fullRect.Height), localRect);
            if (localClipped.Width <= 0 || localClipped.Height <= 0)
                throw new InvalidOperationException("截图区域超出主窗口范围");

            CaptureRegion = new Rectangle(fullRect.Left + localClipped.X, fullRect.Top + localClipped.Y, localClipped.Width, localClipped.Height);

            //复用缓冲区，避免每帧分配整窗大小位图导致LOH频繁GC
            var fullBmp = EnsureBuffer(ref _fullBuffer, fullRect.Width, fullRect.Height, PixelFormat.Format32bppArgb);
            //清空缓冲区，避免PrintWindow未写入时把上一帧残留内容误判为抓取成功
            using (var g = Graphics.FromImage(fullBmp))
            {
                g.Clear(Color.Black);
            }

            if (!TryCaptureWindow(hwnd, fullBmp, IsSessionDisplayActive()))
                throw new InvalidOperationException("抓取主窗口失败");

            var cropBmp = EnsureBuffer(ref _cropBuffer, localClipped.Width, localClipped.Height, PixelFormat.Format32bppArgb);
            CopyRegion(fullBmp, localClipped, cropBmp);
            captureSw.Stop();

            var overlaySw = Stopwatch.StartNew();
            ComposeCefOverlay(cropBmp, CaptureRegion);
            overlaySw.Stop();

            var encodeSw = Stopwatch.StartNew();
            //EncoderParameters/EncoderParameter 包装了非托管 GDI+ 句柄，每次截图都必须释放，否则会持续累积
            using (var encoderParams = new EncoderParameters(1))
            using (var ms = new MemoryStream())
            {
                encoderParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, JpegQuality);
                cropBmp.Save(ms, JpegEncoder, encoderParams);
                encodeSw.Stop();
                totalSw.Stop();

                var bytes = ms.ToArray();
                var metrics = new CaptureFrameMetrics
                {
                    CaptureMs = captureSw.ElapsedMilliseconds,
                    OverlayMs = overlaySw.ElapsedMilliseconds,
                    EncodeMs = encodeSw.ElapsedMilliseconds,
                    TotalMs = totalSw.ElapsedMilliseconds,
                    Width = cropBmp.Width,
                    Height = cropBmp.Height,
                    ByteSize = bytes.Length,
                    CapturedAtUtc = DateTime.UtcNow
                };

                return new CaptureFrameResult
                {
                    Bytes = bytes,
                    Metrics = metrics
                };
            }
        }

        private static Bitmap EnsureBuffer(ref Bitmap buffer, int width, int height, PixelFormat format)
        {
            if (buffer != null && buffer.Width == width && buffer.Height == height)
                return buffer;

            buffer?.Dispose();
            buffer = new Bitmap(width, height, format);
            return buffer;
        }

        private static void CopyRegion(Bitmap source, Rectangle srcRect, Bitmap target)
        {
            //逐行复制像素，避免Clone每帧分配大对象，也不依赖HDC之间的BitBlt
            var srcData = source.LockBits(srcRect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var dstRect = new Rectangle(0, 0, srcRect.Width, srcRect.Height);
                var dstData = target.LockBits(dstRect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try
                {
                    var rowBytes = srcRect.Width * 4;
                    var rowBuffer = new byte[rowBytes];
                    for (int y = 0; y < srcRect.Height; y++)
                    {
                        Marshal.Copy(IntPtr.Add(srcData.Scan0, y * srcData.Stride), rowBuffer, 0, rowBytes);
                        Marshal.Copy(rowBuffer, 0, IntPtr.Add(dstData.Scan0, y * dstData.Stride), rowBytes);
                    }
                }
                finally
                {
                    target.UnlockBits(dstData);
                }
            }
            finally
            {
                source.UnlockBits(srcData);
            }
        }

        private void ComposeCefOverlay(Bitmap target, Rectangle captureRegion)
        {
            var painter = CefOverlayPainter;
            if (painter == null)
                return;

            try
            {
                using (var g = Graphics.FromImage(target))
                {
                    painter(g, captureRegion);
                }
            }
            catch
            {
            }
        }

        private static readonly ImageCodecInfo JpegEncoder = GetJpegEncoder();

        private static ImageCodecInfo GetJpegEncoder()
        {
            foreach (var codec in ImageCodecInfo.GetImageEncoders())
            {
                if (codec.MimeType == "image/jpeg")
                    return codec;
            }
            throw new InvalidOperationException("未找到JPEG编码器");
        }

        private const uint PW_RENDERFULLCONTENT = 0x00000002;
        private const int SRCCOPY = 0x00CC0020;

        private static bool TryCaptureWindow(IntPtr hwnd, Bitmap target, bool sessionDisplayActive)
        {
            if (!sessionDisplayActive)
            {
                //远程桌面断开或无显示会话时，DWM合成表面不可用，PW_RENDERFULLCONTENT和屏幕拷贝会变慢或拿到黑图，
                //直接让窗口自己通过WM_PRINT绘制，不依赖显示输出
                if (TryPrintWindow(hwnd, target, 0) && !IsNearlyBlack(target))
                    return true;

                if (TryPrintWindow(hwnd, target, PW_RENDERFULLCONTENT) && !IsNearlyBlack(target))
                    return true;

                return TryBitBltWindow(hwnd, target);
            }

            if (TryPrintWindow(hwnd, target, PW_RENDERFULLCONTENT) && !IsNearlyBlack(target))
                return true;

            if (TryPrintWindow(hwnd, target, 0) && !IsNearlyBlack(target))
                return true;

            if (TryCopyFromScreen(hwnd, target) && !IsNearlyBlack(target))
                return true;

            return TryBitBltWindow(hwnd, target);
        }

        private static readonly int CurrentSessionId = GetCurrentSessionId();
        private static int _sessionCheckTick;
        private static bool _sessionDisplayActive = true;

        /// <summary>
        /// 当前会话是否有可用显示输出（远程桌面断开、锁屏等情况下为false）
        /// </summary>
        private static bool IsSessionDisplayActive()
        {
            var now = Environment.TickCount;
            if (unchecked((uint)(now - _sessionCheckTick)) < 500)
                return _sessionDisplayActive;

            var active = QuerySessionDisplayActive();
            _sessionDisplayActive = active;
            _sessionCheckTick = now;
            return active;
        }

        private static bool QuerySessionDisplayActive()
        {
            try
            {
                if (GetForegroundWindow() == IntPtr.Zero)
                    return false;

                IntPtr buffer;
                int bytes;
                if (WTSQuerySessionInformation(IntPtr.Zero, CurrentSessionId, WTS_CONNECT_STATE, out buffer, out bytes)
                    && buffer != IntPtr.Zero)
                {
                    try
                    {
                        if (bytes >= 4)
                        {
                            var state = Marshal.ReadInt32(buffer);
                            //WTSActive=0, WTSConnected=1, WTSShadow=3
                            return state == 0 || state == 1 || state == 3;
                        }
                    }
                    finally
                    {
                        WTSFreeMemory(buffer);
                    }
                }

                return true;
            }
            catch
            {
                return true;
            }
        }

        private static int GetCurrentSessionId()
        {
            try
            {
                using (var p = Process.GetCurrentProcess())
                {
                    return p.SessionId;
                }
            }
            catch
            {
                return -1;
            }
        }

        private static bool TryPrintWindow(IntPtr hwnd, Bitmap target, uint flags)
        {
            using (var g = Graphics.FromImage(target))
            {
                var hdc = g.GetHdc();
                try
                {
                    return PrintWindow(hwnd, hdc, flags);
                }
                finally
                {
                    g.ReleaseHdc(hdc);
                }
            }
        }

        private static bool TryCopyFromScreen(IntPtr hwnd, Bitmap target)
        {
            try
            {
                RECT rect;
                if (!GetWindowRect(hwnd, out rect))
                    return false;

                using (var g = Graphics.FromImage(target))
                {
                    g.CopyFromScreen(rect.Left, rect.Top, 0, 0, new Size(target.Width, target.Height), CopyPixelOperation.SourceCopy);
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool TryBitBltWindow(IntPtr hwnd, Bitmap target)
        {
            var src = GetWindowDC(hwnd);
            if (src == IntPtr.Zero)
                return false;

            using (var g = Graphics.FromImage(target))
            {
                var dst = g.GetHdc();
                try
                {
                    return BitBlt(dst, 0, 0, target.Width, target.Height, src, 0, 0, SRCCOPY);
                }
                finally
                {
                    g.ReleaseHdc(dst);
                    ReleaseDC(hwnd, src);
                }
            }
        }

        private static bool IsNearlyBlack(Bitmap bmp)
        {
            if (bmp.Width <= 0 || bmp.Height <= 0)
                return true;

            int sampleX = Math.Max(1, bmp.Width / 8);
            int sampleY = Math.Max(1, bmp.Height / 8);
            int total = 0;
            int black = 0;

            //用LockBits代替GetPixel，避免逐像素跨托管边界调用
            var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < bmp.Height; y += sampleY)
                {
                    var rowPtr = IntPtr.Add(data.Scan0, y * data.Stride);
                    for (int x = 0; x < bmp.Width; x += sampleX)
                    {
                        total++;
                        var px = Marshal.ReadInt32(rowPtr, x * 4);
                        var b = px & 0xFF;
                        var g = (px >> 8) & 0xFF;
                        var r = (px >> 16) & 0xFF;
                        if (r < 12 && g < 12 && b < 12)
                            black++;
                    }
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }

            return total > 0 && (black * 100 / total) >= 95;
        }

        private static void ComposeOwnedPopupOverlays(IntPtr rootHwnd, Bitmap baseBmp, Rectangle rootRect)
        {
            try
            {
                uint rootProcessId;
                GetWindowThreadProcessId(rootHwnd, out rootProcessId);

                using (var g = Graphics.FromImage(baseBmp))
                {
                    EnumWindows((candidate, lParam) =>
                    {
                        if (candidate == IntPtr.Zero || candidate == rootHwnd)
                            return true;
                        if (!IsWindowVisible(candidate))
                            return true;
                        if (!IsPopupCandidate(candidate, rootHwnd, rootProcessId))
                            return true;

                        RECT popupRectRaw;
                        if (!GetWindowRect(candidate, out popupRectRaw))
                            return true;

                        var popupRect = Rectangle.FromLTRB(popupRectRaw.Left, popupRectRaw.Top, popupRectRaw.Right, popupRectRaw.Bottom);
                        if (popupRect.Width <= 0 || popupRect.Height <= 0)
                            return true;

                        var overlap = Rectangle.Intersect(rootRect, popupRect);
                        if (overlap.Width <= 0 || overlap.Height <= 0)
                            return true;

                        var dstRect = new Rectangle(overlap.Left - rootRect.Left, overlap.Top - rootRect.Top, overlap.Width, overlap.Height);
                        var srcRect = new Rectangle(overlap.Left - popupRect.Left, overlap.Top - popupRect.Top, overlap.Width, overlap.Height);

                        using (var popupBmp = new Bitmap(popupRect.Width, popupRect.Height, PixelFormat.Format32bppArgb))
                        {
                            if (TryCaptureWindow(candidate, popupBmp, IsSessionDisplayActive()))
                            {
                                g.DrawImage(popupBmp, dstRect, srcRect, GraphicsUnit.Pixel);
                            }
                            else
                            {
                                g.CopyFromScreen(overlap.Left, overlap.Top, dstRect.Left, dstRect.Top, overlap.Size, CopyPixelOperation.SourceCopy);
                            }
                        }

                        return true;
                    }, IntPtr.Zero);
                }
            }
            catch
            {
            }
        }

        private static bool IsPopupCandidate(IntPtr candidate, IntPtr rootHwnd, uint rootProcessId)
        {
            uint candidateProcessId;
            GetWindowThreadProcessId(candidate, out candidateProcessId);
            if (candidateProcessId != rootProcessId)
                return false;

            if (IsOwnedBy(candidate, rootHwnd))
                return true;

            if (IsMenuWindow(candidate))
                return true;

            return HasPopupStyle(candidate);
        }

        private static bool HasPopupStyle(IntPtr hwnd)
        {
            var style = GetWindowStyle(hwnd);
            return (style & WS_POPUP) != 0 && (style & WS_CHILD) == 0;
        }

        private static long GetWindowStyle(IntPtr hwnd)
        {
            if (IntPtr.Size == 8)
                return GetWindowLongPtr64(hwnd, GWL_STYLE).ToInt64();

            return GetWindowLong32(hwnd, GWL_STYLE);
        }

        private static bool IsMenuWindow(IntPtr hwnd)
        {
            var sb = new System.Text.StringBuilder(64);
            var len = GetClassName(hwnd, sb, sb.Capacity);
            if (len <= 0)
                return false;

            return string.Equals(sb.ToString(), "#32768", StringComparison.Ordinal);
        }

        private static bool IsOwnedBy(IntPtr hwnd, IntPtr rootHwnd)
        {
            var owner = GetWindow(hwnd, GW_OWNER);
            while (owner != IntPtr.Zero)
            {
                if (owner == rootHwnd)
                    return true;
                owner = GetWindow(owner, GW_OWNER);
            }

            return false;
        }

        private const uint GW_OWNER = 4;
        private const int GWL_STYLE = -16;
        private const int WTS_CONNECT_STATE = 8;
        private const long WS_CHILD = 0x40000000L;
        private const long WS_POPUP = unchecked((int)0x80000000);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("wtsapi32.dll", SetLastError = true)]
        private static extern bool WTSQuerySessionInformation(IntPtr hServer, int sessionId, int wtsInfoClass, out IntPtr ppBuffer, out int pBytes);

        [DllImport("wtsapi32.dll")]
        private static extern void WTSFreeMemory(IntPtr pMemory);

        [DllImport("user32.dll")]
        private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindowDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
        private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern bool BitBlt(IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight, IntPtr hdcSrc, int nXSrc, int nYSrc, int dwRop);

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }
    }
}
