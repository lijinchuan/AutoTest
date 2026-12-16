using AutoTest.Domain.Entity;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace AutoTest.Data
{
    /// <summary>
    /// 影子目录：把库里的左侧树、用例、脚本、环境、测试包镜像成一份只读的磁盘目录，
    /// 供 AI 直接读取。库写入后由 <see cref="ShadowStore"/> 触发增量同步，影子目录随即更新。
    ///
    /// 一致性约定：
    /// - 所有库写入（界面保存、远程控制、导入）都经过 <see cref="ShadowStore"/>，因此都会同步；
    /// - 目录按左侧树：应用/模块/功能/用例，模块下还有脚本/环境/测试包；
    /// - 每个文件里带实体 ID，方便按 ID 定位数据；
    /// - 影子目录是派生数据，随时可以全量重建；不要在目录里手工放东西。
    ///
    /// 重命名、移动、删除通过隐藏索引 .shadow-index.json 记录“实体 Id → 当前相对路径”，
    /// 靠它迁移/清理旧路径，避免留下孤儿目录误导 AI。
    /// </summary>
    public static class ShadowWorkspace
    {
        private const string ConfigFileName = "shadow-workspace.json";
        private const string IndexFileName = ".shadow-index.json";
        private const string MarkerFileName = ".shadow-root";
        private const string ReadmeFileName = "README.md";
        private const string ApiGuideFileName = "API开发指导.md";

        private static readonly object _sync = new object();
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        private static ShadowConfig _config = new ShadowConfig();
        private static ShadowIndex _index;
        private static bool _indexLoaded;
        private static bool _indexValid;

        /// <summary>影子目录的配置文件（和 keywords.json 一样放在程序目录，便于整个目录拷贝）</summary>
        public static string ConfigFilePath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ConfigFileName); }
        }

        public static bool Enabled
        {
            get { lock (_sync) { return _config.Enabled; } }
        }

        public static string Root
        {
            get { lock (_sync) { return _config.Root; } }
        }

        /// <summary>
        /// 启动时读配置。只读配置，不做重建；重建由 <see cref="RebuildInBackground"/> 负责。
        /// </summary>
        public static void LoadConfig()
        {
            lock (_sync)
            {
                _config = new ShadowConfig();
                try
                {
                    if (File.Exists(ConfigFilePath))
                    {
                        var json = File.ReadAllText(ConfigFilePath, Encoding.UTF8);
                        var cfg = JsonConvert.DeserializeObject<ShadowConfig>(json);
                        if (cfg != null)
                        {
                            _config.Enabled = cfg.Enabled;
                            _config.Root = NormalizeRoot(cfg.Root);
                        }
                    }
                }
                catch
                {
                    // 配置坏了就当没启用，不能影响程序启动
                    _config = new ShadowConfig();
                }

                _index = null;
                _indexLoaded = false;
                _indexValid = false;
            }
        }

        /// <summary>
        /// 保存开关和根目录。是否重建由调用方决定（界面上的“保存并重建”会再调 Rebuild）。
        /// </summary>
        public static void Configure(string root, bool enabled)
        {
            lock (_sync)
            {
                var normalized = NormalizeRoot(root);
                if (enabled)
                {
                    ValidateRoot(normalized);
                }

                _config = new ShadowConfig
                {
                    Enabled = enabled,
                    Root = normalized
                };

                _index = null;
                _indexLoaded = false;
                _indexValid = false;

                var json = JsonConvert.SerializeObject(_config, Formatting.Indented);
                WriteAtomic(ConfigFilePath, json);
            }
        }

        /// <summary>启用状态下按当前库全量重建；失败只记日志，不弹窗打扰。</summary>
        public static void RebuildInBackground()
        {
            if (!Enabled)
            {
                return;
            }

            Task.Run(new Action(() =>
            {
                try
                {
                    Rebuild();
                }
                catch (Exception ex)
                {
                    try
                    {
                        LJC.FrameWorkV3.LogManager.LogHelper.Instance.Error("影子目录重建失败", ex);
                    }
                    catch
                    {
                    }
                }
            }));
        }

        /// <summary>
        /// 按当前库全量重建影子目录（同步）。会清空受管根目录后重写，
        /// 根目录必须为空或带有 .shadow-root 标记（防止误清用户目录）。
        /// </summary>
        public static void Rebuild()
        {
            if (!Enabled)
            {
                return;
            }

            var store = DataStoreSwitcher.Current;
            if (store == null)
            {
                return;
            }

            lock (_sync)
            {
                RebuildCore(store);
            }
        }

        /// <summary>
        /// 切库后调用：旧索引对应旧库的实体 Id，不能再拿来迁移文件。
        /// 下一次写入或 <see cref="RebuildInBackground"/> 会按新库全量重建。
        /// </summary>
        public static void InvalidateForDatabaseSwitch()
        {
            lock (_sync)
            {
                _index = null;
                _indexLoaded = false;
                _indexValid = false;
            }
        }

        /// <summary>供界面显示当前状态。</summary>
        public static string GetStatusText()
        {
            lock (_sync)
            {
                if (!_config.Enabled)
                {
                    return "未启用";
                }

                return "已启用：" + _config.Root;
            }
        }

        #region 写入通知（由 ShadowStore 调用）

        internal static void OnInsertOrUpdate(IDataStore store, string tableName, object entity)
        {
            if (entity == null || !Enabled || !IsRelevantTable(tableName))
            {
                return;
            }

            lock (_sync)
            {
                try
                {
                    if (!EnsureIndexForWrite(store))
                    {
                        return;
                    }

                    DispatchSync(store, tableName, entity, GetEntityId(entity));
                    SaveIndex();
                }
                catch (Exception ex)
                {
                    LogError("影子目录增量同步失败：" + tableName, ex);
                }
            }
        }

        internal static void OnDelete(IDataStore store, string tableName, Type entityType, object oldEntity, int id)
        {
            if (!Enabled || !IsRelevantTable(tableName))
            {
                return;
            }

            lock (_sync)
            {
                try
                {
                    if (!EnsureIndexForWrite(store))
                    {
                        return;
                    }

                    DispatchDelete(store, tableName, oldEntity, id);
                    SaveIndex();
                }
                catch (Exception ex)
                {
                    LogError("影子目录删除同步失败：" + tableName, ex);
                }
            }
        }

        /// <summary>
        /// 索引不存在/失效时先全量重建一次，避免增量同步把文件写到错误的重名目录里。
        /// 重建会顺带包含当前这次写入，所以返回 false 表示调用方不需要再做增量。
        /// </summary>
        private static bool EnsureIndexForWrite(IDataStore store)
        {
            if (!_indexLoaded)
            {
                LoadIndex();
            }

            if (!_indexValid)
            {
                RebuildCore(store);
                return false;
            }

            return true;
        }

        private static bool IsRelevantTable(string tableName)
        {
            switch (tableName)
            {
                case nameof(TestSource):
                case nameof(TestSite):
                case nameof(TestPage):
                case nameof(TestCase):
                case nameof(TestScript):
                case nameof(TestEnv):
                case nameof(TestEnvParam):
                case nameof(TestTaskBag):
                case nameof(TestCaseData):
                case nameof(TestCaseSetting):
                case nameof(TestCaseParam):
                case nameof(TestCaseUrlConfig):
                case nameof(APIDoc):
                case nameof(TestCaseDocExample):
                case nameof(RequestInterceptConfig):
                    return true;
                default:
                    return false;
            }
        }

        private static void DispatchSync(IDataStore store, string tableName, object entity, int id)
        {
            switch (tableName)
            {
                case nameof(TestSource):
                    SyncNode(store, NodeKind.Source, id);
                    break;
                case nameof(TestSite):
                    SyncNode(store, NodeKind.Site, id);
                    break;
                case nameof(TestPage):
                    SyncNode(store, NodeKind.Page, id);
                    break;
                case nameof(TestCase):
                    SyncCase(store, id);
                    break;
                case nameof(TestScript):
                    SyncScript(store, id);
                    break;
                case nameof(TestEnv):
                    SyncEnv(store, id);
                    break;
                case nameof(TestEnvParam):
                    SyncEnv(store, GetIntProperty(entity, "EnvId"));
                    break;
                case nameof(TestTaskBag):
                    SyncBag(store, id);
                    break;
                case nameof(TestCaseData):
                case nameof(TestCaseSetting):
                case nameof(TestCaseParam):
                case nameof(TestCaseUrlConfig):
                case nameof(APIDoc):
                case nameof(TestCaseDocExample):
                case nameof(RequestInterceptConfig):
                    SyncCase(store, GetIntProperty(entity, "TestCaseId"));
                    break;
            }
        }

        private static void DispatchDelete(IDataStore store, string tableName, object oldEntity, int id)
        {
            switch (tableName)
            {
                case nameof(TestSource):
                    DeleteEntity("src:" + id);
                    break;
                case nameof(TestSite):
                    DeleteEntity("site:" + id);
                    break;
                case nameof(TestPage):
                    DeleteEntity("page:" + id);
                    break;
                case nameof(TestCase):
                    DeleteEntity("case:" + id);
                    break;
                case nameof(TestScript):
                    DeleteEntity("script:" + id);
                    break;
                case nameof(TestEnv):
                    DeleteEntity("env:" + id);
                    break;
                case nameof(TestEnvParam):
                    if (oldEntity != null)
                    {
                        SyncEnv(store, GetIntProperty(oldEntity, "EnvId"));
                    }
                    else
                    {
                        RebuildCore(store);
                    }
                    break;
                case nameof(TestTaskBag):
                    DeleteEntity("bag:" + id);
                    break;
                case nameof(TestCaseData):
                case nameof(TestCaseSetting):
                case nameof(TestCaseParam):
                case nameof(TestCaseUrlConfig):
                case nameof(APIDoc):
                case nameof(TestCaseDocExample):
                case nameof(RequestInterceptConfig):
                    if (oldEntity != null)
                    {
                        SyncCase(store, GetIntProperty(oldEntity, "TestCaseId"));
                    }
                    else
                    {
                        RebuildCore(store);
                    }
                    break;
            }
        }

        #endregion

        #region 全量重建

        private static void RebuildCore(IDataStore store)
        {
            var root = NormalizeRoot(_config.Root);
            if (string.IsNullOrWhiteSpace(root))
            {
                throw new InvalidOperationException("影子目录未配置根目录");
            }

            ValidateRoot(root);
            PrepareRootForRebuild(root);

            _index = new ShadowIndex();
            _indexLoaded = true;
            _indexValid = false;

            var sources = store.List<TestSource>(nameof(TestSource), 1, int.MaxValue)
                .OrderBy(p => p.Id)
                .ToList();

            foreach (var source in sources)
            {
                var srcPath = EnsureSourcePath(store, source.Id);
                if (srcPath == null)
                {
                    continue;
                }

                // 应用级脚本（SiteId=0）
                foreach (var script in store.Find<TestScript>(nameof(TestScript), p => p.SourceId == source.Id && p.SiteId == 0)
                    .OrderBy(p => p.Order).ThenBy(p => p.Id))
                {
                    WriteScript(store, script);
                }

                var sites = store.Find<TestSite>(nameof(TestSite), p => p.SourceId == source.Id)
                    .OrderBy(p => p.Id)
                    .ToList();
                foreach (var site in sites)
                {
                    var sitePath = EnsureSitePath(store, site.Id);
                    if (sitePath == null)
                    {
                        continue;
                    }

                    var pages = store.Find<TestPage>(nameof(TestPage), p => p.SiteId == site.Id)
                        .OrderBy(p => p.Order).ThenBy(p => p.Id)
                        .ToList();
                    foreach (var page in pages)
                    {
                        var pagePath = EnsurePagePath(store, page.Id);
                        if (pagePath == null)
                        {
                            continue;
                        }

                        var cases = store.Find<TestCase>(nameof(TestCase), p => p.PageId == page.Id)
                            .OrderBy(p => p.Order).ThenBy(p => p.Id)
                            .ToList();
                        foreach (var testCase in cases)
                        {
                            WriteCase(store, testCase, pagePath);
                        }
                    }

                    // 模块级脚本
                    foreach (var script in store.Find<TestScript>(nameof(TestScript), p => p.SourceId == source.Id && p.SiteId == site.Id)
                        .OrderBy(p => p.Order).ThenBy(p => p.Id))
                    {
                        WriteScript(store, script);
                    }

                    // 环境
                    foreach (var env in store.Find<TestEnv>(nameof(TestEnv), p => p.SiteId == site.Id)
                        .OrderBy(p => p.Id))
                    {
                        WriteEnv(store, env);
                    }

                    // 测试包
                    foreach (var bag in store.Find<TestTaskBag>(nameof(TestTaskBag), p => p.SiteId == site.Id)
                        .OrderBy(p => p.Id))
                    {
                        WriteBag(store, bag);
                    }
                }
            }

            WriteFileIfChanged(Path.Combine(root, ReadmeFileName), BuildReadme(store));
            WriteFileIfChanged(Path.Combine(root, ApiGuideFileName), BuildApiGuide());
            _indexValid = true;
            SaveIndex();
        }

        private static void PrepareRootForRebuild(string root)
        {
            if (!Directory.Exists(root))
            {
                Directory.CreateDirectory(root);
            }

            var entries = Directory.GetFileSystemEntries(root);
            var marker = Path.Combine(root, MarkerFileName);
            if (entries.Length > 0 && !File.Exists(marker))
            {
                throw new InvalidOperationException(
                    "影子目录不是空目录，也没有 .shadow-root 标记。为了防止误删，请选择一个空目录或之前用过的影子目录。");
            }

            foreach (var entry in entries)
            {
                var name = Path.GetFileName(entry);
                if (string.Equals(name, MarkerFileName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    if (Directory.Exists(entry))
                    {
                        Directory.Delete(entry, true);
                    }
                    else
                    {
                        File.Delete(entry);
                    }
                }
                catch
                {
                    // 有文件被占用时跳过，尽量继续重建
                }
            }

            WriteFileIfChanged(marker, "AutoTest shadow workspace\r\n");
        }

        #endregion

        #region 实体 → 文件

        private enum NodeKind
        {
            Source,
            Site,
            Page
        }

        private static void SyncNode(IDataStore store, NodeKind kind, int id)
        {
            if (kind == NodeKind.Source)
            {
                EnsureSourcePath(store, id);
            }
            else if (kind == NodeKind.Site)
            {
                EnsureSitePath(store, id);
            }
            else
            {
                EnsurePagePath(store, id);
            }
        }

        private static string EnsureSourcePath(IDataStore store, int id)
        {
            var key = "src:" + id;
            var source = store.FindById<TestSource>(nameof(TestSource), id);
            if (source == null)
            {
                DeleteEntity(key);
                return null;
            }

            var desired = MakeUniquePath(key, string.Empty, SafeName(source.SourceName, "未命名应用"));
            desired = MoveDirectoryIfNeeded(key, desired);
            _index.Paths[key] = desired;
            EnsureDirectory(desired);
            WriteFileIfChanged(Path.Combine(FullPath(desired), "_应用信息.md"), BuildSourceMarkdown(source));
            return desired;
        }

        private static string EnsureSitePath(IDataStore store, int id)
        {
            var key = "site:" + id;
            var site = store.FindById<TestSite>(nameof(TestSite), id);
            if (site == null)
            {
                DeleteEntity(key);
                return null;
            }

            var parent = EnsureSourcePath(store, site.SourceId);
            if (parent == null)
            {
                DeleteEntity(key);
                return null;
            }

            var desired = MakeUniquePath(key, parent, SafeName(site.Name, "未命名模块"));
            desired = MoveDirectoryIfNeeded(key, desired);
            _index.Paths[key] = desired;
            EnsureDirectory(desired);
            WriteFileIfChanged(Path.Combine(FullPath(desired), "_模块信息.md"), BuildSiteMarkdown(site));
            return desired;
        }

        private static string EnsurePagePath(IDataStore store, int id)
        {
            var key = "page:" + id;
            var page = store.FindById<TestPage>(nameof(TestPage), id);
            if (page == null)
            {
                DeleteEntity(key);
                return null;
            }

            var parent = EnsureSitePath(store, page.SiteId);
            if (parent == null)
            {
                DeleteEntity(key);
                return null;
            }

            var desired = MakeUniquePath(key, parent, SafeName(page.Name, "未命名功能"));
            desired = MoveDirectoryIfNeeded(key, desired);
            _index.Paths[key] = desired;
            EnsureDirectory(desired);
            WriteFileIfChanged(Path.Combine(FullPath(desired), "_功能信息.md"), BuildPageMarkdown(page));
            return desired;
        }

        private static void SyncCase(IDataStore store, int id)
        {
            if (id <= 0)
            {
                return;
            }

            var testCase = store.FindById<TestCase>(nameof(TestCase), id);
            if (testCase == null)
            {
                DeleteEntity("case:" + id);
                return;
            }

            var pagePath = EnsurePagePath(store, testCase.PageId);
            if (pagePath == null)
            {
                DeleteEntity("case:" + id);
                return;
            }

            WriteCase(store, testCase, pagePath);
        }

        private static void WriteCase(IDataStore store, TestCase testCase, string pagePath)
        {
            var key = "case:" + testCase.Id;
            var desired = MakeUniquePath(key, pagePath, SafeName(testCase.CaseName, "未命名用例"));
            desired = MoveDirectoryIfNeeded(key, desired);
            _index.Paths[key] = desired;
            EnsureDirectory(desired);

            var dir = FullPath(desired);
            var page = store.FindById<TestPage>(nameof(TestPage), testCase.PageId);
            var site = page == null ? null : store.FindById<TestSite>(nameof(TestSite), page.SiteId);
            var source = site == null ? null : store.FindById<TestSource>(nameof(TestSource), site.SourceId);

            var data = store.Find<TestCaseData>(nameof(TestCaseData), p => p.TestCaseId == testCase.Id).FirstOrDefault();
            var setting = store.Find<TestCaseSetting>(nameof(TestCaseSetting), p => p.TestCaseId == testCase.Id).FirstOrDefault();
            var apiParams = store.Find<TestCaseParam>(nameof(TestCaseParam), p => p.TestCaseId == testCase.Id)
                .OrderBy(p => p.Sort).ThenBy(p => p.Id).ToList();
            var urlConfig = store.Find<TestCaseUrlConfig>(nameof(TestCaseUrlConfig), p => p.TestCaseId == testCase.Id).FirstOrDefault();
            var intercepts = store.Find<RequestInterceptConfig>(nameof(RequestInterceptConfig), p => p.TestCaseId == testCase.Id)
                .OrderBy(p => p.Id).ToList();
            var apiDoc = store.Find<APIDoc>(nameof(APIDoc), p => p.TestCaseId == testCase.Id).FirstOrDefault();
            var examples = store.Find<TestCaseDocExample>(nameof(TestCaseDocExample), p => p.TestCaseId == testCase.Id)
                .OrderBy(p => p.Id).ToList();

            WriteFileIfChanged(Path.Combine(dir, "用例.md"),
                BuildCaseMarkdown(testCase, source, site, page, data, setting, apiParams, urlConfig, intercepts, apiDoc, examples));
            WriteFileIfChanged(Path.Combine(dir, "TestCode.cs"), testCase.TestCode ?? string.Empty);

            var validPath = Path.Combine(dir, "ValidCode.cs");
            if (!string.IsNullOrWhiteSpace(testCase.ValidCode))
            {
                WriteFileIfChanged(validPath, testCase.ValidCode);
            }
            else if (File.Exists(validPath))
            {
                TryDeleteFile(validPath);
            }
        }

        private static void SyncScript(IDataStore store, int id)
        {
            if (id <= 0)
            {
                return;
            }

            var script = store.FindById<TestScript>(nameof(TestScript), id);
            if (script == null)
            {
                DeleteEntity("script:" + id);
                return;
            }

            WriteScript(store, script);
        }

        private static void WriteScript(IDataStore store, TestScript script)
        {
            string parent;
            if (script.SiteId > 0)
            {
                parent = EnsureSitePath(store, script.SiteId);
            }
            else
            {
                parent = EnsureSourcePath(store, script.SourceId);
            }

            if (parent == null)
            {
                DeleteEntity("script:" + script.Id);
                return;
            }

            var scriptsDir = Combine(parent, "脚本");
            var key = "script:" + script.Id;
            var desired = MakeUniquePath(key, scriptsDir, SafeName(script.ScriptName, "未命名脚本"));
            desired = MoveFileIfNeeded(key, desired, ".cs", ".md");
            _index.Paths[key] = desired;
            EnsureDirectory(ParentOf(desired));

            var basePath = FullPath(desired);
            WriteFileIfChanged(basePath + ".cs", script.Body ?? string.Empty);
            WriteFileIfChanged(basePath + ".md", BuildScriptMarkdown(script));
        }

        private static void SyncEnv(IDataStore store, int id)
        {
            if (id <= 0)
            {
                return;
            }

            var env = store.FindById<TestEnv>(nameof(TestEnv), id);
            if (env == null)
            {
                DeleteEntity("env:" + id);
                return;
            }

            WriteEnv(store, env);
        }

        private static void WriteEnv(IDataStore store, TestEnv env)
        {
            var sitePath = EnsureSitePath(store, env.SiteId);
            if (sitePath == null)
            {
                DeleteEntity("env:" + env.Id);
                return;
            }

            var envDir = Combine(sitePath, "环境");
            var key = "env:" + env.Id;
            var desired = MakeUniquePath(key, envDir, SafeName(env.EnvName, "未命名环境"));
            desired = MoveSingleFileIfNeeded(key, desired);
            _index.Paths[key] = desired;
            EnsureDirectory(ParentOf(desired));

            var args = store.Find<TestEnvParam>(nameof(TestEnvParam), p => p.EnvId == env.Id)
                .OrderBy(p => p.Id).ToList();
            WriteFileIfChanged(FullPath(desired) + ".md", BuildEnvMarkdown(env, args));
        }

        private static void SyncBag(IDataStore store, int id)
        {
            if (id <= 0)
            {
                return;
            }

            var bag = store.FindById<TestTaskBag>(nameof(TestTaskBag), id);
            if (bag == null)
            {
                DeleteEntity("bag:" + id);
                return;
            }

            WriteBag(store, bag);
        }

        private static void WriteBag(IDataStore store, TestTaskBag bag)
        {
            var sitePath = EnsureSitePath(store, bag.SiteId);
            if (sitePath == null)
            {
                DeleteEntity("bag:" + bag.Id);
                return;
            }

            var bagDir = Combine(sitePath, "测试包");
            var key = "bag:" + bag.Id;
            var desired = MakeUniquePath(key, bagDir, SafeName(bag.BagName, "未命名测试包"));
            desired = MoveSingleFileIfNeeded(key, desired);
            _index.Paths[key] = desired;
            EnsureDirectory(ParentOf(desired));

            var names = new Dictionary<int, string>();
            foreach (var caseId in (bag.CaseId ?? new List<int>()).Concat(bag.OrderCaseId ?? new List<int>()).Distinct())
            {
                var tc = store.FindById<TestCase>(nameof(TestCase), caseId);
                names[caseId] = tc == null ? "（用例不存在）" : (tc.CaseName ?? string.Empty);
            }

            WriteFileIfChanged(FullPath(desired) + ".md", BuildBagMarkdown(bag, names));
        }

        #endregion

        #region 路径 / 索引

        private static void LoadIndex()
        {
            _indexLoaded = true;
            _indexValid = false;
            _index = new ShadowIndex();

            try
            {
                var indexPath = Path.Combine(NormalizeRoot(_config.Root), IndexFileName);
                if (!File.Exists(indexPath))
                {
                    return;
                }

                var json = File.ReadAllText(indexPath, Encoding.UTF8);
                var idx = JsonConvert.DeserializeObject<ShadowIndex>(json);
                if (idx == null)
                {
                    return;
                }

                _index = new ShadowIndex
                {
                    Version = idx.Version,
                    Paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                };

                foreach (var pair in idx.Paths ?? new Dictionary<string, string>())
                {
                    if (!string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
                    {
                        _index.Paths[pair.Key] = pair.Value;
                    }
                }

                _indexValid = true;
            }
            catch
            {
                _index = new ShadowIndex();
                _indexValid = false;
            }
        }

        private static void SaveIndex()
        {
            if (_index == null)
            {
                return;
            }

            try
            {
                var indexPath = Path.Combine(NormalizeRoot(_config.Root), IndexFileName);
                var json = JsonConvert.SerializeObject(_index, Formatting.Indented);
                WriteAtomic(indexPath, json);
            }
            catch (Exception ex)
            {
                LogError("影子目录索引写入失败", ex);
            }
        }

        private static string MakeUniquePath(string key, string parentRel, string baseName)
        {
            var candidate = Combine(parentRel, baseName);
            var index = 2;
            while (IsPathOccupied(key, candidate))
            {
                candidate = Combine(parentRel, baseName + " (" + index + ")");
                index++;
            }

            return candidate;
        }

        /// <summary>
        /// 目标路径是否被别的实体或历史文件占用。
        /// 除了查索引，还要看磁盘：节点信息文件（_功能信息.md 等）和“脚本/环境/测试包”
        /// 固定子目录可能与同名实体撞车。
        /// </summary>
        private static bool IsPathOccupied(string key, string candidate)
        {
            var old = GetIndexPath(key);
            if (old != null && string.Equals(old, candidate, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (_index.Paths.Any(p => !string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)
                                      && string.Equals(p.Value, candidate, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            var full = FullPath(candidate);
            return Directory.Exists(full)
                || File.Exists(full)
                || File.Exists(full + ".cs")
                || File.Exists(full + ".md");
        }

        private static string MoveDirectoryIfNeeded(string key, string desired)
        {
            var old = GetIndexPath(key);
            if (old == null || string.Equals(old, desired, StringComparison.Ordinal))
            {
                return desired;
            }

            var oldFull = FullPath(old);
            var newFull = FullPath(desired);
            if (!Directory.Exists(oldFull))
            {
                UpdateIndexPrefix(old, desired);
                return desired;
            }

            try
            {
                EnsureDirectory(ParentOf(desired));
                MoveDirectory(oldFull, newFull);
            }
            catch (Exception ex)
            {
                LogError("影子目录移动失败：" + old + " -> " + desired, ex);
            }

            UpdateIndexPrefix(old, desired);
            return desired;
        }

        private static string MoveFileIfNeeded(string key, string desired, params string[] extensions)
        {
            var old = GetIndexPath(key);
            if (old == null || string.Equals(old, desired, StringComparison.Ordinal))
            {
                return desired;
            }

            foreach (var ext in extensions)
            {
                var oldFile = FullPath(old) + ext;
                var newFile = FullPath(desired) + ext;
                if (!File.Exists(oldFile))
                {
                    continue;
                }

                try
                {
                    EnsureDirectory(ParentOf(desired));
                    MoveFile(oldFile, newFile);
                }
                catch (Exception ex)
                {
                    LogError("影子目录文件移动失败：" + oldFile + " -> " + newFile, ex);
                }
            }

            UpdateIndexPrefix(old, desired);
            return desired;
        }

        private static string MoveSingleFileIfNeeded(string key, string desired)
        {
            return MoveFileIfNeeded(key, desired, ".md");
        }

        private static string GetIndexPath(string key)
        {
            string value;
            return _index.Paths.TryGetValue(key, out value) ? value : null;
        }

        private static void UpdateIndexPrefix(string oldRel, string newRel)
        {
            if (string.IsNullOrEmpty(oldRel) || string.Equals(oldRel, newRel, StringComparison.Ordinal))
            {
                return;
            }

            var keys = _index.Paths.Keys.ToList();
            foreach (var key in keys)
            {
                var value = _index.Paths[key];
                if (string.Equals(value, oldRel, StringComparison.OrdinalIgnoreCase))
                {
                    _index.Paths[key] = newRel;
                }
                else if (value.StartsWith(oldRel + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    _index.Paths[key] = newRel + value.Substring(oldRel.Length);
                }
            }
        }

        private static void DeleteEntity(string key)
        {
            var rel = GetIndexPath(key);
            if (rel == null)
            {
                return;
            }

            var full = FullPath(rel);
            try
            {
                if (key.StartsWith("script:", StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFile(full + ".cs");
                    TryDeleteFile(full + ".md");
                }
                else if (key.StartsWith("env:", StringComparison.OrdinalIgnoreCase)
                         || key.StartsWith("bag:", StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFile(full + ".md");
                }
                else
                {
                    if (Directory.Exists(full))
                    {
                        Directory.Delete(full, true);
                    }
                    else if (File.Exists(full))
                    {
                        File.Delete(full);
                    }
                }
            }
            catch
            {
                // 删不掉就留着，下次重建会清掉
            }

            var keys = _index.Paths.Keys.ToList();
            foreach (var k in keys)
            {
                var value = _index.Paths[k];
                if (string.Equals(value, rel, StringComparison.OrdinalIgnoreCase)
                    || value.StartsWith(rel + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    _index.Paths.Remove(k);
                }
            }
        }

        private static string NormalizeRoot(string root)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                return string.Empty;
            }

            try
            {
                return Path.GetFullPath(root.Trim().Trim('"')).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return root.Trim();
            }
        }

        private static void ValidateRoot(string root)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                throw new InvalidOperationException("请选择影子目录");
            }

            var appBase = NormalizeRoot(AppDomain.CurrentDomain.BaseDirectory);
            if (string.Equals(root, appBase, StringComparison.OrdinalIgnoreCase)
                || appBase.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("影子目录不能是程序目录本身或其上级目录，否则重建时会误删程序文件。");
            }
        }

        private static string FullPath(string relative)
        {
            return Path.Combine(NormalizeRoot(_config.Root), relative);
        }

        private static string Combine(string parentRel, string child)
        {
            return string.IsNullOrEmpty(parentRel)
                ? child
                : Path.Combine(parentRel, child);
        }

        private static string ParentOf(string relative)
        {
            return Path.GetDirectoryName(relative) ?? string.Empty;
        }

        private static void EnsureDirectory(string relative)
        {
            if (string.IsNullOrEmpty(relative))
            {
                return;
            }

            Directory.CreateDirectory(FullPath(relative));
        }

        private static void MoveDirectory(string oldFull, string newFull)
        {
            if (string.Equals(oldFull, newFull, StringComparison.OrdinalIgnoreCase))
            {
                // 只有大小写变化：先挪到临时目录再挪回来。不能先删 newFull ——
                // Windows 上大小写不同仍是同一个目录，删它就等于删源目录。
                var temp = oldFull + ".shadowtmp-" + Guid.NewGuid().ToString("N");
                Directory.Move(oldFull, temp);
                Directory.Move(temp, newFull);
                return;
            }

            if (Directory.Exists(newFull))
            {
                Directory.Delete(newFull, true);
            }

            Directory.Move(oldFull, newFull);
        }

        private static void MoveFile(string oldFull, string newFull)
        {
            if (string.Equals(oldFull, newFull, StringComparison.OrdinalIgnoreCase))
            {
                // 同目录只有大小写变化，先改名到临时文件
                var temp = oldFull + ".shadowtmp-" + Guid.NewGuid().ToString("N");
                File.Move(oldFull, temp);
                File.Move(temp, newFull);
                return;
            }

            if (File.Exists(newFull))
            {
                File.Delete(newFull);
            }

            File.Move(oldFull, newFull);
        }

        /// <summary>把名称变成合法、长度可控的文件名；重名由 MakeUniquePath 追加 (2)。</summary>
        private static string SafeName(string name, string fallback)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return fallback;
            }

            var invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            foreach (var ch in name.Trim())
            {
                if (ch == '\r' || ch == '\n' || ch == '\t' || Array.IndexOf(invalid, ch) >= 0)
                {
                    sb.Append('_');
                }
                else
                {
                    sb.Append(ch);
                }
            }

            var result = sb.ToString().Trim().TrimEnd('.');
            if (string.IsNullOrWhiteSpace(result))
            {
                return fallback;
            }

            // 保留设备名（CON/PRN/AUX/NUL/COM1...）不能做文件名
            var upper = result.ToUpperInvariant();
            if (upper == "CON" || upper == "PRN" || upper == "AUX" || upper == "NUL"
                || upper.StartsWith("COM", StringComparison.OrdinalIgnoreCase) && upper.Length == 4
                || upper.StartsWith("LPT", StringComparison.OrdinalIgnoreCase) && upper.Length == 4)
            {
                result = "_" + result;
            }

            if (result.Length > 80)
            {
                result = result.Substring(0, 80).TrimEnd();
            }

            return result;
        }

        #endregion

        #region 文件写入

        private static bool WriteFileIfChanged(string fullPath, string content)
        {
            content = content ?? string.Empty;
            try
            {
                if (File.Exists(fullPath))
                {
                    var old = File.ReadAllText(fullPath, Encoding.UTF8);
                    if (string.Equals(old, content, StringComparison.Ordinal))
                    {
                        return false;
                    }
                }
            }
            catch
            {
            }

            WriteAtomic(fullPath, content);
            return true;
        }

        private static void WriteAtomic(string fullPath, string content)
        {
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var temp = fullPath + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(temp, content ?? string.Empty, Utf8NoBom);
            if (File.Exists(fullPath))
            {
                try
                {
                    File.Replace(temp, fullPath, null);
                }
                catch
                {
                    TryDeleteFile(fullPath);
                    File.Move(temp, fullPath);
                }
            }
            else
            {
                File.Move(temp, fullPath);
            }
        }

        private static void TryDeleteFile(string fullPath)
        {
            try
            {
                if (File.Exists(fullPath))
                {
                    File.Delete(fullPath);
                }
            }
            catch
            {
            }
        }

        #endregion

        #region Markdown 生成

        private static string BuildReadme(IDataStore store)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# AutoTest 影子目录");
            sb.AppendLine();
            sb.AppendLine("本目录由 AutoTest 自动生成，内容与软件当前数据保持一致，**仅供 AI 读取**。");
            sb.AppendLine();
            sb.AppendLine("## 约定");
            sb.AppendLine();
            sb.AppendLine("- 目录按软件左侧树组织：`应用/模块/功能/用例/`。");
            sb.AppendLine("- 模块下有 `脚本/`、`环境/`、`测试包/`；应用下也可以有 `脚本/`。");
            sb.AppendLine("- 对应数据存储：`" + (store == null ? "(未知)" : store.GetType().Name) + "`。");
            sb.AppendLine("- 每个 Markdown 文件里都带有实体 ID（应用ID / 模块ID / 功能ID / 用例ID / 脚本ID / 环境ID / 测试包ID）。");
            sb.AppendLine("- **不要直接修改本目录里的文件**：本目录是只读镜像，");
            sb.AppendLine("  在软件里保存、删除、重命名后会自动同步到这里；手工改的文件会在下次同步时被覆盖。");
            sb.AppendLine("- 用例目录：`用例.md`（说明/请求参数/请求头/表单/认证/设置/拦截/接口文档）、");
            sb.AppendLine("  `TestCode.cs`（测试代码）、`ValidCode.cs`（校验代码，非空时才存在）。");
            sb.AppendLine("- 脚本：`名称.cs` 为脚本正文，`名称.md` 为脚本信息（含脚本ID）。");
            sb.AppendLine("- 目录里 `.shadow-index.json` 和 `.shadow-root` 是同步用的内部文件，请忽略。");
            sb.AppendLine("- **改数据请调用 AutoTest HTTP 接口**（`POST http://127.0.0.1:{SimulateServerPort}/api/{方法名}`），");
            sb.AppendLine("  软件写入数据后会自动同步到本目录；手工改的文件会在下次同步时被覆盖。");
            sb.AppendLine("- 接口地址、字段和示例见同目录的 `API开发指导.md`。");
            sb.AppendLine();
            sb.AppendLine("## 数据层级");
            sb.AppendLine();
            sb.AppendLine("`应用(TestSource) → 模块(TestSite) → 功能(TestPage) → 用例(TestCase)`；");
            sb.AppendLine("脚本、环境、测试包挂在模块下（脚本的 `SiteId=0` 表示挂在应用下）。");
            sb.AppendLine();
            sb.AppendLine("| 数据 | 父级字段 | 对应文件 |");
            sb.AppendLine("| --- | --- | --- |");
            sb.AppendLine("| 应用 | 无 | `应用/_应用信息.md` |");
            sb.AppendLine("| 模块 | `SourceId` | `应用/模块/_模块信息.md` |");
            sb.AppendLine("| 功能 | `SiteId` | `应用/模块/功能/_功能信息.md` |");
            sb.AppendLine("| 用例 | `PageId` | `功能/用例名/用例.md` |");
            sb.AppendLine("| 脚本 | `SourceId` + `SiteId` | `模块/脚本/名称.cs`、`名称.md` |");
            sb.AppendLine("| 环境 | `SiteId` | `模块/环境/名称.md` |");
            sb.AppendLine("| 测试包 | `SiteId` | `模块/测试包/名称.md` |");
            sb.AppendLine();
            sb.AppendLine("本目录是派生数据，随时可以由软件全量重建。");
            return sb.ToString();
        }

        /// <summary>
        /// 影子目录根部的 API 开发指导：AI 只读本目录，改数据必须走 HTTP 接口。
        /// 内容与 AutoTest.Biz/SimulateServer/DataApiHandler.cs 的接口保持一致。
        /// </summary>
        private static string BuildApiGuide()
        {
            var sb = new StringBuilder();
            sb.AppendLine("# AutoTest API 开发指导（简要）");
            sb.AppendLine();
            sb.AppendLine("> 本目录是只读镜像。改数据请调用下面的 HTTP 接口，软件写入数据后会自动同步回本目录；");
            sb.AppendLine("> 不要直接编辑本目录的文件，手工改动会在下次同步时被覆盖。");
            sb.AppendLine();
            sb.AppendLine("## 1. 调用方式");
            sb.AppendLine();
            sb.AppendLine("- 地址：`http://127.0.0.1:55555/api/{方法名}`（端口见软件 `App.config` 的 `SimulateServerPort`）。");
            sb.AppendLine("- 一律 `POST`，请求体为 JSON，请求头 `Content-Type: application/json`；方法名大小写不敏感。");
            sb.AppendLine("- 统一返回：`{ \"Success\": true, \"Msg\": \"\", \"Data\": ... }`；`Success=false` 时原因在 `Msg`。");
            sb.AppendLine("- 接口清单：`GET /api/apidoc`（全部接口名 + 一句话说明）。");
            sb.AppendLine("- 字段表：`POST /api/apidocdetail`，请求 `{\"Name\":\"AddTestCase\"}`，返回该接口请求/响应字段。");
            sb.AppendLine();
            sb.AppendLine("## 2. 数据层级与接口字段");
            sb.AppendLine();
            sb.AppendLine("`应用(App) → 模块(Module) → 功能(Function) → 用例(TestCase)`；");
            sb.AppendLine("脚本、环境、测试包挂在模块下（脚本的 `ModuleId=0` 表示挂在应用下）。");
            sb.AppendLine();
            sb.AppendLine("| 数据 | 父级字段 | 接口字段 | 对应文件 |");
            sb.AppendLine("| --- | --- | --- | --- |");
            sb.AppendLine("| App 应用 | 无 | `AppName` `Desc` | `应用/_应用信息.md` |");
            sb.AppendLine("| Module 模块 | `AppId` | `AppId` `Name` `CheckLoginCode` | `应用/模块/_模块信息.md` |");
            sb.AppendLine("| Function 功能 | `ModuleId` | `ModuleId` `Name` `Url` `Order` | `应用/模块/功能/_功能信息.md` |");
            sb.AppendLine("| TestCase 用例 | `FunctionId` | `FunctionId` `CaseName` `Url` `Order` `WebMethod` `BodyDataType` `ApplicationType` `AuthType` `Desc` `EnvironmentId` `OnlyUserId` | `功能/用例名/用例.md` |");
            sb.AppendLine("| Script 脚本 | `AppId` + `ModuleId` | `AppId` `ModuleId` `ScriptName` `Desc` `Order` `Body` `Enable` | `模块/脚本/名称.cs`、`名称.md` |");
            sb.AppendLine("| Environment 环境 | `ModuleId` | `ModuleId` `EnvironmentName` `EnvironmentDesc` `Used` | `模块/环境/名称.md` |");
            sb.AppendLine("| EnvironmentVariable 环境变量 | `EnvironmentId` | `EnvironmentId` `Name` `Value` | 环境 md 中 |");
            sb.AppendLine("| TestPackage 测试包 | `ModuleId` | `ModuleId` `PackageName` `TestEnvironmentId` `TestCaseIds` `OrderCaseIds` `Cron` | `模块/测试包/名称.md` |");
            sb.AppendLine();
            sb.AppendLine("每个 Markdown 顶部表格里都有对应 ID（应用ID / 模块ID / 功能ID / 用例ID / 脚本ID / 环境ID / 测试包ID），");
            sb.AppendLine("直接拿来调用接口，不需要再去列表里按名字找。");
            sb.AppendLine();
            sb.AppendLine("## 3. 增删改查");
            sb.AppendLine();
            sb.AppendLine("| 数据 | 新增 | 编辑 | 删除 | 查询 | 列表 |");
            sb.AppendLine("| --- | --- | --- | --- | --- | --- |");
            sb.AppendLine("| 应用 | AddApp | UpdateApp | DeleteApp | GetApp | ListApp |");
            sb.AppendLine("| 模块 | AddModule | UpdateModule | DeleteModule | GetModule | ListModule |");
            sb.AppendLine("| 功能 | AddFunction | UpdateFunction | DeleteFunction | GetFunction | ListFunction |");
            sb.AppendLine("| 用例属性 | AddTestCase | UpdateTestCase | DeleteTestCase | GetTestCase | ListTestCase |");
            sb.AppendLine("| 用例代码/请求数据 | SaveTestCaseData | SaveTestCaseData | — | GetTestCaseData | — |");
            sb.AppendLine("| 脚本 | AddScript | UpdateScript | DeleteScript | GetScript | ListScript |");
            sb.AppendLine("| 环境 | AddEnvironment | UpdateEnvironment | DeleteEnvironment | GetEnvironment | ListEnvironment |");
            sb.AppendLine("| 环境变量 | AddEnvironmentVariable | UpdateEnvironmentVariable | DeleteEnvironmentVariable | GetEnvironmentVariable | ListEnvironmentVariable |");
            sb.AppendLine("| 测试包 | AddTestPackage | UpdateTestPackage | DeleteTestPackage | GetTestPackage | ListTestPackage |");
            sb.AppendLine();
            sb.AppendLine("- 新增返回新 Id（在 `Data` 里）；查询/删除传 `{\"Id\": N}`。");
            sb.AppendLine("- `Update*` 只修改传入的非空字段：字段不传或传 `null` 表示不改，字符串传 `\"\"` 表示清空；`Id` 必填。");
            sb.AppendLine("  推荐先 `Get*` 拿到当前对象，改完再整体回传。");
            sb.AppendLine("- `List*` 请求：`{\"ParentId\":N,\"PageIndex\":1,\"PageSize\":100,\"Keyword\":\"可选\"}`。");
            sb.AppendLine("  ParentId 含义：ListModule=应用ID、ListFunction=模块ID、ListTestCase=功能ID、ListEnvironment/ListTestPackage=模块ID、ListEnvironmentVariable=环境ID；");
            sb.AppendLine("  ListScript 用 `AppId`、`ModuleId` 过滤。`PageSize` 最大 500。");
            sb.AppendLine("- 删除只删当前实体，不会级联删除子节点；需要时先删子节点。");
            sb.AppendLine();
            sb.AppendLine("## 4. 常用示例");
            sb.AppendLine();
            sb.AppendLine("新增应用 / 模块 / 功能 / 用例（逐级拿返回的 Id 作为下一级的父级字段）：");
            sb.AppendLine();
            sb.AppendLine("```http");
            sb.AppendLine("POST /api/addapp      {\"AppName\":\"我的应用\",\"Desc\":\"说明\"}");
            sb.AppendLine("POST /api/addmodule   {\"AppId\":1,\"Name\":\"模块A\"}");
            sb.AppendLine("POST /api/addfunction {\"ModuleId\":2,\"Name\":\"功能B\",\"Order\":0}");
            sb.AppendLine("POST /api/addtestcase {\"FunctionId\":3,\"CaseName\":\"用例C\",\"Url\":\"http://127.0.0.1/api/user\",");
            sb.AppendLine("                       \"Desc\":\"说明\"}");
            sb.AppendLine("```");
            sb.AppendLine();
            sb.AppendLine("保存用例代码/请求数据（`TestCaseId` 用上面新增返回的 Id）：");
            sb.AppendLine();
            sb.AppendLine("```http");
            sb.AppendLine("POST /api/savetestcasedata");
            sb.AppendLine("{");
            sb.AppendLine("  \"TestCaseId\": 4,");
            sb.AppendLine("  \"TestCode\": \"Console.WriteLine(\\\"ok\\\");\",");
            sb.AppendLine("  \"ValidCode\": null,");
            sb.AppendLine("  \"Data\": { \"Params\": [ { \"Name\": \"id\", \"Value\": \"1\", \"Checked\": true } ] }");
            sb.AppendLine("}");
            sb.AppendLine("```");
            sb.AppendLine();
            sb.AppendLine("- `TestCode`/`ValidCode`：`null`（或不传）= 不修改，空串 = 清空。");
            sb.AppendLine("- `Data`：`null`（或不传）= 不修改；传了会**整体覆盖**请求数据（Params/Headers/FormDatas/认证等）。");
            sb.AppendLine("  只改其中一项也要先 `gettestcasedata` 拉全量，再改完后把完整 `Data` 带上。");
            sb.AppendLine();
            sb.AppendLine("新增脚本 / 环境 / 环境变量 / 测试包：");
            sb.AppendLine();
            sb.AppendLine("```http");
            sb.AppendLine("POST /api/addscript              {\"AppId\":1,\"ModuleId\":2,\"ScriptName\":\"工具\",\"Body\":\"Console.WriteLine(1);\",\"Enable\":true}");
            sb.AppendLine("POST /api/addenvironment         {\"ModuleId\":2,\"EnvironmentName\":\"测试环境\",\"EnvironmentDesc\":\"说明\",\"Used\":true}");
            sb.AppendLine("POST /api/addenvironmentvariable {\"EnvironmentId\":5,\"Name\":\"host\",\"Value\":\"127.0.0.1\"}");
            sb.AppendLine("POST /api/addtestpackage         {\"ModuleId\":2,\"PackageName\":\"冒烟包\",\"TestEnvironmentId\":5,\"TestCaseIds\":[4]}");
            sb.AppendLine("```");
            sb.AppendLine();
            sb.AppendLine("## 5. 运行用例（已有接口）");
            sb.AppendLine();
            sb.AppendLine("- `POST /api/AddAPITask` `{\"CaseId\":4,\"Params\":{\"key\":\"value\"},\"WatingSecsForResult\":0}` → 返回 `TaskId`（异步入队，需界面已打开任务队列）。");
            sb.AppendLine("- `POST /api/GetAPITaskRequest` `{\"TaskId\":N,\"WatingSecsForResult\":30}` → 返回执行结果 `Result`（最长等待 120 秒）。");
            sb.AppendLine();
            sb.AppendLine("## 6. 改完怎么确认");
            sb.AppendLine();
            sb.AppendLine("接口成功后本目录会立即增量更新；重新读取对应文件即可。若内容还没变，等一两秒再读，");
            sb.AppendLine("不要因为没看到变化就重复提交。文件名只是可读名称，**调用接口以文件里的 ID 为准**。");
            return sb.ToString();
        }

        private static string BuildSourceMarkdown(TestSource source)
        {
            var sb = new StringBuilder();
            sb.AppendLine("<!-- 由 AutoTest 影子目录自动生成，直接改本文件会在下次同步时被覆盖 -->");
            sb.AppendLine();
            sb.AppendLine("# " + OneLine(source.SourceName));
            sb.AppendLine();
            AppendTableHeader(sb, "项", "值");
            AppendTableRow(sb, "应用ID", source.Id.ToString());
            AppendTableRow(sb, "应用名称", OneLine(source.SourceName));
            AppendTableRow(sb, "说明", OneLine(source.Desc));
            return sb.ToString();
        }

        private static string BuildSiteMarkdown(TestSite site)
        {
            var sb = new StringBuilder();
            sb.AppendLine("<!-- 由 AutoTest 影子目录自动生成，直接改本文件会在下次同步时被覆盖 -->");
            sb.AppendLine();
            sb.AppendLine("# " + OneLine(site.Name));
            sb.AppendLine();
            AppendTableHeader(sb, "项", "值");
            AppendTableRow(sb, "模块ID", site.Id.ToString());
            AppendTableRow(sb, "应用ID", site.SourceId.ToString());
            AppendTableRow(sb, "模块名称", OneLine(site.Name));
            if (!string.IsNullOrWhiteSpace(site.CheckLoginCode))
            {
                sb.AppendLine();
                sb.AppendLine("## 登录校验代码");
                sb.AppendLine();
                AppendFence(sb, site.CheckLoginCode, "csharp");
            }

            return sb.ToString();
        }

        private static string BuildPageMarkdown(TestPage page)
        {
            var sb = new StringBuilder();
            sb.AppendLine("<!-- 由 AutoTest 影子目录自动生成，直接改本文件会在下次同步时被覆盖 -->");
            sb.AppendLine();
            sb.AppendLine("# " + OneLine(page.Name));
            sb.AppendLine();
            AppendTableHeader(sb, "项", "值");
            AppendTableRow(sb, "功能ID", page.Id.ToString());
            AppendTableRow(sb, "模块ID", page.SiteId.ToString());
            AppendTableRow(sb, "功能名称", OneLine(page.Name));
            AppendTableRow(sb, "地址", OneLine(page.Url));
            AppendTableRow(sb, "排序", page.Order.ToString());
            return sb.ToString();
        }

        private static string BuildCaseMarkdown(TestCase testCase, TestSource source, TestSite site, TestPage page,
            TestCaseData data, TestCaseSetting setting, List<TestCaseParam> apiParams, TestCaseUrlConfig urlConfig,
            List<RequestInterceptConfig> intercepts, APIDoc apiDoc, List<TestCaseDocExample> examples)
        {
            var sb = new StringBuilder();
            sb.AppendLine("<!-- 由 AutoTest 影子目录自动生成，直接改本文件会在下次同步时被覆盖 -->");
            sb.AppendLine();
            sb.AppendLine("# " + OneLine(testCase.CaseName));
            sb.AppendLine();
            AppendTableHeader(sb, "项", "值");
            AppendTableRow(sb, "用例ID", testCase.Id.ToString());
            AppendTableRow(sb, "功能ID", testCase.PageId.ToString());
            AppendTableRow(sb, "模块ID", page == null ? string.Empty : page.SiteId.ToString());
            AppendTableRow(sb, "应用ID", site == null ? string.Empty : site.SourceId.ToString());
            AppendTableRow(sb, "应用", source == null ? string.Empty : OneLine(source.SourceName));
            AppendTableRow(sb, "模块", site == null ? string.Empty : OneLine(site.Name));
            AppendTableRow(sb, "功能", page == null ? string.Empty : OneLine(page.Name));
            AppendTableRow(sb, "请求方法", testCase.WebMethod.ToString());
            AppendTableRow(sb, "请求地址", OneLine(testCase.Url));
            AppendTableRow(sb, "请求体类型", testCase.BodyDataType.ToString());
            AppendTableRow(sb, "应用类型", testCase.ApplicationType.ToString());
            AppendTableRow(sb, "认证方式", testCase.AuthType.ToString());
            AppendTableRow(sb, "环境ID", testCase.ApiEnvId.ToString());
            AppendTableRow(sb, "限定用户ID", testCase.OnlyUserId.ToString());
            AppendTableRow(sb, "排序", testCase.Order.ToString());

            AppendTextSection(sb, "说明", testCase.Desc);

            AppendParamSection(sb, "请求参数（Params）", data == null ? null : data.Params);
            AppendParamSection(sb, "请求头（Headers）", data == null ? null : data.Headers);
            AppendParamSection(sb, "表单数据（FormDatas）", data == null ? null : data.FormDatas);
            AppendParamSection(sb, "表单编码（XWWWFormUrlEncoded）", data == null ? null : data.XWWWFormUrlEncoded);
            AppendParamSection(sb, "Cookie", data == null ? null : data.Cookies);
            AppendParamSection(sb, "文件表单（Multipart_form_data）", data == null ? null : data.Multipart_form_data);

            if (data != null)
            {
                if (!string.IsNullOrWhiteSpace(data.RawText))
                {
                    AppendTextSection(sb, "原始报文（RawText）", data.RawText);
                }

                if (!string.IsNullOrWhiteSpace(data.BearToken)
                    || !string.IsNullOrWhiteSpace(data.ApiKeyName)
                    || !string.IsNullOrWhiteSpace(data.BasicUserName))
                {
                    sb.AppendLine("## 认证信息");
                    sb.AppendLine();
                    AppendTableHeader(sb, "项", "值");
                    AppendTableRow(sb, "BearToken", Cell(data.BearToken));
                    AppendTableRow(sb, "ApiKeyName", Cell(data.ApiKeyName));
                    AppendTableRow(sb, "ApiKeyValue", Cell(data.ApiKeyValue));
                    AppendTableRow(sb, "ApiKeyAddTo", data.ApiKeyAddTo.ToString());
                    AppendTableRow(sb, "BasicUserName", Cell(data.BasicUserName));
                    AppendTableRow(sb, "BasicUserPwd", Cell(data.BasicUserPwd));
                    sb.AppendLine();
                }
            }

            if (apiParams != null && apiParams.Count > 0)
            {
                sb.AppendLine("## 接口参数定义");
                sb.AppendLine();
                AppendTableHeader(sb, "方向", "名称", "类型", "必填", "说明");
                foreach (var item in apiParams)
                {
                    AppendTableRow(sb, item.Type == 1 ? "出参" : "入参", OneLine(item.Name),
                        OneLine(item.TypeName), item.IsRequried ? "是" : "否", OneLine(item.Desc));
                }
                sb.AppendLine();
            }

            if (urlConfig != null && urlConfig.IgnoreUrls != null && urlConfig.IgnoreUrls.Count > 0)
            {
                sb.AppendLine("## 忽略地址");
                sb.AppendLine();
                foreach (var url in urlConfig.IgnoreUrls)
                {
                    sb.AppendLine("- " + OneLine(url));
                }
                sb.AppendLine();
            }

            if (setting != null && !string.IsNullOrWhiteSpace(setting.SettingJson))
            {
                sb.AppendLine("## 设置");
                sb.AppendLine();
                sb.AppendLine("```json");
                sb.AppendLine(PrettyJson(setting.SettingJson));
                sb.AppendLine("```");
                sb.AppendLine();
            }

            if (intercepts != null && intercepts.Count > 0)
            {
                sb.AppendLine("## 请求拦截");
                sb.AppendLine();
                AppendTableHeader(sb, "启用", "匹配地址", "MIME", "返回内容");
                foreach (var item in intercepts)
                {
                    AppendTableRow(sb, item.Enabled ? "是" : "否", OneLine(item.MatchUrl),
                        OneLine(item.MimeType), OneLine(item.Response));
                }
                sb.AppendLine();
            }

            if (apiDoc != null && !string.IsNullOrWhiteSpace(apiDoc.Mark))
            {
                AppendTextSection(sb, "接口文档", apiDoc.Mark);
            }

            if (examples != null && examples.Count > 0)
            {
                sb.AppendLine("## 文档示例");
                sb.AppendLine();
                foreach (var example in examples)
                {
                    sb.AppendLine("### " + OneLine(example.Name));
                    sb.AppendLine();
                    if (!string.IsNullOrWhiteSpace(example.Req))
                    {
                        sb.AppendLine("请求：");
                        sb.AppendLine();
                        AppendFence(sb, example.Req, string.Empty);
                    }
                    if (!string.IsNullOrWhiteSpace(example.Resp))
                    {
                        sb.AppendLine("响应：");
                        sb.AppendLine();
                        AppendFence(sb, example.Resp, string.Empty);
                    }
                }
            }

            sb.AppendLine("## 代码");
            sb.AppendLine();
            sb.AppendLine("- `TestCode.cs`：测试代码");
            sb.AppendLine("- `ValidCode.cs`：校验代码（仅当有内容时存在）");
            return sb.ToString();
        }

        private static string BuildScriptMarkdown(TestScript script)
        {
            var sb = new StringBuilder();
            sb.AppendLine("<!-- 由 AutoTest 影子目录自动生成，直接改本文件会在下次同步时被覆盖 -->");
            sb.AppendLine();
            sb.AppendLine("# " + OneLine(script.ScriptName));
            sb.AppendLine();
            AppendTableHeader(sb, "项", "值");
            AppendTableRow(sb, "脚本ID", script.Id.ToString());
            AppendTableRow(sb, "应用ID", script.SourceId.ToString());
            AppendTableRow(sb, "模块ID", script.SiteId.ToString());
            AppendTableRow(sb, "脚本名称", OneLine(script.ScriptName));
            AppendTableRow(sb, "启用", script.Enable ? "是" : "否");
            AppendTableRow(sb, "排序", script.Order.ToString());
            AppendTableRow(sb, "说明", OneLine(script.Desc));
            sb.AppendLine();
            sb.AppendLine("脚本正文见同名 `.cs` 文件。");
            return sb.ToString();
        }

        private static string BuildEnvMarkdown(TestEnv env, List<TestEnvParam> args)
        {
            var sb = new StringBuilder();
            sb.AppendLine("<!-- 由 AutoTest 影子目录自动生成，直接改本文件会在下次同步时被覆盖 -->");
            sb.AppendLine();
            sb.AppendLine("# " + OneLine(env.EnvName));
            sb.AppendLine();
            AppendTableHeader(sb, "项", "值");
            AppendTableRow(sb, "环境ID", env.Id.ToString());
            AppendTableRow(sb, "模块ID", env.SiteId.ToString());
            AppendTableRow(sb, "环境名称", OneLine(env.EnvName));
            AppendTableRow(sb, "是否使用", env.Used ? "是" : "否");
            AppendTableRow(sb, "说明", OneLine(env.EnvDesc));
            sb.AppendLine();
            sb.AppendLine("## 环境变量");
            sb.AppendLine();
            AppendTableHeader(sb, "名称", "值");
            foreach (var arg in args ?? new List<TestEnvParam>())
            {
                AppendTableRow(sb, OneLine(arg.Name), OneLine(arg.Val));
            }
            return sb.ToString();
        }

        private static string BuildBagMarkdown(TestTaskBag bag, Dictionary<int, string> caseNames)
        {
            var sb = new StringBuilder();
            sb.AppendLine("<!-- 由 AutoTest 影子目录自动生成，直接改本文件会在下次同步时被覆盖 -->");
            sb.AppendLine();
            sb.AppendLine("# " + OneLine(bag.BagName));
            sb.AppendLine();
            AppendTableHeader(sb, "项", "值");
            AppendTableRow(sb, "测试包ID", bag.Id.ToString());
            AppendTableRow(sb, "模块ID", bag.SiteId.ToString());
            AppendTableRow(sb, "测试包名称", OneLine(bag.BagName));
            AppendTableRow(sb, "环境ID", bag.TestEnvId.ToString());
            AppendTableRow(sb, "账号ID", bag.TestLoginId.ToString());
            AppendTableRow(sb, "Cron", OneLine(bag.Corn));
            sb.AppendLine();
            sb.AppendLine("## 用例");
            sb.AppendLine();
            AppendTableHeader(sb, "顺序", "用例ID", "用例名称");
            var ordered = (bag.OrderCaseId ?? new List<int>()).ToList();
            var all = ordered.Concat(bag.CaseId ?? new List<int>()).Distinct().ToList();
            var order = 1;
            foreach (var caseId in all)
            {
                string name;
                if (!caseNames.TryGetValue(caseId, out name))
                {
                    name = string.Empty;
                }
                AppendTableRow(sb, order.ToString(), caseId.ToString(), OneLine(name));
                order++;
            }
            return sb.ToString();
        }

        private static void AppendTextSection(StringBuilder sb, string title, string text)
        {
            sb.AppendLine("## " + title);
            sb.AppendLine();
            sb.AppendLine(string.IsNullOrWhiteSpace(text) ? "（未填写）" : text.TrimEnd());
            sb.AppendLine();
        }

        private static void AppendParamSection(StringBuilder sb, string title, List<ParamInfo> list)
        {
            sb.AppendLine("## " + title);
            sb.AppendLine();
            if (list == null || list.Count == 0)
            {
                sb.AppendLine("（空）");
                sb.AppendLine();
                return;
            }

            AppendTableHeader(sb, "名称", "值", "说明", "启用");
            foreach (var item in list)
            {
                AppendTableRow(sb, OneLine(item.Name), OneLine(item.Value),
                    OneLine(item.Desc), item.Checked ? "是" : "否");
            }
            sb.AppendLine();
        }

        private static void AppendTableHeader(StringBuilder sb, params string[] cells)
        {
            sb.AppendLine("| " + string.Join(" | ", cells.Select(OneLine)) + " |");
            sb.AppendLine("| " + string.Join(" | ", cells.Select(c => "---")) + " |");
        }

        private static void AppendTableRow(StringBuilder sb, params string[] cells)
        {
            sb.AppendLine("| " + string.Join(" | ", cells.Select(Cell)) + " |");
        }

        private static void AppendFence(StringBuilder sb, string content, string language)
        {
            var fence = "```";
            while (content.IndexOf(fence, StringComparison.Ordinal) >= 0)
            {
                fence += "`";
            }

            sb.AppendLine(fence + (language ?? string.Empty));
            sb.AppendLine(content.TrimEnd());
            sb.AppendLine(fence);
            sb.AppendLine();
        }

        private static string Cell(string text)
        {
            return OneLine(text).Replace("|", "\\|");
        }

        private static string OneLine(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            return text.Replace("\r\n", " ").Replace("\r", " ").Replace("\n", " ").Trim();
        }

        private static string PrettyJson(string json)
        {
            try
            {
                return JsonConvert.SerializeObject(JsonConvert.DeserializeObject(json), Formatting.Indented);
            }
            catch
            {
                return json;
            }
        }

        #endregion

        #region 小工具

        private static int GetEntityId(object entity)
        {
            return GetIntProperty(entity, "Id");
        }

        private static int GetIntProperty(object entity, string propertyName)
        {
            if (entity == null)
            {
                return 0;
            }

            try
            {
                var prop = entity.GetType().GetProperty(propertyName);
                if (prop == null)
                {
                    return 0;
                }

                var value = prop.GetValue(entity);
                return value == null ? 0 : Convert.ToInt32(value);
            }
            catch
            {
                return 0;
            }
        }

        private static void LogError(string message, Exception ex)
        {
            try
            {
                LJC.FrameWorkV3.LogManager.LogHelper.Instance.Error(message, ex);
            }
            catch
            {
            }
        }

        #endregion
    }

    /// <summary>shadow-workspace.json 的结构。放在命名空间级别，Json.NET 反序列化更稳。</summary>
    internal sealed class ShadowConfig
    {
        public bool Enabled { get; set; }

        public string Root { get; set; }
    }

    /// <summary>.shadow-index.json 的结构：实体键 → 相对路径。</summary>
    internal sealed class ShadowIndex
    {
        public int Version { get; set; } = 1;

        public Dictionary<string, string> Paths { get; set; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }
}
