using AutoTest.Data;
using AutoTest.Domain.Entity;
using LJC.FrameWorkV3.Net.HTTP.Server;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace AutoTest.Biz.SimulateServer
{
    /// <summary>
    /// 数据管理 HTTP 接口（POST /api/{方法名}），供 AI 写回影子目录对应的数据。
    /// 所有写操作都走 DataStoreSwitcher.Current，因此会由 ShadowStore 自动同步影子目录。
    ///
    /// 统一返回：{ "Success": true, "Msg": "", "Data": ... }
    /// </summary>
    public class DataApiHandler : IHttpHandler
    {
        private static readonly List<MethodDoc> Docs = new List<MethodDoc>
        {
            // 应用
            new MethodDoc("ListApp", "查询应用列表", typeof(ListRequest), typeof(PageData<AppData>), false),
            new MethodDoc("GetApp", "查询应用详情", typeof(IdRequest), typeof(AppData), false),
            new MethodDoc("AddApp", "新增应用，返回新 Id", typeof(AppAddRequest), typeof(int), false),
            new MethodDoc("UpdateApp", "修改应用", typeof(AppUpdateRequest), typeof(AppData), false),
            new MethodDoc("DeleteApp", "删除应用", typeof(IdRequest), typeof(int), false),
            // 模块
            new MethodDoc("ListModule", "查询模块列表（ParentId=应用Id）", typeof(ListRequest), typeof(PageData<ModuleData>), false),
            new MethodDoc("GetModule", "查询模块详情", typeof(IdRequest), typeof(ModuleData), false),
            new MethodDoc("AddModule", "新增模块，返回新 Id", typeof(ModuleAddRequest), typeof(int), false),
            new MethodDoc("UpdateModule", "修改模块", typeof(ModuleUpdateRequest), typeof(ModuleData), false),
            new MethodDoc("DeleteModule", "删除模块", typeof(IdRequest), typeof(int), false),
            // 功能
            new MethodDoc("ListFunction", "查询功能列表（ParentId=模块Id）", typeof(ListRequest), typeof(PageData<FunctionData>), false),
            new MethodDoc("GetFunction", "查询功能详情", typeof(IdRequest), typeof(FunctionData), false),
            new MethodDoc("AddFunction", "新增功能，返回新 Id", typeof(FunctionAddRequest), typeof(int), false),
            new MethodDoc("UpdateFunction", "修改功能", typeof(FunctionUpdateRequest), typeof(FunctionData), false),
            new MethodDoc("DeleteFunction", "删除功能", typeof(IdRequest), typeof(int), false),
            // 用例
            new MethodDoc("ListTestCase", "查询用例列表（ParentId=功能Id）", typeof(ListRequest), typeof(PageData<TestCaseDto>), false),
            new MethodDoc("GetTestCase", "查询用例属性", typeof(IdRequest), typeof(TestCaseDto), false),
            new MethodDoc("AddTestCase", "新增用例，返回新 Id", typeof(TestCaseAddRequest), typeof(int), false),
            new MethodDoc("UpdateTestCase", "修改用例属性", typeof(TestCaseUpdateRequest), typeof(TestCaseDto), false),
            new MethodDoc("DeleteTestCase", "删除用例", typeof(IdRequest), typeof(int), false),
            new MethodDoc("GetTestCaseData", "查询用例代码与请求数据（TestCode/ValidCode/Data）", typeof(IdRequest), typeof(CaseDataDto), false),
            new MethodDoc("SaveTestCaseData", "保存用例代码与请求数据", typeof(SaveCaseDataRequest), typeof(int), false),
            // 脚本
            new MethodDoc("ListScript", "查询脚本列表（可传 AppId / ModuleId，ModuleId=0 为应用级）", typeof(ScriptListRequest), typeof(PageData<ScriptData>), false),
            new MethodDoc("GetScript", "查询脚本详情（含 Body）", typeof(IdRequest), typeof(ScriptData), false),
            new MethodDoc("AddScript", "新增脚本，返回新 Id", typeof(ScriptAddRequest), typeof(int), false),
            new MethodDoc("UpdateScript", "修改脚本", typeof(ScriptUpdateRequest), typeof(ScriptData), false),
            new MethodDoc("DeleteScript", "删除脚本", typeof(IdRequest), typeof(int), false),
            // 环境
            new MethodDoc("ListEnvironment", "查询环境列表（ParentId=模块Id）", typeof(ListRequest), typeof(PageData<EnvironmentData>), false),
            new MethodDoc("GetEnvironment", "查询环境详情", typeof(IdRequest), typeof(EnvironmentData), false),
            new MethodDoc("AddEnvironment", "新增环境，返回新 Id", typeof(EnvironmentAddRequest), typeof(int), false),
            new MethodDoc("UpdateEnvironment", "修改环境", typeof(EnvironmentUpdateRequest), typeof(EnvironmentData), false),
            new MethodDoc("DeleteEnvironment", "删除环境", typeof(IdRequest), typeof(int), false),
            // 环境变量
            new MethodDoc("ListEnvironmentVariable", "查询环境变量（ParentId 或 EnvironmentId=环境Id）", typeof(EnvVarListRequest), typeof(PageData<EnvVarData>), false),
            new MethodDoc("GetEnvironmentVariable", "查询环境变量详情", typeof(IdRequest), typeof(EnvVarData), false),
            new MethodDoc("AddEnvironmentVariable", "新增环境变量，返回新 Id", typeof(EnvVarAddRequest), typeof(int), false),
            new MethodDoc("UpdateEnvironmentVariable", "修改环境变量", typeof(EnvVarUpdateRequest), typeof(EnvVarData), false),
            new MethodDoc("DeleteEnvironmentVariable", "删除环境变量", typeof(IdRequest), typeof(int), false),
            // 测试包
            new MethodDoc("ListTestPackage", "查询测试包列表（ParentId=模块Id）", typeof(ListRequest), typeof(PageData<TestPackageData>), false),
            new MethodDoc("GetTestPackage", "查询测试包详情", typeof(IdRequest), typeof(TestPackageData), false),
            new MethodDoc("AddTestPackage", "新增测试包，返回新 Id", typeof(TestPackageAddRequest), typeof(int), false),
            new MethodDoc("UpdateTestPackage", "修改测试包", typeof(TestPackageUpdateRequest), typeof(TestPackageData), false),
            new MethodDoc("DeleteTestPackage", "删除测试包", typeof(IdRequest), typeof(int), false),
            // 接口文档
            new MethodDoc("apidoc", "查询全部接口名与说明", typeof(EmptyRequest), typeof(List<MethodBrief>), false),
            new MethodDoc("apidocdetail", "查询接口字段表（Name=接口名）", typeof(ApiDocDetailRequest), typeof(ApiDocDetail), false),
        };

        private readonly IDataStore _storeOverride;

        public DataApiHandler()
        {
        }

        public DataApiHandler(IDataStore store)
        {
            _storeOverride = store;
        }

        private IDataStore Store
        {
            get { return _storeOverride ?? DataStoreSwitcher.Current; }
        }

        public bool Process(HttpServer server, HttpRequest request, HttpResponse response)
        {
            var path = NormalizePath(request.Url);
            if (!path.StartsWith("api/", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var methodName = path.Substring("api/".Length).Trim('/').ToLowerInvariant();

            object result;
            try
            {
                if (methodName == "action" && request.Query != null)
                {
                    // 兼容 /api/action?Action=xxx 风格
                    string action;
                    if (request.Query.TryGetValue("Action", out action) || request.Query.TryGetValue("action", out action))
                    {
                        methodName = action.ToLowerInvariant();
                    }
                }

                var body = ReadBody(request);
                result = Dispatch(methodName, body);
            }
            catch (Exception ex)
            {
                result = Err(ex.Message);
            }

            WriteJson(response, result);
            return true;
        }

        private static string NormalizePath(string url)
        {
            var path = (url ?? string.Empty).ToLower().Split('?')[0];
            if (path.StartsWith("http"))
            {
                var parts = path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 2)
                {
                    path = string.Join("/", parts.Skip(2).ToArray());
                }
            }
            return string.Join("/", path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries));
        }

        private static JObject ReadBody(HttpRequest request)
        {
            if ("get".Equals(request.Method, StringComparison.OrdinalIgnoreCase))
            {
                var dic = new Dictionary<string, object>();
                if (request.Query != null)
                {
                    foreach (var kv in request.Query)
                    {
                        dic[kv.Key] = kv.Value;
                    }
                }
                return JObject.FromObject(dic);
            }

            var content = request.GetContent();
            if (string.IsNullOrWhiteSpace(content))
            {
                return new JObject();
            }
            return JObject.Parse(content);
        }

        private static void WriteJson(HttpResponse response, object result)
        {
            response.ContentType = "application/json;charset=utf-8;";
            response.Content = JsonConvert.SerializeObject(result);
        }

        private static ApiResponse Ok(object data)
        {
            return new ApiResponse { Success = true, Msg = string.Empty, Data = data };
        }

        private static ApiResponse Err(string msg)
        {
            return new ApiResponse { Success = false, Msg = msg, Data = null };
        }

        private object Dispatch(string method, JObject body)
        {
            var store = Store;
            if (store == null)
            {
                return Err("数据存储未初始化");
            }

            switch (method)
            {
                case "apidoc":
                    return Ok(Docs.Select(p => new MethodBrief
                    {
                        Name = p.Name,
                        Desc = p.Desc,
                        RequestType = p.RequestType == null ? null : p.RequestType.Name
                    }).ToList());

                case "apidocdetail":
                {
                    var req = Deserialize<ApiDocDetailRequest>(body);
                    var doc = Docs.FirstOrDefault(p => string.Equals(p.Name, req.Name, StringComparison.OrdinalIgnoreCase));
                    if (doc == null)
                    {
                        return Err("未找到接口：" + req.Name);
                    }
                    return Ok(new ApiDocDetail
                    {
                        Name = doc.Name,
                        Desc = doc.Desc,
                        RequestType = doc.RequestType.Name,
                        ResponseType = doc.ResponseType.Name,
                        RequestFields = DescribeFields(doc.RequestType),
                        ResponseFields = DescribeFields(doc.ResponseType)
                    });
                }

                #region 应用
                case "listapp":
                {
                    var req = Deserialize<ListRequest>(body);
                    var all = store.List<TestSource>(nameof(TestSource), 1, int.MaxValue).ToList();
                    return Ok(Page(all, req, p => Match(p.SourceName, req.Keyword) || Match(p.Desc, req.Keyword)));
                }
                case "getapp":
                {
                    var req = Deserialize<IdRequest>(body);
                    var e = store.FindById<TestSource>(nameof(TestSource), req.Id);
                    if (e == null) return Err("应用不存在：" + req.Id);
                    return Ok(ToApp(e));
                }
                case "addapp":
                {
                    var req = Deserialize<AppAddRequest>(body);
                    if (string.IsNullOrWhiteSpace(req.AppName)) return Err("AppName 不能为空");
                    var e = new TestSource { SourceName = req.AppName, Desc = req.Desc };
                    store.Insert(nameof(TestSource), e);
                    return Ok(e.Id);
                }
                case "updateapp":
                {
                    var req = Deserialize<AppUpdateRequest>(body);
                    var e = store.FindById<TestSource>(nameof(TestSource), req.Id);
                    if (e == null) return Err("应用不存在：" + req.Id);
                    if (req.AppName != null) e.SourceName = req.AppName;
                    if (req.Desc != null) e.Desc = req.Desc;
                    store.Update(nameof(TestSource), e);
                    return Ok(ToApp(e));
                }
                case "deleteapp":
                {
                    var req = Deserialize<IdRequest>(body);
                    return DeleteById<TestSource>(nameof(TestSource), req.Id, "应用");
                }
                #endregion

                #region 模块
                case "listmodule":
                {
                    var req = Deserialize<ListRequest>(body);
                    var all = store.List<TestSite>(nameof(TestSite), 1, int.MaxValue)
                        .Where(p => req.ParentId <= 0 || p.SourceId == req.ParentId).ToList();
                    return Ok(Page(all, req, p => Match(p.Name, req.Keyword)));
                }
                case "getmodule":
                {
                    var req = Deserialize<IdRequest>(body);
                    var e = store.FindById<TestSite>(nameof(TestSite), req.Id);
                    if (e == null) return Err("模块不存在：" + req.Id);
                    return Ok(ToModule(e));
                }
                case "addmodule":
                {
                    var req = Deserialize<ModuleAddRequest>(body);
                    if (req.AppId <= 0) return Err("AppId 不能为空");
                    if (string.IsNullOrWhiteSpace(req.Name)) return Err("Name 不能为空");
                    if (store.FindById<TestSource>(nameof(TestSource), req.AppId) == null) return Err("应用不存在：" + req.AppId);
                    var e = new TestSite { SourceId = req.AppId, Name = req.Name, CheckLoginCode = req.CheckLoginCode };
                    store.Insert(nameof(TestSite), e);
                    return Ok(e.Id);
                }
                case "updatemodule":
                {
                    var req = Deserialize<ModuleUpdateRequest>(body);
                    var e = store.FindById<TestSite>(nameof(TestSite), req.Id);
                    if (e == null) return Err("模块不存在：" + req.Id);
                    if (req.AppId.HasValue) e.SourceId = req.AppId.Value;
                    if (req.Name != null) e.Name = req.Name;
                    if (req.CheckLoginCode != null) e.CheckLoginCode = req.CheckLoginCode;
                    store.Update(nameof(TestSite), e);
                    return Ok(ToModule(e));
                }
                case "deletemodule":
                {
                    var req = Deserialize<IdRequest>(body);
                    return DeleteById<TestSite>(nameof(TestSite), req.Id, "模块");
                }
                #endregion

                #region 功能
                case "listfunction":
                {
                    var req = Deserialize<ListRequest>(body);
                    var all = store.List<TestPage>(nameof(TestPage), 1, int.MaxValue)
                        .Where(p => req.ParentId <= 0 || p.SiteId == req.ParentId)

                        .OrderBy(p => p.Order).ThenBy(p => p.Id).ToList();
                    return Ok(Page(all, req, p => Match(p.Name, req.Keyword) || Match(p.Url, req.Keyword)));
                }
                case "getfunction":
                {
                    var req = Deserialize<IdRequest>(body);
                    var e = store.FindById<TestPage>(nameof(TestPage), req.Id);
                    if (e == null) return Err("功能不存在：" + req.Id);
                    return Ok(ToFunction(e));
                }
                case "addfunction":
                {
                    var req = Deserialize<FunctionAddRequest>(body);
                    if (req.ModuleId <= 0) return Err("ModuleId 不能为空");
                    if (string.IsNullOrWhiteSpace(req.Name)) return Err("Name 不能为空");
                    if (store.FindById<TestSite>(nameof(TestSite), req.ModuleId) == null) return Err("模块不存在：" + req.ModuleId);
                    var e = new TestPage { SiteId = req.ModuleId, Name = req.Name, Url = req.Url, Order = req.Order };
                    store.Insert(nameof(TestPage), e);
                    return Ok(e.Id);
                }
                case "updatefunction":
                {
                    var req = Deserialize<FunctionUpdateRequest>(body);
                    var e = store.FindById<TestPage>(nameof(TestPage), req.Id);
                    if (e == null) return Err("功能不存在：" + req.Id);
                    if (req.ModuleId.HasValue) e.SiteId = req.ModuleId.Value;
                    if (req.Name != null) e.Name = req.Name;
                    if (req.Url != null) e.Url = req.Url;
                    if (req.Order.HasValue) e.Order = req.Order.Value;
                    store.Update(nameof(TestPage), e);
                    return Ok(ToFunction(e));
                }
                case "deletefunction":
                {
                    var req = Deserialize<IdRequest>(body);
                    return DeleteById<TestPage>(nameof(TestPage), req.Id, "功能");
                }
                #endregion

                #region 用例
                case "listtestcase":
                {
                    var req = Deserialize<ListRequest>(body);
                    var all = store.List<TestCase>(nameof(TestCase), 1, int.MaxValue)
                        .Where(p => req.ParentId <= 0 || p.PageId == req.ParentId)
                        .OrderBy(p => p.Order).ThenBy(p => p.Id).ToList();
                    return Ok(Page(all, req, p => Match(p.CaseName, req.Keyword) || Match(p.Url, req.Keyword)));
                }
                case "gettestcase":
                {
                    var req = Deserialize<IdRequest>(body);
                    var e = store.FindById<TestCase>(nameof(TestCase), req.Id);
                    if (e == null) return Err("用例不存在：" + req.Id);
                    return Ok(ToTestCase(e));
                }
                case "addtestcase":
                {
                    var req = Deserialize<TestCaseAddRequest>(body);
                    if (req.FunctionId <= 0) return Err("FunctionId 不能为空");
                    if (string.IsNullOrWhiteSpace(req.CaseName)) return Err("CaseName 不能为空");
                    if (store.FindById<TestPage>(nameof(TestPage), req.FunctionId) == null) return Err("功能不存在：" + req.FunctionId);
                    var e = new TestCase
                    {
                        PageId = req.FunctionId,
                        CaseName = req.CaseName,
                        Url = req.Url,
                        Order = req.Order,
                        Desc = req.Desc,
                        WebMethod = req.WebMethod ?? default(WebMethod),
                        BodyDataType = req.BodyDataType ?? default(BodyDataType),
                        ApplicationType = req.ApplicationType ?? default(ApplicationType),
                        AuthType = req.AuthType ?? default(AuthType),
                        ApiEnvId = req.EnvironmentId ?? 0,
                        OnlyUserId = req.OnlyUserId ?? 0
                    };
                    store.Insert(nameof(TestCase), e);
                    return Ok(e.Id);
                }
                case "updatetestcase":
                {
                    var req = Deserialize<TestCaseUpdateRequest>(body);
                    var e = store.FindById<TestCase>(nameof(TestCase), req.Id);
                    if (e == null) return Err("用例不存在：" + req.Id);
                    if (req.FunctionId.HasValue) e.PageId = req.FunctionId.Value;
                    if (req.CaseName != null) e.CaseName = req.CaseName;
                    if (req.Url != null) e.Url = req.Url;
                    if (req.Order.HasValue) e.Order = req.Order.Value;
                    if (req.Desc != null) e.Desc = req.Desc;
                    if (req.WebMethod.HasValue) e.WebMethod = req.WebMethod.Value;
                    if (req.BodyDataType.HasValue) e.BodyDataType = req.BodyDataType.Value;
                    if (req.ApplicationType.HasValue) e.ApplicationType = req.ApplicationType.Value;
                    if (req.AuthType.HasValue) e.AuthType = req.AuthType.Value;
                    if (req.EnvironmentId.HasValue) e.ApiEnvId = req.EnvironmentId.Value;
                    if (req.OnlyUserId.HasValue) e.OnlyUserId = req.OnlyUserId.Value;
                    store.Update(nameof(TestCase), e);
                    return Ok(ToTestCase(e));
                }
                case "deletetestcase":
                {
                    var req = Deserialize<IdRequest>(body);
                    return DeleteById<TestCase>(nameof(TestCase), req.Id, "用例");
                }
                case "gettestcasedata":
                {
                    var req = Deserialize<IdRequest>(body);
                    var tc = store.FindById<TestCase>(nameof(TestCase), req.Id);
                    if (tc == null) return Err("用例不存在：" + req.Id);
                    var data = store.Find<TestCaseData>(nameof(TestCaseData), p => p.TestCaseId == req.Id).FirstOrDefault();
                    return Ok(new CaseDataDto
                    {
                        TestCaseId = tc.Id,
                        TestCode = tc.TestCode,
                        ValidCode = tc.ValidCode,
                        Data = ToPayload(data)
                    });
                }
                case "savetestcasedata":
                {
                    var req = Deserialize<SaveCaseDataRequest>(body);
                    var tc = store.FindById<TestCase>(nameof(TestCase), req.TestCaseId);
                    if (tc == null) return Err("用例不存在：" + req.TestCaseId);

                    var codeChanged = false;
                    if (req.TestCode != null)
                    {
                        tc.TestCode = req.TestCode;
                        codeChanged = true;
                    }
                    if (req.ValidCode != null)
                    {
                        tc.ValidCode = req.ValidCode;
                        codeChanged = true;
                    }
                    if (codeChanged)
                    {
                        store.Update(nameof(TestCase), tc);
                    }

                    if (req.Data != null)
                    {
                        var d = store.Find<TestCaseData>(nameof(TestCaseData), p => p.TestCaseId == req.TestCaseId).FirstOrDefault();
                        var isNew = d == null;
                        if (isNew)
                        {
                            d = new TestCaseData { TestCaseId = req.TestCaseId };
                        }
                        d.Params = req.Data.Params;
                        d.Headers = req.Data.Headers;
                        d.FormDatas = req.Data.FormDatas;
                        d.XWWWFormUrlEncoded = req.Data.XWWWFormUrlEncoded;
                        d.Cookies = req.Data.Cookies;
                        d.Multipart_form_data = req.Data.Multipart_form_data;
                        d.RawText = req.Data.RawText;
                        d.BearToken = req.Data.BearToken;
                        d.ApiKeyName = req.Data.ApiKeyName;
                        d.ApiKeyValue = req.Data.ApiKeyValue;
                        d.ApiKeyAddTo = req.Data.ApiKeyAddTo ?? 0;
                        d.BasicUserName = req.Data.BasicUserName;
                        d.BasicUserPwd = req.Data.BasicUserPwd;
                        if (isNew)
                        {
                            store.Insert(nameof(TestCaseData), d);
                        }
                        else
                        {
                            store.Update(nameof(TestCaseData), d);
                        }
                    }

                    return Ok(tc.Id);
                }
                #endregion

                #region 脚本
                case "listscript":
                {
                    var req = Deserialize<ScriptListRequest>(body);
                    var moduleId = req.ModuleId ?? req.ParentId;
                    var all = store.List<TestScript>(nameof(TestScript), 1, int.MaxValue)
                        .Where(p => (!req.AppId.HasValue || p.SourceId == req.AppId.Value)
                            && (moduleId <= 0 || p.SiteId == moduleId))
                        .OrderBy(p => p.Order).ThenBy(p => p.Id).ToList();
                    return Ok(Page(all, req, p => Match(p.ScriptName, req.Keyword) || Match(p.Desc, req.Keyword)));
                }
                case "getscript":
                {
                    var req = Deserialize<IdRequest>(body);
                    var e = store.FindById<TestScript>(nameof(TestScript), req.Id);
                    if (e == null) return Err("脚本不存在：" + req.Id);
                    return Ok(ToScript(e));
                }
                case "addscript":
                {
                    var req = Deserialize<ScriptAddRequest>(body);
                    if (req.AppId <= 0) return Err("AppId 不能为空");
                    if (string.IsNullOrWhiteSpace(req.ScriptName)) return Err("ScriptName 不能为空");
                    if (store.FindById<TestSource>(nameof(TestSource), req.AppId) == null) return Err("应用不存在：" + req.AppId);
                    if (req.ModuleId > 0 && store.FindById<TestSite>(nameof(TestSite), req.ModuleId) == null) return Err("模块不存在：" + req.ModuleId);
                    var e = new TestScript
                    {
                        SourceId = req.AppId,
                        SiteId = req.ModuleId,
                        ScriptName = req.ScriptName,
                        Desc = req.Desc,
                        Order = req.Order,
                        Body = req.Body,
                        Enable = req.Enable ?? true
                    };
                    store.Insert(nameof(TestScript), e);
                    return Ok(e.Id);
                }
                case "updatescript":
                {
                    var req = Deserialize<ScriptUpdateRequest>(body);
                    var e = store.FindById<TestScript>(nameof(TestScript), req.Id);
                    if (e == null) return Err("脚本不存在：" + req.Id);
                    if (req.AppId.HasValue) e.SourceId = req.AppId.Value;
                    if (req.ModuleId.HasValue) e.SiteId = req.ModuleId.Value;
                    if (req.ScriptName != null) e.ScriptName = req.ScriptName;
                    if (req.Desc != null) e.Desc = req.Desc;
                    if (req.Order.HasValue) e.Order = req.Order.Value;
                    if (req.Body != null) e.Body = req.Body;
                    if (req.Enable.HasValue) e.Enable = req.Enable.Value;
                    store.Update(nameof(TestScript), e);
                    return Ok(ToScript(e));
                }
                case "deletescript":
                {
                    var req = Deserialize<IdRequest>(body);
                    return DeleteById<TestScript>(nameof(TestScript), req.Id, "脚本");
                }
                #endregion

                #region 环境
                case "listenvironment":
                {
                    var req = Deserialize<ListRequest>(body);
                    var all = store.List<TestEnv>(nameof(TestEnv), 1, int.MaxValue)
                        .Where(p => req.ParentId <= 0 || p.SiteId == req.ParentId).ToList();
                    return Ok(Page(all, req, p => Match(p.EnvName, req.Keyword) || Match(p.EnvDesc, req.Keyword)));
                }
                case "getenv":
                case "getenvironment":
                {
                    var req = Deserialize<IdRequest>(body);
                    var e = store.FindById<TestEnv>(nameof(TestEnv), req.Id);
                    if (e == null) return Err("环境不存在：" + req.Id);
                    return Ok(ToEnvironment(e));
                }
                case "addenv":
                case "addenvironment":
                {
                    var req = Deserialize<EnvironmentAddRequest>(body);
                    if (req.ModuleId <= 0) return Err("ModuleId 不能为空");
                    if (string.IsNullOrWhiteSpace(req.EnvironmentName)) return Err("EnvironmentName 不能为空");
                    if (store.FindById<TestSite>(nameof(TestSite), req.ModuleId) == null) return Err("模块不存在：" + req.ModuleId);
                    var e = new TestEnv
                    {
                        SiteId = req.ModuleId,
                        EnvName = req.EnvironmentName,
                        EnvDesc = req.EnvironmentDesc,
                        Used = req.Used ?? false
                    };
                    store.Insert(nameof(TestEnv), e);
                    return Ok(e.Id);
                }
                case "updateenv":
                case "updateenvironment":
                {
                    var req = Deserialize<EnvironmentUpdateRequest>(body);
                    var e = store.FindById<TestEnv>(nameof(TestEnv), req.Id);
                    if (e == null) return Err("环境不存在：" + req.Id);
                    if (req.ModuleId.HasValue) e.SiteId = req.ModuleId.Value;
                    if (req.EnvironmentName != null) e.EnvName = req.EnvironmentName;
                    if (req.EnvironmentDesc != null) e.EnvDesc = req.EnvironmentDesc;
                    if (req.Used.HasValue) e.Used = req.Used.Value;
                    store.Update(nameof(TestEnv), e);
                    return Ok(ToEnvironment(e));
                }
                case "deleteenv":
                case "deleteenvironment":
                {
                    var req = Deserialize<IdRequest>(body);
                    return DeleteById<TestEnv>(nameof(TestEnv), req.Id, "环境");
                }
                #endregion

                #region 环境变量
                case "listenvironmentvariable":
                {
                    var req = Deserialize<EnvVarListRequest>(body);
                    var envId = req.EnvironmentId ?? req.ParentId;
                    var all = store.List<TestEnvParam>(nameof(TestEnvParam), 1, int.MaxValue)
                        .Where(p => (envId <= 0 || p.EnvId == envId)
                            && (!req.ModuleId.HasValue || p.SiteId == req.ModuleId.Value)).ToList();
                    return Ok(Page(all, req, p => Match(p.Name, req.Keyword) || Match(p.Val, req.Keyword)));
                }
                case "getenvironmentvariable":
                {
                    var req = Deserialize<IdRequest>(body);
                    var e = store.FindById<TestEnvParam>(nameof(TestEnvParam), req.Id);
                    if (e == null) return Err("环境变量不存在：" + req.Id);
                    return Ok(ToEnvVar(e));
                }
                case "addenvironmentvariable":
                {
                    var req = Deserialize<EnvVarAddRequest>(body);
                    if (req.EnvironmentId <= 0) return Err("EnvironmentId 不能为空");
                    if (string.IsNullOrWhiteSpace(req.Name)) return Err("Name 不能为空");
                    var env = store.FindById<TestEnv>(nameof(TestEnv), req.EnvironmentId);
                    if (env == null) return Err("环境不存在：" + req.EnvironmentId);
                    var e = new TestEnvParam
                    {
                        SiteId = req.ModuleId ?? env.SiteId,
                        EnvId = req.EnvironmentId,
                        Name = req.Name,
                        Val = req.Value
                    };
                    store.Insert(nameof(TestEnvParam), e);
                    return Ok(e.Id);
                }
                case "updateenvironmentvariable":
                {
                    var req = Deserialize<EnvVarUpdateRequest>(body);
                    var e = store.FindById<TestEnvParam>(nameof(TestEnvParam), req.Id);
                    if (e == null) return Err("环境变量不存在：" + req.Id);
                    if (req.ModuleId.HasValue) e.SiteId = req.ModuleId.Value;
                    if (req.EnvironmentId.HasValue) e.EnvId = req.EnvironmentId.Value;
                    if (req.Name != null) e.Name = req.Name;
                    if (req.Value != null) e.Val = req.Value;
                    store.Update(nameof(TestEnvParam), e);
                    return Ok(ToEnvVar(e));
                }
                case "deleteenvironmentvariable":
                {
                    var req = Deserialize<IdRequest>(body);
                    return DeleteById<TestEnvParam>(nameof(TestEnvParam), req.Id, "环境变量");
                }
                #endregion

                #region 测试包
                case "listtestpackage":
                {
                    var req = Deserialize<ListRequest>(body);
                    var all = store.List<TestTaskBag>(nameof(TestTaskBag), 1, int.MaxValue)
                        .Where(p => req.ParentId <= 0 || p.SiteId == req.ParentId).ToList();
                    return Ok(Page(all, req, p => Match(p.BagName, req.Keyword)));
                }
                case "gettestpackage":
                {
                    var req = Deserialize<IdRequest>(body);
                    var e = store.FindById<TestTaskBag>(nameof(TestTaskBag), req.Id);
                    if (e == null) return Err("测试包不存在：" + req.Id);
                    return Ok(ToTestPackage(e));
                }
                case "addtestpackage":
                {
                    var req = Deserialize<TestPackageAddRequest>(body);
                    if (req.ModuleId <= 0) return Err("ModuleId 不能为空");
                    if (string.IsNullOrWhiteSpace(req.PackageName)) return Err("PackageName 不能为空");
                    if (store.FindById<TestSite>(nameof(TestSite), req.ModuleId) == null) return Err("模块不存在：" + req.ModuleId);
                    var e = new TestTaskBag
                    {
                        SiteId = req.ModuleId,
                        BagName = req.PackageName,
                        TestEnvId = req.TestEnvironmentId ?? 0,
                        TestLoginId = req.TestLoginId ?? 0,
                        CaseId = req.TestCaseIds ?? new List<int>(),
                        OrderCaseId = req.OrderCaseIds ?? new List<int>(),
                        Corn = req.Cron
                    };
                    store.Insert(nameof(TestTaskBag), e);
                    return Ok(e.Id);
                }
                case "updatetestpackage":
                {
                    var req = Deserialize<TestPackageUpdateRequest>(body);
                    var e = store.FindById<TestTaskBag>(nameof(TestTaskBag), req.Id);
                    if (e == null) return Err("测试包不存在：" + req.Id);
                    if (req.ModuleId.HasValue) e.SiteId = req.ModuleId.Value;
                    if (req.PackageName != null) e.BagName = req.PackageName;
                    if (req.TestEnvironmentId.HasValue) e.TestEnvId = req.TestEnvironmentId.Value;
                    if (req.TestLoginId.HasValue) e.TestLoginId = req.TestLoginId.Value;
                    if (req.TestCaseIds != null) e.CaseId = req.TestCaseIds;
                    if (req.OrderCaseIds != null) e.OrderCaseId = req.OrderCaseIds;
                    if (req.Cron != null) e.Corn = req.Cron;
                    store.Update(nameof(TestTaskBag), e);
                    return Ok(ToTestPackage(e));
                }
                case "deletetestpackage":
                {
                    var req = Deserialize<IdRequest>(body);
                    return DeleteById<TestTaskBag>(nameof(TestTaskBag), req.Id, "测试包");
                }
                #endregion

                default:
                    return Err("未知接口：" + method);
            }
        }

        private ApiResponse DeleteById<T>(string tableName, int id, string displayName) where T : class, new()
        {
            var e = Store.FindById<T>(tableName, id);
            if (e == null)
            {
                return Err(displayName + "不存在：" + id);
            }
            Store.Delete<T>(tableName, id);
            return Ok(id);
        }

        private static T Deserialize<T>(JObject body) where T : new()
        {
            if (body == null)
            {
                return new T();
            }
            var value = body.ToObject<T>();
            if (value == null)
            {
                return new T();
            }
            return value;
        }

        private static object Page<T>(IEnumerable<T> all, ListRequest req, Func<T, bool> match)
        {
            var pidx = Math.Max(1, req.PageIndex <= 0 ? 1 : req.PageIndex);
            var psize = Math.Min(Math.Max(1, req.PageSize <= 0 ? 100 : req.PageSize), 500);
            var q = string.IsNullOrWhiteSpace(req.Keyword) ? all : all.Where(match);
            var list = q.ToList();
            return new PageData<T>
            {
                Total = list.Count,
                List = list.Skip((pidx - 1) * psize).Take(psize).ToList()
            };
        }

        private static object Page<T>(IEnumerable<T> all, ScriptListRequest req, Func<T, bool> match)
        {
            return Page(all, req.ToListRequest(), match);
        }

        private static object Page<T>(IEnumerable<T> all, EnvVarListRequest req, Func<T, bool> match)
        {
            return Page(all, req.ToListRequest(), match);
        }

        private static bool Match(string text, string keyword)
        {
            return string.IsNullOrWhiteSpace(keyword) || (text ?? string.Empty).IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static AppData ToApp(TestSource e)
        {
            return new AppData { Id = e.Id, AppName = e.SourceName, Desc = e.Desc };
        }

        private static ModuleData ToModule(TestSite e)
        {
            return new ModuleData { Id = e.Id, AppId = e.SourceId, Name = e.Name, CheckLoginCode = e.CheckLoginCode };
        }

        private static FunctionData ToFunction(TestPage e)
        {
            return new FunctionData { Id = e.Id, ModuleId = e.SiteId, Name = e.Name, Url = e.Url, Order = e.Order };
        }

        private static TestCaseDto ToTestCase(TestCase e)
        {
            return new TestCaseDto
            {
                Id = e.Id,
                FunctionId = e.PageId,
                CaseName = e.CaseName,
                Url = e.Url,
                Order = e.Order,
                WebMethod = e.WebMethod,
                BodyDataType = e.BodyDataType,
                ApplicationType = e.ApplicationType,
                AuthType = e.AuthType,
                Desc = e.Desc,
                EnvironmentId = e.ApiEnvId,
                OnlyUserId = e.OnlyUserId
            };
        }

        private static CaseDataPayload ToPayload(TestCaseData d)
        {
            if (d == null)
            {
                return new CaseDataPayload();
            }
            return new CaseDataPayload
            {
                Params = d.Params,
                Headers = d.Headers,
                FormDatas = d.FormDatas,
                XWWWFormUrlEncoded = d.XWWWFormUrlEncoded,
                Cookies = d.Cookies,
                Multipart_form_data = d.Multipart_form_data,
                RawText = d.RawText,
                BearToken = d.BearToken,
                ApiKeyName = d.ApiKeyName,
                ApiKeyValue = d.ApiKeyValue,
                ApiKeyAddTo = d.ApiKeyAddTo,
                BasicUserName = d.BasicUserName,
                BasicUserPwd = d.BasicUserPwd
            };
        }

        private static ScriptData ToScript(TestScript e)
        {
            return new ScriptData
            {
                Id = e.Id,
                AppId = e.SourceId,
                ModuleId = e.SiteId,
                ScriptName = e.ScriptName,
                Desc = e.Desc,
                Order = e.Order,
                Body = e.Body,
                Enable = e.Enable
            };
        }

        private static EnvironmentData ToEnvironment(TestEnv e)
        {
            return new EnvironmentData
            {
                Id = e.Id,
                ModuleId = e.SiteId,
                EnvironmentName = e.EnvName,
                EnvironmentDesc = e.EnvDesc,
                Used = e.Used
            };
        }

        private static EnvVarData ToEnvVar(TestEnvParam e)
        {
            return new EnvVarData
            {
                Id = e.Id,
                ModuleId = e.SiteId,
                EnvironmentId = e.EnvId,
                Name = e.Name,
                Value = e.Val
            };
        }

        private static TestPackageData ToTestPackage(TestTaskBag e)
        {
            return new TestPackageData
            {
                Id = e.Id,
                ModuleId = e.SiteId,
                PackageName = e.BagName,
                TestEnvironmentId = e.TestEnvId,
                TestLoginId = e.TestLoginId,
                TestCaseIds = e.CaseId,
                OrderCaseIds = e.OrderCaseId,
                Cron = e.Corn
            };
        }

        private static List<FieldInfoDto> DescribeFields(Type type)
        {
            var result = new List<FieldInfoDto>();
            if (type == null)
            {
                return result;
            }

            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(PageData<>))
            {
                type = type.GetGenericArguments()[0];
            }
            else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
            {
                type = type.GetGenericArguments()[0];
            }

            if (type.IsPrimitive || type == typeof(string) || type.IsEnum || type == typeof(decimal))
            {
                return result;
            }

            foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                result.Add(new FieldInfoDto
                {
                    Name = prop.Name,
                    Type = FriendlyTypeName(prop.PropertyType)
                });
            }
            return result;
        }

        private static string FriendlyTypeName(Type type)
        {
            if (type == null) return string.Empty;
            if (type == typeof(string)) return "string";
            if (type == typeof(int) || type == typeof(int?)) return "int";
            if (type == typeof(bool) || type == typeof(bool?)) return "bool";
            if (type == typeof(List<int>)) return "int[]";
            if (type.IsGenericType)
            {
                var inner = string.Join(",", type.GetGenericArguments().Select(FriendlyTypeName).ToArray());
                return type.Name.Split('`')[0] + "<" + inner + ">";
            }
            return type.Name;
        }
    }

    #region 通用 DTO / 文档

    public class ApiResponse
    {
        public bool Success { get; set; }
        public string Msg { get; set; }
        public object Data { get; set; }
    }

    public class PageData<T>
    {
        public int Total { get; set; }
        public List<T> List { get; set; }
    }

    public class EmptyRequest
    {
    }

    public class IdRequest
    {
        public int Id { get; set; }
    }

    public class ListRequest
    {
        public int ParentId { get; set; }
        public int PageIndex { get; set; }
        public int PageSize { get; set; }
        public string Keyword { get; set; }

        public ListRequest()
        {
            PageIndex = 1;
            PageSize = 100;
        }
    }

    public class ScriptListRequest
    {
        public int ParentId { get; set; }
        public int? AppId { get; set; }
        public int? ModuleId { get; set; }
        public int PageIndex { get; set; }
        public int PageSize { get; set; }
        public string Keyword { get; set; }

        public ScriptListRequest()
        {
            PageIndex = 1;
            PageSize = 100;
        }

        public ListRequest ToListRequest()
        {
            return new ListRequest
            {
                ParentId = ParentId,
                PageIndex = PageIndex,
                PageSize = PageSize,
                Keyword = Keyword
            };
        }
    }

    public class EnvVarListRequest
    {
        public int ParentId { get; set; }
        public int? ModuleId { get; set; }
        public int? EnvironmentId { get; set; }
        public int PageIndex { get; set; }
        public int PageSize { get; set; }
        public string Keyword { get; set; }

        public EnvVarListRequest()
        {
            PageIndex = 1;
            PageSize = 100;
        }

        public ListRequest ToListRequest()
        {
            return new ListRequest
            {
                ParentId = ParentId,
                PageIndex = PageIndex,
                PageSize = PageSize,
                Keyword = Keyword
            };
        }
    }

    public class ApiDocDetailRequest
    {
        public string Name { get; set; }
    }

    public class MethodBrief
    {
        public string Name { get; set; }
        public string Desc { get; set; }
        public string RequestType { get; set; }
    }

    public class ApiDocDetail
    {
        public string Name { get; set; }
        public string Desc { get; set; }
        public string RequestType { get; set; }
        public string ResponseType { get; set; }
        public List<FieldInfoDto> RequestFields { get; set; }
        public List<FieldInfoDto> ResponseFields { get; set; }
    }

    public class FieldInfoDto
    {
        public string Name { get; set; }
        public string Type { get; set; }
    }

    internal class MethodDoc
    {
        public MethodDoc(string name, string desc, Type requestType, Type responseType, bool allowGet)
        {
            Name = name;
            Desc = desc;
            RequestType = requestType;
            ResponseType = responseType;
            AllowGet = allowGet;
        }

        public string Name { get; private set; }
        public string Desc { get; private set; }
        public Type RequestType { get; private set; }
        public Type ResponseType { get; private set; }
        public bool AllowGet { get; private set; }
    }

    #endregion

    #region 实体 DTO

    public class AppData
    {
        public int Id { get; set; }
        public string AppName { get; set; }
        public string Desc { get; set; }
    }

    public class AppAddRequest
    {
        public string AppName { get; set; }
        public string Desc { get; set; }
    }

    public class AppUpdateRequest
    {
        public int Id { get; set; }
        public string AppName { get; set; }
        public string Desc { get; set; }
    }

    public class ModuleData
    {
        public int Id { get; set; }
        public int AppId { get; set; }
        public string Name { get; set; }
        public string CheckLoginCode { get; set; }
    }

    public class ModuleAddRequest
    {
        public int AppId { get; set; }
        public string Name { get; set; }
        public string CheckLoginCode { get; set; }
    }

    public class ModuleUpdateRequest
    {
        public int Id { get; set; }
        public int? AppId { get; set; }
        public string Name { get; set; }
        public string CheckLoginCode { get; set; }
    }

    public class FunctionData
    {
        public int Id { get; set; }
        public int ModuleId { get; set; }
        public string Name { get; set; }
        public string Url { get; set; }
        public int Order { get; set; }
    }

    public class FunctionAddRequest
    {
        public int ModuleId { get; set; }
        public string Name { get; set; }
        public string Url { get; set; }
        public int Order { get; set; }
    }

    public class FunctionUpdateRequest
    {
        public int Id { get; set; }
        public int? ModuleId { get; set; }
        public string Name { get; set; }
        public string Url { get; set; }
        public int? Order { get; set; }
    }

    public class TestCaseDto
    {
        public int Id { get; set; }
        public int FunctionId { get; set; }
        public string CaseName { get; set; }
        public string Url { get; set; }
        public int Order { get; set; }
        public WebMethod WebMethod { get; set; }
        public BodyDataType BodyDataType { get; set; }
        public ApplicationType ApplicationType { get; set; }
        public AuthType AuthType { get; set; }
        public string Desc { get; set; }
        public int EnvironmentId { get; set; }
        public int OnlyUserId { get; set; }
    }

    public class TestCaseAddRequest
    {
        public int FunctionId { get; set; }
        public string CaseName { get; set; }
        public string Url { get; set; }
        public int Order { get; set; }
        public WebMethod? WebMethod { get; set; }
        public BodyDataType? BodyDataType { get; set; }
        public ApplicationType? ApplicationType { get; set; }
        public AuthType? AuthType { get; set; }
        public string Desc { get; set; }
        public int? EnvironmentId { get; set; }
        public int? OnlyUserId { get; set; }
    }

    public class TestCaseUpdateRequest
    {
        public int Id { get; set; }
        public int? FunctionId { get; set; }
        public string CaseName { get; set; }
        public string Url { get; set; }
        public int? Order { get; set; }
        public WebMethod? WebMethod { get; set; }
        public BodyDataType? BodyDataType { get; set; }
        public ApplicationType? ApplicationType { get; set; }
        public AuthType? AuthType { get; set; }
        public string Desc { get; set; }
        public int? EnvironmentId { get; set; }
        public int? OnlyUserId { get; set; }
    }

    public class CaseDataDto
    {
        public int TestCaseId { get; set; }
        public string TestCode { get; set; }
        public string ValidCode { get; set; }
        public CaseDataPayload Data { get; set; }
    }

    public class SaveCaseDataRequest
    {
        public int TestCaseId { get; set; }
        public string TestCode { get; set; }
        public string ValidCode { get; set; }
        public CaseDataPayload Data { get; set; }
    }

    public class CaseDataPayload
    {
        public List<ParamInfo> Params { get; set; }
        public List<ParamInfo> Headers { get; set; }
        public List<ParamInfo> FormDatas { get; set; }
        public List<ParamInfo> XWWWFormUrlEncoded { get; set; }
        public List<ParamInfo> Cookies { get; set; }
        public List<ParamInfo> Multipart_form_data { get; set; }
        public string RawText { get; set; }
        public string BearToken { get; set; }
        public string ApiKeyName { get; set; }
        public string ApiKeyValue { get; set; }
        public int? ApiKeyAddTo { get; set; }
        public string BasicUserName { get; set; }
        public string BasicUserPwd { get; set; }
    }

    public class ScriptData
    {
        public int Id { get; set; }
        public int AppId { get; set; }
        public int ModuleId { get; set; }
        public string ScriptName { get; set; }
        public string Desc { get; set; }
        public int Order { get; set; }
        public string Body { get; set; }
        public bool Enable { get; set; }
    }

    public class ScriptAddRequest
    {
        public int AppId { get; set; }
        public int ModuleId { get; set; }
        public string ScriptName { get; set; }
        public string Desc { get; set; }
        public int Order { get; set; }
        public string Body { get; set; }
        public bool? Enable { get; set; }
    }

    public class ScriptUpdateRequest
    {
        public int Id { get; set; }
        public int? AppId { get; set; }
        public int? ModuleId { get; set; }
        public string ScriptName { get; set; }
        public string Desc { get; set; }
        public int? Order { get; set; }
        public string Body { get; set; }
        public bool? Enable { get; set; }
    }

    public class EnvironmentData
    {
        public int Id { get; set; }
        public int ModuleId { get; set; }
        public string EnvironmentName { get; set; }
        public string EnvironmentDesc { get; set; }
        public bool Used { get; set; }
    }

    public class EnvironmentAddRequest
    {
        public int ModuleId { get; set; }
        public string EnvironmentName { get; set; }
        public string EnvironmentDesc { get; set; }
        public bool? Used { get; set; }
    }

    public class EnvironmentUpdateRequest
    {
        public int Id { get; set; }
        public int? ModuleId { get; set; }
        public string EnvironmentName { get; set; }
        public string EnvironmentDesc { get; set; }
        public bool? Used { get; set; }
    }

    public class EnvVarData
    {
        public int Id { get; set; }
        public int ModuleId { get; set; }
        public int EnvironmentId { get; set; }
        public string Name { get; set; }
        public string Value { get; set; }
    }

    public class EnvVarAddRequest
    {
        public int? ModuleId { get; set; }
        public int EnvironmentId { get; set; }
        public string Name { get; set; }
        public string Value { get; set; }
    }

    public class EnvVarUpdateRequest
    {
        public int Id { get; set; }
        public int? ModuleId { get; set; }
        public int? EnvironmentId { get; set; }
        public string Name { get; set; }
        public string Value { get; set; }
    }

    public class TestPackageData
    {
        public int Id { get; set; }
        public int ModuleId { get; set; }
        public string PackageName { get; set; }
        public int TestEnvironmentId { get; set; }
        public int TestLoginId { get; set; }
        public List<int> TestCaseIds { get; set; }
        public List<int> OrderCaseIds { get; set; }
        public string Cron { get; set; }
    }

    public class TestPackageAddRequest
    {
        public int ModuleId { get; set; }
        public string PackageName { get; set; }
        public int? TestEnvironmentId { get; set; }
        public int? TestLoginId { get; set; }
        public List<int> TestCaseIds { get; set; }
        public List<int> OrderCaseIds { get; set; }
        public string Cron { get; set; }
    }

    public class TestPackageUpdateRequest
    {
        public int Id { get; set; }
        public int? ModuleId { get; set; }
        public string PackageName { get; set; }
        public int? TestEnvironmentId { get; set; }
        public int? TestLoginId { get; set; }
        public List<int> TestCaseIds { get; set; }
        public List<int> OrderCaseIds { get; set; }
        public string Cron { get; set; }
    }

    #endregion
}
