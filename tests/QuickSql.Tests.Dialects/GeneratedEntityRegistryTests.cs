using System.ComponentModel;
using System.ComponentModel.DataAnnotations.Schema;
using QuickSql.Materialization;
using QuickSql.Metadata;
using QuickSql.Providers;
using QuickSql.Schema;
using QuickSql.TestInfra;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace QuickSql.Tests.Dialects;

/// <summary>那唯一的一颗注册表（<see cref="GeneratedEntitySchemaRegistry"/>）的判据。元数据只有源生成这一个来源之后，
/// 这里问四件事：① 命中路径——读写口、导航缝合口都是生成器写好的委托，按列序读写全程零反射；
/// ② 未命中即抛——没有 [Table] 或没挂生成器的类型拒得响亮，消息指得出三条出路，且不留在"已解析"的账上；
/// ③ 取数口有两个来源——显式递进来的先问，其次是进程级登记（各程序集的模块初始化器自登记，调用方不必手递）；
/// ④ DI 入口装出来的就是这一颗注册表，共用登记段的闸门与装配一颗不少。
/// 全程离线（SqlServer 桩工厂），一句 SQL 都不上线。</summary>
public sealed class GeneratedEntityRegistryTests
{
    static readonly IDbProvider Provider = SqlServer.Provider(SqlServer.NoDriverFactory.Instance);

    static GeneratedEntitySchemaRegistry Registry(EntitySchemaOptions? options = null, GeneratedEntityLookup? lookup = null)
        => new(Provider, lookup, options);

    /// <summary>没有 [Table]、项目也没给它挂别的声明：生成器看不见它，于是它是"未生成"那一格的天然靶子。</summary>
    internal sealed class NotGenerated
    {
        public int Id { get; set; }
    }

    /// <summary>本项目的本地实体：证明进程级清单跨程序集——它与 <see cref="Order"/> 不在同一个程序集里。</summary>
    [Table("QuickSqlLocalRow")]
    internal sealed class LocalRow
    {
        public int Id { get; set; }
    }

    // ── ① 命中路径：生成的委托，按列序读写 ───────────────────────────

    [Fact]
    public void The_generated_schema_reads_and_writes_by_ordinal_without_reflection()
    {
        var schema = Registry().Schema<Order>();
        var contract = schema.Contract;
        var entity = schema.New();

        var nameOrdinal = Array.IndexOf(contract.Columns, contract.ByMember[nameof(Order.CustomerName)]);
        schema.SetValue(entity, nameOrdinal, "alice");

        Assert.Equal("alice", schema.GetValue(entity, nameOrdinal));
        Assert.Equal("alice", entity.CustomerName);
    }

    [Fact]
    public void Resolved_types_are_registered_for_structure_sync()
    {
        var registry = Registry();

        Assert.Empty(registry.RegisteredTypes);

        registry.Contract<Order>();

        Assert.Contains(typeof(Order), registry.RegisteredTypes);
    }

    [Fact]
    public void A_failed_resolution_does_not_register_the_type()
    {
        // 生成器放它过去（每一格单看都合法），收尾那一格才拒：自增列不收默认值。
        var registry = Registry();

        Assert.Throws<QuickSqlException>(() => registry.Contract<BrokenRow>());

        Assert.Empty(registry.RegisteredTypes);
    }

    [Fact]
    public void A_writable_to_one_navigation_carries_a_generated_writer()
    {
        // 写口是生成器写好的 lambda（直接强转赋值），不是运行期编译的委托。
        var relationship = Registry().Contract<Order>().Relationships.Single(r => r.MemberName == nameof(Order.Customer));

        Assert.NotNull(relationship.NavigationWriter);

        var order = new Order();
        var customer = new Customer { Id = 7 };
        relationship.NavigationWriter!(order, customer);

        Assert.Same(customer, order.Customer);

        // null 也缝得回去（引用型强转的运行期语义与 MemberAccessors 的 Convert 一致）。
        relationship.NavigationWriter!(order, null);
        Assert.Null(order.Customer);
    }

    [Fact]
    public void A_writable_appendable_collection_carries_generated_bindings()
    {
        // 集合缝合的后三把委托（写/追加/造表）是生成器写好的强类型 lambda，不是运行期
        // MakeGeneric + 编译表达式树 + Expression.New(List<T> ctor)——AOT 全裁剪下 List<T> 无参构造被裁
        // 的那条边界（IncludeMany 探针曾报 WARN）由此消失。Order.Items 是 List<OrderItem>? 公共 set，正样本。
        var edge = Registry().Contract<Order>().Collections.Single(c => c.MemberName == nameof(Order.Items));

        Assert.NotNull(edge.CollectionSetter);
        Assert.NotNull(edge.CollectionAdd);
        Assert.NotNull(edge.NewCollection);

        // 造表口交回的是一只真的 List<OrderItem>（字面 new，裁剪看得见）。
        var collection = edge.NewCollection!();
        Assert.IsType<List<OrderItem>>(collection);

        // 追加口往集合里加一颗（强转声明类型再 Add）。
        var item = new OrderItem { Id = 3 };
        edge.CollectionAdd!(collection, item);
        Assert.Same(item, ((List<OrderItem>) collection)[0]);

        // 写口把整只集合缝回导航属性；读口（NavigationReader）读得回来。
        var order = new Order();
        edge.CollectionSetter!(order, collection);
        Assert.Same(collection, order.Items);
        Assert.Same(collection, edge.NavigationReader(order));

        // null 也写得回。
        edge.CollectionSetter!(order, null);
        Assert.Null(order.Items);
    }

    [Fact]
    public void The_contract_aware_collection_binding_stitches_via_generated_delegates()
    {
        // 契约感知的 BindCollection 用集合边上的生成委托（零反射构造），IncludeMany/补载每行只调 lambda。
        var contract = Registry().Contract<Order>();
        var nav = MemberAccessors.BindCollection(contract, nameof(Order.Items), typeof(OrderItem), "集合导航缺失");

        var order = new Order(); // Items 未初始化（null）
        var item = new OrderItem { Id = 11 };
        nav.Attach(order, item); // 空位 → 造表 → 写回 → 追加

        Assert.NotNull(order.Items);
        Assert.Same(item, order.Items![0]);
    }

    [Fact]
    public void A_writable_readonly_list_collection_carries_generated_bindings()
    {
        // IReadOnlyList<T> 声明类型没有 Add、但能接住 List<T>：生成器以 List<T> 为中转补四把委托，
        // 写口是 protected set 时走生成的访问口——不再落回只认 public setter 的 MemberAccessors 反射退路。
        var contract = Registry().Contract<ReadOnlyListViewShop>();
        var edge = contract.Collections.Single(c => c.MemberName == nameof(ReadOnlyListViewShop.Certs));

        Assert.NotNull(edge.CollectionSetter);
        Assert.NotNull(edge.CollectionAdd);
        Assert.NotNull(edge.NewCollection);

        var nav = MemberAccessors.BindCollection(contract, nameof(ReadOnlyListViewShop.Certs), typeof(ShopCert), "集合导航缺失");
        var shop = new ReadOnlyListViewShop();
        var cert = new ShopCert { Id = 1 };

        nav.Attach(shop, cert);

        Assert.NotNull(shop.Certs);
        Assert.Same(cert, Assert.Single(shop.Certs!));

        var replacement = new List<ShopCert> { cert, new() { Id = 2 } };
        edge.CollectionSetter!(shop, replacement);
        Assert.Same(replacement, edge.NavigationReader(shop));
    }

    [Fact]
    public void Generated_GetValue_boxes_each_column_as_its_declared_type()
    {
        // int + decimal 混合实体是陷阱形状：switch 表达式有自然公共类型 decimal（int→decimal 隐式），
        // 不逐臂 (object?) 装箱的话所有列都按 decimal 交回——跨实体键缝合 boxed decimal ≠ boxed int，
        // 字典永远命不中；写侧参数也会把 int 列绑成 Decimal。2026-11-17 AOT 冒烟闸审出，此钉防回归。
        var schema = Registry().Schema<Order>();
        var contract = schema.Contract;
        var order = new Order { Id = 5, CustomerId = 9, Amount = 3m };

        var id = schema.GetValue(order, Array.IndexOf(contract.Columns, contract.ByMember[nameof(Order.Id)]));
        var customerId = schema.GetValue(order, Array.IndexOf(contract.Columns, contract.ByMember[nameof(Order.CustomerId)]));
        var amount = schema.GetValue(order, Array.IndexOf(contract.Columns, contract.ByMember[nameof(Order.Amount)]));

        Assert.IsType<int>(id);
        Assert.IsType<int>(customerId);
        Assert.IsType<decimal>(amount);
    }

    // ── ② 未命中即抛，不退回反射 ────────────────────────────────────────

    [Fact]
    public void An_entity_outside_the_generated_facts_is_refused_with_an_actionable_message()
    {
        var registry = Registry();

        var error = Assert.Throws<NotSupportedException>(() => registry.Contract<NotGenerated>());

        Assert.Contains(nameof(NotGenerated), error.Message);
        Assert.Contains("[Table]", error.Message);
        Assert.Contains("QuickSql.Generators", error.Message);
        Assert.Contains("没有反射兜底", error.Message);

        // 拒过一次也不进"已解析"的账：否则结构同步那一趟会替它再撞一次同样的墙。
        Assert.Empty(registry.RegisteredTypes);
    }

    // ── ③ 取数口：先问显式递进来的，再问进程级登记 ─────────────────────

    [Fact]
    public void The_registry_finds_generated_entities_without_being_handed_a_lookup()
    {
        // 模块初始化器自登记：调用方一颗取数口都不递，实体照样解析得到。
        Assert.Equal("QuickSqlOrder", Registry().Contract<Order>().Table.Name);
    }

    [Fact]
    public void The_process_wide_list_spans_every_generated_assembly_and_has_no_duplicates()
    {
        var types = ((IGeneratedEntityTypes) Registry()).GeneratedTypes;

        // 一颗在 QuickSql.Tests.Common 里，一颗在本项目里：两颗都在，清单才是"全部生成实体"。
        Assert.Contains(typeof(Order), types);
        Assert.Contains(typeof(LocalRow), types);

        // 重复登记（同一颗取数口登记两次）不许把清单撑出重复项。
        Assert.Equal(types.Count, types.Distinct().Count());
    }

    /// <summary>两个来源抢同一颗 CLR 类型 → 当场拒，不按登记次序静默取胜。这一格的依据与备份线那颗
    /// <c>GeneratedEntityCatalog</c> 相同：两份事实的表名与列清单可以不同，"取哪一份"取决于哪个程序集先登记,
    /// 而那正是改名重构会动的东西——建出来的表跟着换姓，症状推迟到第一次写入或第一次同步才现形。
    /// 旧判据只比委托身份（Method + Target），手工包一层 lambda 就绕过它，把同一颗型撑进清单两遍，
    /// Script 档于是对同一张表重复发 CREATE TABLE。<b>这一颗在旧实现上会红</b>（旧代码不抛，而是撑出重复项）。</summary>
    [Fact]
    public void A_second_source_claiming_an_already_listed_type_is_refused_rather_than_won_by_order()
    {
        var before = GeneratedEntityRegistry.Types.Count;

        GeneratedEntityLookup wrapper = static (type, out metadata) =>
        {
            metadata = null;

            return false;
        };

        // Order 由 QuickSql.Tests.Common 的模块初始化器报过；这颗 wrapper 是另一个来源，抢同一颗型。
        var raised = Assert.Throws<InvalidOperationException>(() => GeneratedEntityRegistry.Register(wrapper, typeof(Order)));

        Assert.Contains("两个来源", raised.Message, StringComparison.Ordinal);
        Assert.Equal(before, GeneratedEntityRegistry.Types.Count);
        Assert.Equal(1, GeneratedEntityRegistry.Types.Count(static type => type == typeof(Order)));
    }

    [Fact]
    public void A_type_touched_only_through_typeof_is_reached_and_can_build_sql()
    {
        // QuickSql.Tests.TouchFixture 是只放这一颗实体的小程序集，全仓只有本用例命名它：
        // 到 Assert.True 之前只做 typeof，不实例化、不读静态成员；Select<T>() 在断言之后才把它当泛型实参。
        var type = typeof(QuickSql.Tests.TouchFixture.TouchOnlyEntity);

        Assert.True(GeneratedEntityRegistry.TryGet(type, out var facts));
        Assert.NotNull(facts);
        Assert.Equal("QuickSqlTouchOnly", facts!.Table.Name);

        var orm = new QuickSqlOrm(new QuickSqlOrmOptions
        {
            Provider = Provider,
            ConnectionString = "Server=(localdb)\\fake;Database=test;",
        });

        var sql = orm.Select<QuickSql.Tests.TouchFixture.TouchOnlyEntity>().ToSql();

        Assert.Contains("QuickSqlTouchOnly", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Re_registering_the_same_source_with_the_same_types_is_an_idempotent_replacement()
    {
        var (lookup, types) = DialectsGeneratedFacts();
        var before = GeneratedEntityRegistry.Types.Count;

        GeneratedEntityRegistry.Register(lookup, types);

        Assert.Equal(before, GeneratedEntityRegistry.Types.Count);
        Assert.True(GeneratedEntityRegistry.TryGet(typeof(LocalRow), out var facts));
        Assert.NotNull(facts);
    }

    [Fact]
    public void Re_registering_the_same_source_with_a_different_type_list_is_refused()
    {
        var (lookup, types) = DialectsGeneratedFacts();
        var before = GeneratedEntityRegistry.Types.ToArray();
        Type[] widened = [.. types, typeof(NotGenerated)];

        var raised = Assert.Throws<InvalidOperationException>(() =>
            GeneratedEntityRegistry.Register(lookup, widened));

        Assert.Contains("同一来源", raised.Message, StringComparison.Ordinal);
        Assert.Equal(before, GeneratedEntityRegistry.Types);
    }

    /// <summary>取本项目生成的那颗 <c>QuickSql.Generated.QuickSqlGeneratedMetadata</c> 的取数口与清单。
    /// 不直接写类型名：本项目与 QuickSql.Tests.Common 各有一颗同名公开类，直接点名会撞 CS0436
    /// （TreatWarningsAsErrors 下即错误），这也正是生产文档不让宿主硬点名它的原因。</summary>
    static (GeneratedEntityLookup Lookup, Type[] Types) DialectsGeneratedFacts()
    {
        var metadata = typeof(LocalRow).Assembly.GetType("QuickSql.Generated.QuickSqlGeneratedMetadata", throwOnError: true)!;
        var types = (Type[]) metadata.GetField("Types")!.GetValue(null)!;
        var lookup = (GeneratedEntityLookup) Delegate.CreateDelegate(
            typeof(GeneratedEntityLookup), metadata.GetMethod("TryGet")!);

        return (lookup, types);
    }

    [Fact]
    public void An_explicit_lookup_answers_before_the_process_wide_one()
    {
        // 手工接线那一格：测试替身、按租户改表名那一类用法递进来一颗取数口，它先说话。
        GeneratedEntityLookup retargeted = (type, out metadata) =>
        {
            if (type == typeof(Order) && GeneratedEntityRegistry.TryGet(type, out var facts) && facts is not null)
            {
                metadata = facts with { Table = facts.Table with { Name = "QuickSqlOrderRetargeted" } };
                return true;
            }

            metadata = null;
            return false;
        };

        Assert.Equal("QuickSqlOrderRetargeted", Registry(lookup: retargeted).Contract<Order>().Table.Name);

        // 没递的那一台不受牵连：进程级登记里那一份原封不动。
        Assert.Equal("QuickSqlOrder", Registry().Contract<Order>().Table.Name);
    }

    // ── 校验只有 ContractOnly / Off 两档 ────────────────────────────────

    [Fact]
    public void ContractOnly_validation_uses_the_generated_rulers()
    {
        var validator = Registry().Validator<Order>();
        var entity = new Order { CustomerName = new string('x', 65) };   // 契约长度 64
        var failures = new List<ValidationFailure>();

        Assert.Equal(ValidationMode.ContractOnly, validator.Mode);
        Assert.False(validator.TryValidate(entity, failures));
        Assert.NotEmpty(failures);
    }

    [Fact]
    public void Off_validation_passes_everything()
    {
        var validator = Registry(new EntitySchemaOptions(Mode: ValidationMode.Off)).Validator<Order>();

        Assert.Equal(ValidationMode.Off, validator.Mode);
        Assert.True(validator.TryValidate(new Order(), []));
    }

    [Theory]
    [InlineData(ValidationMode.DataAnnotations)]
    [InlineData(ValidationMode.Custom)]
    public void Validation_modes_that_need_runtime_attribute_instances_are_refused(ValidationMode mode)
    {
        var registry = Registry(new EntitySchemaOptions(Mode: mode));

        var error = Assert.Throws<NotSupportedException>(() => registry.Validator<Order>());

        Assert.Contains($"ValidationMode.{mode}", error.Message);
        Assert.Contains("ContractOnly", error.Message);
    }

    // ── ④ DI 入口 ─────────────────────────────────────────────────────

    static IServiceCollection Register(Action<QuickSqlOrmBuilder>? configure = null)
        => new ServiceCollection().AddQuickSqlOrm(
            DbKind.SqlServer, SqlServer.OfflineConnectionString, SqlServer.NoDriverFactory.Instance, configure);

    static QuickSqlOrm Resolve(IServiceCollection services)
    {
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        return scope.ServiceProvider.GetRequiredService<QuickSqlOrm>();
    }

    [Fact]
    public void The_di_entry_wires_the_generated_registry()
    {
        var orm = Resolve(Register());

        Assert.IsType<GeneratedEntitySchemaRegistry>(orm.Schemas);

        // 命中实体：读链与按实体写链都出得来语句（离线，只到文本）。
        Checks.Has("FROM [QuickSqlOrder] AS [t0]", orm.Select<Order>().ToSql());
        Checks.Has("UPDATE [t0] SET [CustomerName]", orm.Update(new Order { Id = 1, CustomerName = "bob" }).ToSql());
    }

    [Fact]
    public void The_di_entry_refuses_an_ungenerated_entity_at_first_contract_ask()
    {
        var orm = Resolve(Register());

        Assert.Throws<NotSupportedException>(() => orm.Select<NotGenerated>());
    }

    [Fact]
    public void The_di_entry_keeps_the_shared_registration_gates_and_assembly()
    {
        // 空串在注册期就红（共用登记段的闸门）。
        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddQuickSqlOrm(DbKind.SqlServer, "", SqlServer.NoDriverFactory.Instance));

        // AfterBuild 装配照跑（共用登记段的那一颗快照清单）。
        var seen = new List<QuickSqlOrm>();
        var orm = Resolve(Register(b => b.AfterBuild.Add((_, target) => seen.Add(target))));

        Assert.Single(seen);
        Assert.Same(orm, seen[0]);
    }
}

/// <summary>收尾期才拒的坏形状：主键声明成自增，又配了默认值。生成器逐格看都合法，所以它编得过、解析才红。</summary>
[Table("QuickSqlBrokenRow")]
public class BrokenRow
{
    [QuickColumn(IsPrimary = TriState.Yes, IsIdentity = TriState.Yes)]
    [DefaultValue(1)]
    public int Id { get; set; }
}
