using AutoTest.Data;
using AutoTest.Domain.Entity;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace AutoTest.BizTests
{
    /// <summary>
    /// 影子目录的目录结构和增量同步测试：用内存 store + 临时根目录，
    /// 通过 ShadowStore 走和界面完全相同的写入口。
    /// </summary>
    [TestClass]
    public class ShadowWorkspaceTests
    {
        private string _root;
        private InMemoryStore _inner;
        private ShadowStore _store;

        [TestInitialize]
        public void Init()
        {
            _root = Path.Combine(Path.GetTempPath(), "shadow-root-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);

            ShadowWorkspace.Configure(_root, true);
            _inner = new InMemoryStore();
            _store = new ShadowStore(_inner);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { ShadowWorkspace.Configure(string.Empty, false); } catch { }
            try { if (File.Exists(ShadowWorkspace.ConfigFilePath)) File.Delete(ShadowWorkspace.ConfigFilePath); } catch { }
            try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
        }

        [TestMethod]
        public void 按树结构生成用例和脚本()
        {
            var source = AddSource("应用A");
            var site = AddSite(source.Id, "模块B");
            var page = AddPage(site.Id, "功能C");
            var testCase = AddCase(page.Id, "用例D", "var a = 1;", "if (a != 1) throw new Exception();");
            var script = AddScript(source.Id, site.Id, "脚本E", "var b = 2;");

            var caseDir = Path.Combine(_root, "应用A", "模块B", "功能C", "用例D");
            Assert.IsTrue(File.Exists(Path.Combine(_root, "应用A", "_应用信息.md")), "应用信息不存在");
            Assert.IsTrue(File.Exists(Path.Combine(_root, "应用A", "模块B", "_模块信息.md")), "模块信息不存在");
            Assert.IsTrue(File.Exists(Path.Combine(_root, "应用A", "模块B", "功能C", "_功能信息.md")), "功能信息不存在");
            Assert.IsTrue(File.Exists(Path.Combine(caseDir, "用例.md")), "用例说明不存在");
            Assert.AreEqual("var a = 1;", File.ReadAllText(Path.Combine(caseDir, "TestCode.cs")));
            Assert.IsTrue(File.Exists(Path.Combine(caseDir, "ValidCode.cs")));

            var caseMd = File.ReadAllText(Path.Combine(caseDir, "用例.md"));
            StringAssert.Contains(caseMd, "用例ID");
            StringAssert.Contains(caseMd, testCase.Id.ToString());
            StringAssert.Contains(caseMd, "功能ID");
            StringAssert.Contains(caseMd, page.Id.ToString());

            var scriptBase = Path.Combine(_root, "应用A", "模块B", "脚本", "脚本E");
            Assert.AreEqual("var b = 2;", File.ReadAllText(scriptBase + ".cs"));
            StringAssert.Contains(File.ReadAllText(scriptBase + ".md"), script.Id.ToString());
        }

        [TestMethod]
        public void 用例改名和换功能会迁移目录()
        {
            var source = AddSource("应用A");
            var site = AddSite(source.Id, "模块B");
            var page1 = AddPage(site.Id, "功能C");
            var page2 = AddPage(site.Id, "功能D");
            var testCase = AddCase(page1.Id, "用例D", "var a = 1;", null);

            var oldDir = Path.Combine(_root, "应用A", "模块B", "功能C", "用例D");
            Assert.IsTrue(Directory.Exists(oldDir));

            testCase.CaseName = "用例改名";
            _store.Update(nameof(TestCase), testCase);
            Assert.IsFalse(Directory.Exists(oldDir), "旧目录没有迁移");
            var renamedDir = Path.Combine(_root, "应用A", "模块B", "功能C", "用例改名");
            Assert.IsTrue(Directory.Exists(renamedDir), "新目录不存在");

            testCase.PageId = page2.Id;
            _store.Update(nameof(TestCase), testCase);
            Assert.IsFalse(Directory.Exists(renamedDir), "换功能后旧目录还在");
            Assert.IsTrue(Directory.Exists(Path.Combine(_root, "应用A", "模块B", "功能D", "用例改名")), "换功能后目录不对");
        }

        [TestMethod]
        public void 重名用例自动加序号且删除后清理()
        {
            var source = AddSource("应用A");
            var site = AddSite(source.Id, "模块B");
            var page = AddPage(site.Id, "功能C");
            var first = AddCase(page.Id, "同名用例", "var a = 1;", null);
            var second = AddCase(page.Id, "同名用例", "var a = 2;", null);

            var firstDir = Path.Combine(_root, "应用A", "模块B", "功能C", "同名用例");
            var secondDir = Path.Combine(_root, "应用A", "模块B", "功能C", "同名用例 (2)");
            Assert.IsTrue(Directory.Exists(firstDir));
            Assert.IsTrue(Directory.Exists(secondDir));
            Assert.AreEqual("var a = 1;", File.ReadAllText(Path.Combine(firstDir, "TestCode.cs")));
            Assert.AreEqual("var a = 2;", File.ReadAllText(Path.Combine(secondDir, "TestCode.cs")));

            _store.Delete<TestCase>(nameof(TestCase), first.Id);
            Assert.IsFalse(Directory.Exists(firstDir), "删除后目录还在");
            Assert.IsTrue(Directory.Exists(secondDir), "误删了另一个重名用例");
        }

        [TestMethod]
        public void 清空校验代码会删除ValidCode文件()
        {
            var source = AddSource("应用A");
            var site = AddSite(source.Id, "模块B");
            var page = AddPage(site.Id, "功能C");
            var testCase = AddCase(page.Id, "用例D", "var a = 1;", "return true;");

            var validPath = Path.Combine(_root, "应用A", "模块B", "功能C", "用例D", "ValidCode.cs");
            Assert.IsTrue(File.Exists(validPath));

            testCase.ValidCode = string.Empty;
            _store.Update(nameof(TestCase), testCase);
            Assert.IsFalse(File.Exists(validPath), "清空 ValidCode 后文件还在");
        }

        [TestMethod]
        public void 模块改名会带走整个子树()
        {
            var source = AddSource("应用A");
            var site = AddSite(source.Id, "模块B");
            var page = AddPage(site.Id, "功能C");
            AddCase(page.Id, "用例D", "var a = 1;", null);

            site.Name = "模块改名";
            _store.Update(nameof(TestSite), site);

            Assert.IsFalse(Directory.Exists(Path.Combine(_root, "应用A", "模块B")), "旧模块目录还在");
            Assert.IsTrue(File.Exists(Path.Combine(_root, "应用A", "模块改名", "功能C", "用例D", "TestCode.cs")),
                "模块改名后用例没有跟过去");
        }

        [TestMethod]
        public void 用例子表的增删改都会刷新用例文件()
        {
            var source = AddSource("应用A");
            var site = AddSite(source.Id, "模块B");
            var page = AddPage(site.Id, "功能C");
            var testCase = AddCase(page.Id, "用例D", "var a = 1;", null);
            var caseMdPath = Path.Combine(_root, "应用A", "模块B", "功能C", "用例D", "用例.md");

            // 请求参数 / 请求头
            var data = new TestCaseData
            {
                TestCaseId = testCase.Id,
                Params = new List<ParamInfo>
                {
                    new ParamInfo { Name = "入参1", Value = "值1", Desc = "说明" }
                },
                Headers = new List<ParamInfo>
                {
                    new ParamInfo { Name = "头1", Value = "值2" }
                }
            };
            _store.Insert(nameof(TestCaseData), data);
            var md = File.ReadAllText(caseMdPath);
            StringAssert.Contains(md, "入参1");
            StringAssert.Contains(md, "头1");

            // 接口参数定义 / 忽略地址
            _store.Insert(nameof(TestCaseParam), new TestCaseParam
            {
                TestCaseId = testCase.Id,
                Name = "订单号",
                Type = 1,
                IsRequried = true,
                Desc = "出参说明"
            });
            _store.Insert(nameof(TestCaseUrlConfig), new TestCaseUrlConfig
            {
                TestCaseId = testCase.Id,
                IgnoreUrls = new List<string> { "http://ignore.me" }
            });
            md = File.ReadAllText(caseMdPath);
            StringAssert.Contains(md, "订单号");
            StringAssert.Contains(md, "http://ignore.me");

            // 拦截配置新增后删除
            var intercept = new RequestInterceptConfig
            {
                TestCaseId = testCase.Id,
                MatchUrl = "http://intercept.me",
                Enabled = true
            };
            _store.Insert(nameof(RequestInterceptConfig), intercept);
            StringAssert.Contains(File.ReadAllText(caseMdPath), "http://intercept.me");
            _store.Delete<RequestInterceptConfig>(nameof(RequestInterceptConfig), intercept.Id);
            Assert.IsFalse(File.ReadAllText(caseMdPath).Contains("http://intercept.me"), "删除拦截配置后用例文件没更新");
        }

        [TestMethod]
        public void 脚本改名移动和删除会同步()
        {
            var source = AddSource("应用A");
            var site = AddSite(source.Id, "模块B");
            var script = AddScript(source.Id, site.Id, "脚本E", "var b = 2;");

            var basePath = Path.Combine(_root, "应用A", "模块B", "脚本", "脚本E");
            Assert.IsTrue(File.Exists(basePath + ".cs"));

            script.ScriptName = "脚本改名";
            _store.Update(nameof(TestScript), script);
            Assert.IsFalse(File.Exists(basePath + ".cs"), "旧脚本文件还在");
            var renamed = Path.Combine(_root, "应用A", "模块B", "脚本", "脚本改名");
            Assert.AreEqual("var b = 2;", File.ReadAllText(renamed + ".cs"));

            script.SiteId = 0;
            _store.Update(nameof(TestScript), script);
            Assert.IsFalse(File.Exists(renamed + ".cs"), "移到应用级后旧文件还在");
            var appLevel = Path.Combine(_root, "应用A", "脚本", "脚本改名");
            Assert.IsTrue(File.Exists(appLevel + ".cs"), "应用级脚本没有生成");

            _store.Delete<TestScript>(nameof(TestScript), script.Id);
            Assert.IsFalse(File.Exists(appLevel + ".cs"), "删除脚本后文件还在");
            Assert.IsFalse(File.Exists(appLevel + ".md"), "删除脚本后说明文件还在");
        }

        [TestMethod]
        public void 环境和测试包会同步()
        {
            var source = AddSource("应用A");
            var site = AddSite(source.Id, "模块B");

            var env = new TestEnv { SiteId = site.Id, EnvName = "测试环境", EnvDesc = "说明", Used = true };
            _store.Insert(nameof(TestEnv), env);
            _store.Insert(nameof(TestEnvParam), new TestEnvParam { SiteId = site.Id, EnvId = env.Id, Name = "host", Val = "127.0.0.1" });
            var envPath = Path.Combine(_root, "应用A", "模块B", "环境", "测试环境.md");
            Assert.IsTrue(File.Exists(envPath));
            StringAssert.Contains(File.ReadAllText(envPath), "127.0.0.1");

            var bag = new TestTaskBag
            {
                SiteId = site.Id,
                BagName = "冒烟包",
                TestEnvId = env.Id,
                CaseId = new List<int>()
            };
            _store.Insert(nameof(TestTaskBag), bag);
            Assert.IsTrue(File.Exists(Path.Combine(_root, "应用A", "模块B", "测试包", "冒烟包.md")));

            env.EnvName = "环境改名";
            _store.Update(nameof(TestEnv), env);
            Assert.IsFalse(File.Exists(envPath), "旧环境文件还在");
            Assert.IsTrue(File.Exists(Path.Combine(_root, "应用A", "模块B", "环境", "环境改名.md")));

            _store.Delete<TestEnv>(nameof(TestEnv), env.Id);
            Assert.IsFalse(File.Exists(Path.Combine(_root, "应用A", "模块B", "环境", "环境改名.md")));
        }

        [TestMethod]
        public void 全量重建会生成README()
        {
            var source = AddSource("应用A");
            var site = AddSite(source.Id, "模块B");
            var page = AddPage(site.Id, "功能C");
            AddCase(page.Id, "用例D", "var a = 1;", null);

            // 直接走生产用的 RebuildCore（反射传入测试 store），避免初始化全局 DataStoreSwitcher
            var method = typeof(ShadowWorkspace).GetMethod("RebuildCore", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(method, "RebuildCore 不存在");
            method.Invoke(null, new object[] { _store });

            var readmePath = Path.Combine(_root, "README.md");
            Assert.IsTrue(File.Exists(readmePath), "README 没有生成");
            var readme = File.ReadAllText(readmePath);
            StringAssert.Contains(readme, "只读");
            StringAssert.Contains(readme, "应用(TestSource)");
            Assert.IsTrue(File.Exists(Path.Combine(_root, "API开发指导.md")), "API开发指导 没有生成");
            Assert.IsTrue(File.Exists(Path.Combine(_root, "应用A", "模块B", "功能C", "用例D", "TestCode.cs")),
                "重建后用例文件不存在");
        }

        [TestMethod]
        public void API接口写入后会同步影子目录()
        {
            var handler = new AutoTest.Biz.SimulateServer.DataApiHandler(_store);
            var dispatch = typeof(AutoTest.Biz.SimulateServer.DataApiHandler)
                .GetMethod("Dispatch", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(dispatch, "Dispatch 不存在");

            // 新增应用
            var addApp = InvokeApi(dispatch, handler, "addapp", "{\"AppName\":\"API应用\",\"Desc\":\"说明\"}");
            Assert.IsTrue(addApp.Success, addApp.Msg);
            var appId = Convert.ToInt32(addApp.Data);
            Assert.IsTrue(File.Exists(Path.Combine(_root, "API应用", "_应用信息.md")), "接口新增应用后影子目录没更新");

            // 新增模块 + 功能 + 用例
            var addModule = InvokeApi(dispatch, handler, "addmodule", "{\"AppId\":" + appId + ",\"Name\":\"模块A\"}");
            Assert.IsTrue(addModule.Success, addModule.Msg);
            var moduleId = Convert.ToInt32(addModule.Data);

            var addFunction = InvokeApi(dispatch, handler, "addfunction", "{\"ModuleId\":" + moduleId + ",\"Name\":\"功能A\"}");
            Assert.IsTrue(addFunction.Success, addFunction.Msg);
            var functionId = Convert.ToInt32(addFunction.Data);

            var addCase = InvokeApi(dispatch, handler, "addtestcase",
                "{\"FunctionId\":" + functionId + ",\"CaseName\":\"用例A\",\"Desc\":\"说明\"}");
            Assert.IsTrue(addCase.Success, addCase.Msg);
            var caseId = Convert.ToInt32(addCase.Data);

            // 保存用例代码：影子目录里 TestCode.cs 应更新
            var save = InvokeApi(dispatch, handler, "savetestcasedata",
                "{\"TestCaseId\":" + caseId + ",\"TestCode\":\"var x = 1;\",\"Data\":{\"Params\":[{\"Name\":\"p1\",\"Value\":\"v1\"}]}}");
            Assert.IsTrue(save.Success, save.Msg);

            var caseDir = Path.Combine(_root, "API应用", "模块A", "功能A", "用例A");
            Assert.AreEqual("var x = 1;", File.ReadAllText(Path.Combine(caseDir, "TestCode.cs")));
            StringAssert.Contains(File.ReadAllText(Path.Combine(caseDir, "用例.md")), "p1");

            // 改名
            var update = InvokeApi(dispatch, handler, "updatetestcase",
                "{\"Id\":" + caseId + ",\"CaseName\":\"用例改名\"}");
            Assert.IsTrue(update.Success, update.Msg);
            Assert.IsFalse(Directory.Exists(caseDir), "改名后旧目录还在");
            Assert.IsTrue(Directory.Exists(Path.Combine(_root, "API应用", "模块A", "功能A", "用例改名")));

            // 接口清单
            var doc = InvokeApi(dispatch, handler, "apidoc", "{}");
            Assert.IsTrue(doc.Success, doc.Msg);
        }

        private static AutoTest.Biz.SimulateServer.ApiResponse InvokeApi(MethodInfo dispatch, object handler, string method, string json)
        {
            return (AutoTest.Biz.SimulateServer.ApiResponse)dispatch.Invoke(handler, new object[]
            {
                method,
                Newtonsoft.Json.Linq.JObject.Parse(json)
            });
        }

        private TestSource AddSource(string name)
        {
            var entity = new TestSource { SourceName = name };
            _store.Insert(nameof(TestSource), entity);
            return entity;
        }

        private TestSite AddSite(int sourceId, string name)
        {
            var entity = new TestSite { SourceId = sourceId, Name = name };
            _store.Insert(nameof(TestSite), entity);
            return entity;
        }

        private TestPage AddPage(int siteId, string name)
        {
            var entity = new TestPage { SiteId = siteId, Name = name };
            _store.Insert(nameof(TestPage), entity);
            return entity;
        }

        private TestCase AddCase(int pageId, string name, string testCode, string validCode)
        {
            var entity = new TestCase
            {
                PageId = pageId,
                CaseName = name,
                TestCode = testCode,
                ValidCode = validCode
            };
            _store.Insert(nameof(TestCase), entity);
            return entity;
        }

        private TestScript AddScript(int sourceId, int siteId, string name, string body)
        {
            var entity = new TestScript
            {
                SourceId = sourceId,
                SiteId = siteId,
                ScriptName = name,
                Body = body
            };
            _store.Insert(nameof(TestScript), entity);
            return entity;
        }

        /// <summary>
        /// 内存版 IDataStore：测试不依赖 SQLite 运行时，行为对齐真实 store（Insert 回填 Id）。
        /// </summary>
        private sealed class InMemoryStore : IDataStore
        {
            private readonly Dictionary<string, List<object>> _tables = new Dictionary<string, List<object>>();
            private int _nextId = 1;

            private List<object> Table(string tableName)
            {
                List<object> list;
                if (!_tables.TryGetValue(tableName, out list))
                {
                    list = new List<object>();
                    _tables[tableName] = list;
                }
                return list;
            }

            private static int GetId(object entity)
            {
                var prop = entity.GetType().GetProperty("Id");
                if (prop == null) return 0;
                var val = prop.GetValue(entity);
                return val == null ? 0 : Convert.ToInt32(val);
            }

            private static void SetId(object entity, int id)
            {
                var prop = entity.GetType().GetProperty("Id");
                if (prop != null) prop.SetValue(entity, id);
            }

            public T FindById<T>(string tableName, int id) where T : class, new()
            {
                return Table(tableName).OfType<T>().FirstOrDefault(p => GetId(p) == id);
            }

            public T Find<T>(string tableName, int id) where T : class, new()
            {
                return FindById<T>(tableName, id);
            }

            public IEnumerable<T> Find<T>(string tableName, string indexName, object[] keys) where T : class, new()
            {
                return Enumerable.Empty<T>();
            }

            public IEnumerable<T> Find<T>(string tableName, Func<T, bool> predicate) where T : class, new()
            {
                return Table(tableName).OfType<T>().Where(predicate).ToList();
            }

            public IEnumerable<T> FindBatch<T>(string tableName, IEnumerable<object> keys) where T : class, new()
            {
                var ids = new HashSet<int>((keys ?? Enumerable.Empty<object>()).Select(k => Convert.ToInt32(k)));
                return Table(tableName).OfType<T>().Where(p => ids.Contains(GetId(p))).ToList();
            }

            public long Count(string tableName, string indexName, object[] keys)
            {
                return Table(tableName).Count;
            }

            public IEnumerable<T> Scan<T>(string tableName, string indexName, object[] endKeys, object[] startKeys, int pageIndex, int pageSize, ref long total) where T : class, new()
            {
                var list = Table(tableName).OfType<T>().ToList();
                total = list.Count;
                return list;
            }

            public void Delete<T>(string tableName, int id) where T : class, new()
            {
                Table(tableName).RemoveAll(p => GetId(p) == id);
            }

            public IEnumerable<T> List<T>(string tableName, int pageIndex, int pageSize) where T : class, new()
            {
                return Table(tableName).OfType<T>().OrderBy(GetId).ToList();
            }

            public void Insert<T>(string tableName, T entity) where T : class, new()
            {
                if (GetId(entity) <= 0)
                {
                    SetId(entity, _nextId++);
                }
                Table(tableName).Add(entity);
            }

            public void InsertBatch<T>(string tableName, IEnumerable<T> entities) where T : class, new()
            {
                if (entities == null) return;
                foreach (var entity in entities) Insert(tableName, entity);
            }

            public void Update<T>(string tableName, T entity) where T : class, new()
            {
                var list = Table(tableName);
                var id = GetId(entity);
                var index = list.FindIndex(p => GetId(p) == id);
                if (index >= 0) list[index] = entity; else list.Add(entity);
            }

            public void Upsert<T>(string tableName, T entity) where T : class, new()
            {
                if (GetId(entity) > 0 && Table(tableName).Any(p => GetId(p) == GetId(entity)))
                {
                    Update(tableName, entity);
                }
                else
                {
                    Insert(tableName, entity);
                }
            }

            public void Init()
            {
            }
        }
    }
}
