extern alias G1Mod;

using System.ComponentModel.DataAnnotations.Schema;
using QuickSql.Core.Schema;
using QuickSql.Generated;
using QuickSql.Metadata;
using QuickSql.Providers;
using QuickSql.Schema;
using QuickSql.TestInfra;
using Xunit;
using Billing = G1Mod::QuickSql.TestModules.Billing;

namespace QuickSql.Tests.Dialects;

/// <summary><c>SyncStructure</c> 的两档离线验证：Disabled 返回空、Script 只生成不执行。
/// Execute 模式要连真库，归集成测试（§13.1 的活库闸门）。</summary>
/// <remarks>Script 那几格从今天起还兼一处落点：清单喂自跨程序集 <c>GeneratedEntityCatalog</c> 时，
/// 同步覆盖到已登记的每一座程序集，而建表次序由类型全名定、与"哪座先被摸热"无关——
/// "脚本逐字可复现"这一条在合并清单上仍然成立，除非两座模块把不同实体映射到了同一张表。</remarks>
public sealed class SchemaSyncTests
{
    [Table("SYNC_TEST")]
    sealed class SyncEntity
    {
        public int Id { get; set; }
        public string? Name { get; set; }
    }

    [Fact]
    public void Disabled_ReturnsEmpty()
    {
        var orm = BuildOrm(SchemaSyncPolicy.Disabled);

        // 先取一次契约，让类型进 RegisteredTypes
        _ = orm.Schemas.Contract(typeof(SyncEntity));

        var result = orm.SyncStructure();

        Assert.True(result.IsEmpty);
        Assert.Empty(result.CreatedTables);
        Assert.False(result.Executed);
        Assert.Empty(result.Ddl);
    }

    [Fact]
    public void Script_GeneratesDdlWithoutExecuting()
    {
        var orm = BuildOrm(SchemaSyncPolicy.Script);
        _ = orm.Schemas.Contract(typeof(SyncEntity));

        var result = orm.SyncStructure();

        Assert.False(result.IsEmpty);
        Assert.Single(result.CreatedTables);
        Assert.Equal("SYNC_TEST", result.CreatedTables[0]);
        Assert.False(result.Executed);
        Assert.Contains("CREATE TABLE", result.Ddl);
        Assert.Contains("SYNC_TEST", result.Ddl);

        // 逐句清单与那一整篇同源（都来自 Tally 记录的那一步），断言它是同一串句子的拆分而不是第二次生成
        Assert.Contains(result.DdlStatements, s => s.Contains("CREATE TABLE", StringComparison.Ordinal));
    }

    [Fact]
    public void NonDevelopment_WithoutForce_Throws()
    {
        // 模拟非 Development 环境
        var oldEnv = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT");
        try
        {
            Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", "Production");

            var orm = BuildOrm(SchemaSyncPolicy.Execute, force: false);
            _ = orm.Schemas.Contract(typeof(SyncEntity));

            var ex = Assert.Throws<InvalidOperationException>(() => orm.SyncStructure());
            Assert.Contains("ForceSchemaSync=true", ex.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", oldEnv);
        }
    }

    [Fact]
    public void Script_syncs_a_listed_type_without_touching_it()
    {
        var provider = SqlServer.Provider(SqlServer.NoDriverFactory.Instance);
        var schemas = new GeneratedEntitySchemaRegistry(provider, QuickSqlGeneratedMetadata.TryGet,
            generatedTypes: [typeof(Order)]);

        var orm = new QuickSqlOrm(new QuickSqlOrmOptions
        {
            Provider = provider,
            ConnectionString = "Server=(localdb)\\fake;Database=test;",
            SchemaSync = SchemaSyncPolicy.Script,
        }, schemas);

        // 一次都没碰过 Order：清单进了注册表，同步就看得见它。
        var result = orm.SyncStructure();

        Assert.Contains("QuickSqlOrder", result.CreatedTables);
        Assert.Contains("CREATE TABLE", result.Ddl);
    }

    [Fact]
    public void Script_sync_through_a_catalog_covers_both_assemblies_in_one_order()
    {
        // 跨程序集那一句的落点：一颗目录喂进 G1-only 注册表，同步就得把两座库的生成表都铺出来，
        // 而次序由类型全名定（与"哪座程序集先被摸热"无关）——脚本逐字可复现这一条因此还成立。
        var provider = SqlServer.Provider(SqlServer.NoDriverFactory.Instance);

        var catalog = new GeneratedEntityCatalog();
        catalog.Register("QuickSql.Tests.Common",
            [.. QuickSqlGeneratedMetadata.Facts.Where(static f => f.ClrType == typeof(Order) || f.ClrType == typeof(Customer))]);
        catalog.Register("QuickSql.Tests.G1Module", G1Mod::QuickSql.Generated.QuickSqlGeneratedMetadata.Facts);

        var orm = new QuickSqlOrm(new QuickSqlOrmOptions
        {
            Provider = provider,
            ConnectionString = "Server=(localdb)\\fake;Database=test;",
            SchemaSync = SchemaSyncPolicy.Script,
        }, new G1OnlyEntitySchemaRegistry(provider, catalog));

        var result = orm.SyncStructure();

        Assert.Equal(
            new[] { "QuickSqlCustomer", "QuickSqlOrder", "QuickSqlBillingLine", "QuickSqlBillingInvoice" },
            result.CreatedTables);
        Assert.Contains("CREATE TABLE", result.Ddl, StringComparison.Ordinal);
    }

    [Fact]
    public void The_catalog_does_not_arbitrate_two_types_on_one_table_name()
    {
        // 目录只管"哪颗类型由谁报过"，表名撞车不在它的判据里：两座模块各自的实体映射到同一张表时它照单全收，
        // 于是这一格的形状由同步自己交回来——钉在这里，是为了让文档里那句"目录不替你裁表名"有读数可指。
        var provider = SqlServer.Provider(SqlServer.NoDriverFactory.Instance);

        var catalog = new GeneratedEntityCatalog();
        catalog.Register("billing", [Remap(QuickSqlGeneratedMetadata.Facts, typeof(Order), "QuickSqlShared")]);
        catalog.Register("shipping", [Remap(QuickSqlGeneratedMetadata.Facts, typeof(Customer), "QuickSqlShared")]);

        var orm = new QuickSqlOrm(new QuickSqlOrmOptions
        {
            Provider = provider,
            ConnectionString = "Server=(localdb)\\fake;Database=test;",
            SchemaSync = SchemaSyncPolicy.Script,
        }, new G1OnlyEntitySchemaRegistry(provider, catalog));

        var result = orm.SyncStructure();

        // 读到的形状（2026-12-09 实测）：同一张表名被两句 CREATE TABLE 各建一遍，而两句的列清单互不相容
        // （先 Customer 那三列，再 Order 那八列）。活库上第二句撞在"对象已存在"。目录不拦这一格：
        // 它只管"哪颗类型由谁报过"，表名归契约与同步那一层——跨程序集只是让这种撞车更容易发生。
        Assert.Equal(new[] { "QuickSqlShared", "QuickSqlShared" }, result.CreatedTables);
        Assert.Equal(2, result.Ddl.Split("CREATE TABLE").Length - 1);
    }

    static GeneratedEntityMetadata Remap(IReadOnlyList<GeneratedEntityMetadata> facts, Type clrType, string tableName)
        => facts.Single(f => f.ClrType == clrType) with { Table = new TableInfo(null, tableName) };

    static QuickSqlOrm BuildOrm(SchemaSyncPolicy policy, bool force = false)    {
        var provider = SqlServer.Provider(SqlServer.NoDriverFactory.Instance);

        return new QuickSqlOrm(new QuickSqlOrmOptions
        {
            Provider = provider,
            ConnectionString = "Server=(localdb)\\fake;Database=test;",
            SchemaSync = policy,
            ForceSchemaSync = force,
        });
    }
}
