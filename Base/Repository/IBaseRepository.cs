using Base.Models.Common;
using Dapper; // 仍需引用，因為有 DynamicParameters
using Dapper.DbEngine.Abstractions;
using Dapper.DbEngine.Builders;
using System.Data;

namespace Base.Repository
{
    public interface IBaseRepository<T, TKey> where T : class
    {
        // Query
        Task<T?> GetAsync(TKey id, IDbTransaction? tran = null);
        Task<T?> GetAsync(string whereClause, object? param = null, IDbTransaction? tran = null);
        Task<IEnumerable<T>> GetAllAsync();
        Task<IEnumerable<T>> GetListAsync(string? whereClause = null, object? param = null, IDbTransaction? tran = null);
        Task<PagedList<T>> GetPagedListAsync(PageQuery query, string sortSql, string? whereClause = null, object? param = null);

        // Raw SQL Support
        Task<IEnumerable<TResult>> QueryListAsync<TResult>(string sql, object? param = null, IDbTransaction? tran = null);
        Task<TResult?> ExecuteScalarAsync<TResult>(string sql, object? param = null, IDbTransaction? tran = null);

        // Command (Write)
        Task<long> InsertAsync(T entity, IDbTransaction? tran = null);
        Task<long> BatchInsertAsync(IEnumerable<T> entities, IDbTransaction? tran = null);

        Task<int> UpdateAsync(T entity, IDbTransaction? tran = null);
        Task<bool> BatchUpdateAsync(IEnumerable<T> entities, IDbTransaction? tran = null);
        IUpdateBuilder<T> CreateUpdateBuilder(TKey id); // 移除 tran 參數 (Builder 通常延遲執行)

        Task<int> DeleteAsync(TKey id, IDbTransaction? tran = null);
    }

    public abstract class BaseRepository<T, TKey> : IBaseRepository<T, TKey> where T : class
    {
        protected readonly IDbExecutor _dbExecutor;

        // [架構升級] 不再需要手動解析 Key，交給底層 Metadata
        // 但為了 BuildWhereClause 方便，我們仍可保留一個預設 Alias
        protected const string DefaultAlias = "t";

        private const int MaxSqlParams = 2000;

        protected BaseRepository(IDbExecutor dbExecutor)
        {
            _dbExecutor = dbExecutor;
        }

        #region Public Query Methods

        public virtual async Task<TResult?> ExecuteScalarAsync<TResult>(string sql, object? param = null, IDbTransaction? tran = null)
        {
            return await _dbExecutor.ExecuteScalarAsync<TResult>(sql, param, tran);
        }

        public virtual async Task<IEnumerable<TResult>> QueryListAsync<TResult>(string sql, object? param = null, IDbTransaction? tran = null)
        {
            return await _dbExecutor.QueryAsync<TResult>(sql, param, tran);
        }

        public virtual async Task<T?> GetAsync(TKey id, IDbTransaction? tran = null)
        {
            string pkCol = SqlBuilder.GetKeyColName<T>();
            string sql = $"{SqlBuilder.BuildSelectSql<T>(DefaultAlias)} WHERE {DefaultAlias}.{pkCol} = @Id";

            return await _dbExecutor.QueryFirstOrDefaultAsync<T>(sql, new { Id = id }, tran);
        }

        public virtual async Task<T?> GetAsync(string whereClause, object? param = null, IDbTransaction? tran = null)
        {
            var (sqlWhere, finalParams) = BuildWhereClause(whereClause, param, DefaultAlias);

            string sql = SqlBuilder.BuildSelectSql<T>(
                tableAlias: DefaultAlias,
                whereClause: sqlWhere // 這裡的 sqlWhere 已經包含了 " WHERE ..."
            );

            return await _dbExecutor.QueryFirstOrDefaultAsync<T>(sql, finalParams, tran);
        }

        public virtual async Task<IEnumerable<T>> GetAllAsync()
        {
            return await GetListAsync();
        }
        #endregion

        #region Protected Advanced Query Logic

        public async Task<IEnumerable<T>> GetListAsync(
            string? whereClause = null,
            object? param = null,
            IDbTransaction? tran = null)
        {
            var (sqlWhere, finalParams) = BuildWhereClause(whereClause, param, DefaultAlias);
            if (sqlWhere == "__NO_ACCESS__") return new List<T>();

            // [升級] 使用 SqlBuilder
            string sql = SqlBuilder.BuildSelectSql<T>(tableAlias: DefaultAlias) + sqlWhere;

            return await _dbExecutor.QueryAsync<T>(sql, finalParams, tran);
        }

        public async Task<PagedList<T>> GetPagedListAsync(
            PageQuery query,
            string sortSql,
            string? whereClause = null,
            object? param = null)
        {
            var (sqlWhere, finalParams) = BuildWhereClause(whereClause, param, DefaultAlias);

            if (sqlWhere == "__NO_ACCESS__")
                return new PagedList<T>(new List<T>(), 0, query.Page, query.PageSize);

            var baseSql = SqlBuilder.BuildSelectSql<T>(tableAlias: DefaultAlias, whereClause: sqlWhere);

            var result = await _dbExecutor.QueryPagedAsync<T>(
                baseSql, finalParams, query.Page, query.PageSize, sortSql
            );

            return new PagedList<T>(result.Items, result.TotalCount, query.Page, query.PageSize);
        }

        /// <summary>
        /// 批次查詢實作
        /// </summary>
        protected async Task<IEnumerable<T>> GetByBatchAsync<TVal>(IEnumerable<TVal> ids, string propName)
        {
            if (ids == null || !ids.Any()) return new List<T>();

            var idList = ids.ToList();
            var allResults = new List<T>();

            var baseSql = SqlBuilder.BuildSelectSql<T>(tableAlias: DefaultAlias);

            // [升級] 使用 SqlBuilder.GetColName 解析 Expression 是最好的
            // 但這裡傳入的是 string propName (Reflection name)
            // 我們可以使用 SqlBuilder.GetColName(propName) (需要擴充，見後文)
            // 暫時先用 SqlSyntax.Escape 加上 Alias

            // 假設 propName 是 "Id"，我們希望得到 "t.[Id]"
            // 這裡無法得知 DB Column Name，只能假設 Property Name = Column Name (或依賴 SqlBuilder 擴充)

            // 為了嚴謹，我們應該擴充 SqlBuilder 支援 string 屬性名查找
            // 這裡先演示理想調用：
            string dbCol = SqlBuilder.GetColName<T>(propName);
            string scopedCol = $"{DefaultAlias}.{dbCol}";

            for (int i = 0; i < idList.Count; i += MaxSqlParams)
            {
                var batchIds = idList.Skip(i).Take(MaxSqlParams).ToList();
                string sql = $"{baseSql} WHERE {scopedCol} IN @Ids";
                var results = await _dbExecutor.QueryAsync<T>(sql, new { Ids = batchIds });
                allResults.AddRange(results);
            }

            return allResults;
        }
        #endregion

        #region Update Methods (CUD)

        // [架構升級]
        // 舊版：手動取得 SQL -> 呼叫 ExecuteScalar
        // 新版：委託 DapperExtensions.InsertAsync，但需要 Connection

        // 這裡遇到 DbExecutor 封裝過深的問題。
        // 如果 DbExecutor 沒有開放 "執行任意 Func<Conn, Task>" 的方法，我們就無法使用 DapperExtensions。
        // 
        // 解決方案：
        // 1. 回到「手動組 SQL」模式 (使用 SqlBuilder 提供的 SQL)。
        // 2. 這符合你的 DbExecutor 設計 (只接收 SQL 字串)。

        public async Task<long> InsertAsync(T entity, IDbTransaction? tran = null)
        {
            // 1. 從 Cache 取得預生成的 SQL
            string sql = SqlBuilder.GetInsertSql<T>(returnId: true); // 需擴充 SqlBuilder

            // 2. 執行
            var newId = await _dbExecutor.ExecuteScalarAsync<long?>(sql, entity, tran);
            return newId ?? 0;
        }

        public virtual async Task<long> BatchInsertAsync(IEnumerable<T> entities, IDbTransaction? tran = null)
        {
            // 1. 取得純 Insert SQL (無 SCOPE_IDENTITY)
            string sql = SqlBuilder.GetInsertSql<T>(returnId: false); // 需擴充 SqlBuilder

            // 2. 執行
            return await _dbExecutor.ExecuteSqlAsync(sql, entities, tran);
        }

        public async Task<int> UpdateAsync(T entity, IDbTransaction? tran = null)
        {
            string? sql = SqlBuilder.GetUpdateSql<T>(); // 需擴充 SqlBuilder

            if (string.IsNullOrEmpty(sql))
                throw new InvalidOperationException($"Type {typeof(T).Name} has no Key defined, cannot Update.");

            return await _dbExecutor.ExecuteSqlAsync(sql, entity, tran);
        }

        public virtual async Task<bool> BatchUpdateAsync(IEnumerable<T> entities, IDbTransaction? tran = null)
        {
            var entityList = entities as IList<T> ?? entities.ToList();
            if (entityList.Count == 0) return false;

            string? sql = SqlBuilder.GetUpdateSql<T>();

            if (string.IsNullOrEmpty(sql))
                throw new InvalidOperationException($"Type {typeof(T).Name} cannot be updated.");

            int affectedRows = await _dbExecutor.ExecuteSqlAsync(sql, entityList, tran);

            if (affectedRows != entityList.Count)
            {
                return false;
            }
            return true;
        }

        public async Task<int> DeleteAsync(TKey id, IDbTransaction? tran = null)
        {
            string? sql = SqlBuilder.GetDeleteSql<T>();

            if (string.IsNullOrEmpty(sql))
                throw new InvalidOperationException($"Type {typeof(T).Name} has no Key defined.");

            // 這裡必須傳入參數 @Id。
            // SqlBuilder 生成的 DeleteSql 固定使用 @Id。
            return await _dbExecutor.ExecuteSqlAsync(sql, new { Id = id }, tran);
        }

        public IUpdateBuilder<T> CreateUpdateBuilder(TKey id)
        {
            // UpdateBuilder 保持不變，它內部會自己處理 SQL 生成
            return new UpdateBuilder<T, TKey>(_dbExecutor, id);
        }
        #endregion

        #region Helpers

        protected static (string SqlWhere, DynamicParameters Params) BuildWhereClause(
            string? externalWhere,
            object? externalParam,
            string? tableAlias)
        {
            var p = new DynamicParameters();
            if (externalParam != null) p.AddDynamicParams(externalParam);

            var conditions = new List<string>();

            if (!string.IsNullOrWhiteSpace(externalWhere))
            {
                conditions.Add($"({externalWhere})");
            }

            if (!conditions.Any()) return (string.Empty, p);
            return (" WHERE " + string.Join(" AND ", conditions), p);
        }
        #endregion
    }
}