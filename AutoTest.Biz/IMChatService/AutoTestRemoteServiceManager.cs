using LJC.FrameWorkV3.LogManager;
using System;
using System.Configuration;
using System.Threading;

namespace AutoTest.Biz.IMChatService
{
    /// <summary>
    /// IMChat 订阅服务(AutoTest远程控制)生命周期管理。
    /// 读取 App.config 的 IMChatESBServer / IMChatESBPort(IMChat的ESB地址)，IMChatESBServer 为空则不启动。
    /// </summary>
    public static class AutoTestRemoteServiceManager
    {
        private static readonly object SyncRoot = new object();

        private static AutoTestRemoteService _service;

        public static bool IsRunning
        {
            get
            {
                lock (SyncRoot)
                {
                    return _service != null;
                }
            }
        }

        /// <summary>
        /// 启动订阅服务(后台线程连接ESB并注册服务号，不阻塞界面启动)
        /// </summary>
        public static bool Start()
        {
            lock (SyncRoot)
            {
                if (_service != null)
                {
                    return false;
                }

                var server = (ConfigurationManager.AppSettings["IMChatESBServer"] ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(server))
                {
                    LogHelper.Instance.Info("未配置IMChatESBServer，跳过启动AutoTest远程控制订阅服务");
                    return false;
                }

                int port;
                if (!int.TryParse((ConfigurationManager.AppSettings["IMChatESBPort"] ?? string.Empty).Trim(), out port) || port <= 0)
                {
                    port = 20000;
                }

                var service = new AutoTestRemoteService(server, port);
                service.Error += Service_Error;
                _service = service;

                var thread = new Thread(() =>
                {
                    try
                    {
                        service.StartService();
                        LogHelper.Instance.Info(string.Format("AutoTest远程控制订阅服务启动成功,服务号:{0},ESB:{1}:{2}",
                            AutoTestRemoteService.RemoteServiceNo, server, port));
                    }
                    catch (Exception ex)
                    {
                        LogHelper.Instance.Error("AutoTest远程控制订阅服务启动失败", ex);
                    }
                });
                thread.IsBackground = true;
                thread.Name = "AutoTestRemoteService";
                thread.Start();

                return true;
            }
        }

        /// <summary>
        /// 停止订阅服务(反注册并释放连接)
        /// </summary>
        public static bool Stop()
        {
            AutoTestRemoteService service;
            lock (SyncRoot)
            {
                service = _service;
                _service = null;
            }

            if (service == null)
            {
                return false;
            }

            try
            {
                var thread = new Thread(() =>
                {
                    try
                    {
                        service.UnRegisterService();
                    }
                    catch
                    {
                    }
                    try
                    {
                        service.Dispose();
                    }
                    catch
                    {
                    }
                });
                thread.IsBackground = true;
                thread.Name = "AutoTestRemoteServiceStop";
                thread.Start();
                //ESB不可达时反注册可能阻塞，最多等待1秒，不拖慢程序退出
                thread.Join(1000);
            }
            catch
            {
            }

            return true;
        }

        private static void Service_Error(Exception ex)
        {
            LogHelper.Instance.Error("AutoTest远程控制订阅服务出错", ex);
        }
    }
}
