using iml6yu.Database.Constant.Entities;
using iml6yu.Database.Constant.Paras;
using iml6yu.Result;
using Microsoft.Extensions.Logging;
using SqlSugar;
using System.Linq.Expressions;
using System.Reflection;

namespace iml6yu.Database.Constant.Services
{
    /// <summary>
    /// 数据库基础服务
    /// </summary>
    public abstract class BasicService
    {
        /// <summary>
        /// 构造函数
        /// </summary>
        /// <param name="db"></param>
        /// <param name="loggerFactory"></param>
        public BasicService(ISqlSugarClient db, ILoggerFactory loggerFactory)
        {
            ArgumentNullException.ThrowIfNull(db);
            ArgumentNullException.ThrowIfNull(loggerFactory);
            Db = db;
            Logger = loggerFactory.CreateLogger(GetType());
        }

        /// <summary>
        /// 数据库操作对象
        /// </summary>
        public ISqlSugarClient Db { get; set; }

        /// <summary>
        /// 日志对象
        /// </summary>
        public ILogger Logger { get; set; }

        /// <summary>
        /// 初始化数据库
        /// </summary>
        /// <returns></returns>
        public MessageResult InitDb()
        {
            try
            {
                if (Db.CurrentConnectionConfig.DbType == DbType.Sqlite)
                {
                    var fileName = GetSqliteDataSource(Db.CurrentConnectionConfig.ConnectionString);
                    if (!string.IsNullOrWhiteSpace(fileName) && !IsSqliteMemory(fileName))
                    {
                        fileName = Path.GetFullPath(fileName);
                        if (File.Exists(fileName))
                        {
                            return MessageResult.Success();
                        }
                        var dir = Path.GetDirectoryName(fileName);
                        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        {
                            Directory.CreateDirectory(dir);
                        }
                    }
                }
                Db.DbMaintenance.CreateDatabase();
                return MessageResult.Success();
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "初始化数据库发生异常！");
                return MessageResult.Failed(ResultType.Failed, ex.Message, ex);
            }
        }

        /// <summary>
        /// 初始化表
        /// </summary>
        /// <param name="tables"></param>
        /// <returns></returns>
        public MessageResult InitTables(params Type[] tables)
        {
            if (tables == null || tables.Length == 0 || tables.Any(t => t == null))
            {
                return MessageResult.Failed(ResultType.ParameterError, "表类型集合不能为空。");
            }
            try
            {
                Db.CodeFirst.InitTables(tables);
                return MessageResult.Success();
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "初始化数据表发生异常！");
                return MessageResult.Failed(ResultType.Failed, ex.Message, ex);
            }
        }

        /// <summary>
        /// 从 SQLite 连接字符串中解析数据源路径
        /// </summary>
        /// <param name="connectionString"></param>
        /// <returns></returns>
        private static string? GetSqliteDataSource(string? connectionString)
        {
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                return null;
            }

            foreach (var part in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var index = part.IndexOf('=');
                if (index <= 0)
                {
                    continue;
                }

                var key = part[..index].Trim();
                if (!key.Equals("Data Source", StringComparison.OrdinalIgnoreCase)
                    && !key.Equals("DataSource", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var value = part[(index + 1)..].Trim();
                if (value.Length >= 2 &&
                    ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
                {
                    value = value[1..^1];
                }
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }

            return null;
        }

        /// <summary>
        /// 判断是否为 SQLite 内存数据库
        /// </summary>
        /// <param name="dataSource"></param>
        /// <returns></returns>
        private static bool IsSqliteMemory(string dataSource)
        {
            return dataSource.Equals(":memory:", StringComparison.OrdinalIgnoreCase)
                || dataSource.StartsWith("file::memory:", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// 基础实体服务
    /// </summary>
    /// <typeparam name="TEntity"></typeparam>
    public abstract class BasicService<TEntity> : BasicService where TEntity : BasicEntity, new()
    {
        /// <summary>
        /// 构造函数
        /// </summary>
        /// <param name="db"></param>
        /// <param name="loggerFactory"></param>
        public BasicService(ISqlSugarClient db, ILoggerFactory loggerFactory) : base(db, loggerFactory)
        {
        }

        /// <summary>
        /// 通过id获取实体
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        public virtual async Task<DataResult<TEntity>> GetAsync(long id)
        {
            try
            {
                var result = await FindAsync(id);
                if (result == null)
                {
                    return DataResult<TEntity>.Failed(ResultType.NotFind, "未找到指定数据。");
                }
                return DataResult<TEntity>.Success(result);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "根据Id获取数据发生异常，Id：{Id}", id);
                return DataResult<TEntity>.Failed(ResultType.Failed, ex.Message, ex);
            }
        }

        /// <summary>
        /// 通过查询条件获取实体集合
        /// </summary>
        /// <param name="search">查询条件</param>
        /// <returns></returns>
        public virtual async Task<CollectionResult<TEntity>> GetAsync(ParSearch search)
        {
            if (search == null)
            {
                return CollectionResult<TEntity>.Failed(ResultType.ParameterError, "查询条件不能为空。");
            }
            try
            {
                var (pageIndex, pageSize) = NormalizePaging(search);
                var result = await FindAsync(search);
                return CollectionResult<TEntity>.Success(pageIndex, pageSize, result.Item1, result.Item2);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "分页查询数据发生异常。");
                return CollectionResult<TEntity>.Failed(ResultType.Failed, ex.Message, ex);
            }
        }

        /// <summary>
        /// 获取所有实体集合
        /// </summary>
        /// <returns></returns>
        public virtual async Task<CollectionResult<TEntity>> GetAsync()
        {
            try
            {
                var datas = await Db.Queryable<TEntity>().Where(t => !t.Deleted).ToListAsync();
                return CollectionResult<TEntity>.Success(ParSearch.DefaultPageIndex, datas.Count, datas, datas.Count);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "获取全部数据发生异常。");
                return CollectionResult<TEntity>.Failed(ResultType.Failed, ex.Message, ex);
            }
        }

        /// <summary>
        /// 插入一条数据信息
        /// </summary>
        /// <param name="entity">数据</param>
        /// <returns></returns>
        public virtual async Task<MessageResult> SaveAsync(TEntity entity)
        {
            if (entity == null)
            {
                return MessageResult.Failed(ResultType.ParameterError, "保存的数据不能为空。");
            }
            try
            {
                PrepareForInsert(entity);
                await Db.Insertable(entity).ExecuteCommandAsync();
                return MessageResult.Success();
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "保存数据发生异常。");
                return MessageResult.Failed(ResultType.Failed, ex.Message, ex);
            }
        }

        /// <summary>
        /// 插入多条数据信息
        /// </summary>
        /// <param name="entities">数据</param>
        /// <returns></returns>
        public virtual async Task<MessageResult> SaveAsync(List<TEntity> entities)
        {
            if (entities == null)
            {
                return MessageResult.Failed(ResultType.ParameterError, "保存的数据集合不能为空。");
            }
            if (entities.Count == 0)
            {
                return MessageResult.Success();
            }
            if (entities.Any(t => t == null))
            {
                return MessageResult.Failed(ResultType.ParameterError, "保存的数据集合中不能包含空数据。");
            }
            try
            {
                foreach (var entity in entities)
                {
                    PrepareForInsert(entity);
                }
                await Db.Insertable(entities).ExecuteCommandAsync();
                return MessageResult.Success();
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "批量保存数据发生异常。");
                return MessageResult.Failed(ResultType.Failed, ex.Message, ex);
            }
        }

        /// <summary>
        /// 更新一条数据信息
        /// </summary>
        /// <param name="entity">数据</param>
        /// <returns></returns>
        public virtual async Task<MessageResult> UpdateAsync(TEntity entity)
        {
            if (entity == null)
            {
                return MessageResult.Failed(ResultType.ParameterError, "更新的数据不能为空。");
            }
            if (entity.Id == 0)
            {
                return MessageResult.Failed(ResultType.ParameterError, "更新数据的Id不能为空。");
            }
            try
            {
                entity.UpdateTime = DateTime.Now;
                var rows = await Db.Updateable(entity).ExecuteCommandAsync();
                if (rows == 0)
                {
                    return MessageResult.Success(ResultType.Code201, "未找到需要更新的数据。");
                }
                return MessageResult.Success();
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "更新数据发生异常，Id：{Id}", entity.Id);
                return MessageResult.Failed(ResultType.Failed, ex.Message, ex);
            }
        }

        /// <summary>
        /// 批量更新数据信息
        /// </summary>
        /// <param name="entities"></param>
        /// <returns></returns>
        public virtual async Task<MessageResult> UpdateAsync(List<TEntity> entities)
        {
            if (entities == null)
            {
                return MessageResult.Failed(ResultType.ParameterError, "更新的数据集合不能为空。");
            }
            if (entities.Count == 0)
            {
                return MessageResult.Success();
            }
            if (entities.Any(t => t == null))
            {
                return MessageResult.Failed(ResultType.ParameterError, "更新的数据集合中不能包含空数据。");
            }
            if (entities.Any(t => t.Id == 0))
            {
                return MessageResult.Failed(ResultType.ParameterError, "更新数据的Id不能为空。");
            }
            try
            {
                var now = DateTime.Now;
                foreach (var entity in entities)
                {
                    entity.UpdateTime = now;
                }
                var rows = await Db.Updateable(entities).ExecuteCommandAsync();
                if (rows == 0)
                {
                    return MessageResult.Success(ResultType.Code201, "未找到需要更新的数据。");
                }
                return MessageResult.Success();
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "批量更新数据发生异常。");
                return MessageResult.Failed(ResultType.Failed, ex.Message, ex);
            }
        }

        /// <summary>
        /// 根据id列表删除数据
        /// </summary>
        /// <param name="ids"></param>
        /// <returns></returns>
        public virtual async Task<MessageResult> DeleteAsync(long[] ids)
        {
            if (ids == null)
            {
                return MessageResult.Failed(ResultType.ParameterError, "待删除数据的Id集合不能为空。");
            }
            if (ids.Length == 0)
            {
                return MessageResult.Success();
            }
            try
            {
                var entities = await FindListAsync(ids);
                if (entities.Count == 0)
                {
                    return MessageResult.Failed(ResultType.NotFind, "未找到需要删除的数据。");
                }
                return await DeleteAsync(entities);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "根据Id集合删除数据发生异常。");
                return MessageResult.Failed(ResultType.Failed, ex.Message, ex);
            }
        }

        /// <summary>
        /// 根据id删除数据
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        public virtual async Task<MessageResult> DeleteAsync(long id)
        {
            try
            {
                var entity = await FindAsync(id);
                if (entity == null)
                {
                    return MessageResult.Failed(ResultType.NotFind, "未找到需要删除的数据。");
                }
                return await DeleteAsync(entity);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "根据Id删除数据发生异常，Id：{Id}", id);
                return MessageResult.Failed(ResultType.Failed, ex.Message, ex);
            }
        }

        /// <summary>
        /// 根基实体删除数据
        /// </summary>
        /// <param name="entity"></param>
        /// <returns></returns>
        public virtual async Task<MessageResult> DeleteAsync(TEntity entity)
        {
            if (entity == null)
            {
                return MessageResult.Failed(ResultType.ParameterError, "删除的数据不能为空。");
            }
            try
            {
                var rows = await Db.Deleteable(entity).ExecuteCommandAsync();
                if (rows == 0)
                {
                    return MessageResult.Success(ResultType.Code201, "未找到需要删除的数据。");
                }
                return MessageResult.Success();
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "删除数据发生异常，Id：{Id}", entity.Id);
                return MessageResult.Failed(ResultType.Failed, ex.Message, ex);
            }
        }

        /// <summary>
        /// 根据实体集合删除数据
        /// </summary>
        /// <param name="entities"></param>
        /// <returns></returns>
        public virtual async Task<MessageResult> DeleteAsync(List<TEntity> entities)
        {
            if (entities == null)
            {
                return MessageResult.Failed(ResultType.ParameterError, "删除的数据集合不能为空。");
            }
            if (entities.Count == 0)
            {
                return MessageResult.Success();
            }
            if (entities.Any(t => t == null))
            {
                return MessageResult.Failed(ResultType.ParameterError, "删除的数据集合中不能包含空数据。");
            }
            try
            {
                var rows = await Db.Deleteable(entities).ExecuteCommandAsync();
                if (rows == 0)
                {
                    return MessageResult.Success(ResultType.Code201, "未找到需要删除的数据。");
                }
                return MessageResult.Success();
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "批量删除数据发生异常。");
                return MessageResult.Failed(ResultType.Failed, ex.Message, ex);
            }
        }

        /// <summary>
        /// 根据id查找实体
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        public virtual async Task<TEntity?> FindAsync(long id)
        {
            return await Db.Queryable<TEntity>().Where(t => t.Id == id && !t.Deleted).FirstAsync();
        }

        /// <summary>
        /// 根据ids查找首个实体
        /// </summary>
        /// <param name="ids"></param>
        /// <returns></returns>
        public virtual async Task<TEntity?> FindAsync(long[] ids)
        {
            if (ids == null || ids.Length == 0)
            {
                return null;
            }
            return await Db.Queryable<TEntity>().Where(t => ids.Contains(t.Id) && !t.Deleted).FirstAsync();
        }

        /// <summary>
        /// 根据ids查找实体集合
        /// </summary>
        /// <param name="ids"></param>
        /// <returns></returns>
        public virtual async Task<List<TEntity>> FindListAsync(long[] ids)
        {
            if (ids == null || ids.Length == 0)
            {
                return new List<TEntity>();
            }
            return await Db.Queryable<TEntity>().Where(t => ids.Contains(t.Id) && !t.Deleted).ToListAsync();
        }

        /// <summary>
        /// 根据表达式查找实体集合
        /// </summary>
        /// <param name="expression"></param>
        /// <returns></returns>
        public virtual async Task<List<TEntity>> FindAsync(Expression<Func<TEntity, bool>> expression)
        {
            ArgumentNullException.ThrowIfNull(expression);
            return await Db.Queryable<TEntity>().Where(expression).ToListAsync();
        }

        /// <summary>
        /// 根据查询条件查找实体集合
        /// </summary>
        /// <param name="search"></param>
        /// <returns></returns>
        public virtual async Task<(List<TEntity>, int)> FindAsync(ParSearch search)
        {
            ArgumentNullException.ThrowIfNull(search);
            var q = Db.Queryable<TEntity>().Where(t => !t.Deleted);
            if (search.Conditionals != null && search.Conditionals.Count > 0)
            {
                q = q.Where(search.Conditionals.Select(t => (IConditionalModel)t).ToList());
            }

            var total = await q.CountAsync();

            if (search.OrderByArray != null && search.OrderByArray.Count > 0)
            {
                foreach (var item in search.OrderByArray)
                {
                    if (string.IsNullOrWhiteSpace(item.Key))
                    {
                        continue;
                    }
                    var property = typeof(TEntity).GetProperty(item.Key.Trim(), BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                    if (property == null)
                    {
                        throw new ArgumentException($"无效的排序字段：{item.Key}", nameof(search));
                    }
                    var orderType = string.Equals(item.Value?.Trim(), "asc", StringComparison.OrdinalIgnoreCase)
                        ? OrderByType.Asc
                        : OrderByType.Desc;
                    q = q.OrderByPropertyName(property.Name, orderType);
                }
            }

            var (pageIndex, pageSize) = NormalizePaging(search);
            var data = await q.ToPageListAsync(pageIndex, pageSize);

            return (data, total);
        }

        /// <summary>
        /// 表是否存在,判断表存不存在
        /// </summary>
        /// <param name="tableName"></param>
        /// <returns></returns>
        public virtual bool ExistTable(string tableName)
        {
            if (string.IsNullOrWhiteSpace(tableName))
            {
                return false;
            }
            return Db.DbMaintenance.IsAnyTable(tableName.Trim(), false);
        }

        /// <summary>
        /// 规整分页参数，处理小于等于0的非法值
        /// </summary>
        /// <param name="search"></param>
        /// <returns></returns>
        private static (int PageIndex, int PageSize) NormalizePaging(ParSearch search)
        {
            var pageIndex = search.PageIndex <= 0 ? ParSearch.DefaultPageIndex : search.PageIndex;
            var pageSize = search.PageSize <= 0 ? ParSearch.DefaultPageSize : search.PageSize;
            return (pageIndex, pageSize);
        }

        /// <summary>
        /// 补齐新增数据的默认字段
        /// </summary>
        /// <param name="entity"></param>
        private static void PrepareForInsert(TEntity entity)
        {
            if (entity.Id == 0)
            {
                entity.Id = iml6yu.Fingerprint.GetId();
            }
            if (entity.CreateTime == default)
            {
                entity.CreateTime = DateTime.Now;
            }
        }
    }
}
