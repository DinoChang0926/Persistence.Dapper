namespace Base.Models.Common
{
    public class PagedList<T>
    {
        public IEnumerable<T> Items { get; set; } = Enumerable.Empty<T>();
        public int TotalCount { get; set; }
        public int CurrentPage { get; set; }
        public int PageSize { get; set; }

        // 計算總頁數 (唯讀)
        public int TotalPages => (int)Math.Ceiling((double)TotalCount / PageSize);

        public PagedList(IEnumerable<T> items, int totalCount, int page, int pageSize)
        {
            Items = items ?? Enumerable.Empty<T>();
            TotalCount = totalCount;
            CurrentPage = page;
            PageSize = pageSize > 0 ? pageSize : 10;
        }

        // 這允許你把 PagedList<Server> 轉換成 PagedList<ViewModel>，但保留分頁資訊
        public PagedList<TResult> Select<TResult>(Func<T, TResult> selector)
        {
            var mappedItems = Items.Select(selector).ToList();

            // 回傳一個新的 PagedList<TResult>，並將原本的分頁數據複製過去
            return new PagedList<TResult>(mappedItems, TotalCount, CurrentPage, PageSize);
        }
    }
}
