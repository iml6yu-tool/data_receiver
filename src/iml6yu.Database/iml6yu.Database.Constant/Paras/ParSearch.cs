using SqlSugar;

namespace iml6yu.Database.Constant.Paras
{
    /// <summary>
    /// 通用分页查询条件
    /// </summary>
    public class ParSearch
    {
        /// <summary>
        /// 默认页码
        /// </summary>
        public const int DefaultPageIndex = 1;

        /// <summary>
        /// 默认每页数量
        /// </summary>
        public const int DefaultPageSize = 10;

        /// <summary>
        /// 页码，从 1 开始
        /// </summary>
        public int PageIndex { get; set; } = DefaultPageIndex;

        /// <summary>
        /// 每页数量
        /// </summary>
        public int PageSize { get; set; } = DefaultPageSize;

        /// <summary>
        /// 查询条件集合
        /// </summary>
        public List<ConditionalModel> Conditionals { get; set; } = new();

        /// <summary>
        /// 排序字段及方向（asc/desc）
        /// </summary>
        public Dictionary<string, string> OrderByArray { get; set; } = new();
    }
}
