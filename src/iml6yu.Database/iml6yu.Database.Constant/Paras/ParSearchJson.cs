namespace iml6yu.Database.Constant.Paras
{
    /// <summary>
    /// 基于 JSON 字符串的分页查询条件
    /// </summary>
    public class ParSearchJson
    {
        /// <summary>
        /// 页码，从 1 开始
        /// </summary>
        public int PageIndex { get; set; } = ParSearch.DefaultPageIndex;

        /// <summary>
        /// 每页数量
        /// </summary>
        public int PageSize { get; set; } = ParSearch.DefaultPageSize;

        /// <summary>
        /// 查询条件 JSON 字符串
        /// </summary>
        public string ConditionalJson { get; set; } = string.Empty;

        /// <summary>
        /// 排序字段及方向（asc/desc）
        /// </summary>
        public Dictionary<string, string> OrderByArray { get; set; } = new();
    }
}
