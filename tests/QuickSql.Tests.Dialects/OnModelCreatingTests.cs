using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations.Schema;
using System.Data.Common;
using System.Reflection;
using System.Threading;
using QuickSql.Metadata;
using QuickSql.Metadata.Fluent;
using QuickSql.Providers;
using QuickSql.Query;
using QuickSql.Schema;
using QuickSql.TestInfra;
using Xunit;

namespace QuickSql.Tests.Dialects;

/// <summary><c>DbContext.OnModelCreating</c>/<see cref="ModelBuilder"/> 那一格（2026-11-01 落地，
/// §8.1 挂账销账）的离线半。判四件只有这里能穷举的事：
///
/// <para>① <b>覆写即整份模型</b>：覆写钩子的上下文按自己配的那份 Fluent 出 SQL（列名/表名改判生效）；
/// ② <b>隔离</b>：两个上下文类型各配各的，互不串扰，而 <c>orm.Select&lt;T&gt;()</c>（组装根那份模型）
/// 逐字不变 —— "同一个 Type 在两个 DbContext 里配置不同"就是这一格要开口的形状（规格 L895 那道硬约束）；
/// ③ <b>每派生类型恰跑一次</b>：配置按类型缓存，两只同型实例共享；
/// ④ <b>预登记</b>：<c>mb.Entity&lt;T&gt;()</c> 点过名的实体在首次查询之前就在会话注册表的在册清单里。</para>
///
/// <para>靶实体只归本文件用（本地类，G2 解析 —— 本册不挂生成器）。</para></summary>
public sealed class OnModelCreatingTests
{
    [Table("QuickSqlHookRow")]
    public class HookRow
    {
        public int Id { get; set; }

        public string? Name { get; set; }
    }

    public class HookRow2
    {
        public int Id { get; set; }

        [QuickColumn(Length = 16)]
        public string? Tag { get; set; }
    }

    /// <summary>覆写钩子的上下文：两张实体各配各的表名，第一张连列名一起改判。</summary>
    public class RenamingContext : DbContext
    {
        public RenamingContext(QuickSqlOrm orm) : base(orm) { }

        public static int ModelBuilds;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            ModelBuilds++;

            modelBuilder.Entity<HookRow>(e =>
            {
                e.ToTable("QuickSqlHookRowRenamed");
                e.Property(r => r.Name).HasColumnName("HookName");
            });

            modelBuilder.Entity<HookRow2>().ToTable("QuickSqlHookRow2Renamed");
        }
    }

    /// <summary>只改导航目标表的上下文：用来钉住 AsNoTracking 不能丢掉会话模型。</summary>
    public class CustomerRenamingContext : DbContext
    {
        public CustomerRenamingContext(QuickSqlOrm orm) : base(orm) { }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<Customer>().ToTable("CtxCustomer");
    }

    /// <summary>另一只覆写钩子的上下文：同一实体配成另一张表 —— 隔离那半的对照。</summary>
    public class AnotherRenamingContext : DbContext
    {
        public AnotherRenamingContext(QuickSqlOrm orm) : base(orm) { }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
            => modelBuilder.Entity<HookRow>().ToTable("QuickSqlHookRowAnother");
    }

    public class ThrowingContext : DbContext
    {
        public ThrowingContext(QuickSqlOrm orm) : base(orm) { }

        public static int Builds;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            Builds++;
            throw new InvalidOperationException("model hook failed");
        }
    }

    public class BlockingContext : DbContext
    {
        public BlockingContext(QuickSqlOrm orm) : base(orm) { }

        public static ManualResetEventSlim Entered { get; } = new(false);
        public static ManualResetEventSlim Release { get; } = new(false);

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            Entered.Set();
            Release.Wait(TestContext.Current.CancellationToken);
            modelBuilder.Entity<HookRow>().ToTable("QuickSqlHookRowBlocked");
            modelBuilder.Entity<HookRow2>().ToTable("QuickSqlHookRow2Blocked");
        }
    }

    /// <summary>不覆写的上下文：零变化那一半的对照（ModelSchemas 为 null，走组装根）。</summary>
    public class PlainContext : DbContext
    {
        public PlainContext(QuickSqlOrm orm) : base(orm) { }
    }

    /// <summary>计数器专用型：本型只归"恰一次"那一颗用例摸，保证它读到的是冷启动（缓存未暖）。</summary>
    public class CountingContext : DbContext
    {
        public CountingContext(QuickSqlOrm orm) : base(orm) { }

        public static int ModelBuilds;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            ModelBuilds++;

            modelBuilder.Entity<HookRow>().ToTable("QuickSqlHookRowCounted");
        }
    }

    static DbContext Hooked() => new RenamingContext(TestInfra.SqlServer.Orm());

    [Fact]
    public void An_overridden_model_renames_columns_and_tables_in_the_emitted_sql()
    {
        var sql = Hooked().Set<HookRow>().Where(r => r.Name == "x").ToSql();

        Checks.Has("[QuickSqlHookRowRenamed]", sql);
        Checks.Has("[HookName]", sql);
        Checks.Absent("[QuickSqlHookRow]", sql);
        Checks.Absent("[Name]", sql);
    }

    [Fact]
    public void AsNoTracking_keeps_the_context_schema_for_navigation_joins()
    {
        using var context = new CustomerRenamingContext(TestInfra.SqlServer.Orm());

        var tracked = context.Set<Order>().Where(o => o.Customer!.City == "X").ToSql();
        var untracked = context.Set<Order>().AsNoTracking().Where(o => o.Customer!.City == "X").ToSql();

        Checks.Has("[CtxCustomer]", tracked);
        Checks.Has("[CtxCustomer]", untracked);
        Checks.Absent("[QuickSqlCustomer]", untracked);
    }

    [Fact]
    public void Explicit_join_and_include_keep_the_context_schema()
    {
        using var context = new CustomerRenamingContext(TestInfra.SqlServer.Orm());

        var joined = context.Set<Order>()
            .LeftJoin<Customer>((o, c) => o.CustomerId == c.Id)
            .Select((o, c) => o)
            .ToSql();
        var included = context.Set<Order>().Include(o => o.Customer!).ToSql();

        Checks.Has("[CtxCustomer]", joined);
        Checks.Has("[CtxCustomer]", included);
        Checks.Absent("[QuickSqlCustomer]", joined);
        Checks.Absent("[QuickSqlCustomer]", included);
    }

    [Fact]
    public void Context_model_inherits_the_application_key_option()
    {
        var orm = new QuickSqlOrm(new QuickSqlOrmOptions
        {
            Provider = SqlServer.Provider(SqlServer.NoDriverFactory.Instance),
            ConnectionString = SqlServer.OfflineConnectionString,
            IntegralPrimaryKeyAutoIncrement = false,
        });
        using var context = new RenamingContext(orm);

        var globalContract = orm.Schemas.Contract<HookRow>();
        var contextContract = context.Set<HookRow>().Explain().Ast.From!.Ref.Contract!;
        var globalId = globalContract.Columns.Single(c => c.MemberName == nameof(HookRow.Id));
        var contextId = contextContract.Columns.Single(c => c.MemberName == nameof(HookRow.Id));

        Assert.False(globalId.IsIdentity);
        Assert.False(contextId.IsIdentity);
        Assert.Equal("QuickSqlHookRowRenamed", contextContract.Table.Name);
    }

    [Fact]
    public void Context_model_inherits_custom_registry_effective_options()
    {
        var provider = SqlServer.Provider(SqlServer.NoDriverFactory.Instance);
        var options = new QuickSqlOrmOptions
        {
            Provider = provider,
            ConnectionString = SqlServer.OfflineConnectionString,
            IntegralPrimaryKeyAutoIncrement = true,
            DefaultStringLength = 32,
        };
        var inner = new EntitySchemaRegistry(new ContractResolver(provider, null,
            integralPrimaryKeyAutoIncrement: false, defaultStringLength: 64));
        var registry = new ConfiguredRegistry(inner, integralPrimaryKeyAutoIncrement: false,
            defaultStringLength: 64);
        var orm = new QuickSqlOrm(options, registry);
        using var context = new RenamingContext(orm);

        var globalContract = orm.Schemas.Contract<HookRow>();
        var contextContract = context.Set<HookRow>().Explain().Ast.From!.Ref.Contract!;
        var globalId = globalContract.Columns.Single(c => c.MemberName == nameof(HookRow.Id));
        var contextId = contextContract.Columns.Single(c => c.MemberName == nameof(HookRow.Id));
        var globalName = globalContract.Columns.Single(c => c.MemberName == nameof(HookRow.Name));
        var contextName = contextContract.Columns.Single(c => c.MemberName == nameof(HookRow.Name));

        Assert.False(globalId.IsIdentity);
        Assert.False(contextId.IsIdentity);
        Assert.Equal(64, globalName.MaxChars);
        Assert.Equal(64, contextName.MaxChars);
    }

    [Fact]
    public void A_failed_model_hook_is_retried_instead_of_silently_using_the_global_model()
    {
        var before = ThrowingContext.Builds;
        using var context = new ThrowingContext(TestInfra.SqlServer.Orm());

        Assert.Throws<InvalidOperationException>(() => context.Set<HookRow>());
        Assert.Throws<InvalidOperationException>(() => context.Set<HookRow>());
        Assert.Equal(before + 2, ThrowingContext.Builds);
    }

    [Fact]
    public async Task Concurrent_first_Set_builds_one_tracker()
    {
        var cache = (ConcurrentDictionary<Type, ModelConfiguration?>)typeof(DbContext)
            .GetField("ContextModels", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        cache.TryRemove(typeof(BlockingContext), out _);
        BlockingContext.Entered.Reset();
        BlockingContext.Release.Reset();
        using var context = new BlockingContext(TestInfra.SqlServer.Orm());
        var first = Task.Factory.StartNew(() => context.Set<HookRow>(), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task? second = null;
        using var secondStarted = new ManualResetEventSlim(false);

        try
        {
            Assert.True(BlockingContext.Entered.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            second = Task.Factory.StartNew(() =>
            {
                secondStarted.Set();
                return context.Set<HookRow2>();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(secondStarted.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            await Task.Delay(250, TestContext.Current.CancellationToken);
        }
        finally
        {
            BlockingContext.Release.Set();
        }

        await Task.WhenAll(first, second ?? Task.CompletedTask);

        var tracker = typeof(DbContext).GetField("_tracker", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(context)!;
        Assert.Same(tracker, EngineTracker(context, typeof(HookRow)));
        Assert.Same(tracker, EngineTracker(context, typeof(HookRow2)));
    }

    static object EngineTracker(DbContext context, Type entityType)
    {
        var set = typeof(DbContext).GetMethod(nameof(DbContext.Set))!.MakeGenericMethod(entityType)
            .Invoke(context, null)!;
        var engine = set.GetType().GetProperty("Engine", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(set)!;
        return engine.GetType().GetField("_tracker", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(engine)!;
    }

    [Fact]
    public void Two_context_types_configuring_the_same_entity_stay_isolated()
    {
        var first = new RenamingContext(TestInfra.SqlServer.Orm()).Set<HookRow>().ToSql();
        var second = new AnotherRenamingContext(TestInfra.SqlServer.Orm()).Set<HookRow>().ToSql();
        var bare = TestInfra.SqlServer.Orm().Select<HookRow>().ToSql();

        // 各配各的：两只上下文两张表名，而组装根那份模型照旧是原表名 —— 三份互不串。
        Assert.Contains("QuickSqlHookRowRenamed", first, StringComparison.Ordinal);
        Assert.Contains("QuickSqlHookRowAnother", second, StringComparison.Ordinal);
        Assert.Contains("[QuickSqlHookRow]", bare, StringComparison.Ordinal);
        Assert.DoesNotContain("QuickSqlHookRowRenamed", bare, StringComparison.Ordinal);
    }

    /// <summary>配置按派生类型缓存：同型的两只实例共享同一份模型，钩子只跑一次。
    /// 计数器从测试起点的读数起算 —— 本册别的用例已经让它跑过。第二只实例只 <c>ToSql()</c>
    /// 不发查询：模型构建挂在跟踪器懒建那一格，<c>Set&lt;T&gt;()</c> 那一刻就发生了。</summary>
    [Fact]
    public void The_hook_runs_once_per_derived_type()
    {
        var before = CountingContext.ModelBuilds;

        _ = new CountingContext(TestInfra.SqlServer.Orm()).Set<HookRow>().ToSql();
        _ = new CountingContext(TestInfra.SqlServer.Orm()).Set<HookRow>().ToSql();

        // 两只实例、两次 Set<T>，钩子只在第一只上跑：配置按派生类型缓存，第二只共享。
        Assert.Equal(before + 1, CountingContext.ModelBuilds);
    }

    /// <summary>预登记的公开面：<c>mb.Entity&lt;T&gt;()</c> 点过名的<em>每一只</em>实体都按覆写模型解析 ——
    /// 只摸过第一张表的情况下，第二张（从未被任何查询碰过的那一只）出来的仍是改名后的表。
    /// 注册表清单那一格是 internal（<c>RegisteredTypes</c>），它的账由 SchemaSync 那条线接线时一起钉。</summary>
    [Fact]
    public void Every_named_entity_resolves_through_the_context_model()
    {
        var context = Hooked();

        _ = context.Set<HookRow>().ToSql();

        var sql = context.Set<HookRow2>().ToSql();

        Assert.Contains("QuickSqlHookRow2Renamed", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("[QuickSqlHookRow2]", sql, StringComparison.Ordinal);
    }

    /// <summary>没覆写的上下文零变化：列名、表名照组装根那份模型逐字不变 ——
    /// 懒建与模型缓存对"绝大多数不覆写的上下文"一颗字节都不多付。</summary>
    [Fact]
    public void A_context_without_the_hook_stays_on_the_orm_model()
    {
        var sql = new PlainContext(TestInfra.SqlServer.Orm()).Set<HookRow>().Where(r => r.Name == "x").ToSql();

        Assert.Contains("[QuickSqlHookRow]", sql, StringComparison.Ordinal);
        Assert.Contains("[Name]", sql, StringComparison.Ordinal);
    }

    private sealed class ConfiguredRegistry(
        IEntitySchemaRegistry inner,
        bool integralPrimaryKeyAutoIncrement,
        int? defaultStringLength)
        : IEntitySchemaRegistry, IEntitySchemaConfiguration
    {
        public bool IntegralPrimaryKeyAutoIncrement { get; } = integralPrimaryKeyAutoIncrement;
        public int? DefaultStringLength { get; } = defaultStringLength;
        public IReadOnlyCollection<Type> RegisteredTypes => inner.RegisteredTypes;

        public IEntityTypeSchema<T> Schema<T>() where T : class => inner.Schema<T>();
        public IEntityValidator<T> Validator<T>() where T : class => inner.Validator<T>();
        public EntityContract Contract<T>() where T : class => inner.Contract<T>();
        public EntityContract Contract(Type clrType) => inner.Contract(clrType);
        public Func<DbDataReader, ReadPlan, object> ReadDelegate(Type clrType) => inner.ReadDelegate(clrType);
        public IBoxedEntityAccessor Accessors(Type clrType) => inner.Accessors(clrType);
    }
}
