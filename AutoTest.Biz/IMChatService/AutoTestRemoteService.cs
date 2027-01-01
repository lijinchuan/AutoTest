using AutoTest.Biz.RemoteControl;
using LJC.FrameWork.SOA;
using LJC.FrameWorkV3.LogManager;
using Ljc.Com.IMChat.Contract;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;

namespace AutoTest.Biz.IMChatService
{
    /// <summary>
    /// AutoTest 屏幕远程操控订阅服务(IMChat 服务提供者)。
    /// 实现 IMChat 的订阅契约(ISubscribeContract)与服务页面契约(IServicePageContract)：
    /// IMChat 用户添加服务号为好友(订阅)后，可在 APP 聊天窗口打开“远程控制”页面，
    /// 通过总线调用查看 AutoTest 主窗口截图、模拟鼠标操作、切换Tab、调用接口。
    /// </summary>
    public class AutoTestRemoteService : SOABusService, IServicePageContract, ISubscribeContract
    {
        /// <summary>
        /// 服务提供者服务号(IMChat 系统服务号必须小于等于 100000)
        /// </summary>
        public const int RemoteServiceNo = 2027;

        /// <summary>
        /// 服务显示名称(也用于好友列表中的服务名)
        /// </summary>
        public const string ServiceTitle = "AutoTest远程控制";

        private const string MenuKey_Remote = "remote";

        private const string PageResourceName = "AutoTest.Biz.RemoteControl.RemoteControlPage.html";

        private static readonly Lazy<string> PageHtml = new Lazy<string>(LoadPageHtml);

        public AutoTestRemoteService(string esbServer, int esbPort)
            : base(esbServer, esbPort, RemoteServiceNo, serviceName: ServiceTitle, endPointName: "AutoTestRemoteService")
        {
        }

        private static string LoadPageHtml()
        {
            var assembly = typeof(AutoTestRemoteService).Assembly;
            using (var stream = assembly.GetManifestResourceStream(PageResourceName))
            {
                if (stream == null)
                {
                    throw new Exception("未找到远程控制页面资源:" + PageResourceName);
                }
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    return reader.ReadToEnd();
                }
            }
        }

        #region IServicePageContract

        public GetServiceManifestResponse GetServiceManifest(GetServiceManifestRequest request)
        {
            var resp = new GetServiceManifestResponse();
            var uid = request == null ? 0 : request.Uid;
            var err = CheckUser(uid);
            if (err != null)
            {
                resp.ErrMsg = err;
                return resp;
            }

            resp.Success = true;
            resp.Version = 1;
            resp.Title = ServiceTitle;
            resp.DefaultKey = MenuKey_Remote;
            resp.Menus = new[]
            {
                new ServiceMenuInfo { Key = MenuKey_Remote, Title = "远程控制" }
            };
            resp.DefaultPage = BuildPage();
            return resp;
        }

        public GetServicePageResponse GetServicePage(GetServicePageRequest request)
        {
            var resp = new GetServicePageResponse();
            var uid = request == null ? 0 : request.Uid;
            var err = CheckUser(uid);
            if (err != null)
            {
                resp.ErrMsg = err;
                return resp;
            }

            var key = request == null ? string.Empty : request.MenuKey;
            if (!string.IsNullOrWhiteSpace(key) && !string.Equals(key, MenuKey_Remote, StringComparison.OrdinalIgnoreCase))
            {
                resp.ErrMsg = "不存在的页面:" + key;
                return resp;
            }

            resp.Success = true;
            resp.Version = 1;
            resp.Page = BuildPage();
            return resp;
        }

        public ServiceActionResponse ServiceAction(ServiceActionRequest request)
        {
            var resp = new ServiceActionResponse();
            var uid = request == null ? 0 : request.Uid;
            var err = CheckUser(uid);
            if (err != null)
            {
                resp.ErrMsg = err;
                return resp;
            }

            try
            {
                var action = (request.Action ?? string.Empty).Trim().ToLowerInvariant();
                var data = ParseData(request.Data);
                switch (action)
                {
                    case "state":
                        resp.ResultData = BuildStateJson();
                        break;

                    case "screenshot":
                        resp.ResultData = CaptureScreenshotJson(data);
                        break;

                    case "mousedown":
                    case "mousemove":
                    case "mouseup":
                        HandleMouse(action, data);
                        break;

                    case "nexttab":
                        if (!ScreenCaptureService.Instance.SwitchToNextTab())
                        {
                            throw new Exception("切换Tab失败，请确认主程序窗口已初始化");
                        }
                        break;

                    case "invokeapi":
                        {
                            var caseId = (int)GetDouble(data, "caseId");
                            var parameters = data == null || data["parameters"] == null
                                ? string.Empty
                                : data["parameters"].ToString();
                            var result = RemoteControlActions.InvokeApi(caseId, parameters);
                            resp.ResultData = JsonConvert.SerializeObject(result);
                        }
                        break;

                    case "setregion":
                        HandleSetRegion(data);
                        resp.ResultData = BuildStateJson();
                        break;

                    default:
                        throw new Exception("不支持的操作:" + action);
                }

                resp.Success = true;
            }
            catch (Exception ex)
            {
                resp.Success = false;
                resp.ErrMsg = ex.Message;
                LogHelper.Instance.Error("AutoTest远程控制服务操作失败:" + (request == null ? string.Empty : request.Action), ex);
            }

            return resp;
        }

        #endregion

        #region ISubscribeContract

        /// <summary>
        /// 请求订阅(加好友授权)：允许IMChat普通用户订阅本服务
        /// </summary>
        public bool RequestSubscribe(RequestSubscribeRequest request)
        {
            if (request == null)
            {
                return false;
            }

            return request.Uid > Ljc.Com.IMChat.Contract.Consts.ServiceNo;
        }

        #endregion

        private static string CheckUser(int uid)
        {
            if (uid <= Ljc.Com.IMChat.Contract.Consts.ServiceNo)
            {
                return "无权调用，UserId必须大于" + Ljc.Com.IMChat.Contract.Consts.ServiceNo;
            }
            return null;
        }

        private static ServicePageInfo BuildPage()
        {
            return new ServicePageInfo
            {
                Key = MenuKey_Remote,
                Title = "远程控制",
                Html = PageHtml.Value
            };
        }

        #region 远程操控操作

        private static string BuildStateJson()
        {
            var svc = ScreenCaptureService.Instance;
            var region = svc.ConfiguredRegion;
            return JsonConvert.SerializeObject(new
            {
                quality = svc.JpegQuality,
                hasRegion = !region.IsEmpty,
                region = new
                {
                    x = region.X,
                    y = region.Y,
                    width = region.Width,
                    height = region.Height
                }
            });
        }

        private static string CaptureScreenshotJson(JObject data)
        {
            var svc = ScreenCaptureService.Instance;
            long? quality = null;
            if (data != null && data["quality"] != null)
            {
                var q = (int)GetDouble(data, "quality");
                if (q > 0)
                {
                    quality = q;
                }
            }

            var frame = svc.CaptureJpegFrame(quality);
            var metrics = frame.Metrics;
            return JsonConvert.SerializeObject(new
            {
                b64 = Convert.ToBase64String(frame.Bytes),
                width = metrics.Width,
                height = metrics.Height,
                bytes = metrics.ByteSize,
                captureMs = metrics.CaptureMs,
                overlayMs = metrics.OverlayMs,
                encodeMs = metrics.EncodeMs,
                serverMs = metrics.TotalMs,
                region = RectangleToJson(svc.CaptureRegion)
            });
        }

        private static void HandleMouse(string action, JObject data)
        {
            var nx = GetDouble(data, "x");
            var ny = GetDouble(data, "y");
            if (nx < 0 || nx > 1 || ny < 0 || ny > 1)
            {
                throw new Exception("坐标超出范围");
            }

            var svc = ScreenCaptureService.Instance;
            EnsureCaptureReady(svc);
            var region = svc.CaptureRegion;
            if (region.Width <= 0 || region.Height <= 0)
            {
                throw new Exception("尚未获取到截图区域，请先刷新截图");
            }

            var pt = Win32MouseSimulator.NormalizedToScreen(nx, ny, region);
            var hwnd = svc.CurrentWindowHandle;
            if (string.Equals(action, "mousedown", StringComparison.Ordinal))
            {
                Win32MouseSimulator.LeftDownOnWindow(hwnd, pt.X, pt.Y);
            }
            else if (string.Equals(action, "mousemove", StringComparison.Ordinal))
            {
                Win32MouseSimulator.MoveToOnWindow(hwnd, pt.X, pt.Y);
            }
            else
            {
                Win32MouseSimulator.LeftUpOnWindow(hwnd, pt.X, pt.Y);
            }
        }

        private static void EnsureCaptureReady(ScreenCaptureService svc)
        {
            if (svc.CurrentWindowHandle == IntPtr.Zero
                || svc.CaptureRegion.Width <= 0
                || svc.CaptureRegion.Height <= 0)
            {
                //先截一帧，初始化窗口句柄和屏幕捕获区域
                svc.CaptureJpegFrame();
            }
        }

        private static void HandleSetRegion(JObject data)
        {
            var svc = ScreenCaptureService.Instance;
            var x = (int)GetDouble(data, "x");
            var y = (int)GetDouble(data, "y");
            var width = (int)GetDouble(data, "width");
            var height = (int)GetDouble(data, "height");
            svc.SetRegion(x, y, width, height);

            var quality = GetDouble(data, "quality", svc.JpegQuality);
            svc.JpegQuality = Math.Max(1, Math.Min(100, (long)quality));
        }

        private static object RectangleToJson(Rectangle rect)
        {
            return new
            {
                x = rect.X,
                y = rect.Y,
                width = rect.Width,
                height = rect.Height
            };
        }

        private static JObject ParseData(string data)
        {
            if (string.IsNullOrWhiteSpace(data))
            {
                return null;
            }

            var text = data.Trim();
            if (!text.StartsWith("{", StringComparison.Ordinal))
            {
                return null;
            }

            try
            {
                return JObject.Parse(text);
            }
            catch
            {
                return null;
            }
        }

        private static double GetDouble(JObject data, string name, double defaultValue = 0)
        {
            var token = data == null ? null : data[name];
            if (token == null || token.Type == JTokenType.Null)
            {
                return defaultValue;
            }

            if (token.Type == JTokenType.Float || token.Type == JTokenType.Integer)
            {
                return token.Value<double>();
            }

            double value;
            if (double.TryParse(token.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out value))
            {
                return value;
            }

            return defaultValue;
        }

        #endregion
    }
}
