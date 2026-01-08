using Base.Models.Common;
using Dapper;
using Dapper.DbEngine.Abstractions;
using Dapper.DbEngine.Core;
using Dapper.DbEngine.Helper;
using System.ComponentModel.DataAnnotations.Schema;
using System.Data;
using System.Reflection;

namespace Base.Repository
{
    public interface IBaseRepository<T, TKey> where T : class
    {
        Task<IEnumerable<TResult>> QueryListAsync<TResult>(string sql, object? param = null, IDbTransaction? tran = null);
        Task<TResult?> ExecuteScalarAsync<TResult>(string sql, object? param = null, IDbTransaction? tran = null);
        Task<T?> GetAsync(TKey id);
        Task<T?> GetAsync(string whereClause, object? param = null, IDbTransaction? tran = null);
        Task<IEnumerable<T>> GetAllAsync();
        Task<IEnumerable<T>> GetListAsync(string? whereClause = null, object? param = null, IDbTransaction? tran = null);
        Task<PagedList<T>> GetPagedListAsync(PageQuery query, string sortSql, string? whereClause = null, object? param = null);
        IUpdateBuilder<T> CreateUpdateBuilder(TKey id, IDbTransaction? tran = null);
        Task<long> InsertAsync(T entity, string? tableName = null, IDbTransaction? tran = null);
        Task<int> UpdateAsync(T entity, string? tableName = null, IDbTransaction? tran = null);
        Task<int> DeleteAsync(TKey id, string? tableName = null, IDbTransaction? tran = null);
        Task<long> BatchInsertAsync(IEnumerable<T> entities, string? tableName = null, IDbTransaction? tran = null);
        Task<bool> BatchUpdateAsync(IEnumerable<T> entities, string? tableName = null, IDbTransaction? tran = null);
    }

    public abstract class BaseRepository<T, TKey> : IBaseRepository<T, TKey> where T : class
    {
        protected readonly IDbExecutor _dbExecutor;
        protected readonly string? _dbKeyColumnName;

        // [架構決策] 定義全域唯一的 Alias，確保 SELECT/WHERE/ORDER BY 上下文一致
        protected const string DefaultAlias = "t";

        private const int MaxSqlParams = 2000;

        protected BaseRepository(IDbExecutor dbExecutor)
        {
            _dbExecutor = dbExecutor;
            _dbKeyColumnName = ResolvePrimaryKey();
        }

        #region Public Query Methods
        public virtual async Task<TResult?> ExecuteScalarAsync<TResult>(string sql, object? param = null, IDbTransaction? tran = null)
        {
            return await _dbExecutor.ExecuteScalarAsync<TResult>(sql, param, tran);
        }

        public virtual async Task<IEnumerable<TResult>> QueryListAsync<TResult>(string sql, object? param = null, IDbTransaction? tran = null)
        {
            // Dapper 能夠自動處理單一欄位到 Primitive Type (string, int) 的映射
            return await _dbExecutor.QueryAsync<TResult>(sql, param, tran);
        }

        public virtual async Task<T?> GetAsync(TKey id)
        {
            // 單筆查詢通常不需要複雜 Alias，但為了習慣一致，我們還是可以加上
            string sql = SqlSelectBuilder.BuildSelectSql<T>(
                tableAlias: DefaultAlias,
                whereClause: $"{DefaultAlias}.{_dbKeyColumnName} = @Id"
            );
            return await _dbExecutor.QueryFirstOrDefaultAsync<T>(sql, new { Id = id });
        }

        public virtual async Task<T?> GetAsync(string whereClause, object? param = null, IDbTransaction? tran = null)
        {
            string sql = SqlSelectBuilder.BuildSelectSql<T>(
                tableAlias: DefaultAlias,
                whereClause: whereClause
            );

            // 2. 執行查詢
            return await _dbExecutor.QueryFirstOrDefaultAsync<T>(sql, param, tran);
        }

        public virtual async Task<IEnumerable<T>> GetAllAsync()
        {
            return await GetListAsync();
        }
        #endregion

        #region Protected Advanced Query Logic

        /// <summary>
        /// [核心方法] 取得清單 (無分頁)
        /// </summary>
        public async Task<IEnumerable<T>> GetListAsync(
            string? whereClause = null,
            object? param = null,
            IDbTransaction? tran = null)
        {
            // 1. 組裝 WHERE (傳入 Alias)
            var (sqlWhere, finalParams) = BuildWhereClause(whereClause, param, DefaultAlias);

            // Fail Fast
            if (sqlWhere == "__NO_ACCESS__") return new List<T>();

            // 2. 組裝 SELECT (傳入 Alias)
            var sql = SqlSelectBuilder.BuildSelectSql<T>(tableAlias: DefaultAlias) + sqlWhere;

            // 3. 執行
            return await _dbExecutor.QueryAsync<T>(sql, finalParams, tran);
        }

        /// <summary>
        /// [核心方法] 統一分頁查詢
        /// </summary>
        public async Task<PagedList<T>> GetPagedListAsync(
            PageQuery query,
            string sortSql,
            string? whereClause = null,

            object? param = null)
        {

            // 1. 組裝 WHERE (傳入 Alias)
            var (sqlWhere, finalParams) = BuildWhereClause(whereClause, param, DefaultAlias);

            if (sqlWhere == "__NO_ACCESS__")
                return new PagedList<T>(new List<T>(), 0, query.Page, query.PageSize);

            // 2. 組裝 SELECT (傳入 Alias)
            var baseSql = SqlSelectBuilder.BuildSelectSql<T>(tableAlias: DefaultAlias, whereClause: sqlWhere);

            // 3. 執行
            var result = await _dbExecutor.QueryPagedAsync<T>(
                baseSql, finalParams, query.Page, query.PageSize, sortSql
            );

            return new PagedList<T>(result.Items, result.TotalCount, query.Page, query.PageSize);
        }

        /// <summary>
        /// 批次查詢實作 (解決 2000 參數限制)
        /// </summary>
        protected async Task<IEnumerable<T>> GetByBatchAsync<TVal>(IEnumerable<TVal> ids, string columnName)
        {
            if (ids == null || !ids.Any()) return new List<T>();

            var idList = ids.ToList();
            var allResults = new List<T>();

            // 統一使用 Alias，避免混淆
            var baseSql = SqlSelectBuilder.BuildSelectSql<T>(tableAlias: DefaultAlias);

            // 確保 columnName 有正確的前綴 (如果傳入的是 "Id"，變為 "t.Id")
            string scopedCol = columnName.Contains(".") ? columnName : $"{DefaultAlias}.{columnName}";

            for (int i = 0; i < idList.Count; i += MaxSqlParams)
            {
                var batchIds = idList.Skip(i).Take(MaxSqlParams).ToList();

                // WHERE t.Id IN @Ids
                string sql = $"{baseSql} WHERE {scopedCol} IN @Ids";

                var results = await _dbExecutor.QueryAsync<T>(sql, new { Ids = batchIds });
                allResults.AddRange(results);
            }

            return allResults;
        }
        #endregion
        #region Update Methods

        public async Task<long> InsertAsync(T entity, string? tableName = null, IDbTransaction? tran = null)
        {
            string sql = SqlMetadata<T>.GetInsertSql(tableName);

            // ExecuteScalarAsync 自動處理 SCOPE_IDENTITY 的回傳轉型
            var newId = await _dbExecutor.ExecuteScalarAsync<long?>(sql, entity, tran);
            return newId ?? 0;
        }

        public virtual async Task<long> BatchInsertAsync(IEnumerable<T> entities, string? tableName = null, IDbTransaction? tran = null)
        {
            // [重點] 使用 GetBatchInsertSql (無回傳值，純 Insert)
            // 這樣 Dapper 才能正確處理 pipeline，且回傳受影響總行數
            string sql = SqlMetadata<T>.GetBatchInsertSql(tableName);

            // ExecuteSqlAsync 回傳 int (Affected Rows)
            return await _dbExecutor.ExecuteSqlAsync(sql, entities, tran);
        }

        public async Task<int> UpdateAsync(T entity, string? tableName = null, IDbTransaction? tran = null)
        {
            string sql = SqlMetadata<T>.GetUpdateSql(tableName);

            if (string.IsNullOrEmpty(sql))
                throw new InvalidOperationException($"Type {typeof(T).Name} does not have a Primary Key defined, cannot perform Update.");

            return await _dbExecutor.ExecuteSqlAsync(sql, entity, tran);
        }

        public virtual async Task<bool> BatchUpdateAsync(IEnumerable<T> entities, string? tableName = null, IDbTransaction? tran = null)
        {
            // 1. Materialize List (避免重複列舉並取得預期數量)
            // 若傳入的是 Linq Query (Deferred Execution)，這裡會立即執行
            var entityList = entities as IList<T> ?? entities.ToList();

            if (entityList.Count == 0) return false;

            // 2. 取得 SQL (重用 SqlMetadata 的 UpdateSql)
            // Update 通常不需要像 Insert 那樣區分 Batch/Single，因為都不需要回傳 Identity
            string sql = SqlMetadata<T>.GetUpdateSql(tableName);

            if (string.IsNullOrEmpty(sql))
            {
                throw new InvalidOperationException(
                    $"Entity {typeof(T).Name} does not have a Primary Key or updateable columns defined. Batch Update aborted.");
            }

            // 3. 執行批次更新 (Atomic Execution via Dapper)
            // DbExecutor.ExecuteSqlAsync 接收 IEnumerable 時，會自動進行參數綁定迭代
            // 回傳值 affectedRows 是所有批次指令受影響行數的總和
            int affectedRows = await _dbExecutor.ExecuteSqlAsync(sql, entityList, tran);

            // 4. 嚴格一致性驗證 (Safety Check)
            // 預期：每一筆實體都應該成功更新 1 行資料
            // 若 affectedRows < entityList.Count，代表有資料 ID 不存在 (可能已被刪除)
            if (affectedRows != entityList.Count)
            {
                // [架構決策] 這裡回傳 false，由呼叫端決定是否要 Throw Exception 或 Rollback
                // 若系統要求強一致性 (ACID)，建議呼叫端收到 false 後立即 Rollback Transaction
                return false;
            }

            return true;
        }

        public async Task<int> DeleteAsync(TKey id, string? tableName = null, IDbTransaction? tran = null)
        {
            string sql = SqlMetadata<T>.GetDeleteSql(tableName);

            // 必須找出 PK 的屬性名稱 (例如 "Id" 或 "UserId") 才能建立參數
            var pkPropName = SqlHelper.GetKeyProperty<T>()?.Name
                             ?? throw new InvalidOperationException("PK not found");

            // 使用 Dapper 的 DynamicParameters 建立參數
            var param = new DynamicParameters();
            param.Add(pkPropName, id);

            return await _dbExecutor.ExecuteSqlAsync(sql, param, tran);
        }

        public IUpdateBuilder<T> CreateUpdateBuilder(TKey id, IDbTransaction? tran = null)
        {
            return new UpdateBuilder<T, TKey>(_dbExecutor, id);
        }
        #endregion

        #region Helpers

        /// <summary>
        /// [DRY] 統一組裝 WHERE (Alias Context Aware)
        /// </summary>
        protected static (string SqlWhere, DynamicParameters Params) BuildWhereClause(
            string? externalWhere,
            object? externalParam,
            string? tableAlias)
        {
            var p = new DynamicParameters();
            if (externalParam != null) p.AddDynamicParams(externalParam);

            var conditions = new List<string>();

            // A. 外部條件
            if (!string.IsNullOrWhiteSpace(externalWhere))
            {
                // 注意：呼叫端必須保證 externalWhere 內的欄位已正確加上 alias
                // 或者是使用 QueryBuilder.BuildCondition 生成的
                conditions.Add($"({externalWhere})");
            }


            if (!conditions.Any()) return (string.Empty, p);
            return (" WHERE " + string.Join(" AND ", conditions), p);
        }

        private static string? ResolvePrimaryKey()
        {
            var type = typeof(T);
            var props = type.GetProperties();

            // 1. 嘗試查找 Key Attribute
            var keyProp = props.FirstOrDefault(p =>
                p.IsDefined(typeof(Dapper.Contrib.Extensions.ExplicitKeyAttribute)) ||
                p.IsDefined(typeof(Dapper.Contrib.Extensions.KeyAttribute)) ||
                p.IsDefined(typeof(System.ComponentModel.DataAnnotations.KeyAttribute)));

            // 2. Fallback: 查找名為 "Id" 的屬性
            if (keyProp == null)
            {
                keyProp = props.FirstOrDefault(p => p.Name.Equals("Id", StringComparison.OrdinalIgnoreCase));
            }

            // [核心修改] 找不到 Key 時，不再拋出異常，而是回傳 null
            // 這代表此 Model 是一個 "Keyless Entity" (無鍵實體)，通常僅用於查詢 (View/DTO)
            if (keyProp == null)
            {
                return null;
            }

            var colAttr = keyProp.GetCustomAttribute<ColumnAttribute>();
            var rawName = colAttr?.Name ?? keyProp.Name;

            return $"[{rawName.Trim('[', ']')}]";
        }


        #endregion
    }
}