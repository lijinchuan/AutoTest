using AutoTest.Domain.Entity;
using LJC.FrameWorkV3.Comm;
using LJC.FrameWorkV3.LogManager;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace AutoTest.Data
{
    /// <summary>
    /// 历史数据保留期清理：TestResult / APITaskRequest / APITaskResult / TestCaseInvokeLog。
    ///
    /// 这几张表每次跑测试、调接口都会插入，之前没有任何清理，已涨到 7GB 以上。
    /// - 启动时（界面打开前）同步清理一次；SQLite 下如果空闲页很多，顺便 VACUUM 收缩文件；
    /// - 运行期间每隔几小时在后台再清理一次（只删数据，不做 VACUUM，避免锁库影响使用）。
    ///
    /// 配置（App.config appSettings）：
    ///   DataRetentionDays      保留天数，默认 30；&lt;=0 表示不清理
    ///   DataRetentionVacuum    启动时是否在空闲页较多时 VACUUM，默认 true
    /// </summary>
    public static class DataRetention
    {
        public const int DefaultRetentionDays = 30;
        private const int DeleteChunkSize = 20000;
        private const int PeriodicIntervalHours = 6;
        private const long VacuumFreeBytesThreshold = 256L * 1024 * 1024;
        private const long VacuumReservedDiskBytes = 512L * 1024 * 1024;

        private static readonly object _sync = new object();
        private static int _timerStarted = 0;
        private static Timer _timer;

        public static int RetentionDays
        {
            get
            {
                var text = ConfigHelper.AppConfig("DataRetentionDays");
                int days;
                if (int.TryParse(text, out days))
                {
                    return days;
                }
                return DefaultRetentionDays;
            }
        }

        private static bool VacuumEnabled
        {
            get
            {
                var text = ConfigHelper.AppConfig("DataRetentionVacuum");
                bool enabled;
                if (bool.TryParse((text ?? string.Empty).Trim(), out enabled))
                {
                    return enabled;
                }
                return true;
            }
        }

        /// <summary>
        /// 按 cutoff 清理四张历史表，返回每张表删除的行数。无状态、可在测试中直接调用。
        /// </summary>
        public static Dictionary<string, int> Cleanup(IDataStore store, DateTime cutoff)
        {
            var result = new Dictionary<string, int>();
            if (store == null)
            {
                return result;
            }

            var sqlite = FindSqliteStore(store);

            result[nameof(TestResult)] = CleanupTable<TestResult>(store, sqlite, nameof(TestResult), nameof(TestResult.TestStartDate), cutoff);
            result[nameof(APITaskResult)] = CleanupTable<APITaskResult>(store, sqlite, nameof(APITaskResult), nameof(APITaskResult.CDate), cutoff);
            result[nameof(APITaskRequest)] = CleanupTable<APITaskRequest>(store, sqlite, nameof(APITaskRequest), nameof(APITaskRequest.CDate), cutoff);
            result[nameof(TestCaseInvokeLog)] = CleanupTable<TestCaseInvokeLog>(store, sqlite, nameof(TestCaseInvokeLog), nameof(TestCaseInvokeLog.CDate), cutoff);

            return result;
        }

        /// <summary>
        /// 程序启动时调用（在 DataStoreSwitcher.Init 之后、打开界面之前）。
        /// </summary>
        public static void RunOnStartup()
        {
            lock (_sync)
            {
                try
                {
                    var days = RetentionDays;
                    if (days <= 0)
                    {
                        LogHelper.Instance.Info("历史数据清理未启用(DataRetentionDays<=0)");
                        return;
                    }

                    var store = DataStoreSwitcher.Current;
                    if (store == null)
                    {
                        return;
                    }

                    var cutoff = DateTime.Now.AddDays(-days);
                    var sw = Stopwatch.StartNew();
                    LogHelper.Instance.Info($"开始清理历史数据：保留{days}天，删除早于{cutoff:yyyy-MM-dd HH:mm:ss}的记录");
                    var deleted = Cleanup(store, cutoff);
                    var total = deleted.Values.Sum();
                    if (total > 0)
                    {
                        LogHelper.Instance.Info($"历史数据清理完成：保留{days}天，删除{total}行（{string.Join(",", deleted.Select(p => p.Key + "=" + p.Value))}），用时{sw.ElapsedMilliseconds}ms");
                    }

                    TryVacuumOnStartup(store);
                }
                catch (Exception ex)
                {
                    LogHelper.Instance.Error("历史数据清理失败", ex);
                }
            }

            StartPeriodic();
        }

        private static void StartPeriodic()
        {
            if (Interlocked.Exchange(ref _timerStarted, 1) == 1)
            {
                return;
            }

            if (RetentionDays <= 0)
            {
                return;
            }

            _timer = new Timer(_ => RunPeriodic(), null, TimeSpan.FromHours(PeriodicIntervalHours), TimeSpan.FromHours(PeriodicIntervalHours));
        }

        private static void RunPeriodic()
        {
            if (!Monitor.TryEnter(_sync))
            {
                return;
            }

            try
            {
                var days = RetentionDays;
                if (days <= 0)
                {
                    return;
                }

                var store = DataStoreSwitcher.Current;
                if (store == null)
                {
                    return;
                }

                var cutoff = DateTime.Now.AddDays(-days);
                var sw = Stopwatch.StartNew();
                var deleted = Cleanup(store, cutoff);
                var total = deleted.Values.Sum();
                if (total > 0)
                {
                    LogHelper.Instance.Info($"定时清理历史数据：保留{days}天，删除{total}行（{string.Join(",", deleted.Select(p => p.Key + "=" + p.Value))}），用时{sw.ElapsedMilliseconds}ms");
                }
            }
            catch (Exception ex)
            {
                LogHelper.Instance.Error("定时清理历史数据失败", ex);
            }
            finally
            {
                Monitor.Exit(_sync);
            }
        }

        private static SqliteStore FindSqliteStore(IDataStore store)
        {
            var current = store;
            while (current is ShadowStore shadow)
            {
                current = shadow.Inner;
            }
            return current as SqliteStore;
        }

        private static int CleanupTable<T>(IDataStore store, SqliteStore sqlite, string tableName, string dateColumn, DateTime cutoff) where T : class, new()
        {
            try
            {
                if (sqlite != null)
                {
                    int failedChunks = 0;
                    Exception lastError = null;
                    var deleted = sqlite.DeleteOlderThan(tableName, dateColumn, cutoff, DeleteChunkSize, ex =>
                    {
                        failedChunks++;
                        lastError = ex;
                    });

                    if (failedChunks > 0)
                    {
                        LogHelper.Instance.Error($"清理表{tableName}时有{failedChunks}个分块失败（可能数据库有损坏页），已成功删除{deleted}行", lastError);
                    }

                    return deleted;
                }

                return CleanupGeneric<T>(store, tableName, dateColumn, cutoff);
            }
            catch (Exception ex)
            {
                LogHelper.Instance.Error("清理表" + tableName + "失败", ex);
                return 0;
            }
        }

        /// <summary>
        /// 非 SQLite 存储（BigEntityStore）的兜底实现：列出全部再按日期删。
        /// </summary>
        private static int CleanupGeneric<T>(IDataStore store, string tableName, string dateColumn, DateTime cutoff) where T : class, new()
        {
            var dateProp = typeof(T).GetProperty(dateColumn, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            var idProp = typeof(T).GetProperty("Id", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (dateProp == null || idProp == null)
            {
                return 0;
            }

            var expiredIds = new List<int>();
            foreach (var item in store.List<T>(tableName, 1, int.MaxValue))
            {
                var val = dateProp.GetValue(item, null);
                if (val is DateTime && ((DateTime)val) < cutoff)
                {
                    expiredIds.Add(Convert.ToInt32(idProp.GetValue(item, null)));
                }
            }

            foreach (var id in expiredIds)
            {
                store.Delete<T>(tableName, id);
            }

            return expiredIds.Count;
        }

        private static void TryVacuumOnStartup(IDataStore store)
        {
            if (!VacuumEnabled)
            {
                return;
            }

            var sqlite = FindSqliteStore(store);
            if (sqlite == null)
            {
                return;
            }

            long totalBytes;
            long freeBytes;
            try
            {
                freeBytes = sqlite.GetFreeBytes(out totalBytes);
            }
            catch (Exception ex)
            {
                LogHelper.Instance.Error("读取数据库空闲空间失败", ex);
                return;
            }

            if (freeBytes < VacuumFreeBytesThreshold)
            {
                return;
            }

            long fileSize = 0;
            try
            {
                var fullPath = Path.GetFullPath(sqlite.FilePath);
                var fileInfo = new FileInfo(fullPath);
                fileSize = fileInfo.Length;
                var drive = new DriveInfo(Path.GetPathRoot(fullPath));
                if (drive.AvailableFreeSpace < fileSize + VacuumReservedDiskBytes)
                {
                    LogHelper.Instance.Error($"磁盘剩余空间不足，跳过数据库压缩（数据库文件{fileSize / 1024 / 1024}MB，可用{drive.AvailableFreeSpace / 1024 / 1024}MB）");
                    return;
                }
            }
            catch (Exception ex)
            {
                LogHelper.Instance.Error("检查磁盘空间失败，跳过数据库压缩", ex);
                return;
            }

            var sw = Stopwatch.StartNew();
            LogHelper.Instance.Info($"开始压缩数据库：文件{fileSize / 1024 / 1024}MB，空闲页{freeBytes / 1024 / 1024}MB");
            try
            {
                sqlite.Vacuum();
                var newSize = new FileInfo(sqlite.FilePath).Length;
                LogHelper.Instance.Info($"数据库压缩完成：{fileSize / 1024 / 1024}MB -> {newSize / 1024 / 1024}MB，用时{sw.ElapsedMilliseconds}ms");
            }
            catch (Exception ex)
            {
                LogHelper.Instance.Error("数据库压缩失败（如有损坏页需要先修复数据库）", ex);
            }
        }
    }
}
