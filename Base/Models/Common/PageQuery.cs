namespace Base.Models.Common
{
    public class PageQuery
    {
        // 預設第 1 頁，每頁 20 筆
        public int Page { get; set; } = 1;
        public int PageSize { get; set; } = 20;
        public string OrderBy { get; set; } = "Id DESC";

    }
}
