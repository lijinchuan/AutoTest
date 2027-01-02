using AutoTest.Biz.RemoteControl;
using CefSharp;
using CefSharp.DevTools.Page;
using CefSharp.WinForms;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AutoTest.UI.WebBrowser
{
    public static class CefRemoteCaptureBridge
    {
        private sealed class BrowserCaptureState
        {
            public readonly object SyncRoot = new object();
            public Bitmap Frame;
            public int LastCaptureTick;
            public int LastWakeTick;
            public int Capturing;
            public Rectangle ScreenRect;
            public int LastRectTick;
            public bool RectValid;
            public bool BrowserShown = true;
            public Form TrackedForm;
        }

        private static readonly object locker = new object();
        private static readonly Dictionary<ChromiumWebBrowser, BrowserCaptureState> browserStates = new Dictionary<ChromiumWebBrowser, BrowserCaptureState>();
        private static bool initialized = false;
        private const int CaptureRefreshIntervalMs = 33;
        private const int CaptureTimeoutMs = 800;
        private const int MaxFrameAgeMs = 500;
        //仅当超过该时长没有成功取到新帧时才尝试唤醒浏览器重绘，正常出帧期间不干预
        private const int FrameStallMs = 500;
        private const int WakeMinIntervalMs = 1000;
        //无显示会话(远程桌面断开/锁屏)或窗口最小化时保持原有唤醒频率，保证CEF持续出帧；此时本地看不到，不会闪烁
        private const int InactiveWakeIntervalMs = 150;
        private const int RectRefreshIntervalMs = 1000;
        private const int OverlayJpegQuality = 70;

        public static void Register(ChromiumWebBrowser browser)
        {
            if (browser == null)
                return;

            EnsureInitialized();

            lock (locker)
            {
                if (browserStates.ContainsKey(browser))
                    return;

                browserStates[browser] = new BrowserCaptureState();
            }

            browser.Disposed += Browser_Disposed;
            browser.LocationChanged += Browser_GeometryChanged;
            browser.SizeChanged += Browser_GeometryChanged;
            browser.VisibleChanged += Browser_GeometryChanged;
            browser.ParentChanged += Browser_ParentChanged;
            browser.HandleCreated += Browser_GeometryChanged;
        }

        private static void Browser_ParentChanged(object sender, EventArgs e)
        {
            var browser = sender as ChromiumWebBrowser;
            if (browser == null)
                return;

            BrowserCaptureState state;
            lock (locker)
            {
                if (!browserStates.TryGetValue(browser, out state))
                    return;
            }

            lock (state.SyncRoot)
            {
                state.RectValid = false;
            }

            //主窗口移动/缩放时子控件不会触发LocationChanged，需要跟踪顶层窗体
            Form form = null;
            try
            {
                form = browser.FindForm();
            }
            catch
            {
            }

            Form oldForm;
            lock (state.SyncRoot)
            {
                if (ReferenceEquals(state.TrackedForm, form))
                    return;
                oldForm = state.TrackedForm;
                state.TrackedForm = form;
            }

            if (oldForm != null)
            {
                oldForm.LocationChanged -= Browser_GeometryChanged;
                oldForm.SizeChanged -= Browser_GeometryChanged;
            }
            if (form != null)
            {
                form.LocationChanged += Browser_GeometryChanged;
                form.SizeChanged += Browser_GeometryChanged;
            }
        }

        private static void Browser_GeometryChanged(object sender, EventArgs e)
        {
            var browser = sender as ChromiumWebBrowser;
            if (browser == null)
                return;

            BrowserCaptureState state;
            lock (locker)
            {
                if (!browserStates.TryGetValue(browser, out state))
                    return;
            }

            lock (state.SyncRoot)
            {
                state.RectValid = false;
            }
        }

        private static void Browser_Disposed(object sender, EventArgs e)
        {
            if (!(sender is ChromiumWebBrowser browser))
                return;

            browser.Disposed -= Browser_Disposed;
            browser.LocationChanged -= Browser_GeometryChanged;
            browser.SizeChanged -= Browser_GeometryChanged;
            browser.VisibleChanged -= Browser_GeometryChanged;
            browser.ParentChanged -= Browser_ParentChanged;
            browser.HandleCreated -= Browser_GeometryChanged;

            BrowserCaptureState state = null;
            lock (locker)
            {
                if (browserStates.TryGetValue(browser, out state))
                {
                    browserStates.Remove(browser);
                }
            }

            if (state != null)
            {
                Form form;
                lock (state.SyncRoot)
                {
                    form = state.TrackedForm;
                    state.TrackedForm = null;
                }
                if (form != null)
                {
                    form.LocationChanged -= Browser_GeometryChanged;
                    form.SizeChanged -= Browser_GeometryChanged;
                }
            }

            DisposeState(state);
        }

        /// <summary>
        /// 释放所有浏览器缓存的截图帧，应用退出时调用
        /// </summary>
        public static void Clear()
        {
            List<BrowserCaptureState> states;
            lock (locker)
            {
                states = browserStates.Values.ToList();
                browserStates.Clear();
            }

            foreach (var state in states)
            {
                DisposeState(state);
            }
        }

        private static void EnsureInitialized()
        {
            if (initialized)
                return;

            lock (locker)
            {
                if (initialized)
                    return;

                ScreenCaptureService.Instance.CefOverlayPainter = PaintOverlay;
                initialized = true;
            }
        }

        private static void PaintOverlay(Graphics g, Rectangle captureRegion)
        {
            if (captureRegion.Width <= 0 || captureRegion.Height <= 0)
                return;

            List<KeyValuePair<ChromiumWebBrowser, BrowserCaptureState>> snapshot;
            lock (locker)
            {
                snapshot = browserStates.Where(p => p.Key != null && !p.Key.IsDisposed).ToList();
            }

            if (snapshot.Count == 0)
                return;

            g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceOver;

            foreach (var item in snapshot)
            {
                DrawSingleBrowser(item.Key, item.Value, captureRegion, g);
            }
        }

        private static void DrawSingleBrowser(ChromiumWebBrowser browser, BrowserCaptureState state, Rectangle captureRegion, Graphics g)
        {
            Rectangle browserRect;
            if (!TryGetBrowserRect(browser, state, out browserRect))
                return;

            if (browserRect.Width <= 0 || browserRect.Height <= 0)
                return;

            var hit = Rectangle.Intersect(browserRect, captureRegion);
            if (hit.Width <= 0 || hit.Height <= 0)
                return;

            TryRefreshFrameAsync(browser, state);

            lock (state.SyncRoot)
            {
                if (state.Frame == null)
                    return;

                var age = unchecked(Environment.TickCount - state.LastCaptureTick);
                if (age > MaxFrameAgeMs)
                {
                    state.Frame.Dispose();
                    state.Frame = null;
                    return;
                }

                var srcRect = new Rectangle(hit.X - browserRect.X, hit.Y - browserRect.Y, hit.Width, hit.Height);
                srcRect = Rectangle.Intersect(srcRect, new Rectangle(0, 0, state.Frame.Width, state.Frame.Height));
                if (srcRect.Width <= 0 || srcRect.Height <= 0)
                    return;

                var destRect = new Rectangle(hit.X - captureRegion.X, hit.Y - captureRegion.Y, srcRect.Width, srcRect.Height);
                g.DrawImage(state.Frame, destRect, srcRect, GraphicsUnit.Pixel);
            }
        }

        /// <summary>
        /// 获取浏览器屏幕位置，优先使用缓存（由布局事件失效），避免每帧同步Invoke到UI线程
        /// </summary>
        private static bool TryGetBrowserRect(ChromiumWebBrowser browser, BrowserCaptureState state, out Rectangle rect)
        {
            var now = Environment.TickCount;
            lock (state.SyncRoot)
            {
                if (state.RectValid && unchecked(now - state.LastRectTick) < RectRefreshIntervalMs)
                {
                    rect = state.ScreenRect;
                    return true;
                }
            }

            Rectangle current = Rectangle.Empty;
            var shown = true;
            if (!TryInvoke(browser, () =>
            {
                var form = browser.FindForm();
                shown = browser.Visible
                    && (form == null || (form.Visible && form.WindowState != FormWindowState.Minimized));

                if (!browser.IsHandleCreated || browser.Width <= 0 || browser.Height <= 0 || !browser.Visible || !browser.IsBrowserInitialized)
                    return false;

                current = browser.RectangleToScreen(new Rectangle(0, 0, browser.Width, browser.Height));
                return true;
            }))
            {
                rect = Rectangle.Empty;
                return false;
            }

            lock (state.SyncRoot)
            {
                state.ScreenRect = current;
                state.LastRectTick = now;
                state.RectValid = true;
                state.BrowserShown = shown;
            }

            rect = current;
            return true;
        }

        private static void TryRefreshFrameAsync(ChromiumWebBrowser browser, BrowserCaptureState state)
        {
            var now = Environment.TickCount;
            lock (state.SyncRoot)
            {
                if (state.Frame != null && unchecked(now - state.LastCaptureTick) < CaptureRefreshIntervalMs)
                    return;
            }

            if (Interlocked.CompareExchange(ref state.Capturing, 1, 0) != 0)
                return;

            Task.Run(async () =>
            {
                Bitmap newFrame = null;
                try
                {
                    if (browser.IsDisposed)
                        return;

                    var needWake = false;
                    var displayActive = ScreenCaptureService.IsSessionDisplayActive();
                    lock (state.SyncRoot)
                    {
                        var currentTick = Environment.TickCount;
                        //正常出帧时频繁调用Invalidate/WasHidden会强制CEF整窗重绘，界面会不停闪烁；
                        //只有长时间没有成功取到新帧、无显示会话(远程桌面断开/锁屏)或窗口最小化时才唤醒重绘
                        var frameStalled = state.LastCaptureTick == 0
                            || ElapsedAtLeast(currentTick, state.LastCaptureTick, FrameStallMs);
                        if (frameStalled)
                        {
                            needWake = ElapsedAtLeast(currentTick, state.LastWakeTick, WakeMinIntervalMs);
                        }
                        else if (!displayActive || !state.BrowserShown)
                        {
                            needWake = ElapsedAtLeast(currentTick, state.LastWakeTick, InactiveWakeIntervalMs);
                        }
                    }

                    if (needWake)
                    {
                        if (TryInvoke(browser, () =>
                        {
                            if (browser.IsDisposed || !browser.IsBrowserInitialized)
                                return false;

                            var host = browser.GetBrowserHost();
                            if (host == null)
                                return false;

                            //远程桌面断开等场景下CEF可能被标记为隐藏而停止出帧，强制恢复可见并重绘
                            host.WasHidden(false);
                            host.Invalidate(PaintElementType.View);
                            return true;
                        }))
                        {
                            lock (state.SyncRoot)
                            {
                                state.LastWakeTick = Environment.TickCount;
                            }
                        }
                    }

                    //用JPEG代替默认PNG，CEF编码和托管端解码都快很多
                    var captureTask = browser.CaptureScreenshotAsync(CaptureScreenshotFormat.Jpeg, OverlayJpegQuality);
                    var completed = await Task.WhenAny(captureTask, Task.Delay(CaptureTimeoutMs)).ConfigureAwait(false);
                    if (completed != captureTask)
                        return;

                    var bytes = captureTask.Result;
                    if (bytes == null || bytes.Length == 0)
                        return;

                    using (var ms = new MemoryStream(bytes))
                    using (var bmp = new Bitmap(ms))
                    {
                        newFrame = new Bitmap(bmp);
                    }

                    Bitmap oldFrame = null;
                    lock (state.SyncRoot)
                    {
                        oldFrame = state.Frame;
                        state.Frame = newFrame;
                        state.LastCaptureTick = Environment.TickCount;
                    }

                    newFrame = null;
                    if (oldFrame != null)
                        oldFrame.Dispose();
                }
                catch
                {
                }
                finally
                {
                    if (newFrame != null)
                        newFrame.Dispose();

                    Interlocked.Exchange(ref state.Capturing, 0);
                }
            });
        }

        private static bool ElapsedAtLeast(int now, int since, int interval)
        {
            return unchecked((uint)(now - since)) >= (uint)interval;
        }

        private static void DisposeState(BrowserCaptureState state)
        {
            if (state == null)
                return;

            lock (state.SyncRoot)
            {
                if (state.Frame != null)
                {
                    state.Frame.Dispose();
                    state.Frame = null;
                }
            }
        }

        private static bool TryInvoke(Control control, Func<bool> action)
        {
            try
            {
                if (control.IsDisposed)
                    return false;

                if (control.InvokeRequired)
                {
                    return (bool)control.Invoke(action);
                }

                return action();
            }
            catch
            {
                return false;
            }
        }
    }
}
