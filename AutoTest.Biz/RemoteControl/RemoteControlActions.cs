using AutoTest.Biz.SimulateServer;
using AutoTest.Data;
using AutoTest.Domain.Entity;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;

namespace AutoTest.Biz.RemoteControl
{
    /// <summary>
    /// 远程控制公共操作(HTTP页面与IMChat订阅服务共用)
    /// </summary>
    public static class RemoteControlActions
    {
        /// <summary>
        /// 解析接口调用参数(JSON对象字符串)
        /// </summary>
        public static Dictionary<string, string> ParseApiParams(string parameters)
        {
            if (string.IsNullOrWhiteSpace(parameters))
            {
                return new Dictionary<string, string>();
            }

            var raw = JsonConvert.DeserializeObject<Dictionary<string, object>>(parameters);
            var dic = new Dictionary<string, string>();
            if (raw == null)
            {
                return dic;
            }

            foreach (var kv in raw)
            {
                dic[kv.Key] = kv.Value == null ? string.Empty : kv.Value.ToString();
            }

            return dic;
        }

        /// <summary>
        /// 提交接口调用任务
        /// </summary>
        public static object EnqueueApiTask(int caseId, Dictionary<string, string> apiParams)
        {
            if (caseId <= 0)
            {
                return new { code = 400, message = "CaseId不能为空", taskId = 0 };
            }

            var newTask = new TaskBiz().CreateTask(caseId);
            if (newTask == null)
            {
                return new { code = 404, message = "没有找到任务", taskId = 0 };
            }

            var addReq = new APITaskRequest
            {
                CaseId = caseId,
                CDate = DateTime.Now,
                Params = apiParams,
                State = 0
            };

            DataStoreSwitcher.Current.Insert(nameof(APITaskRequest), addReq);
            if (!ApiTaskTrigger.TryEnqueue(newTask, addReq))
            {
                DataStoreSwitcher.Current.Delete<APITaskRequest>(nameof(APITaskRequest), addReq.Id);
                return new { code = 429, message = "队列已满", taskId = 0 };
            }

            return new { code = 200, message = "已提交", taskId = addReq.Id };
        }

        /// <summary>
        /// 执行接口调用(CaseId + 参数JSON字符串)
        /// </summary>
        public static object InvokeApi(int caseId, string parameters)
        {
            return EnqueueApiTask(caseId, ParseApiParams(parameters));
        }
    }
}
