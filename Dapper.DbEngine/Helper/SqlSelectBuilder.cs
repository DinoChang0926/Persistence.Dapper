using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations.Schema; // 標準 Schema (Table, Column, NotMapped)
using System.Reflection;
using System.Text;

// 引用 Dapper.Contrib 以支援 ExplicitKey, Computed, Write(false)
using DapperComputedAttribute = Dapper.Contrib.Extensions.ComputedAttribute;
// 相容舊有代碼若使用了 Dapper 的 Table
using DapperTableAttribute = Dapper.Contrib.Extensions.TableAttribute;
using DapperWriteAttribute = Dapper.Contrib.Extensions.WriteAttribute;
// 解決 TableAttribute 名稱衝突
using TableAttribute = System.ComponentModel.DataAnnotations.Schema.TableAttribute;

namespace Dapper.DbEngine.Helper
{
    /// <summary>
    /// [高效能] 靜態 SQL SELECT 語句建構器。
    /// <para>特點：Metadata 快取、Zero Allocation 字串拼接、統一 Alias 策略。</para>
    /// </summary>
    public static class SqlSelectBuilder
    {
        // 使用 ConcurrentDictionary 保證多執行緒下的 Metadata 快取安全
        private static readonly ConcurrentDictionary<Type, SelectMetadata> _cache = new();

        /// <summary>
        /// 取得結構化的欄位資訊 (專用於 CTE / UNION / Complex Joins / Dapper Multi-Mapping)
        /// </summary>
        /// <param name="tableAlias">資料表別名 (e.g. "se")</param>
        /// <param name="aliasPrefix">欄位前綴 (e.g. "Service_")</param>
        public static IEnumerable<ColumnSchema> GetColumnSchemas<T>(string tableAlias, string aliasPrefix)
        {
            var meta = GetOrAddMetadata<T>();

            foreach (var col in meta.Columns)
            {
                // 1. Alias: 組合前綴並轉義 -> "[Service_Id]"
                // 使用 SqlSyntax.Escape 確保安全
                var rawAliasName = aliasPrefix + col.RawPropName;
                var quotedAlias = SqlSyntax.Escape(rawAliasName);

                // 2. PropNameQuoted: 原始屬性名 -> "[Id]" (供 Dapper SplitOn 使用)
                var propNameQuoted = SqlSyntax.Escape(col.RawPropName);

                // 3. Source Column: 套用 Table Alias -> "se.[Id]"
                // col.DbColQuoted 已經是 "[Id]"，ApplyAlias 會把它變成 "se.[Id]"
                string sourceCol = SqlSyntax.ApplyAlias(col.DbColQuoted, tableAlias);

                // [防護] DateTime 轉換邏輯 (維持業務邏輯一致性)
                if (col.IsDateTime)
                {
                    sourceCol = $"TRY_CONVERT(datetime2, NULLIF({sourceCol}, ''))";
                }

                // 4. Selection SQL: "se.[Id] AS [Service_Id]"
                var selection = $"{sourceCol} AS {quotedAlias}";

                yield return new ColumnSchema(selection, quotedAlias, propNameQuoted);
            }
        }

        // 定義回傳結構 (若尚未定義)
        public record ColumnSchema(string SelectionSql, string QuotedAlias, string QuotedPropName);

        /// <summary>
        /// 取得欄位列表字串 (e.g. "t.[Id], t.[Name] AS [Name]")
        /// </summary>
        public static string GetColumns<T>(string? tableAlias = null, string? columnPrefix = null)
        {
            var meta = GetOrAddMetadata<T>();
            return meta.BuildColumnString(tableAlias, columnPrefix);
        }

        /// <summary>
        /// 取得欄位列表 (IEnumerable)，用於特殊組裝 (如 CTE, UNION)
        /// </summary>
        public static IEnumerable<string> GetColumnList<T>(string? tableAlias = null, string? columnPrefix = null)
        {
            var meta = GetOrAddMetadata<T>();
            return meta.BuildColumnEnumerable(tableAlias, columnPrefix);
        }

        /// <summary>
        /// 產生標準單表 SELECT SQL
        /// </summary>
        /// <param name="tableAlias">統一的 Table Alias (建議使用 "t")</param>
        /// <param name="whereClause">WHERE 子句 (需包含 "WHERE" 關鍵字或由外部組裝)</param>      
        public static string BuildSelectSql<T>(
            string? tableAlias = null,
            string? whereClause = null)
        {
            var meta = GetOrAddMetadata<T>();

            // 使用 StringBuilder 進行高效組裝
            var sb = new StringBuilder("SELECT ");

            // 1. Columns (自動注入 Alias)
            sb.Append(meta.BuildColumnString(tableAlias, null));

            // 2. FROM [Schema].[Table]
            sb.Append(" FROM ").Append(meta.FormattedTableName);

            // 3. Table Alias
            if (!string.IsNullOrWhiteSpace(tableAlias))
            {
                // [安全性] Alias 也必須經過嚴格轉義
                sb.Append(' ').Append(SqlSyntax.Escape(tableAlias));
            }

            // 4. Where (注意：外部傳入的 whereClause 預期已經處理好 Alias)
            if (!string.IsNullOrWhiteSpace(whereClause))
            {
                // 容錯處理：若外部沒加 WHERE 關鍵字，可在此判斷 (依團隊規範)
                if (!whereClause.TrimStart().StartsWith("WHERE", StringComparison.OrdinalIgnoreCase))
                    sb.Append(" WHERE ");

                sb.Append(whereClause);
            }

            return sb.ToString();
        }

        /// <summary>
        /// 取得已格式化的 Table Name (包含 Schema 與引號)
        /// </summary>
        public static string GetFormattedTableName<T>() => GetOrAddMetadata<T>().FormattedTableName;

        // ========================================================================
        // Internal Metadata & Logic (內部中繼資料結構)
        // ========================================================================

        private sealed class SelectMetadata
        {
            /// <summary>預先格式化好的表名 (e.g. "[dbo].[Users]")</summary>
            public string FormattedTableName { get; init; } = null!;

            /// <summary>預先解析好的欄位資訊</summary>
            public (string DbColQuoted, string RawPropName, bool IsDateTime)[] Columns { get; init; } = Array.Empty<(string, string, bool)>();

            /// <summary>
            /// 建構 SELECT 欄位字串 (核心熱路徑)
            /// </summary>
            public string BuildColumnString(string? tableAlias, string? colPrefix)
            {
                var sb = new StringBuilder();
                bool first = true;

                foreach (var col in Columns)
                {
                    if (!first) sb.Append(",\n");
                    first = false;

                    // [業務邏輯] DateTime 轉換：處理空字串與 NULL
                    if (col.IsDateTime) sb.Append("TRY_CONVERT(datetime2, NULLIF(");

                    // [關鍵修正] 使用 SqlSyntax.ApplyAlias 進行智慧注入
                    // 這裡不會盲目地 "t." + "[Col]"，而是先檢查
                    string scopedCol = SqlSyntax.ApplyAlias(col.DbColQuoted, tableAlias ?? string.Empty);
                    sb.Append(scopedCol);

                    if (col.IsDateTime) sb.Append(", ''))");

                    // AS Clause (C# Property Name)
                    sb.Append(" AS ");

                    // Prefix 處理 (通常用於 JOIN 時區分欄位)
                    // 這裡手動拼接 [PrefixPropName] 以節省 Escape 開銷 (因 PropName 已知安全)
                    sb.Append('[');
                    if (!string.IsNullOrEmpty(colPrefix)) sb.Append(colPrefix);
                    sb.Append(col.RawPropName);
                    sb.Append(']');
                }
                return sb.ToString();
            }

            /// <summary>
            /// 建構欄位字串列表 (IEnumerable)
            /// </summary>
            public IEnumerable<string> BuildColumnEnumerable(string? tableAlias, string? colPrefix)
            {
                foreach (var col in Columns)
                {
                    var sb = new StringBuilder();
                    if (col.IsDateTime) sb.Append("TRY_CONVERT(datetime2, NULLIF(");

                    sb.Append(SqlSyntax.ApplyAlias(col.DbColQuoted, tableAlias ?? string.Empty));

                    if (col.IsDateTime) sb.Append(", ''))");

                    sb.Append(" AS ");
                    sb.Append('[');
                    if (!string.IsNullOrEmpty(colPrefix)) sb.Append(colPrefix);
                    sb.Append(col.RawPropName);
                    sb.Append(']');

                    yield return sb.ToString();
                }
            }
        }

        /// <summary>
        /// [反射層] 讀取並快取型別 T 的 Metadata (只會在 App 啟動或第一次存取時執行)
        /// </summary>
        private static SelectMetadata GetOrAddMetadata<T>()
        {
            return _cache.GetOrAdd(typeof(T), type =>
            {
                // --- 1. Table Name 解析 ---
                // 優先權: [Table] > [Dapper.Table] > Class Name
                var tableAttr = type.GetCustomAttribute<TableAttribute>();
                var dapperTableAttr = type.GetCustomAttribute<DapperTableAttribute>();

                string rawName = tableAttr?.Name ?? dapperTableAttr?.Name ?? type.Name;
                string? explicitSchema = tableAttr?.Schema; // DapperAttr 不支援 Schema

                // 若無明確 Schema 但名稱包含點號 (e.g. "dbo.Users")，嘗試拆解
                if (string.IsNullOrEmpty(explicitSchema) && rawName.Contains('.'))
                {
                    var parts = rawName.Split('.');
                    if (parts.Length == 2)
                    {
                        explicitSchema = parts[0];
                        rawName = parts[1];
                    }
                }

                // 清洗與轉義 (使用 SqlSyntax 統一標準)
                string Clean(string? input) => input?.Replace("\"", "").Replace("`", "").Trim() ?? "";

                // [關鍵] 在 Metadata 階段就將表名 Escape 好，後續直接使用
                string formattedTable = !string.IsNullOrEmpty(explicitSchema)
                    ? $"{SqlSyntax.Escape(Clean(explicitSchema))}.{SqlSyntax.Escape(Clean(rawName))}"
                    : SqlSyntax.Escape(Clean(rawName));

                // --- 2. Columns 解析 ---
                var props = type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                                .Where(p => p.CanRead);

                var colList = new List<(string, string, bool)>();

                foreach (var p in props)
                {
                    // 排除邏輯：[NotMapped], [Computed], [Write(false)]
                    if (p.IsDefined(typeof(NotMappedAttribute)) ||
                        p.IsDefined(typeof(DapperComputedAttribute)) ||
                        (p.GetCustomAttribute<DapperWriteAttribute>()?.Write == false))
                    {
                        continue;
                    }

                    var colAttr = p.GetCustomAttribute<ColumnAttribute>();
                    var rawDbName = colAttr?.Name ?? p.Name;

                    // [關鍵] 儲存時就已經是標準的 "[Col]" 格式，減少 Runtime 計算
                    string dbColQuoted = SqlSyntax.Escape(rawDbName);
                    string rawPropName = p.Name;

                    // 判斷是否為 DateTime (含 Nullable)
                    bool isDateTime = p.PropertyType == typeof(DateTime) ||
                                      p.PropertyType == typeof(DateTime?) ||
                                      Nullable.GetUnderlyingType(p.PropertyType) == typeof(DateTime);

                    colList.Add((dbColQuoted, rawPropName, isDateTime));
                }

                return new SelectMetadata
                {
                    FormattedTableName = formattedTable,
                    Columns = colList.ToArray()
                };
            });
        }
    }
}