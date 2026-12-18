using QuickSql.Materialization;
using QuickSql.Providers;
using QuickSql.Schema;
using QuickSql.TestInfra;
using Xunit;

namespace QuickSql.Tests.Dialects;

/// <summary>ABP 风格实体（protected 无参构造器 + 非公共 setter + 跨程序集基类）的生成与运行时写口。</summary>
public sealed class AbpStyleEntityTests
{
    static readonly IDbProvider Provider = SqlServer.Provider(SqlServer.NoDriverFactory.Instance);

    [Fact]
    public void Protected_constructor_and_non_public_setters_work_on_the_generated_schema()
    {
        var registry = new GeneratedEntitySchemaRegistry(Provider);
        var schema = registry.Schema<AbpStyleRole>();
        var contract = schema.Contract;

        Assert.Equal("QuickSqlAbpStyleRole", contract.Table.Name);

        var entity = schema.New();

        // 生成的构造走 [UnsafeAccessor(Constructor)]，实例仍是实体本身而不是派生垫片。
        Assert.Equal(typeof(AbpStyleRole), entity.GetType());

        var id = Guid.NewGuid();
        var now = new DateTime(2026, 12, 17, 8, 30, 0, DateTimeKind.Utc);

        Set(schema, entity, contract, nameof(AbpStyleRole.Id), id);                 // 泛型基类 protected set → 表达式委托
        Set(schema, entity, contract, nameof(AbpStyleRole.CreationTime), now);     // 非泛型基类 protected set → UnsafeAccessor
        Set(schema, entity, contract, nameof(AbpStyleRole.BaseCode), "B-1");       // 泛型基类 protected set → 表达式委托
        Set(schema, entity, contract, nameof(AbpStyleRole.Name), "admin");         // 本类 protected internal set → 直接赋值
        Set(schema, entity, contract, nameof(AbpStyleRole.TenantId), (Guid?)null);// 本类 protected set → UnsafeAccessor
        Set(schema, entity, contract, nameof(AbpStyleRole.EntityVersion), 7);      // 本类 protected set → UnsafeAccessor
        Set(schema, entity, contract, nameof(AbpStyleRole.PrivateNote), "private");// 本类 private set → UnsafeAccessor
        Set(schema, entity, contract, nameof(AbpStyleRole.IsPublic), true);        // public set → 直接赋值

        Assert.Equal(id, entity.Id);
        Assert.Equal(now, entity.CreationTime);
        Assert.Equal("B-1", entity.BaseCode);
        Assert.Equal("admin", entity.Name);
        Assert.Null(entity.TenantId);
        Assert.Equal(7, entity.EntityVersion);
        Assert.Equal("private", entity.PrivateNote);
        Assert.True(entity.IsPublic);
    }

    [Fact]
    public void Materialization_writes_every_column_including_non_public_setters()
    {
        var registry = new GeneratedEntitySchemaRegistry(Provider);
        var contract = registry.Contract<AbpStyleRole>();

        var id = Guid.NewGuid();
        var now = new DateTime(2026, 12, 17, 8, 30, 0, DateTimeKind.Utc);

        using var reader = new RawReader(
            ("CreationTime", typeof(DateTime), new[] { now }, null),
            ("Id", typeof(Guid), new[] { id }, null),
            ("BaseCode", typeof(string), new[] { "B-2" }, null),
            ("Name", typeof(string), new[] { "reader" }, null),
            ("TenantId", typeof(Guid), new[] { Guid.Empty }, new[] { true }),
            ("EntityVersion", typeof(int), new[] { 9 }, null),
            ("PrivateNote", typeof(string), new[] { "p2" }, null),
            ("IsPublic", typeof(bool), new[] { false }, null));

        Assert.True(reader.Read());

        var plan = ReadOps.Build(reader, contract, 0);
        var row = (AbpStyleRole) registry.ReadDelegate(typeof(AbpStyleRole))(reader, plan);

        Assert.Equal(typeof(AbpStyleRole), row.GetType());
        Assert.Equal(id, row.Id);
        Assert.Equal(now, row.CreationTime);
        Assert.Equal("B-2", row.BaseCode);
        Assert.Equal("reader", row.Name);
        Assert.Null(row.TenantId);
        Assert.Equal(9, row.EntityVersion);
        Assert.Equal("p2", row.PrivateNote);
        Assert.False(row.IsPublic);
    }

    static void Set<T>(IEntityTypeSchema<T> schema, T entity, QuickSql.Metadata.EntityContract contract, string member, object? value)
        where T : class
        => schema.SetValue(entity, Array.IndexOf(contract.Columns, contract.ByMember[member]), value);
}
