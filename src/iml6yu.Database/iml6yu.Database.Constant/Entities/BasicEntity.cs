using SqlSugar;

namespace iml6yu.Database.Constant.Entities
{
    /// <summary>
    /// 基础实体
    /// </summary>
    public abstract class BasicEntity : IEntity
    {
        /// <summary>
        /// 构造函数
        /// </summary>
        protected BasicEntity()
        {
            Id = iml6yu.Fingerprint.GetId();
        }

        /// <summary>
        /// Key
        /// </summary>
        [SugarColumn(IsPrimaryKey = true)]
        public long Id { get; set; }

        /// <summary>
        /// 创建时间
        /// </summary>
        public DateTime CreateTime { get; set; } = DateTime.Now;

        /// <summary>
        /// 创建人Id
        /// </summary>
        [SugarColumn(IsNullable = true)]
        public long? CreatorId { get; set; } = 0;

        /// <summary>
        /// 是否已删除
        /// </summary>
        public bool Deleted { get; set; }

        /// <summary>
        /// 租户ID
        /// </summary>
        [SugarColumn(IsNullable = true)]
        public long? TenantId { get; set; }

        /// <summary>
        /// 更新时间
        /// </summary>
        [SugarColumn(IsNullable = true)]
        public DateTime? UpdateTime { get; set; }
    }
}
