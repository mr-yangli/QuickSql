extern alias G1Mod;

using System.Collections.Concurrent;
using QuickSql.Generated;
using QuickSql.Metadata;
using QuickSql.Providers;
using QuickSql.Schema;
using QuickSql.TestInfra;
using Xunit;
using Billing = G1Mod::QuickSql.TestModules.Billing;

namespace QuickSql.Tests.Dialects;

/// <summary>跨程序集的 G1 事实聚合目录（<see cref="GeneratedEntityCatalog"/>）。这一册只问目录本身：
/// 两份真生成物能不能合成一颗 lookup、合并清单的次序与判据、重复登记的处置、空目录是什么形状、
/// 并发登记与读取会不会读到半截状态。注册口吃目录之后的行为（G1-only 拒绝、混合档退回兜底、
/// 结构同步覆盖两座库）分别钉在 <see cref="G1OnlyRegistryTests"/> 与 <see cref="SchemaSyncTests"/>。
///
/// <para><b>第二座程序集是真的</b>：<c>QuickSql.Tests.G1Module</c> 把生成器挂作 Analyzer，
/// 产出自己的一颗 <c>QuickSqlGeneratedMetadata</c>。它在工程引用上钉了 <c>Aliases="G1Mod"</c>——
/// 两座程序集共用同一个生成类名，不设别名的话本册几十个文件里那句裸 <c>QuickSqlGeneratedMetadata</c>
/// 会整片撞 CS0433。触发登记靠摸一次各自的静态成员（<c>typeof(...)</c> 不触发模块初始化，
/// 那一坑记在 <see cref="ProviderRegistrationTests"/>）。</para>
///
/// <para>全程不连库：<c>NoDriverFactory</c> 一被碰到就抛（§13.1）。</para></summary>
public sealed class GeneratedEntityCatalogTests
{
    /// <summary>把两座生成物程序集的模块初始化各摸热一次：各自的生成事实落进进程级 Shared。
    /// 读的是静态属性而不是类型句柄，理由见本册类注释那一坑。</summary>
    static void TouchBothGeneratedAssemblies()
    {
        _ = SqlServer.NoDriverFactory.Instance;
        _ = Billing.BillingModule.Entities;
    }

    /// <summary>目录测试只要"哪颗类型由哪一段答"这件事，事实内容用最小颗：表名可给可不给，
    /// 工厂口永不被调（真解析归 G1OnlyRegistryTests 那几格）。</summary>
    static GeneratedEntityMetadata Stub(Type clrType, string? table = null)
        => new(clrType, new TableInfo(null, table ?? clrType.Name), [], [], [], [], _ => null!);

    // ── 合并 ────────────────────────────────────────────────────────────

    [Fact]
    public void Two_generated_assemblies_merge_into_one_lookup_and_one_list()
    {
        TouchBothGeneratedAssemblies();

        var catalog = GeneratedEntityCatalog.Shared;

        Assert.Contains("QuickSql.Tests.Common", catalog.Sources, StringComparer.Ordinal);
        Assert.Contains("QuickSql.Tests.G1Module", catalog.Sources, StringComparer.Ordinal);

        Assert.Contains(typeof(Order), catalog.Types);
        Assert.Contains(typeof(Billing.InvoiceRow), catalog.Types);

        Assert.True(catalog.Lookup(typeof(Order), out var order));
        Assert.Equal("QuickSqlOrder", order!.Table.Name);

        Assert.True(catalog.Lookup(typeof(Billing.InvoiceRow), out var invoice));
        Assert.Equal("QuickSqlBillingInvoice", invoice!.Table.Name);

        // 两册都不认的实体仍然答 false —— 合并没有把"未生成"这一格放宽成"生成过"。
        Assert.False(catalog.Lookup(typeof(Untouched), out var nothing));
        Assert.Null(nothing);
    }

    sealed class Untouched
    {
        public int Id { get; set; }
    }

    [Fact]
    public void A_module_can_be_poured_into_its_own_catalog()
    {
        var catalog = new GeneratedEntityCatalog();

        Billing.BillingModule.AddG1Facts(catalog);

        Assert.Equal(new[] { typeof(Billing.InvoiceLineRow), typeof(Billing.InvoiceRow) }, catalog.Types);
        Assert.False(catalog.IsEmpty);

        // 同一颗再倒一次是替换而不是冲突：模块初始化已经跑过、宿主组装根又显式调一次，是合法组合。
        Billing.BillingModule.AddG1Facts(catalog);

        Assert.Single(catalog.Sources);
        Assert.Equal(2, catalog.Types.Count);
    }

    [Fact]
    public void A_single_source_merged_list_equals_the_emitted_all_types_list_verbatim()
    {
        // "没挂多程序集时行为与今天逐字一致"这一句的静态证法：单来源目录交回的清单，
        // 次序与内容都必须等于生成器自己那份 AllTypes（同步的建表次序因此不变）。
        var catalog = new GeneratedEntityCatalog();

        catalog.Register("QuickSql.Tests.Common", QuickSqlGeneratedMetadata.Facts);

        Assert.Equal(QuickSqlGeneratedMetadata.AllTypes, catalog.Types);
        Assert.Equal(QuickSqlGeneratedMetadata.Facts.Count, catalog.Types.Count);
    }

    [Fact]
    public void The_merged_list_order_does_not_depend_on_registration_order()
    {
        var forward = new GeneratedEntityCatalog();
        forward.Register("billing", [Stub(typeof(Billing.InvoiceRow)), Stub(typeof(Order))]);
        forward.Register("common", [Stub(typeof(Customer)), Stub(typeof(Billing.InvoiceLineRow))]);

        var reverse = new GeneratedEntityCatalog();
        reverse.Register("common", [Stub(typeof(Customer)), Stub(typeof(Billing.InvoiceLineRow))]);
        reverse.Register("billing", [Stub(typeof(Billing.InvoiceRow)), Stub(typeof(Order))]);

        Assert.Equal(forward.Types, reverse.Types);

        // 次序由类型全名定，而不是由"谁先登记"定：跨两座库的建表次序因此与装载次序无关。
        Assert.Equal(new[]
        {
            "QuickSql.TestInfra.Customer",
            "QuickSql.TestInfra.Order",
            "QuickSql.TestModules.Billing.InvoiceLineRow",
            "QuickSql.TestModules.Billing.InvoiceRow",
        }, forward.Types.Select(static t => t.FullName).ToArray());
    }

    // ── 重复登记的处置 ───────────────────────────────────────────────────

    [Fact]
    public void Two_sources_claiming_one_entity_red_and_leave_the_catalog_untouched()
    {
        var catalog = new GeneratedEntityCatalog();
        catalog.Register("billing", [Stub(typeof(Order), "QuickSqlOrder")]);

        var error = Assert.Throws<InvalidOperationException>(() =>
            catalog.Register("shipping", [Stub(typeof(Order), "QuickSqlShippingOrder"), Stub(typeof(Customer))]));

        Assert.Contains(typeof(Order).FullName!, error.Message, StringComparison.Ordinal);
        Assert.Contains("billing", error.Message, StringComparison.Ordinal);
        Assert.Contains("shipping", error.Message, StringComparison.Ordinal);

        // 整段登记要么成、要么没动：第二颗类型（Customer）也不能留下占着格的幽灵来源，
        // 否则 shipping 换个类型再登时会撞在一册上并不存在的事实。
        Assert.Equal(new[] { "billing" }, catalog.Sources);
        Assert.Equal(new[] { typeof(Order) }, catalog.Types);

        catalog.Register("shipping", [Stub(typeof(Customer))]);

        Assert.Equal(2, catalog.Types.Count);
        Assert.Equal(new[] { "billing", "shipping" }, catalog.Sources);
    }

    [Fact]
    public void Re_registering_a_source_replaces_only_its_own_segment()
    {
        var catalog = new GeneratedEntityCatalog();
        catalog.Register("billing", [Stub(typeof(Billing.InvoiceRow)), Stub(typeof(Billing.InvoiceLineRow))]);
        catalog.Register("common", [Stub(typeof(Order))]);

        Assert.Equal(3, catalog.Types.Count);

        // 筛过的清单覆盖上一份全量的（"只想同步一部分"那一格），且别家那一格不受牵连。
        catalog.Register("billing", [Stub(typeof(Billing.InvoiceRow))]);

        Assert.Equal(new[] { typeof(Order), typeof(Billing.InvoiceRow) }, catalog.Types);
        Assert.DoesNotContain(typeof(Billing.InvoiceLineRow), catalog.Types);

        // 摘掉的格子是真的放开了：另一座现在可以报它。
        catalog.Register("other", [Stub(typeof(Billing.InvoiceLineRow))]);

        Assert.Contains(typeof(Billing.InvoiceLineRow), catalog.Types);
        Assert.Equal(3, catalog.Types.Count);
    }

    [Fact]
    public void A_source_may_list_the_same_entity_twice_in_one_registration()
    {
        var catalog = new GeneratedEntityCatalog();

        catalog.Register("billing", [Stub(typeof(Order)), Stub(typeof(Order))]);

        Assert.Single(catalog.Types);
    }

    [Fact]
    public void A_hole_in_the_registration_is_refused_and_changes_nothing()
    {
        var catalog = new GeneratedEntityCatalog();
        catalog.Register("billing", [Stub(typeof(Order))]);

        Assert.Throws<ArgumentNullException>(() => catalog.Register("shipping", null!));
        Assert.Throws<ArgumentException>(() => catalog.Register("", [Stub(typeof(Customer))]));
        Assert.Throws<ArgumentException>(() => catalog.Register("shipping", [Stub(typeof(Customer)), null!]));

        Assert.Equal(new[] { "billing" }, catalog.Sources);
        Assert.Equal(new[] { typeof(Order) }, catalog.Types);
    }

    [Fact]
    public void Registration_copies_the_batch_so_later_mutation_cannot_reach_the_ledger()
    {
        // 在册事实与建出来的表必须是同一份：调用方之后改自己那份清单，不该把已登记的条目一起改掉。
        var batch = new List<GeneratedEntityMetadata> { Stub(typeof(Order)) };
        var catalog = new GeneratedEntityCatalog();

        catalog.Register("billing", batch);

        batch[0] = Stub(typeof(Customer));
        batch.Add(Stub(typeof(OrderItem)));

        Assert.Equal(new[] { typeof(Order) }, catalog.Types);
        Assert.True(catalog.Lookup(typeof(Order), out _));
        Assert.False(catalog.Lookup(typeof(OrderItem), out _));
    }

    [Fact]
    public void Re_registering_a_source_with_a_disjoint_batch_evicts_the_first_one()
    {
        // 这一格是「同一座模块程序集被装进两个 AssemblyLoadContext」的机制面：生成物的来源键是程序集名，
        // 两座装载报的是不同的 Type 颗而名字相同，于是后一座把前一座整段摘掉，前一座的实体此后再答不出。
        // 装载器现场读数（2026-12-09 scratch）：两次装载后 Shared 仍只有一个来源、链只对第二座答 true；
        // 给两次装载各自的来源名（或各自的目录）则四颗并存、两颗都答得出。
        var catalog = new GeneratedEntityCatalog();

        catalog.Register("module", [Stub(typeof(Order))]);
        catalog.Register("module", [Stub(typeof(Customer))]);

        Assert.Equal(new[] { typeof(Customer) }, catalog.Types);
        Assert.False(catalog.Lookup(typeof(Order), out _));
        Assert.True(catalog.Lookup(typeof(Customer), out _));
    }

    // ── 空目录 ──────────────────────────────────────────────────────────

    [Fact]
    public void An_empty_catalog_is_an_empty_chain()
    {
        var catalog = new GeneratedEntityCatalog();

        Assert.True(catalog.IsEmpty);
        Assert.Empty(catalog.Types);
        Assert.Empty(catalog.Sources);
        Assert.False(catalog.Lookup(typeof(Order), out var metadata));
        Assert.Null(metadata);
    }

    // ── 并发 ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Concurrent_registration_and_reading_never_expose_a_half_state()
    {
        // 不同模块的模块初始化可以由不同线程各自首次触碰而并发跑到这里，而读侧一把锁都不拿——
        // 所以这里量的是那道易失读：任一时刻清单里的每一颗，链都必须已经答得出。
        var catalog = new GeneratedEntityCatalog();
        var entities = new[]
        {
            typeof(Order), typeof(Customer), typeof(OrderItem), typeof(SessionToken),
            typeof(InventoryItem), typeof(AuditRow), typeof(Project), typeof(Milestone),
        };

        var problems = new ConcurrentBag<string>();
        using var start = new ManualResetEventSlim();

        var writers = entities.Select((entity, index) => Task.Run(() =>
        {
            start.Wait();
            catalog.Register($"mod{index}", [Stub(entity)]);
        })).ToArray();

        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            start.Wait();

            for (var tick = 0; tick < 500; tick++)
                foreach (var type in catalog.Types)
                    if (!catalog.Lookup(type, out var metadata) || metadata!.ClrType != type)
                        problems.Add($"{type.Name} 在清单里而链答不出（第 {tick} 轮）");
        })).ToArray();

        start.Set();
        await Task.WhenAll(writers.Concat(readers));

        Assert.Empty(problems);
        Assert.Equal(entities.Length, catalog.Types.Count);
        Assert.Equal(entities.Length, catalog.Sources.Count);

        foreach (var entity in entities)
            Assert.Contains(entity, catalog.Types);
    }

    // ── 生成物那一侧的接缝 ───────────────────────────────────────────────

    [Fact]
    public void An_emitted_facts_batch_is_exactly_what_the_emitted_lookup_answers()
    {
        // 目录的清单由条目自带的 ClrType 派生，而取数走的是同一批条目的引用相等比较：两颗必须说同一份
        // 名单、且交回同一颗对象。漂了的形状是"清单看得见这张表、链却答不出"——同步会建一张解析不了的表。
        AssertSameBatch(QuickSqlGeneratedMetadata.Facts, QuickSqlGeneratedMetadata.TryGet);
        AssertSameBatch(G1Mod::QuickSql.Generated.QuickSqlGeneratedMetadata.Facts, G1Mod::QuickSql.Generated.QuickSqlGeneratedMetadata.TryGet);
    }

    static void AssertSameBatch(IReadOnlyList<GeneratedEntityMetadata> facts, GeneratedEntityLookup lookup)
    {
        Assert.NotEmpty(facts);

        foreach (var fact in facts)
        {
            Assert.True(lookup(fact.ClrType, out var hit));
            Assert.Same(fact, hit);
        }

        Assert.False(lookup(typeof(Untouched), out _));
    }
}
