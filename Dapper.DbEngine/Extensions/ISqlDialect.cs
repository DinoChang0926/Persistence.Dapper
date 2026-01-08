using Dapper;
using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations.Schema;
using System.Data;
using System.Reflection;
// 引用標準 Column 以支援欄位映射
using ColumnAttribute = System.ComponentModel.DataAnnotations.Schema.ColumnAttribute;
// 引用 Dapper.Contrib 以支援 ExplicitKey, Computed, Write(false)
using DapperComputedAttribute = Dapper.Contrib.Extensions.ComputedAttribute;
using DapperExplicitKeyAttribute = Dapper.Contrib.Extensions.ExplicitKeyAttribute;
using DapperKeyAttribute = Dapper.Contrib.Extensions.KeyAttribute;
using DapperTableAttribute = Dapper.Contrib.Extensions.TableAttribute;
using DapperWriteAttribute = Dapper.Contrib.Extensions.WriteAttribute;

namespace Core.Infrastructure.Data.Extensions
{
    // ========================================================================
    // 1. SQL 方言介面與實作 (Dialect Strategy)
    // ========================================================================

    public interface ISqlDialect
    {
        // 基礎符號定義
        char OpenQuote { get; }
        char CloseQuote { get; }
        string BatchSeperator { get; }
        char ParameterPrefix { get; }

        /// <summary>
        /// 建構 Insert 語句並處理 Identity 回傳 (解決 RETURNING/SCOPE_IDENTITY 差異)
        /// </summary>
        string GetIdentitySql(string tableName, IEnumerable<string> columns, IEnumerable<string> paramNames, string? identityColumn);

        /// <summary>
        /// 生成分頁與總數查詢的批次 SQL
        /// </summary>
        string BuildPagingSql(string baseSql, string orderBy, int offset, int limit);
    }

    public class SqlServerDialect : ISqlDialect
    {
        public char OpenQuote => '[';
        public char CloseQuote => ']';
        public char ParameterPrefix => '@';
        public string BatchSeperator => ";";

        public string GetIdentitySql(string tableName, IEnumerable<string> columns, IEnumerable<string> paramNames, string? identityColumn)
        {
            var sql = $"INSERT INTO {tableName} ({string.Join(", ", columns)}) VALUES ({string.Join(", ", paramNames)});";

            if (!string.IsNullOrEmpty(identityColumn))
            {
                // SQL Server: 附加 SELECT SCOPE_IDENTITY()
                sql += " SELECT CAST(SCOPE_IDENTITY() AS bigint);";
            }
            return sql;
        }

        public string BuildPagingSql(string baseSql, string orderBy, int offset, int limit)
        {
            // SQL Server 的 OFFSET FETCH 強制需要 ORDER BY
            if (string.IsNullOrWhiteSpace(orderBy))
            {
                throw new ArgumentException("SQL Server pagination requires an ORDER BY clause.", nameof(orderBy));
            }

            baseSql = baseSql.Trim().TrimEnd(';');

            // 組合 Batch SQL:
            // 1. 資料查詢: 加上 ORDER BY 與 OFFSET
            // 2. 總數查詢: 包裹子查詢 (Count 不受 Order By 影響)
            var batchSql = $@"
                {baseSql}
                {orderBy}
                OFFSET {offset} ROWS FETCH NEXT {limit} ROWS ONLY;
                
                SELECT COUNT(1) FROM ({baseSql}) AS [CountTable];
            ";

            return batchSql;
        }
    }

    // ========================================================================
    // 2. Dapper 擴充核心 (Main Extensions)
    // ========================================================================

    public static class DapperExtensions
    {
        // 全域配置：預設使用 SQL Server (可在 Program.cs 替換為 PostgresDialect)
        public static ISqlDialect Dialect { get; set; } = new SqlServerDialect();

        private static readonly ConcurrentDictionary<Type, TypeMetadata> _metadataCache = new();

        // ------------------------------------------------------------------------
        // CRUD Operations
        // ------------------------------------------------------------------------

        public static async Task<T?> GetByIdAsync<T, TKey>(this IDbConnection conn, TKey id, IDbTransaction? tx = null) where T : class
        {
            var meta = GetOrAddMetadata<T>();
            var sql = $"SELECT * FROM {meta.TableName} WHERE {meta.KeyColumnName} = {Dialect.ParameterPrefix}Id";

            var param = new DynamicParameters();
            param.Add("Id", id);

            return await conn.QueryFirstOrDefaultAsync<T>(sql, param, tx);
        }

        public static async Task<long> InsertAsync<T>(this IDbConnection conn, T entity, IDbTransaction? tx = null) where T : class
        {
            var meta = GetOrAddMetadata<T>();

            // 情境 A: 有 Key 且非 Explicit (Identity) -> 執行 Insert 並回填 ID
            if (meta.KeyProp != null && !meta.KeyIsExplicit)
            {
                var result = await conn.ExecuteScalarAsync<object>(meta.InsertSqlAndReturnId, entity, tx);
                long newId = result != null ? Convert.ToInt64(result) : 0;

                if (newId > 0 && meta.KeyProp.CanWrite)
                {
                    var underlyingType = Nullable.GetUnderlyingType(meta.KeyProp.PropertyType) ?? meta.KeyProp.PropertyType;
                    meta.KeyProp.SetValue(entity, Convert.ChangeType(newId, underlyingType));
                }
                return newId;
            }
            // 情境 B: 無 Key 或 Explicit Key (Guid/String) -> 直接 Insert
            else
            {
                await conn.ExecuteAsync(meta.InsertSql, entity, tx);
                return 0;
            }
        }

        public static async Task<int> BatchInsertAsync<T>(this IDbConnection conn, IEnumerable<T> entities, IDbTransaction? tx = null) where T : class
        {
            var meta = GetOrAddMetadata<T>();
            // 批次使用純 Insert SQL (不回傳 ID 以提升效能)
            return await conn.ExecuteAsync(meta.InsertSql, entities, tx);
        }

        public static async Task<bool> UpdateAsync<T>(this IDbConnection conn, T entity, IDbTransaction? tx = null) where T : class
        {
            var meta = GetOrAddMetadata<T>();
            if (string.IsNullOrEmpty(meta.UpdateSql)) throw new InvalidOperationException($"Type {typeof(T).Name} has no Key defined for Update.");

            return await conn.ExecuteAsync(meta.UpdateSql, entity, tx) > 0;
        }

        public static async Task<bool> DeleteAsync<T, TKey>(this IDbConnection conn, TKey id, IDbTransaction? tx = null) where T : class
        {
            var meta = GetOrAddMetadata<T>();
            if (string.IsNullOrEmpty(meta.DeleteSql)) throw new InvalidOperationException($"Type {typeof(T).Name} has no Key defined for Delete.");

            var p = new DynamicParameters();
            p.Add("Id", id);

            return await conn.ExecuteAsync(meta.DeleteSql, p, tx) > 0;
        }

        // ------------------------------------------------------------------------
        // Paged Query (Strategy Pattern Implementation)
        // ------------------------------------------------------------------------

        public static async Task<(List<T> Items, int Total)> QueryPagedListAsync<T>(
            this IDbConnection conn,
            string baseSql,
            object? param,
            int page,
            int pageSize,
            string orderBy)
        {
            if (page < 1) page = 1;
            int offset = (page - 1) * pageSize;

            // [修正] 將 baseSql 與 orderBy 分開傳入，讓 Dialect 能生成優化的 Count SQL
            var batchSql = Dialect.BuildPagingSql(baseSql, orderBy, offset, pageSize);

            // 執行 QueryMultiple (一次 Round-trip)
            using var multi = await conn.QueryMultipleAsync(batchSql, param);

            var items = (await multi.ReadAsync<T>()).ToList();
            var total = await multi.ReadFirstAsync<int>();

            return (items, total);
        }

        /// <summary>
        /// 分頁查詢擴充方法
        /// </summary>
        public static async Task<(IEnumerable<T> Items, int TotalCount)> QueryPagedAsync<T>(
            this IDbConnection conn,
            string sql,
            object? param,
            int page,
            int pageSize,
            string orderBy,
            IDbTransaction? tran = null)
        {
            // 1. 計算 Offset
            if (page < 1) page = 1;
            int offset = (page - 1) * pageSize;

            // 2. 利用 Dialect 生成 SQL
            string pagingSql = Dialect.BuildPagingSql(sql, orderBy, offset, pageSize);

            // 3. 執行 QueryMultiple (一次來回，取得兩份結果)
            using var multi = await conn.QueryMultipleAsync(pagingSql, param, transaction: tran);

            var items = await multi.ReadAsync<T>();
            var total = await multi.ReadFirstAsync<int>();

            return (items, total);
        }

        // ========================================================================
        // 3. Metadata Cache & Reflection Logic
        // ========================================================================

        private sealed class TypeMetadata
        {
            public string TableName { get; init; } = null!;
            public string KeyColumnName { get; init; } = null!;
            public PropertyInfo? KeyProp { get; init; }
            public bool KeyIsExplicit { get; init; }
            public string InsertSql { get; init; } = null!;
            public string InsertSqlAndReturnId { get; init; } = null!;
            public string? UpdateSql { get; init; }
            public string? DeleteSql { get; init; }
        }

        private static TypeMetadata GetOrAddMetadata<T>()
        {
            return _metadataCache.GetOrAdd(typeof(T), type =>
            {
                var qOpen = Dialect.OpenQuote;
                var qClose = Dialect.CloseQuote;

                // 1. 解析 Table Name (支援 Schema 屬性)
                var tableAttr = type.GetCustomAttribute<TableAttribute>(); // System.ComponentModel
                var dapperTableAttr = type.GetCustomAttribute<DapperTableAttribute>(); // Dapper.Contrib

                string rawName = tableAttr?.Name ?? dapperTableAttr?.Name ?? type.Name;
                string? explicitSchema = tableAttr?.Schema; // 只有標準 Attribute 支援 Schema

                // 簡單的格式化 (若要更強的清洗邏輯，可參考我們在 SqlSelectBuilder 的實作)
                string formattedTableName = !string.IsNullOrEmpty(explicitSchema)
                    ? $"{qOpen}{explicitSchema}{qClose}.{qOpen}{rawName}{qClose}"
                    : $"{qOpen}{rawName}{qClose}";

                // 2. 篩選屬性
                var props = type.GetProperties().Where(p =>
                    p.CanRead &&
                    !p.IsDefined(typeof(NotMappedAttribute)) &&         // 排除 [NotMapped]
                    !p.IsDefined(typeof(DapperComputedAttribute)) &&    // 排除 [Computed]
                    !IsWriteDisabled(p)                                 // 排除 [Write(false)]
                ).ToList();

                // 3. 解析 Key
                var keyProp = props.FirstOrDefault(p =>
                    p.IsDefined(typeof(DapperKeyAttribute)) ||
                    p.IsDefined(typeof(DapperExplicitKeyAttribute)) ||
                    p.IsDefined(typeof(System.ComponentModel.DataAnnotations.KeyAttribute)));

                // Fallback: 找 "Id"
                if (keyProp == null)
                {
                    keyProp = props.FirstOrDefault(p => p.Name.Equals("Id", StringComparison.OrdinalIgnoreCase));
                }

                bool keyIsExplicit = keyProp?.IsDefined(typeof(DapperExplicitKeyAttribute)) ?? false;

                // 智慧判斷 Explicit Key (String/Guid 視為 Explicit)
                if (keyProp != null && !keyIsExplicit)
                {
                    var typeCode = Type.GetTypeCode(Nullable.GetUnderlyingType(keyProp.PropertyType) ?? keyProp.PropertyType);
                    if (typeCode == TypeCode.String || typeCode == TypeCode.Object) // Object usually means Guid in DB context
                    {
                        keyIsExplicit = true;
                    }
                }

                // 4. 解析 Column Names (使用標準 [Column] Attribute)
                string GetColName(PropertyInfo p)
                {
                    var colAttr = p.GetCustomAttribute<ColumnAttribute>();
                    return colAttr != null && !string.IsNullOrEmpty(colAttr.Name) ? colAttr.Name! : p.Name;
                }

                string keyColName = keyProp != null ? $"{qOpen}{GetColName(keyProp)}{qClose}" : "";

                // --- 生成 SQL ---

                // INSERT
                var insertProps = props.Where(p => keyIsExplicit || p != keyProp).ToList();
                var columnList = insertProps.Select(p => $"{qOpen}{GetColName(p)}{qClose}");
                var paramList = insertProps.Select(p => $"{Dialect.ParameterPrefix}{p.Name}");

                var insertSql = Dialect.GetIdentitySql(formattedTableName, columnList, paramList, null);

                var insertSqlIdentity = insertSql;
                if (keyProp != null && !keyIsExplicit)
                {
                    // 傳入 Raw Key Name 讓 Dialect 決定如何回傳
                    insertSqlIdentity = Dialect.GetIdentitySql(formattedTableName, columnList, paramList, GetColName(keyProp));
                }

                // UPDATE
                string? updateSql = null;
                if (keyProp != null)
                {
                    var updateProps = props.Where(p => p != keyProp && p.CanWrite).ToList();
                    var setClause = string.Join(", ", updateProps.Select(p => $"{qOpen}{GetColName(p)}{qClose} = {Dialect.ParameterPrefix}{p.Name}"));
                    updateSql = $"UPDATE {formattedTableName} SET {setClause} WHERE {keyColName} = {Dialect.ParameterPrefix}{keyProp.Name}"; // 修正: Update 使用 Key 屬性名作為參數
                }

                // DELETE
                string? deleteSql = null;
                if (keyProp != null)
                {
                    // Delete 固定使用 @Id 作為參數
                    deleteSql = $"DELETE FROM {formattedTableName} WHERE {keyColName} = {Dialect.ParameterPrefix}Id";
                }

                return new TypeMetadata
                {
                    TableName = formattedTableName,
                    KeyColumnName = keyColName,
                    KeyProp = keyProp,
                    KeyIsExplicit = keyIsExplicit,
                    InsertSql = insertSql,
                    InsertSqlAndReturnId = insertSqlIdentity,
                    UpdateSql = updateSql,
                    DeleteSql = deleteSql
                };
            });
        }

        private static bool IsWriteDisabled(PropertyInfo p)
        {
            var writeAttr = p.GetCustomAttribute<DapperWriteAttribute>();
            return writeAttr != null && !writeAttr.Write;
        }
    }
}