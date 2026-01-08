using Dapper.Contrib.Extensions; // 需要 Dapper.Contrib
using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;


namespace Dapper.DbEngine.Helper
{
    /// <summary>
    /// 提供資料庫映射的中介資料解析，包含高效快取機制與嚴格的契約強制。
    /// <para>設計目標：O(1) 運行效能、防止 SQL 邏輯錯誤、自動處理 Snake_case 映射。</para>
    /// </summary>
    public static class SqlHelper
    {
        // =========================================================================================
        // 快取層 (Caching Layer)
        // =========================================================================================

        // 1. 屬性中介資料快取：PropertyInfo -> Metadata
        private static readonly ConcurrentDictionary<PropertyInfo, ColumnMetadata> _metadataCache = new();

        // 2. 類別主鍵快取：Type -> Key PropertyInfo
        private static readonly ConcurrentDictionary<Type, PropertyInfo> _typeKeyCache = new();

        // 3. SELECT 列表字串快取：Type -> "col_name AS PropName, ..."
        private static readonly ConcurrentDictionary<Type, string> _selectAliasCache = new();

        // 4. 快取 Table Name：Type -> "TableName"
        private static readonly ConcurrentDictionary<Type, string> _tableNameCache = new();

        /// <summary>
        /// 內部中介資料容器 (Immutable Record)
        /// <para>使用自定義屬性名稱以避免遮蔽外部靜態方法 (Fix S3218)</para>
        /// </summary>
        private sealed record ColumnMetadata(string ColName, bool HasMapping, bool IsPrimaryKey);

        // =========================================================================================
        // 公開 API - 欄位名稱獲取 (Column Name Resolution)
        // =========================================================================================
        /// <summary>
        /// 取得實體對應的資料庫 Table 名稱。
        /// <para>優先讀取 [Table] Attribute，若無則回傳類別名稱。</para>
        /// </summary>
        public static string GetTableName<T>()
        {
            return _tableNameCache.GetOrAdd(typeof(T), type =>
            {
                // 1. 嘗試讀取標準 Schema TableAttribute
                // 注意：必須使用完整名稱以避免與 Dapper.Contrib 的 TableAttribute 衝突
                var attr = type.GetCustomAttribute<System.ComponentModel.DataAnnotations.Schema.TableAttribute>();

                if (attr != null && !string.IsNullOrEmpty(attr.Name))
                {
                    return attr.Name;
                }

                // 2. 若無 Attribute，回傳類別名稱 (Convention)
                return type.Name;
            });
        }

        public static string GetTableName(Type type)
        {
            return _tableNameCache.GetOrAdd(type, t =>
            {
                // 優先讀取 [Table("Name")]
                var tableAttr = t.GetCustomAttribute<System.ComponentModel.DataAnnotations.Schema.TableAttribute>();
                if (tableAttr != null) return $"[{tableAttr.Name}]";

                // Fallback 到 Class Name
                return $"[{t.Name}]";
            });
        }

        /// <summary>
        /// 透過 Lambda 表達式取得對應的資料庫欄位名稱 (重構安全)。
        /// <para>若屬性被標記為 [Computed]，此方法將拋出異常。</para>
        /// </summary>
        /// <example>SqlHelper.GetColName&lt;User&gt;(x => x.UserName)</example>
        public static string GetColName<T>(Expression<Func<T, object>> selector)
        {
            PropertyInfo prop = GetPropertyInfo(selector);
            return GetColName(prop);
        }


        /// <summary>
        /// 取得屬性對應的資料庫欄位名稱。
        /// </summary>
        /// <exception cref="InvalidOperationException">當屬性標記為 [Computed] (無對應欄位) 時拋出。</exception>
        public static string GetColName(PropertyInfo prop)
        {
            var meta = GetMetadata(prop);

            // 契約強制：Fail Fast
            // 請求 SQL 欄位名稱意味著該屬性必須存在於資料庫中。
            if (!meta.HasMapping)
            {
                throw new InvalidOperationException($"Property '{prop.DeclaringType?.Name}.{prop.Name}' is marked as [Computed] and cannot be used in SQL generation.");
            }

            return meta.ColName;
        }

        // =========================================================================================
        // 公開 API - 狀態判斷 (State Inspection)
        // =========================================================================================

        /// <summary>
        /// 檢查屬性是否對應至資料庫欄位 (即非 Computed)。
        /// </summary>
        public static bool IsMapped(PropertyInfo prop)
        {
            return GetMetadata(prop).HasMapping;
        }

        /// <summary>
        /// 檢查屬性是否為主鍵 (Key / ExplicitKey / Id)。
        /// </summary>
        public static bool IsKey(PropertyInfo prop)
        {
            return GetMetadata(prop).IsPrimaryKey;
        }

        /// <summary>
        /// 判斷屬性是否為資料庫計算/唯讀欄位 (Insert/Update 時應跳過)
        /// </summary>
        public static bool IsComputed(PropertyInfo prop)
        {
            // 1. 檢查是否有 Dapper.Contrib 的 [Computed]
            // 這是最優先的判斷，專門給 Dapper 用的
            if (Attribute.IsDefined(prop, typeof(ComputedAttribute)))
            {
                return true;
            }

            // 2. 檢查是否有標準的 [DatabaseGenerated]
            // 選項包括：
            // - Computed: 資料庫會在 Insert/Update 時計算 (如 Total = Price * Qty)
            // - Identity: 資料庫會在 Insert 時自動產生 (如自增主鍵)
            // 只要不是 "None"，都視為由資料庫託管，我們不應該手動寫入
            var dbGenAttr = prop.GetCustomAttribute<DatabaseGeneratedAttribute>();
            if (dbGenAttr != null && dbGenAttr.DatabaseGeneratedOption != DatabaseGeneratedOption.None)
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// 判斷是否為「明確指定的主鍵」 (手動給 ID)
        /// </summary>
        public static bool IsExplicitKey(PropertyInfo p)
        {
            // 1. Dapper.Contrib 的 [ExplicitKey]
            if (p.IsDefined(typeof(ExplicitKeyAttribute))) return true;

            // 2. EF/DataAnnotations 的 [DatabaseGenerated(None)] 也視為 Explicit
            var dbGenAttr = p.GetCustomAttribute<DatabaseGeneratedAttribute>();
            if (dbGenAttr != null && dbGenAttr.DatabaseGeneratedOption == DatabaseGeneratedOption.None)
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// 判斷是否為「自動遞增的主鍵」 (Identity)
        /// </summary>
        public static bool IsIdentity(PropertyInfo p)
        {
            // 邏輯：是 Key，但不是 ExplicitKey，就視為 Identity
            // (這符合 Dapper.Contrib 的預設行為：[Key] = Identity, [ExplicitKey] = Manual)
            return IsKey(p) && !IsExplicitKey(p);
        }

        // =========================================================================================
        // 公開 API - 主鍵與別名生成 (Keys & Aliases)
        // =========================================================================================

        /// <summary>
        /// 取得實體的主鍵欄位名稱 (DB Column Name)。
        /// </summary>
        public static string GetKeyColName<T>()
        {
            var prop = GetKeyProperty<T>();
            return GetColName(prop);
        }

        public static PropertyInfo? GetKeyProperty(Type type)
        {
            // GetOrAdd 允許 ValueFactory 回傳 null，只要 Dictionary 定義為 nullable
            return _typeKeyCache.GetOrAdd(type, t =>
            {
                var props = t.GetProperties();

                // 優先權 1: Dapper/EF [Key] 或 [ExplicitKey]
                var keyProp = props.FirstOrDefault(p =>
                    p.IsDefined(typeof(KeyAttribute)) ||
                    p.IsDefined(typeof(Dapper.Contrib.Extensions.ExplicitKeyAttribute)) ||
                    p.IsDefined(typeof(Dapper.Contrib.Extensions.KeyAttribute)));

                // 優先權 2: 命名為 "Id" (Case Insensitive)
                if (keyProp == null)
                {
                    keyProp = props.FirstOrDefault(p => p.Name.Equals("Id", StringComparison.OrdinalIgnoreCase));
                }

                // 這裡回傳 null 是合法的，會被存入快取中
                // 下次查詢此 Type 時，會直接從快取拿 null，不會再跑一次反射
                return keyProp;
            });
        }

        /// <summary>
        /// 取得實體的主鍵屬性資訊 (PropertyInfo)。
        /// <para>優先尋找 [Key] 或 [ExplicitKey]，若無則尋找名為 "Id" 的屬性。</para>
        /// </summary>
        public static PropertyInfo GetKeyProperty<T>()
        {
            return _typeKeyCache.GetOrAdd(typeof(T), type =>
            {
                var props = type.GetProperties();

                // 1. 使用 LINQ 簡化迴圈
                // 優先尋找被標記為 Key 的屬性
                var keyProp = props.FirstOrDefault(p => IsKey(p));

                if (keyProp != null)
                {
                    return keyProp;
                }

                // 2. Fallback: 尋找名稱為 "Id" 的屬性 (Dapper 慣例)
                // StringComparison.OrdinalIgnoreCase 比 InvariantCulture 效能更好
                var fallbackId = props.FirstOrDefault(p => p.Name.Equals("Id", StringComparison.OrdinalIgnoreCase));

                if (fallbackId != null)
                {
                    return fallbackId;
                }

                // 3. 失敗：拋出異常
                throw new InvalidOperationException(
                    $"Type '{type.FullName}' has no property marked with [Key]/[ExplicitKey] or named 'Id'.");
            });
        }

        /// <summary>
        /// 產生適用於 Dapper 映射的 SELECT 列表字串 (自動處理別名映射)。
        /// <para>格式: "db_col_name AS PropName, ..."</para>
        /// </summary>
        public static string BuildSelectAliases<T>()
        {
            return _selectAliasCache.GetOrAdd(typeof(T), type =>
            {
                var sb = new StringBuilder(256);
                var props = type.GetProperties();

                foreach (var prop in props)
                {
                    // 1. 跳過 Computed
                    if (!IsMapped(prop)) continue;

                    // 2. 取得名稱
                    string dbColName = GetColName(prop);
                    string propName = prop.Name;

                    // 3. 組合別名
                    sb.Append(dbColName).Append(" AS ").Append(propName).Append(", ");
                }

                if (sb.Length == 0) return string.Empty;

                // 移除最後的 ", "
                return sb.ToString(0, sb.Length - 2);
            });
        }

        // =========================================================================================
        // 私有核心邏輯 (Core Logic)
        // =========================================================================================

        private static ColumnMetadata GetMetadata(PropertyInfo prop)
        {
            if (prop == null) throw new ArgumentNullException(nameof(prop));

            return _metadataCache.GetOrAdd(prop, p =>
            {
                // A. 判定 Computed (最優先排除)
                if (p.GetCustomAttribute<ComputedAttribute>() != null)
                {
                    return new ColumnMetadata(p.Name, HasMapping: false, IsPrimaryKey: false);
                }

                // B. 判定 Key
                // 邏輯：有 [Key] 或 [ExplicitKey] 標籤 OR 名稱叫做 "Id" (Dapper 慣例)
                bool isKey = p.GetCustomAttribute<KeyAttribute>() != null
                             || p.GetCustomAttribute<ExplicitKeyAttribute>() != null
                             || p.Name.Equals("Id", StringComparison.OrdinalIgnoreCase);

                // C. 解析欄位名稱 (優先讀取 [Column])
                var colAttr = p.GetCustomAttribute<ColumnAttribute>();
                string finalName = !string.IsNullOrEmpty(colAttr?.Name) ? colAttr.Name : p.Name;

                return new ColumnMetadata(finalName, HasMapping: true, IsPrimaryKey: isKey);
            });
        }

        private static PropertyInfo GetPropertyInfo<T>(Expression<Func<T, object>> selector)
        {
            if (selector == null) throw new ArgumentNullException(nameof(selector));

            MemberExpression? body = selector.Body as MemberExpression;

            // 處理 Boxing (例如 x => x.Id (int) 會被包成 Convert(x.Id))
            if (body == null && selector.Body is UnaryExpression ubody)
            {
                body = ubody.Operand as MemberExpression;
            }

            if (body?.Member is PropertyInfo propInfo)
            {
                return propInfo;
            }

            throw new ArgumentException($"Expression '{selector}' refers to a method or field, not a property.");
        }
    }
}