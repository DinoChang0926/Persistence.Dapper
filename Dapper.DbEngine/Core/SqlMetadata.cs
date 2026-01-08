using Dapper.DbEngine.Helper;
using System.Collections.Concurrent;
using System.Text;

namespace Dapper.DbEngine.Core
{
    // ===================================================================================
    // 1. 非泛型核心 (Core Engine)：負責邏輯生成與動態型別快取
    //    這裡取代了原本的 SqlMetadataProvider，並收納了所有 Generate 邏輯
    // ===================================================================================
    public static class SqlMetadata
    {
        // 快取: (Type + TableName) -> SQL
        // 使用 Tuple (Type, string) 作為 Key，以支援動態 Table Name
        private static readonly ConcurrentDictionary<(Type, string?), string> _insertCache = new();
        private static readonly ConcurrentDictionary<(Type, string?), string> _batchInsertCache = new();
        private static readonly ConcurrentDictionary<(Type, string?), string> _updateCache = new();
        private static readonly ConcurrentDictionary<(Type, string?), string> _deleteCache = new();

        // -------------------------------------------------------------------------
        // Public Dynamic API (供 Service 層傳入 Type 使用)
        // -------------------------------------------------------------------------

        public static string GetInsertSql(Type type, string? tableName = null)
        {
            return _insertCache.GetOrAdd((type, tableName), k => GenerateInsertSql(k.Item1, k.Item2, returnIdentity: true));
        }

        public static string GetBatchInsertSql(Type type, string? tableName = null)
        {
            return _batchInsertCache.GetOrAdd((type, tableName), k => GenerateInsertSql(k.Item1, k.Item2, returnIdentity: false));
        }

        public static string GetUpdateSql(Type type, string? tableName = null)
        {
            return _updateCache.GetOrAdd((type, tableName), k => GenerateUpdateSql(k.Item1, k.Item2));
        }

        public static string GetDeleteSql(Type type, string? tableName = null)
        {
            return _deleteCache.GetOrAdd((type, tableName), k => GenerateDeleteSql(k.Item1, k.Item2));
        }

        // -------------------------------------------------------------------------
        // Internal Generators (邏輯核心 - 這裡的代碼是從原本泛型版搬過來的，並改為 Type 參數)
        // -------------------------------------------------------------------------

        private static string GenerateInsertSql(Type type, string? tableName, bool returnIdentity)
        {
            var targetTable = tableName ?? SqlHelper.GetTableName(type); // 這裡需要 SqlHelper 支援 (Type)

            // 過濾：已映射 + 非計算 + 非主鍵 (假設 PK 為 Identity)
            var props = type.GetProperties().Where(p =>
                SqlHelper.IsMapped(p)
                && !SqlHelper.IsComputed(p)
                && !SqlHelper.IsIdentity(p)
            ).ToList();

            if (!props.Any()) return string.Empty;

            var sb = new StringBuilder();
            sb.Append("INSERT INTO \n").Append(targetTable).Append(" (");
            sb.Append(string.Join(",\n ", props.Select(p => SqlSyntax.Escape(SqlHelper.GetColName(p)))));
            sb.Append(") \nVALUES \n(");
            sb.Append(string.Join(", ", props.Select(p => $"@{p.Name}")));
            sb.Append(");");

            if (returnIdentity)
            {
                sb.Append(" SELECT CAST(SCOPE_IDENTITY() as BIGINT);");
            }

            return sb.ToString();
        }

        private static string GenerateUpdateSql(Type type, string? tableName)
        {
            var targetTable = tableName ?? SqlHelper.GetTableName(type);
            var pkProp = SqlHelper.GetKeyProperty(type); // 這裡需要 SqlHelper 支援 (Type)

            if (pkProp == null) return string.Empty; // Fail Fast

            var pkCol = SqlHelper.GetColName(pkProp);

            var updateProps = type.GetProperties().Where(p =>
                SqlHelper.IsMapped(p) &&
                !SqlHelper.IsComputed(p) &&
                !SqlHelper.IsKey(p)
            ).ToList();

            if (!updateProps.Any()) return string.Empty;

            var sb = new StringBuilder();
            sb.Append("UPDATE ").Append(targetTable).Append(" SET ");
            sb.Append(string.Join(", ", updateProps.Select(p =>
                $"{SqlSyntax.Escape(SqlHelper.GetColName(p))} = @{p.Name}"
            )));
            sb.Append(" WHERE ");
            sb.Append(SqlSyntax.Escape(pkCol)).Append(" = @").Append(pkProp.Name);

            return sb.ToString();
        }

        private static string GenerateDeleteSql(Type type, string? tableName)
        {
            var targetTable = tableName ?? SqlHelper.GetTableName(type);
            var pkProp = SqlHelper.GetKeyProperty(type);

            if (pkProp == null) return string.Empty;

            var pkCol = SqlHelper.GetColName(pkProp);

            return $"DELETE FROM {targetTable} WHERE {SqlSyntax.Escape(pkCol)} = @{pkProp.Name}";
        }
    }

    // ===================================================================================
    // 2. 泛型封裝 (Generic Wrapper)：保留給 BaseRepository<T> 使用，提供最高效能
    // ===================================================================================
#pragma warning disable S2743
    public static class SqlMetadata<T> where T : class
    {
        // 靜態初始化的效能最高，因為它只會在 AppDomain 載入 T 時執行一次
        // 這裡直接委派給非泛型的核心邏輯

        public static readonly string InsertSql = SqlMetadata.GetInsertSql(typeof(T));
        public static readonly string BatchInsertSql = SqlMetadata.GetBatchInsertSql(typeof(T));
        public static readonly string UpdateSql = SqlMetadata.GetUpdateSql(typeof(T));
        public static readonly string DeleteSql = SqlMetadata.GetDeleteSql(typeof(T));

        // 若需要動態表名，依舊可以呼叫核心
        public static string GetInsertSql(string? tableName = null)
            => string.IsNullOrEmpty(tableName) ? InsertSql : SqlMetadata.GetInsertSql(typeof(T), tableName);

        public static string GetBatchInsertSql(string? tableName = null)
            => string.IsNullOrEmpty(tableName) ? BatchInsertSql : SqlMetadata.GetBatchInsertSql(typeof(T), tableName);

        public static string GetUpdateSql(string? tableName = null)
            => string.IsNullOrEmpty(tableName) ? UpdateSql : SqlMetadata.GetUpdateSql(typeof(T), tableName);

        public static string GetDeleteSql(string? tableName = null)
            => string.IsNullOrEmpty(tableName) ? DeleteSql : SqlMetadata.GetDeleteSql(typeof(T), tableName);
    }
}