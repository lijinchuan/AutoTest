using System;
using System.Collections.Generic;

namespace AutoTest.Data
{
    /// <summary>
    /// IDataStore 装饰器：所有写操作落库后通知 <see cref="ShadowWorkspace"/> 做增量同步。
    /// 读操作原样转发，不改变任何现有行为。
    ///
    /// 之所以包在真实 store（SqliteStore / BigEntityStore）外面，是为了覆盖全部写入口：
    /// 界面保存、远程控制、导入等最终都走 DataStoreSwitcher.Current.Insert/Update/Delete。
    ///
    /// 同步过程中的读操作直接走内层 store。
    /// </summary>
    public sealed class ShadowStore : IDataStore, IDisposable
    {
        private readonly IDataStore _inner;

        /// <summary>
        /// 内层真实 store。历史数据清理等需要按存储实现走优化路径时使用。
        /// </summary>
        public IDataStore Inner
        {
            get { return _inner; }
        }

        public ShadowStore(IDataStore inner)
        {
            if (inner == null)
            {
                throw new ArgumentNullException(nameof(inner));
            }

            _inner = inner;
        }

        public T FindById<T>(string tableName, int id) where T : class, new()
        {
            return _inner.FindById<T>(tableName, id);
        }

        public T Find<T>(string tableName, int id) where T : class, new()
        {
            return _inner.Find<T>(tableName, id);
        }

        public IEnumerable<T> Find<T>(string tableName, string indexName, object[] keys) where T : class, new()
        {
            return _inner.Find<T>(tableName, indexName, keys);
        }

        public IEnumerable<T> Find<T>(string tableName, Func<T, bool> predicate) where T : class, new()
        {
            return _inner.Find<T>(tableName, predicate);
        }

        public IEnumerable<T> FindBatch<T>(string tableName, IEnumerable<object> keys) where T : class, new()
        {
            return _inner.FindBatch<T>(tableName, keys);
        }

        public long Count(string tableName, string indexName, object[] keys)
        {
            return _inner.Count(tableName, indexName, keys);
        }

        public IEnumerable<T> Scan<T>(string tableName, string indexName, object[] endKeys, object[] startKeys, int pageIndex, int pageSize, ref long total) where T : class, new()
        {
            return _inner.Scan<T>(tableName, indexName, endKeys, startKeys, pageIndex, pageSize, ref total);
        }

        public void Delete<T>(string tableName, int id) where T : class, new()
        {
            // 删除子表（TestCaseData/APIDoc 等）前先拿到它的父用例 Id，删完才能同步父用例
            object old = null;
            try
            {
                old = _inner.FindById<T>(tableName, id);
            }
            catch
            {
            }

            _inner.Delete<T>(tableName, id);
            ShadowWorkspace.OnDelete(_inner, tableName, typeof(T), old, id);
        }

        public IEnumerable<T> List<T>(string tableName, int pageIndex, int pageSize) where T : class, new()
        {
            return _inner.List<T>(tableName, pageIndex, pageSize);
        }

        public void Insert<T>(string tableName, T entity) where T : class, new()
        {
            _inner.Insert(tableName, entity);
            ShadowWorkspace.OnInsertOrUpdate(_inner, tableName, entity);
        }

        public void InsertBatch<T>(string tableName, IEnumerable<T> entities) where T : class, new()
        {
            _inner.InsertBatch(tableName, entities);
            if (entities != null)
            {
                foreach (var entity in entities)
                {
                    ShadowWorkspace.OnInsertOrUpdate(_inner, tableName, entity);
                }
            }
        }

        public void Update<T>(string tableName, T entity) where T : class, new()
        {
            _inner.Update(tableName, entity);
            ShadowWorkspace.OnInsertOrUpdate(_inner, tableName, entity);
        }

        public void Upsert<T>(string tableName, T entity) where T : class, new()
        {
            _inner.Upsert(tableName, entity);
            ShadowWorkspace.OnInsertOrUpdate(_inner, tableName, entity);
        }

        public void Init()
        {
            _inner.Init();
        }

        /// <summary>
        /// 切库/退出时由 SwitchingStore 调用；必须继续把 Dispose 传给内层 SqliteStore，
        /// 否则连接不会释放，SQLite 文件会一直被占用。
        /// </summary>
        public void Dispose()
        {
            var disposable = _inner as IDisposable;
            if (disposable != null)
            {
                disposable.Dispose();
            }
        }
    }
}
