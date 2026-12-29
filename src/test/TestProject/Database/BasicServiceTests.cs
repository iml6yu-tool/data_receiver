using iml6yu.Database.Constant.Entities;
using iml6yu.Database.Constant.Paras;
using iml6yu.Database.Constant.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SqlSugar;

namespace TestProject.Database;

public class TestEntity : BasicEntity
{
    public string Name { get; set; } = string.Empty;
    public int Age { get; set; }
}

public class TestEntityService : BasicService<TestEntity>
{
    public TestEntityService(ISqlSugarClient db, ILoggerFactory loggerFactory) : base(db, loggerFactory)
    {
    }
}

[TestClass]
public class BasicServiceTests
{
    private string _tempDir = string.Empty;
    private string _dbFile = string.Empty;
    private SqlSugarClient _db = null!;
    private TestEntityService _service = null!;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "iml6yu-db-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbFile = Path.Combine(_tempDir, "test.db");
        (_db, _service) = CreateService($"Data Source={_dbFile};Pooling=False");
        var initDb = _service.InitDb();
        Assert.IsTrue(initDb.State, initDb.Message);
        var initTables = _service.InitTables(typeof(TestEntity));
        Assert.IsTrue(initTables.State, initTables.Message);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
        catch
        {
            // 忽略清理异常
        }
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, true);
            }
        }
        catch
        {
            // 忽略清理异常
        }
    }

    private static (SqlSugarClient, TestEntityService) CreateService(string connectionString)
    {
        var db = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = connectionString,
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true
        });
        return (db, new TestEntityService(db, NullLoggerFactory.Instance));
    }

    private static TestEntity Entity(string name, int age = 0, bool deleted = false)
        => new() { Name = name, Age = age, Deleted = deleted };

    [TestMethod]
    public void Constructor_WithNullArguments_ShouldThrow()
    {
        Assert.ThrowsException<ArgumentNullException>(() => new TestEntityService(null!, NullLoggerFactory.Instance));
        Assert.ThrowsException<ArgumentNullException>(() => new TestEntityService(_db, null!));
    }

    [TestMethod]
    public void InitDb_WhenDatabaseFileExists_ShouldReturnSuccess()
    {
        Assert.IsTrue(File.Exists(_dbFile));

        var result = _service.InitDb();

        Assert.IsTrue(result.State);
    }

    [TestMethod]
    public void InitDb_WithNestedDirectoryAndLowercaseDataSource_ShouldCreateDatabase()
    {
        var nestedDir = Path.Combine(_tempDir, "nested", "sub");
        var nestedFile = Path.Combine(nestedDir, "lowercase.db");
        var (_, service) = CreateService($"data source = {nestedFile};Pooling=False");

        var result = service.InitDb();

        Assert.IsTrue(result.State, result.Message);
        Assert.IsTrue(Directory.Exists(nestedDir));
        Assert.IsTrue(File.Exists(nestedFile));
    }

    [TestMethod]
    public void InitDb_WithJsonStyleDataSource_ShouldParse()
    {
        var nestedDir = Path.Combine(_tempDir, "json", "style");
        var nestedFile = Path.Combine(nestedDir, "json.db");
        var (_, service) = CreateService($"DataSource=\"{nestedFile}\";Pooling=False");

        var result = service.InitDb();

        Assert.IsTrue(result.State, result.Message);
        Assert.IsTrue(File.Exists(nestedFile));
    }

    [TestMethod]
    public void InitTables_WithEmptyTypes_ShouldFail()
    {
        var result = _service.InitTables();

        Assert.IsFalse(result.State);
    }

    [TestMethod]
    public void ExistTable_ShouldCheckTable()
    {
        Assert.IsTrue(_service.ExistTable(nameof(TestEntity)));
        Assert.IsTrue(_service.ExistTable($"  {nameof(TestEntity)}  "));
        Assert.IsFalse(_service.ExistTable("NotExistTable"));
        Assert.IsFalse(_service.ExistTable(string.Empty));
    }

    [TestMethod]
    public async Task SaveAndGetById_ShouldRoundTrip()
    {
        var entity = Entity("alice", 18);

        var saveResult = await _service.SaveAsync(entity);
        var getResult = await _service.GetAsync(entity.Id);

        Assert.IsTrue(saveResult.State, saveResult.Message);
        Assert.IsTrue(getResult.State, getResult.Message);
        Assert.IsNotNull(getResult.Data);
        Assert.AreEqual(entity.Id, getResult.Data!.Id);
        Assert.AreEqual("alice", getResult.Data.Name);
        Assert.AreEqual(18, getResult.Data.Age);
    }

    [TestMethod]
    public async Task GetAsync_WithMissingId_ShouldNotFind()
    {
        var result = await _service.GetAsync(123456789L);

        Assert.IsFalse(result.State);
    }

    [TestMethod]
    public async Task SaveAsync_WithNullEntity_ShouldFail()
    {
        var result = await _service.SaveAsync((TestEntity)null!);

        Assert.IsFalse(result.State);
    }

    [TestMethod]
    public async Task SaveAsync_WithEmptyList_ShouldSuccess()
    {
        var result = await _service.SaveAsync(new List<TestEntity>());

        Assert.IsTrue(result.State);
    }

    [TestMethod]
    public async Task SaveAsync_WithListContainingNull_ShouldFail()
    {
        var result = await _service.SaveAsync(new List<TestEntity> { Entity("a"), null! });

        Assert.IsFalse(result.State);
    }

    [TestMethod]
    public async Task UpdateAsync_ShouldUpdateFieldsAndUpdateTime()
    {
        var entity = Entity("before", 1);
        await _service.SaveAsync(entity);

        entity.Name = "after";
        entity.Age = 2;
        var updateResult = await _service.UpdateAsync(entity);
        var reloaded = await _service.FindAsync(entity.Id);

        Assert.IsTrue(updateResult.State, updateResult.Message);
        Assert.IsNotNull(reloaded);
        Assert.AreEqual("after", reloaded!.Name);
        Assert.AreEqual(2, reloaded.Age);
        Assert.IsNotNull(reloaded.UpdateTime);
    }

    [TestMethod]
    public async Task UpdateAsync_WithMissingId_ShouldNotThrowAndKeepSuccessState()
    {
        var entity = Entity("ghost", 99);

        var result = await _service.UpdateAsync(entity);

        Assert.IsTrue(result.State);
        Assert.IsNull(await _service.FindAsync(entity.Id));
    }

    [TestMethod]
    public async Task UpdateAsync_WithNullEntity_ShouldFail()
    {
        var result = await _service.UpdateAsync((TestEntity)null!);

        Assert.IsFalse(result.State);
    }

    [TestMethod]
    public async Task DeleteAsync_ById_ShouldDelete()
    {
        var entity = Entity("to-delete");
        await _service.SaveAsync(entity);

        var result = await _service.DeleteAsync(entity.Id);
        var reloaded = await _service.FindAsync(entity.Id);

        Assert.IsTrue(result.State, result.Message);
        Assert.IsNull(reloaded);
    }

    [TestMethod]
    public async Task DeleteAsync_WithMissingId_ShouldFail()
    {
        var result = await _service.DeleteAsync(987654321L);

        Assert.IsFalse(result.State);
    }

    [TestMethod]
    public async Task DeleteAsync_ByIds_ShouldDeleteAllMatchedEntities()
    {
        var e1 = Entity("e1");
        var e2 = Entity("e2");
        var e3 = Entity("e3");
        await _service.SaveAsync(new List<TestEntity> { e1, e2, e3 });

        var result = await _service.DeleteAsync(new[] { e1.Id, e3.Id });
        var remaining = await _service.GetAsync();

        Assert.IsTrue(result.State, result.Message);
        Assert.IsNotNull(remaining.Data);
        Assert.AreEqual(1, remaining.Data!.Count);
        Assert.AreEqual(e2.Id, remaining.Data[0].Id);
    }

    [TestMethod]
    public async Task DeleteAsync_WithEmptyIds_ShouldSuccess()
    {
        var result = await _service.DeleteAsync(Array.Empty<long>());

        Assert.IsTrue(result.State);
    }

    [TestMethod]
    public async Task DeleteAsync_WithNullIds_ShouldFail()
    {
        var result = await _service.DeleteAsync((long[])null!);

        Assert.IsFalse(result.State);
    }

    [TestMethod]
    public async Task FindListAsync_ShouldReturnMatchedEntities()
    {
        var e1 = Entity("a");
        var e2 = Entity("b");
        var e3 = Entity("c");
        await _service.SaveAsync(new List<TestEntity> { e1, e2, e3 });

        var list = await _service.FindListAsync(new[] { e1.Id, e2.Id, 999L });

        Assert.AreEqual(2, list.Count);
        CollectionAssert.AreEquivalent(new[] { e1.Id, e2.Id }, list.Select(t => t.Id).ToList());
    }

    [TestMethod]
    public async Task Queries_ShouldExcludeDeletedEntities()
    {
        var alive = Entity("alive");
        var deleted = Entity("deleted", deleted: true);
        await _service.SaveAsync(new List<TestEntity> { alive, deleted });

        var all = await _service.GetAsync();
        var byId = await _service.GetAsync(deleted.Id);
        var search = await _service.FindAsync(new ParSearch());

        Assert.AreEqual(1, all.Data!.Count);
        Assert.AreEqual(alive.Id, all.Data[0].Id);
        Assert.IsFalse(byId.State);
        Assert.AreEqual(1, search.Item2);
        Assert.AreEqual(alive.Id, search.Item1[0].Id);
    }

    [TestMethod]
    public async Task GetAsync_BySearch_ShouldReturnCorrectPageSizeAndData()
    {
        var entities = Enumerable.Range(1, 15).Select(i => Entity($"item-{i:00}", i)).ToList();
        await _service.SaveAsync(entities);

        var result = await _service.GetAsync(new ParSearch
        {
            PageIndex = 2,
            PageSize = 5,
            OrderByArray = new Dictionary<string, string> { { "Age", "asc" } }
        });

        Assert.IsTrue(result.State, result.Message);
        Assert.AreEqual(2, result.PageIndex);
        Assert.AreEqual(5, result.PageSize);
        Assert.AreEqual(15, result.Total);
        Assert.AreEqual(3, result.TotalPage);
        Assert.AreEqual(5, result.Data!.Count);
        Assert.AreEqual(6, result.Data[0].Age);
    }

    [TestMethod]
    public async Task GetAsync_BySearch_OrderDirectionShouldBeCaseInsensitive()
    {
        await _service.SaveAsync(new List<TestEntity>
        {
            Entity("b", 2), Entity("a", 1), Entity("c", 3)
        });

        var result = await _service.GetAsync(new ParSearch
        {
            PageIndex = 1,
            PageSize = 10,
            OrderByArray = new Dictionary<string, string> { { "Name", "ASC" } }
        });

        Assert.IsTrue(result.State, result.Message);
        CollectionAssert.AreEqual(new[] { "a", "b", "c" }, result.Data!.Select(t => t.Name).ToList());
    }

    [TestMethod]
    public async Task GetAsync_BySearch_WithDefaultPaging_ShouldUseDefaults()
    {
        await _service.SaveAsync(Enumerable.Range(1, 12).Select(i => Entity($"item-{i:00}", i)).ToList());

        var result = await _service.GetAsync(new ParSearch());

        Assert.IsTrue(result.State, result.Message);
        Assert.AreEqual(ParSearch.DefaultPageIndex, result.PageIndex);
        Assert.AreEqual(ParSearch.DefaultPageSize, result.PageSize);
        Assert.AreEqual(12, result.Total);
        Assert.AreEqual(10, result.Data!.Count);
    }

    [TestMethod]
    public async Task GetAsync_BySearch_WithInvalidPaging_ShouldNormalize()
    {
        await _service.SaveAsync(new List<TestEntity> { Entity("a"), Entity("b") });

        var result = await _service.GetAsync(new ParSearch { PageIndex = 0, PageSize = -1 });

        Assert.IsTrue(result.State, result.Message);
        Assert.AreEqual(ParSearch.DefaultPageIndex, result.PageIndex);
        Assert.AreEqual(ParSearch.DefaultPageSize, result.PageSize);
        Assert.AreEqual(2, result.Data!.Count);
    }

    [TestMethod]
    public async Task GetAsync_BySearch_WithNullSearch_ShouldFail()
    {
        var result = await _service.GetAsync((ParSearch)null!);

        Assert.IsFalse(result.State);
    }

    [TestMethod]
    public async Task GetAsync_BySearch_WithInvalidOrderField_ShouldFail()
    {
        await _service.SaveAsync(Entity("a"));

        var result = await _service.GetAsync(new ParSearch
        {
            OrderByArray = new Dictionary<string, string> { { "NotExist", "asc" } }
        });

        Assert.IsFalse(result.State);
    }

    [TestMethod]
    public async Task GetAsync_BySearch_WithConditionals_ShouldFilter()
    {
        await _service.SaveAsync(new List<TestEntity>
        {
            Entity("a", 1), Entity("b", 2), Entity("b", 3)
        });

        var result = await _service.GetAsync(new ParSearch
        {
            Conditionals = new List<ConditionalModel>
            {
                new() { FieldName = nameof(TestEntity.Name), ConditionalType = ConditionalType.Equal, FieldValue = "b" }
            }
        });

        Assert.IsTrue(result.State, result.Message);
        Assert.AreEqual(2, result.Total);
        Assert.AreEqual(2, result.Data!.Count);
        Assert.IsTrue(result.Data.All(t => t.Name == "b"));
    }

    [TestMethod]
    public async Task FindAsync_ByExpression_ShouldFilter()
    {
        await _service.SaveAsync(new List<TestEntity> { Entity("a", 1), Entity("b", 5) });

        var list = await _service.FindAsync(t => t.Age > 3);

        Assert.AreEqual(1, list.Count);
        Assert.AreEqual("b", list[0].Name);
    }

    [TestMethod]
    public async Task GetAsync_WithoutSearch_ShouldReturnAllNotDeleted()
    {
        var e1 = Entity("a");
        var e2 = Entity("b");
        await _service.SaveAsync(new List<TestEntity> { e1, e2 });

        var result = await _service.GetAsync();

        Assert.IsTrue(result.State, result.Message);
        Assert.AreEqual(2, result.Total);
        Assert.AreEqual(2, result.Data!.Count);
    }
}
