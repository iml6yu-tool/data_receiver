using SqlSugar;

namespace iml6yu.Database.Constant.Entities
{
    /// <summary>
    /// 实体接口
    /// </summary>
    public interface IEntity
    {
        /// <summary>
        /// Key
        /// </summary>
        [SugarColumn(IsPrimaryKey = true)]
        long Id { get; set; }

        /// <summary>
        /// 创建时间
        /// </summary>
        DateTime CreateTime { get; set; }

        /// <summary>
        /// 更新时间
        /// </summary>
        DateTime? UpdateTime { get; set; }

        /// <summary>
        /// 创建人Id
        /// </summary>
        long? CreatorId { get; set; }

        /// <summary>
        /// 否已删除
        /// </summary>
        bool Deleted { get; set; }

        /// <summary>
        /// 租户ID
        /// </summary>
        long? TenantId { get; set; }
    }
}
