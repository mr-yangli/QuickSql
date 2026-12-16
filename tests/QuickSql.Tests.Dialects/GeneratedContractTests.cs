using System.Data;
using QuickSql.Materialization;
using QuickSql.Metadata;
using QuickSql.Providers;
using QuickSql.Schema;
using QuickSql.TestInfra;
using Xunit;

namespace QuickSql.Tests.Dialects;

/// <summary>生成契约的黄金样本比对。反射解析那一侧退场之后，"逐字段相同"这件事失去了对拍的那一头，
/// 于是它换了一种形态留在这里：31 颗共用实体各自的那份契约摊成一行一格，与
/// <c>golden/metadata/*.shape</c> 逐字符相等。那批文件是在删反射侧之前从它身上录下来的，
/// 所以这一册量的是"<b>只剩源生成这一条路之后，契约与当初两侧共同承认的那一份一字未动</b>"。
///
/// <para><b>为什么还要一张盘上的基线</b>：两条实现互比只能拦分叉，拦不住两条一起变；而现在只有一条，
/// 任何一次改动都天然"自己等于自己"。基线让契约成了一份要显式承认的变更——列序、长度量纲、可空、
/// origin 那一串人话、分表与集群那几颗参数，改了哪一格，diff 里就读得到哪一格。</para>
///
/// <para>另有一组绝对值断言（<see cref="Contract_carries_the_layer_it_claims"/>）：黄金样本本身也可能被
/// 一次 <c>QUICKSQL_GOLDEN=update</c> 整片重写，那几条不读盘，专门拦"基线被顺手改成了错的那一份"。</para>
///
/// <para><b>全程不连库</b>：<see cref="SqlServer.NoDriverFactory"/> 一被碰到就抛。</para></summary>
public sealed class GeneratedContractTests
{
    static readonly IDbProvider Provider = SqlServer.Provider(SqlServer.NoDriverFactory.Instance);

    static IEntitySchemaRegistry Registry() => new GeneratedEntitySchemaRegistry(Provider);

    // ── 黄金样本：31 颗共用实体 ─────────────────────────────────────────

    [Theory]
    [InlineData(typeof(Order))]
    [InlineData(typeof(OrderItem))]
    [InlineData(typeof(Customer))]
    [InlineData(typeof(SessionToken))]
    [InlineData(typeof(InventoryItem))]
    [InlineData(typeof(DefaultsRow))]
    [InlineData(typeof(LegacyShipment))]
    // 可空上下文之外那一格（<c>NullabilityDeclared</c>）：生成器问的是 Roslyn 的 <c>NullableAnnotation.None</c>。
    // 它在契约上落成什么值决定了同一份代码挡不挡写入，而那种变化不改变任何一条 SQL 的文本。
    [InlineData(typeof(ObliviousRow))]
    [InlineData(typeof(SpokenRow))]
    // 只读计算属性那一档（<c>Expression must be writeable</c> 那颗真 500 的来路）：摘掉，且摘在链上的位置也算形状。
    [InlineData(typeof(ComputedMemberRow))]
    [InlineData(typeof(AuditRow))]
    [InlineData(typeof(Project))]
    [InlineData(typeof(Milestone))]
    [InlineData(typeof(SelfRef))]
    [InlineData(typeof(TwoKeys))]
    // 分表这两张（§16.4）：档、成员、桶数、换算后的列名只要差一格，落进库里的就是两张不同的表。
    [InlineData(typeof(ShardLog))]
    [InlineData(typeof(TenantRow))]
    // 超级表那张（v0.39 第六笔）：Subtable 模板与 TAG 成员清单漏一颗，TAGS 子句与子表名从第一天起就不同。
    [InlineData(typeof(StableMeter))]
    // 集群归属这两张（§16.4①）：那一格变了不让任何一条 SQL 变红 —— 它让一句读发到另一座库里去。
    // ArchiveNote 是第三、第四颗参数同时非空的那一张。
    [InlineData(typeof(ReportRow))]
    [InlineData(typeof(ArchiveNote))]
    // 级联那几对（§8.2 的集合边）：[NoCascade] 与 [ForeignKey] 点名的成员名，以及第三层链（架 → 位 → 钩）。
    [InlineData(typeof(Board))]
    [InlineData(typeof(Card))]
    [InlineData(typeof(Rack))]
    [InlineData(typeof(ShelfSlot))]
    [InlineData(typeof(SlotHook))]
    [InlineData(typeof(Folder))]
    [InlineData(typeof(Paper))]
    [InlineData(typeof(Ledger))]
    [InlineData(typeof(LedgerNote))]
    [InlineData(typeof(Crate))]
    [InlineData(typeof(Parcel))]
    public void The_contract_matches_the_frozen_shape(Type clrType)
    {
        var produced = "\n" + string.Join('\n', Shape(Registry().Contract(clrType))) + "\n";
        var path = Golden.PathFor("metadata", clrType.Name + ".shape");

        if (Environment.GetEnvironmentVariable(Golden.UpdateSwitch) == "update")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            // 盘上那份 .shape 是从第一行 table= 开头的（对比两侧都 .Trim()，前导空行不进判定）。
            // 写回去时必须剔掉它，否则 update 一跑就给每份基线添一个前导空行——31 颗凭空多出的 diff，
            // 看起来像契约变了，实际是量具自己不安分。
            File.WriteAllText(path, produced.TrimStart('\n'));

            // 同 Golden.Verify：写盘这一跑没比过一个字节，记跳过不记通过。三十一颗元数据基线
            // 从前在 update 档是一串安静的绿。
            Assert.Skip($"{Golden.UpdateSwitch}=update：本次重写基线 metadata/{clrType.Name}.shape，不做比对。");
        }

        Assert.True(File.Exists(path),
            $"缺少元数据黄金样本 metadata/{clrType.Name}.shape。先用 {Golden.UpdateSwitch}=update 生成，" +
            "人工逐行确认那确实是想要的契约，再提交基线。");

        Assert.Equal(File.ReadAllText(path).Replace("\r\n", "\n").Trim(), produced.Trim());
    }

    // ── 绝对值：不读盘的那一半 ─────────────────────────────────────────

    [Theory]
    [InlineData(typeof(Order), "table = -.QuickSqlOrder", "primary = Id", "index IX_QuickSqlOrder_CreatedAt NonClustered (CreatedAt) → (CreatedAt)",
        "nav Customer → QuickSql.TestInfra.Customer fk=(CustomerId) cols=(CustomerId)",
        "coll Items → QuickSql.TestInfra.OrderItem fk=() cascade=True")]
    [InlineData(typeof(LegacyShipment), "table = -.QuickSqlLegacyShipment", "primary = ShipmentId", "[1] CarrierCode clr=String col=carrier_code len=Char:32/64B")]
    [InlineData(typeof(Project), "nav = (0)")]
    [InlineData(typeof(Milestone), "nav Project → QuickSql.TestInfra.Project fk=(ProjectId) cols=(ProjectId) origin=Convention: 约定：Project ⇒ ProjectId")]
    [InlineData(typeof(SelfRef), "nav Manager → QuickSql.TestInfra.SelfRef fk=(ManagerId) cols=(ManagerId)")]
    [InlineData(typeof(TwoKeys), "nav = (0)")]
    [InlineData(typeof(ReportRow), "source = report")]
    // 超级表那一格：把它记成"普通表"会让 CREATE STABLE 发成 CREATE TABLE。
    [InlineData(typeof(StableMeter), "table = -.QuickSqlStableMeter",
        "stable = template=QuickSqlStableMeter_{device} tags=(Device→Device,GroupId→GroupId)")]
    // 开关那一格：把 [NoCascade] 读成"照旧级联"，看板会带出一串卡片。
    [InlineData(typeof(Board), "coll Cards → QuickSql.TestInfra.Card fk=() cascade=False")]
    [InlineData(typeof(Crate), "coll Parcels → QuickSql.TestInfra.Parcel fk=() cascade=False")]
    [InlineData(typeof(Rack), "coll Slots → QuickSql.TestInfra.ShelfSlot fk=(RackKey) cascade=True")]
    [InlineData(typeof(ShelfSlot), "coll Hooks → QuickSql.TestInfra.SlotHook fk=(SlotId) cascade=True")]
    public void Contract_carries_the_layer_it_claims(Type clrType, params string[] expected)
    {
        var shape = Shape(Registry().Contract(clrType));

        foreach (var line in expected)
            Assert.Contains(shape, l => l == line || l.StartsWith(line, StringComparison.Ordinal));

        // 自增不是哪一层声明的，是「整型主键 ⇒ 自增」这条约定在收尾时补的。
        // Project 的主键是 Guid、StableMeter 的主键是 DateTime，那一格必须是 False ——
        // 无条件断 True 等于把这条约定念成"每个主键都自增"。
        Assert.Contains(shape, l => l.Contains("identity=" + (clrType == typeof(Project) || clrType == typeof(StableMeter) ? "False" : "True"), StringComparison.Ordinal));
    }

    /// <summary>按列序读值那一颗非泛型口（树形闭包的键账与急切加载的回填都走它）：交回生成期写死的强转，
    /// 热路径上不按名字反射读成员。</summary>
    [Fact]
    public void The_boxed_value_getter_reads_the_cells_by_ordinal()
    {
        var order = new Order { Id = 7, CustomerName = "甲", Amount = 12.5m };
        var contract = Registry().Contract<Order>();

        var key = Array.IndexOf(contract.Columns, contract.PrimaryKey[0]);
        var name = Array.IndexOf(contract.Columns, contract.Columns.Single(c => c.MemberName == nameof(Order.CustomerName)));

        Assert.Equal(7, Registry().Accessors(typeof(Order)).GetValue(order, key));
        Assert.Equal("甲", Registry().Accessors(typeof(Order)).GetValue(order, name));
    }

    [Fact]
    public void The_generated_entity_is_materialized_by_generated_code_not_by_reflection()
    {
        // 这一句是「生成的那一份真的在跑」的证据：没有它，上面的比对新基线可能只是另一条路录下来的。
        Assert.Equal("QuickSqlGeneratedOrderSchema", Registry().Schema<Order>().GetType().Name);
        Assert.Equal("QuickSqlGeneratedOrderValidator", Registry().Validator<Order>().GetType().Name);

        // 让路判据看的是"有没有可映射的公共属性"，不是"有没有边"，所以零条边的 Project
        // 与一条边的 Milestone 都该是生成的 schema。
        Assert.Equal("QuickSqlGeneratedProjectSchema", Registry().Schema<Project>().GetType().Name);
        Assert.Equal("QuickSqlGeneratedMilestoneSchema", Registry().Schema<Milestone>().GetType().Name);

        // 分表与集群那几张同理：`[SplitTable]` 的枚举实参在生成侧是从 TypedConstant 抄成表达式文本的，
        // `[DataSource]` 是抄进第四颗参数字面量的 —— 那两条翻译路只有真的走一遍，上面的基线才有内容。
        Assert.Equal("QuickSqlGeneratedShardLogSchema", Registry().Schema<ShardLog>().GetType().Name);
        Assert.Equal("QuickSqlGeneratedTenantRowSchema", Registry().Schema<TenantRow>().GetType().Name);
        Assert.Equal("QuickSqlGeneratedReportRowSchema", Registry().Schema<ReportRow>().GetType().Name);
        Assert.Equal("QuickSqlGeneratedArchiveNoteSchema", Registry().Schema<ArchiveNote>().GetType().Name);
    }

    [Fact]
    public void An_ungenerated_entity_is_refused_instead_of_falling_back()
    {
        // BareReport 没标 [Table]，生成器看不见它。没有反射兜底之后，它不是"约定解析的那一张表"，
        // 而是一句指得出路的拒绝。
        var error = Assert.Throws<NotSupportedException>(() => Registry().Contract<BareReport>());

        Assert.Contains(nameof(BareReport), error.Message);
    }

    // ── 读：生成的读取器 ───────────────────────────────────────────────

    [Fact]
    public void The_generated_reader_reads_an_order_row()
    {
        var generated = Assert.IsType<Order>(Read(typeof(Order), OrderRow()));

        Assert.Equal(OrderState.Shipped, generated.State);
        Assert.Equal(1234.5600m, generated.Amount);
        Assert.Equal(1, generated.Id);
        Assert.Equal("张三", generated.CustomerName);
        Assert.Equal(42, generated.CustomerId);
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5), generated.CreatedAt);
        Assert.Null(generated.PaidAt);
        Assert.Equal("加急，别丢字", generated.Note);
    }

    [Fact]
    public void The_generated_reader_reads_a_dataannotations_row()
    {
        var generated = Assert.IsType<LegacyShipment>(Read(typeof(LegacyShipment), ShipmentRow()));

        Assert.Equal(7, generated.ShipmentId);
        Assert.Equal("SFxxx", generated.CarrierCode);
        Assert.Equal(12.3400m, generated.Weight);
        Assert.Equal(new DateTime(2026, 3, 5, 10, 0, 0), generated.DispatchedAt);

        // [NotMapped] 不在契约里，所以它连读取序号都没有：这一列必须保持默认值。
        Assert.Null(generated.TrackingUrl);
    }

    /// <summary>读取委托读一份 <see cref="DataTableReader"/>。序号取 <c>0..n-1</c> 的前提是
    /// 「契约列序 == 选列序」，那句前提就在下面的断言里。</summary>
    static object Read(Type clrType, DataTable table)
    {
        var registry = Registry();
        var contract = registry.Contract(clrType);
        var ordinals = new int[contract.Columns.Length];

        for (var i = 0; i < ordinals.Length; i++)
            ordinals[i] = i;

        Assert.Equal(contract.Columns.Select(c => c.ColumnName), table.Columns.Cast<DataColumn>().Select(c => c.ColumnName).Take(ordinals.Length));

        using var reader = table.CreateDataReader();

        Assert.True(reader.Read());

        var plan = ReadOps.Build(reader, contract, 0);

        return registry.ReadDelegate(clrType)(reader, plan);
    }

    static DataTable OrderRow()
    {
        var table = new DataTable();

        table.Columns.Add("Id", typeof(int));
        table.Columns.Add("CustomerName", typeof(string));
        table.Columns.Add("CustomerId", typeof(int));
        table.Columns.Add("Amount", typeof(decimal));
        table.Columns.Add("State", typeof(int));
        table.Columns.Add("CreatedAt", typeof(DateTime));
        table.Columns.Add("PaidAt", typeof(DateTime));
        table.Columns.Add("Note", typeof(string));

        table.Rows.Add(1, "张三", 42, 1234.5600m, (int) OrderState.Shipped, new DateTime(2026, 1, 2, 3, 4, 5), DBNull.Value, "加急，别丢字");

        return table;
    }

    static DataTable ShipmentRow()
    {
        var table = new DataTable();

        table.Columns.Add("ShipmentId", typeof(int));
        table.Columns.Add("carrier_code", typeof(string));
        table.Columns.Add("Weight", typeof(decimal));
        table.Columns.Add("DispatchedAt", typeof(DateTime));
        table.Columns.Add("TrackingUrl", typeof(string));

        table.Rows.Add(7, "SFxxx", 12.3400m, new DateTime(2026, 3, 5, 10, 0, 0), "不该被读");

        return table;
    }

    // ── 校验：生成的校验器 ─────────────────────────────────────────────

    [Fact]
    public void The_generated_validator_reports_the_length_failure()
    {
        var oversize = new Order { CustomerName = new string('n', 65), Note = "ok" };
        var inside = new Order { CustomerName = "刚好", Note = null };

        Assert.Equal("length", Rules(oversize));
        Assert.Empty(Failures(inside));
    }

    [Fact]
    public void The_required_and_length_rulers_apply_on_dataannotations_columns()
    {
        var missing = new LegacyShipment { Weight = 1m };
        var oversize = new LegacyShipment { CarrierCode = new string('c', 33), Weight = 1m };

        Assert.Equal("required", Rules(missing));
        Assert.Equal("length", Rules(oversize));
    }

    static string Rules<T>(T entity) where T : class
        => string.Join(",", Failures(entity).Select(f => f.Rule));

    static List<ValidationFailure> Failures<T>(T entity) where T : class
    {
        var failures = new List<ValidationFailure>();

        Registry().Validator<T>().TryValidate(entity, failures);

        return failures;
    }

    // ── SQL：同一颗注册表出得来语句 ────────────────────────────────────

    [Fact]
    public void Sql_comes_out_of_the_generated_contract()
    {
        var orm = new QuickSqlOrm(new QuickSqlOrmOptions { Provider = Provider, ConnectionString = SqlServer.OfflineConnectionString });

        Checks.Has("FROM [QuickSqlOrder] AS [t0]",
            orm.Select<Order>().Where(o => o.State == OrderState.Paid && o.Amount > 100m).OrderByDescending(o => o.CreatedAt).ToSql());
        Checks.Has("[carrier_code]",
            orm.Select<LegacyShipment>().Where(s => s.CarrierCode != null).ToSql());
    }

    /// <summary>把契约摊成一行一个字段：集合相等的失败消息只会说「两个集合不同」，
    /// 而这里要的是<b>哪一格</b>变了。origin 随行——它是"这一格是谁说的"那份人话，也是基线的一部分。
    /// <c>conc=</c> 那一格（v0.18）不加进来的话，并发标记落在哪一侧、落不落，这里全绿；
    /// <c>nav</c> 那一格（v0.20）同一取向：引用导航少一根，<c>SaveChanges</c> 就排不出这一根依赖。</summary>
    static string[] Shape(EntityContract contract)
    {
        var lines = new List<string>
        {
            // 表备注搭在同一行：它是"改了备注而库里永远不改"的唯一读数（§9.5 的备注同步以这一格为来路）。
            $"table = {contract.Table.Schema ?? "-"}.{contract.Table.Name} comment={contract.Table.Comment ?? "-"}",

            // 分表那一格（§16.4）：表名之外还要有"这一张是模板、按哪一档、从哪一列换算"。
            // 只比表名的话，桶数从 4 变成 0 也照样绿，而算出的物理片名从第一天起就不同。
            $"split = {(contract.Table.Split is { } split ? $"{split.Kind} member={split.MemberName} column={split.ColumnName} buckets={split.Buckets} time={split.IsTime}" : "-")}",

            // 集群归属那一格（§16.4①）：report 读成 archive 时表照样建得出、SQL 照样出，只是发往另一座库。
            $"source = {contract.Table.Source?.Name ?? "-"}",

            // 超级表那一格（v0.39 第六笔）：模板与 TAG 清单（成员名→列名、声明序）。
            $"stable = {(contract.Stable is { } stable ? $"template={stable.SubtableTemplate ?? "-"} tags=({string.Join(",", stable.Tags.Select(t => t.MemberName + "→" + t.ColumnName))})" : "-")}",

            $"primary = {string.Join(",", contract.PrimaryKey.Select(c => c.MemberName))}",
            $"nav = ({contract.Relationships.Count})",

            // 集合边那一格（级联的来路）：有几根。不比委托的身份——生成的 lambda 每次建契约都是新对象，
            // 而它不在的话 EntityContractFactory 在建契约时就抛了，这一格根本到不了这里。
            $"coll = ({contract.Collections.Count})",
        };

        for (var i = 0; i < contract.Columns.Length; i++)
        {
            var c = contract.Columns[i];

            lines.Add($"[{i}] {c.MemberName} clr={c.ClrType.Name} col={c.ColumnName} len={c.LengthSemantics}:{c.MaxChars?.ToString() ?? "-"}/{c.MaxBytes?.ToString() ?? "-"}B unicode={c.Unicode} null={c.IsNullable} spoken={c.NullabilityDeclared} key={c.IsPrimary} identity={c.IsIdentity} conc={c.IsConcurrencyToken} prec={c.Precision?.ToString() ?? "-"}/{c.Scale?.ToString() ?? "-"} store={c.StoreTypeName ?? "-"} comment={c.Comment ?? "-"} origin={c.Origin}");
        }

        foreach (var index in contract.Indexes)
            lines.Add($"index {index.Name} {index.Kind} ({string.Join(",", index.MemberNames)}) → ({string.Join(",", index.ColumnNames)}) desc={index.Descending}");

        foreach (var nav in contract.Relationships)
            lines.Add($"nav {nav.MemberName} → {nav.TargetType.FullName} fk=({string.Join(",", nav.MemberNames)}) cols=({string.Join(",", nav.ColumnNames)}) origin={nav.Origin}");

        // 集合边：外键成员名属于子端那张表，这里只列声明的原样（没声明就是空），换算在级联那一处运行期做。
        foreach (var edge in contract.Collections)
            lines.Add($"coll {edge.MemberName} → {edge.ChildType.FullName} fk=({string.Join(",", edge.DeclaredForeignKeyMembers)}) cascade={edge.Cascade} origin={edge.Origin}");

        return [.. lines];
    }
}
