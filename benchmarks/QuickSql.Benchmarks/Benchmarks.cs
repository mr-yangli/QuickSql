using System.Data;
using System.Data.Common;
using System.Reflection;
using System.Text;
using BenchmarkDotNet.Attributes;
using Dapper;
using QuickSql.Benchmarks.Offline;
using QuickSql.Execution;
using QuickSql.Materialization;
using QuickSql.Metadata;
using QuickSql.Query;
using QuickSql.Query.Model;
using QuickSql.Schema;
using QuickSql.Sql;
using QuickSql.Sql.Ast;
using QuickSql.Write;

namespace QuickSql.Benchmarks;

/// <summary>§12.8 指定的七个基准名<b>全部能跑</b>：最后一格 <c>ChangeTrackerDetect10k</c> 由 v0.17 补上
/// （见 <see cref="ChangeTrackerBench"/>），倒数第二格 <c>BulkInsert10k</c> 是 v0.12 随写路径落地的
/// （见 <see cref="BulkInsertBench"/>，那里写着它的行数为什么取 1000）。
/// 不在这里放空转的基准方法：它会在报告里占一行，而那一行的含义是"已经量过了"。
/// <para>这里与 <see cref="Gates"/> 的分工：门禁给红绿（几秒、退出码），本文件给人看的对比数字
/// （BDN 的显著性与交叉验证是判据用不起的，也是 PR 附件该带的）。两边跑的是同一批调用形状。</para>
/// <para><b>派生类不能 <c>sealed</c></b>：BDN 靠生成子类来跑基准，验证阶段会把 sealed 的类整批判成无效
/// 并且只打一行提示，看起来像"跑完了但没数字"。</para></summary>
[MemoryDiagnoser]
public abstract class BenchBase
{
    protected const int Rows = 1_001;

    protected IEntitySchemaRegistry Generated { get; private set; } = null!;

    protected IEntitySchemaRegistry Reflected { get; private set; } = null!;

    protected QuickSqlOrm Orders { get; private set; } = null!;

    protected QuickSqlOrm Wide { get; private set; } = null!;

    protected DataTable WideTable { get; private set; } = null!;

    protected DataTable OrderTable { get; private set; } = null!;

    /// <summary>BDN 一个类只允许一个 <c>[GlobalSetup]</c>，所以派生类扩展这里是 override 而不是再加一个。
    /// <para><b>假结果集一律在这里建好</b>：resolver 是每次执行命令时调一次，写成 <c>_ => Harness.Table(...)</c>
    /// 就把"造 1001 行 DataTable"计进了被测量 —— 那会让 <c>SelectSimple</c> 报出一个仍然"看着正常"的数字。</para></summary>
    [GlobalSetup]
    public virtual void Setup()
    {
        var provider = Harness.Provider(_ => null);

        Generated = Harness.Generated(provider);
        Reflected = Harness.Reflected(provider);

        WideTable = Harness.Table(Generated, typeof(WideRow), Rows);
        OrderTable = Harness.Table(Generated, typeof(BenchOrder), Rows);

        Wide = Harness.Orm(_ => WideTable, Generated);
        Orders = Harness.Orm(_ => OrderTable, Generated);
    }
}

/// <summary>基准名 <c>MetadataLookup</c>（§12.8 第 5、7 行）。G1 与 G2 各测一次同样的三件事：
/// 取契约、取 schema、取读取委托 —— 也就是"缓存命中之后每次查询要付的元数据税"。</summary>
[MemoryDiagnoser]
public class MetadataLookupBench : BenchBase
{
    [Benchmark(Baseline = true)]
    public EntityContract G1_Contract() => Generated.Contract<BenchOrder>();

    [Benchmark]
    public IEntityTypeSchema<BenchOrder> G1_Schema() => Generated.Schema<BenchOrder>();

    [Benchmark]
    public Func<System.Data.Common.DbDataReader, ReadPlan, object> G1_ReadDelegate() => Generated.ReadDelegate(typeof(BenchOrder));

    [Benchmark]
    public EntityContract G2_Contract() => Reflected.Contract<BenchOrder>();

    [Benchmark]
    public IEntityTypeSchema<BenchOrder> G2_Schema() => Reflected.Schema<BenchOrder>();

    [Benchmark]
    public Func<System.Data.Common.DbDataReader, ReadPlan, object> G2_ReadDelegate() => Reflected.ReadDelegate(typeof(BenchOrder));
}

/// <summary>基准名 <c>CatalogChain</c>（§12.8 第 5 行的跨程序集那一格）：同一批生成实体分别登进 1 / 2 / 4 段
/// <see cref="GeneratedEntityCatalog"/>，量"一颗类型要吃几段链"。目录的读侧是逐段引用相等比较（0 字典、0 反射），
/// 段数是这条链唯一多出来的成本。分段用本汇编那份 <c>Facts</c> 按序切块、各给一个来源名（<c>modNN</c> 定宽，
/// 来源名序即段序），于是实体总数与被问的类型都不变，差的只有段数本身。
/// <para><b>两臂隔离</b>（首版把归因写成推断，被自己的审查挑出来，这里改成可量的对照）：
/// ① <c>Facts_array_direct</c> 不走委托也不走段，直接在同一批条目数组上比引用相等；
/// ② <c>Registry_via_tryget_concrete</c> 与 <c>Registry_via_tryget</c> 是<b>同一颗注册表实例</b>，
/// 只差调用点写的是具体类型还是 <see cref="IEntitySchemaRegistry"/>。</para>
/// <para><b>MediumRun 读数</b>（IterationCount=15 / LaunchCount=2 / WarmupCount=10，.NET 11.0.0 X64 RyuJIT，
/// 本机，日志 <c>obj/logs/catalog-chain-medium.log</c>；八臂全 0 分配）：裸 TryGet 1.007±0.009 ∶
/// 条目数组直走 2.482±0.145 ∶ 目录一段 4.960±0.026 ∶ 两段 5.698±0.042 ∶ 四段 6.012±0.056 ns。
/// 于是三笔账分得开：数组走法比生成链贵约 1.5 ns，"经字段取委托 + 走段循环"再贵约 2.5 ns，
/// 而段数从一到四只再加约 1.05 ns。注册口那两臂（同为接口口）15.763±0.505 对 16.197±0.411 ns、
/// 中位数 16.305 对 16.033——均值与中位数方向相反，<b>量不出回归</b>；同实例的具体类型口是
/// 10.415±1.163（中位数 8.948，两次 launch 有漂移），比接口口低约 5.8 ns 且 CI 不重叠，
/// 所以首版"目录反而快一半"那笔假读数红在分派形状上，不是进料口。
/// <b>Short 档判不出这些</b>：同一批臂在 Short 下给出两段 6.67±16.7 比四段 6.16±5.38 还慢的交错读数，
/// 归因要 Medium 才作数。</para></summary>
[MemoryDiagnoser]
public class CatalogChainBench : BenchBase
{
    readonly GeneratedEntityCatalog[] _catalogs = new GeneratedEntityCatalog[3];

    GeneratedEntityMetadata[] _facts = null!;

    IEntitySchemaRegistry _viaCatalog = null!;

    GeneratedEntitySchemaRegistry _viaTryGetConcrete = null!;

    public override void Setup()
    {
        base.Setup();

        var batch = QuickSql.Generated.QuickSqlGeneratedMetadata.Facts;
        _facts = [.. batch];

        for (var slots = 1; slots <= 4; slots *= 2)
        {
            var catalog = new GeneratedEntityCatalog();
            var size = (_facts.Length + slots - 1) / slots;

            for (var start = 0; start < _facts.Length; start += size)
            {
                var slice = new GeneratedEntityMetadata[Math.Min(size, _facts.Length - start)];
                Array.Copy(_facts, start, slice, 0, slice.Length);
                catalog.Register($"mod{start / size:D2}", slice);
            }

            _catalogs[slots / 2] = catalog;
        }

        _viaCatalog = new GeneratedEntitySchemaRegistry(Harness.Provider(_ => null), _catalogs[0]);
        _viaTryGetConcrete = (GeneratedEntitySchemaRegistry) Generated;
    }

    [Benchmark(Baseline = true)]
    public bool Generated_TryGet_chain() => QuickSql.Generated.QuickSqlGeneratedMetadata.TryGet(typeof(BenchOrder), out _);

    [Benchmark]
    public GeneratedEntityMetadata? Facts_array_direct()
    {
        foreach (var fact in _facts)
            if (fact.ClrType == typeof(BenchOrder))
                return fact;

        throw new InvalidOperationException("条目数组里没有 BenchOrder");
    }

    [Benchmark]
    public GeneratedEntityMetadata? Catalog_one_segment() => Ask(_catalogs[0]);

    [Benchmark]
    public GeneratedEntityMetadata? Catalog_two_segments() => Ask(_catalogs[1]);

    [Benchmark]
    public GeneratedEntityMetadata? Catalog_four_segments() => Ask(_catalogs[2]);

    [Benchmark]
    public EntityContract Registry_via_catalog() => _viaCatalog.Contract<BenchOrder>();

    [Benchmark]
    public EntityContract Registry_via_tryget() => Generated.Contract<BenchOrder>();

    [Benchmark]
    public EntityContract Registry_via_tryget_concrete() => _viaTryGetConcrete.Contract<BenchOrder>();

    static GeneratedEntityMetadata? Ask(GeneratedEntityCatalog catalog)
    {
        if (!catalog.Lookup(typeof(BenchOrder), out var metadata))
            throw new InvalidOperationException("目录链没答出 BenchOrder（分段把它切没了？）");

        return metadata;
    }
}

/// <summary>基准名 <c>SqlBuild100</c>（§12.8 第 4 行）。链在 setup 里就搭好，
/// 量的只是"从模型到 SQL 文本"这一步 —— 把建链也计进来就会变成量闭包分配。</summary>
[MemoryDiagnoser]
public class SqlBuildBench : BenchBase
{
    Func<string> _hundred = null!;

    Func<string> _one = null!;

    public override void Setup()
    {
        base.Setup();

        static Func<string> Chain(int predicates)
        {
            var orm = Harness.Orm(_ => null);

            return () =>
            {
                var query = orm.Select<BenchOrder>();

                for (var i = 0; i < predicates; i++)
                    query = query.Where(o => o.Id > i);

                return query.ToSql();
            };
        }

        _hundred = Chain(100);
        _one = Chain(1);
    }

    [Benchmark(Description = "SqlBuild100（100 步 Where → ToSql）")]
    public string Hundred() => _hundred();

    [Benchmark(Description = "SqlBuild1（同一条链的截距）")]
    public string One() => _one();
}

/// <summary>持静态查询重复执行变体口（2026-11-30 P1 发射缓存变体记忆的见证）。链在 setup 里搭好持住，
/// 量的是「同一条链循环跑 First/Count/Any」每次执行的开销。变体模型记忆落地后，同一种变体重复执行
/// 命中发射缓存，Compile+SqlWriter+Emit 整段跳过——<see cref="CountHeld"/>/<see cref="AnyHeld"/> 的分配列
/// 只剩异步机器与读一个 int（≈1.7 KB），对照臂 <see cref="FirstFreshChain"/> 每次重建链永远 miss 付全价
/// （≈244 KB），两臂差就是「每次执行重付 Compile+Emit」那笔税。
/// <para><b>FirstHeld 那一行不是 P1-1 的反证，也不是「读委托每执行重建」</b>（2026-11-30 核实更正）：
/// 实体 First 走 CappedAsync(1) → Rows → QueryAsync，把驱动交回的<b>每一行</b>都物化进 List；离线假驱动
/// 不认 SQL 的 LIMIT，于是 1001 行整批物化（≈224 KB），这是假结果集的产物，不是读委托的钱——
/// registry.ReadDelegate 是 GetOrAdd 缓存的，EntityRows 每执行只重建一颗小闭包（≈百字节）。
/// 真驱动上 LIMIT 1 只交回一行，这一格会缩到与 Count/Any 同量级。要看 P1-1 的净收益读 Count/Any 两臂
/// （标量档走 AdoExecutor.FirstAsync 单行口，不缓冲 List）。假结果集对 COUNT/Any 交回的是 Id 列而非
/// 真计数，但这一格量的是构建与执行的开销、不是结果的正确性（正确性由集成册判）。</para></summary>
[MemoryDiagnoser]
public class HeldQueryBench : BenchBase
{
    IQuery<BenchOrder> _held = null!;

    public override void Setup()
    {
        base.Setup();

        _held = Orders.Select<BenchOrder>().Where(o => o.Id > 0);
    }

    [Benchmark(Baseline = true, Description = "FirstHeld（持链重复 First，变体记忆命中）")]
    public Task<BenchOrder> FirstHeld() => _held.FirstAsync();

    [Benchmark(Description = "CountHeld（持链重复 Count，无键聚合记忆命中）")]
    public Task<int> CountHeld() => _held.CountAsync();

    [Benchmark(Description = "AnyHeld（持链重复 Any，探针记忆命中）")]
    public Task<bool> AnyHeld() => _held.AnyAsync();

    [Benchmark(Description = "FirstFreshChain（每次重建链，永远 miss 付全价）")]
    public Task<BenchOrder> FirstFreshChain() => Orders.Select<BenchOrder>().Where(o => o.Id > 0).FirstAsync();
}

/// <summary>读侧参数表零 record 的见证（2026-11-30 P1-2）。同一份手搭的 256 项 IN AST，分别经旧读侧的
/// legacy 构造口（每参数物化一颗 <see cref="AdoParameter"/> record）与新读侧的容量口（<see cref="ParameterTable"/>
/// struct entry，执行层直绑、不物化 record）发射，量的是「发射这一步」的分配差。两臂 AST 逐字相同、
/// 文本容量相同，唯一变量是参数表形状——分配列的差就是每参数那颗 record 的钱（256 颗）。
/// 不走执行（无驱动），正确性由集成册判；这里只量发射分配。AST 用公开元数据手搭，与 QueryEngine
/// 分裂读那一段同形（SourceTable + InExpression(ParameterValue…)），所以两臂都不碰 QueryEngine 内部。</summary>
[MemoryDiagnoser]
public class ReadParamBench : BenchBase
{
    SelectStatement _ast = null!;
    ISqlDialect _dialect = null!;
    int _textCapacity;
    int _paramCapacity;

    public override void Setup()
    {
        base.Setup();

        _dialect = Harness.Provider(_ => null).Dialect;

        var contract = Generated.Contract<BenchOrder>();
        var table = new TableRef(0, "t0", contract.Table, contract);
        var key = contract.PrimaryKey[0];

        var values = new SqlExpression[256];

        for (var i = 0; i < values.Length; i++)
            values[i] = new ParameterValue(i + 1, key);

        _ast = new SelectStatement
        {
            Columns = [new Projection(new ColumnExpression(table, key), null)],
            From = new SourceTable(table),
            Where = new InExpression(new ColumnExpression(table, key), values),
        };

        _textCapacity = QueryCompiler.EstimateSqlLength(_ast);
        _paramCapacity = QueryCompiler.EstimateParameterCount(_ast);
    }

    [Benchmark(Baseline = true, Description = "LegacyList（旧读侧：每参数一颗 record）")]
    public string LegacyList()
    {
        var writer = new SqlWriter(new StringBuilder(_textCapacity), _dialect.ParameterPrefix);
        _dialect.Emit(in _ast, writer);
        return writer.ToSqlString();
    }

    [Benchmark(Description = "ParameterTable（新读侧：struct entry，零 record）")]
    public string ParameterTable()
    {
        var writer = new SqlWriter(new StringBuilder(_textCapacity), _paramCapacity, _dialect.ParameterPrefix);
        _dialect.Emit(in _ast, writer);
        return writer.ToSqlString();
    }
}

/// <summary>DTO 投影零装箱的见证（2026-11-30 P1-3）。同一张 1001 行 (int,int,decimal) 假表、同一个
/// <see cref="Triple"/> 形状，两臂各把整批行物化成 Triple 再求和（求和是为了不另配一只 List 把分配盖过去）：
/// <see cref="Boxed"/> 走旧 DTO 的取数口（每槽 <c>ValueConverter.Read&lt;T&gt;</c> → GetValue 装箱），
/// <see cref="Ticket"/> 走新 DTO 的按票直读（<c>Materializer.Create</c>，int/decimal 落直读臂、零装箱）。
/// 两臂都物化 1001 颗 Triple（那笔共有），分配列的差就是每行三颗值类型盒（int×2 + decimal）的钱。
/// 编译体在 setup 里编一次持住，量的是稳态每行物化、不是编译；正确性由 MaterializerCacheTests 与集成册判。</summary>
[MemoryDiagnoser]
public class DtoMaterializeBench : BenchBase
{
    DataTable _table = null!;
    Func<DbDataReader, Triple> _ticket = null!;

    public override void Setup()
    {
        base.Setup();

        _table = new DataTable();
        _table.Columns.Add("Id", typeof(int));
        _table.Columns.Add("CustomerId", typeof(int));
        _table.Columns.Add("Amount", typeof(decimal));

        for (var row = 0; row < Rows; row++)
            _table.Rows.Add(row, row % 97, row % 13 * 1.5m);

        var projection = new ObjectProjection(typeof(Triple),
        [
            new ProjectionSlot("Id", new InlineLiteral("[Id]"), typeof(int)),
            new ProjectionSlot("CustomerId", new InlineLiteral("[CustomerId]"), typeof(int)),
            new ProjectionSlot("Amount", new InlineLiteral("[Amount]"), typeof(decimal)),
        ], ViaConstructor: true);

        _ticket = Materializer.Create<Triple>(new QueryModel { Tables = [], Plan = projection }, Generated);
    }

    [Benchmark(Baseline = true, Description = "Boxed（旧 DTO：每槽 GetValue 装箱）")]
    public decimal Boxed()
    {
        using var reader = _table.CreateDataReader();
        decimal sum = 0;

        while (reader.Read())
        {
            var t = new Triple(ValueConverter.Read<int>(reader, 0), ValueConverter.Read<int>(reader, 1), ValueConverter.Read<decimal>(reader, 2));
            sum += t.Id + t.Amount;
        }

        return sum;
    }

    [Benchmark(Description = "Ticket（新 DTO：按票直读，零装箱）")]
    public decimal Ticket()
    {
        using var reader = _table.CreateDataReader();
        decimal sum = 0;

        while (reader.Read())
        {
            var t = _ticket(reader);
            sum += t.Id + t.Amount;
        }

        return sum;
    }
}

/// <summary>原生 SQL 参数形状缓存的见证（2026-11-30 P1-4）。同一个匿名参数对象（同一运行期 Type）反复
/// 造 DialectSql：<see cref="LegacyScan"/> 每执行重付 GetProperties + 滤索引器那两步反射扫描，
/// <see cref="Cached"/> 走 RawSql.ToDialectSql 的按 Type 形状缓存。两臂都每执行造匿名对象、List、
/// AdoParameter record 与带前缀名（那些共有），分配列的差就是反射扫描那几颗数组（PropertyInfo[] /
/// ParameterInfo[]）的钱。值仍每执行 GetValue，缓存只缓元数据；正确性由 RawAdoTests 判。</summary>
[MemoryDiagnoser]
public class RawSqlBench : BenchBase
{
    [Benchmark(Baseline = true, Description = "LegacyScan（每执行 GetProperties + 滤索引器）")]
    public DialectSql LegacyScan()
    {
        var args = new { id = 1, name = "x", amount = 1.5m };
        var properties = args.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance);
        var parameters = new List<AdoParameter>(properties.Length);

        foreach (var property in properties)
        {
            if (property.GetIndexParameters().Length > 0)
                continue;

            parameters.Add(new AdoParameter("@" + property.Name, property.GetValue(args), DbType.Object, 0));
        }

        return new DialectSql("select 1", parameters);
    }

    [Benchmark(Description = "Cached（形状按 Type 缓存）")]
    public DialectSql Cached()
        => RawSql.ToDialectSql("select 1", new { id = 1, name = "x", amount = 1.5m }, '@');
}

/// <summary>基准名 <c>SelectSimple</c> / <c>SelectJoin3</c> / <c>MaterializeWide</c>（§12.8 第 1、2、3 行）。
/// Dapper 那一条与 <c>MaterializeWide</c> 同表同驱动同进程，所以报告里的 Ratio 列直接就是第 2 行要的那个百分比。</summary>
[MemoryDiagnoser]
public class MaterializeBench : BenchBase
{
    QuickSqlOrm _join = null!;

    QuickSqlOrm _dto = null!;

    public override void Setup()
    {
        base.Setup();

        var table = JoinTable();
        var triple = TripleTable();

        _join = Harness.Orm(_ => table, Generated);
        _dto = Harness.Orm(_ => triple, Generated);
    }

    [Benchmark(Description = "SelectSimple（BenchOrder 1001 行整行）")]
    public Task<List<BenchOrder>> SelectSimple() => Orders.Select<BenchOrder>().ToListAsync();

    [Benchmark(Description = "SelectJoin3（三表 + 三列投影 1001 行）")]
    public Task<List<Line>> SelectJoin3() => Join();

    [Benchmark(Baseline = true, Description = "MaterializeWide（30 列 1001 行，G1）")]
    public Task<List<WideRow>> MaterializeWide() => Wide.Select<WideRow>().ToListAsync();

    /// <summary><b>这一条是 <see cref="SelectJoin3"/> 的对照，为的是把"贵"归给谁问清楚</b>：它与
    /// <see cref="SelectSimple"/> 同表同链，只差"投影成 DTO"这一步；与 <see cref="SelectJoin3"/> 只差那两张联进来的表。
    /// 于是三行的数一读就能分开"每行成本"与"每次执行的开销"。DTO 的编译体本就进 DtoReaders 指纹缓存（编译一次），
    /// 历史上每行多出来的那笔是<b>每槽 GetValue 装箱</b>，不是"每次执行重编委托"——2026-11-30 P1-3 已给 DTO 槽位
    /// 接上零装箱票（见 <see cref="DtoMaterializeBench"/> 的 Boxed/Ticket 对照，1001 行 Triple 分配 117.7→39.8 KB）。
    /// 换掉原先那个"同一条 DTO 查询连跑十次"的探针是必要的：<b>它不判别任何东西</b> —— BDN 的预热已经把每次执行的
    /// 编译与每行的成本一起摊平了，跑十次当然还是十份，那个数无法把"编译没缓存"与"委托本身慢"分开。</summary>
    [Benchmark(Description = "SelectSimpleDto（同一条单表链，只多一步 DTO 投影）")]
    public Task<List<Triple>> SelectSimpleDto() =>
        _dto.Select<BenchOrder>().Select(o => new Triple(o.Id, o.CustomerId, o.Amount)).ToListAsync();

    Task<List<Line>> Join() => _join.Select<BenchOrder>()
        .InnerJoin<BenchCustomer>((o, c) => o.CustomerId == c.Id)
        .InnerJoin<BenchItem>((o, c, i) => i.OrderId == o.Id)
        .OrderBy((o, c, i) => o.Id)
        .ToListAsync((o, c, i) => new Line(o.Id, c.City, i.Quantity));

    [Benchmark(Description = "MaterializeWide 对照组：Dapper QueryAsync<WideRow>")]
    public async Task<List<WideRow>> MaterializeWideDapper()
        => (await new OfflineConnection(_ => WideTable).QueryAsync<WideRow>("select * from [BenchWideRow]")).ToList();

    /// <summary>假结果集与 SQL 是各写各的，所以"投影列数变了但样本没跟上"必须响（<see cref="Selected"/>），
    /// 不能安静地量出一个看起来正常的数字。
    /// <para>两处口径与 <see cref="SelectJoin3"/> 不完全重合，都是被签名逼的：① 拿<b>带投影</b>的那条 SQL 来数，
    /// 联表链不带投影的 <c>ToSql()</c> 发射的是整行（八列），列裁剪发生在 <c>Select(projector)</c> 之后 ——
    /// 这句是断言第一次跑就炸出来的，它当场拦下了我按整行写死的 3 列假设；② 这里<b>不带 <c>OrderBy</c></b>，
    /// 因为 <c>IOrderedJoinQuery&lt;T1,T2,T3&gt;</c> 只有 <c>ToListAsync(projector)</c> 而没有 <c>Select</c>
    /// （§16.14 那一族的第四个实例：<b>有序联表投影没有离线出口</b>，与 §13.9 的聚合剥序是同一个形状）。
    /// 于是这条断言量的是"投影段的列数"，而序段按 §16.15 的实测不进投影，两者互不影响。</para></summary>
    static DataTable JoinTable()
    {
        var orm = Harness.Orm(_ => null);

        var sql = orm.Select<BenchOrder>()
            .InnerJoin<BenchCustomer>((o, c) => o.CustomerId == c.Id)
            .InnerJoin<BenchItem>((o, c, i) => i.OrderId == o.Id)
            .Select((o, c, i) => new Line(o.Id, c.City, i.Quantity))
            .ToSql();

        Selected(sql, 3);

        var table = new DataTable();

        table.Columns.Add("Id", typeof(int));
        table.Columns.Add("City", typeof(string));
        table.Columns.Add("Quantity", typeof(int));

        for (var row = 0; row < Rows; row++)
            table.Rows.Add(row, "city" + (row & 63), row % 7);

        return table;
    }

    /// <summary><see cref="SelectSimpleDto"/> 的三列假结果集，按<b>投影之后</b>的列序建：
    /// DTO 的槽位读的是结果集序号 0..n-1（<c>Materializer.Assemble</c>），所以拿实体那张八列表喂它会串位 ——
    /// 第 1 个槽读走 `CustomerName`，于是"类型对不对"这种本该由投影层负责的事会伪装成一次转换异常。</summary>
    static DataTable TripleTable()
    {
        var orm = Harness.Orm(_ => null);

        var sql = orm.Select<BenchOrder>().Select(o => new Triple(o.Id, o.CustomerId, o.Amount)).ToSql();

        Selected(sql, 3);

        var table = new DataTable();

        table.Columns.Add("Id", typeof(int));
        table.Columns.Add("CustomerId", typeof(int));
        table.Columns.Add("Amount", typeof(decimal));

        for (var row = 0; row < Rows; row++)
            table.Rows.Add(row, row % 97, row % 13 * 1.5m);

        return table;
    }

    /// <summary>数 SELECT 段到底发了几列。<b>列名不校验</b>：QuickSql 侧按序号取，名字进不了这条路径。</summary>
    static void Selected(string sql, int expected)
    {
        var at = sql.IndexOf(" FROM ", StringComparison.Ordinal);

        if (at < 0)
            throw new InvalidOperationException($"这条 SQL 里没有 ` FROM `，数不出投影段：{Environment.NewLine}{sql}");

        var columns = sql[..at].Split(',').Length;

        if (columns != expected)
            throw new InvalidOperationException($"假结果集按 {expected} 列投影写死，而这条 SQL 选了 {columns} 列：{Environment.NewLine}{sql}");
    }
}

/// <summary>三列投影的落地形状。<b>不用匿名类型</b>：BDN 的返回值校验与字段计数都要一个具名类型，
/// 而匿名类型跨方法签名会把它自己摊平成 <c>object</c>。
/// <para>Live 三方对照（Live/LiveReadBench.cs）也用这个类型，于是多了一颗无参构造器：
/// SQLite 把 INTEGER 列交回 <see cref="long"/>，Dapper 与 SqlSugar 的物化器要求
/// "无参构造器或与列类型逐字匹配的构造器"，<c>(int, string?, int)</c> 那颗匹配不上 ——
/// 交回的数是 long。QuickSql 与裸 ADO 的构造调用不受影响（int 实参照旧命中主构造器）。</para></summary>
public sealed record Line(int Id, string? City, int Quantity)
{
    public Line() : this(0, null, 0) { }
}

/// <summary>基准名 <c>BulkInsert10k</c>（§12.8 第 6 行，v0.12 写路径落地后才有可跑的东西）。
/// <b>名字里的 10k 与门禁行的 1000 行不一致，这一条按门禁行走</b>：那两半（<c>1000 行 × 30 列 批量插入</c>
/// 与 <c>BulkInsert10k</c>）在 §12.8 里本来就各写一处，取行数一致的那一份，是为了让 BDN 报告的 Alloc Ratio
/// 与 <c>--gate</c> 的红绿比的是同一次插入 —— 名字保留原样，是为了对得上那张表里的那一格（§12.8 的
/// 基准名对照里记着这次取舍）。
/// <para>实体数组建在 <see cref="Setup"/> 里：写侧的分配几乎全在被测量之内（每格两颗对象 + 一份文本），
/// 把 1000 个 <see cref="WideRow"/> 的构造也计进来只会让每一格都多一个与判据无关的常数。
/// 与门禁同一档出口（<c>ExecuteAffrowsAsync</c>，不回填键），回填那一档多出的分配属于第 3 行的口径。</para></summary>
[MemoryDiagnoser]
public class BulkInsertBench : BenchBase
{
    const int BulkRows = 1_000;

    WideRow[] _rows = null!;

    QuickSqlOrm _write = null!;

    public override void Setup()
    {
        base.Setup();

        // 值各不相同：全默认会让每一格的装箱命中那点小整数缓存，报出来的每行字节就成了乐观下界。
        _rows = new WideRow[BulkRows];

        for (var row = 0; row < BulkRows; row++)
            _rows[row] = new WideRow { Id = row, Code1 = "c" + row, Qty1 = row, Money1 = row + 0.5m, Key1 = Guid.NewGuid(), State = BenchState.Placed };

        _write = Harness.Orm(_ => null, Generated);
    }

    /// <summary>每次都是<b>新引擎</b>（<c>InsertRange</c> 在方法体里）：引擎会缓存计划，
    /// 把 <c>var insert = _write.InsertRange(_rows)</c> 提到 <see cref="Setup"/> 里量出来的就是"第二次读缓存"，
    /// 与 §12.8 那句"稳态 0 分配"比的不是同一件事。</summary>
    [Benchmark(Description = "BulkInsert10k（1000 行 × 29 列写侧，L3 多值 + 16 块，G1）")]
    public Task<int> BulkInsert10k() => _write.InsertRange(_rows).ExecuteAffrowsAsync();
}

/// <summary>P1-8 见证：<c>UpdateRange</c> 并档（一句多语句批，每行一句 UPDATE）走的是
/// <see cref="UpdateBulkEngine"/> 的 Build 循环。P1-8 把每行一只 <c>new StringBuilder(256)</c> +
/// <c>ToSqlString</c> 中间字符串 + <c>text.Append</c> 拷贝，换成一条命令一只共享书写器直接写进共享 text。
/// 省的是「每行一只 256 容量 StringBuilder（含 ~512B char[] 缓冲 + 对象）+ 一只中间字符串 + 一次拷贝」×行数。
/// 文本与占位符名逐字不变（编号长在共享 ParameterTable 上），离线 <c>BulkWriteLayerTests</c> 的黄金文本钉与
/// SQLite 真库 <c>UpdateRange</c> 用例都已复验绿。</summary>
public class UpdateRangeBench : BenchBase
{
    const int UpdateRows = 1_000;

    WideRow[] _rows = null!;

    QuickSqlOrm _write = null!;

    public override void Setup()
    {
        base.Setup();

        // 值各不相同（同 BulkInsertBench 那条理由）：全默认会让装箱命中小整数缓存，报出乐观下界。
        // Id=i+1 给实（UpdateRange 按主键定位，0 键会被 RequireDefinite 当场拒）。
        _rows = new WideRow[UpdateRows];

        for (var row = 0; row < UpdateRows; row++)
            _rows[row] = new WideRow { Id = row + 1, Code1 = "c" + row, Qty1 = row, Money1 = row + 0.5m, Key1 = Guid.NewGuid(), State = BenchState.Placed };

        _write = Harness.Orm(_ => null, Generated);
    }

    /// <summary>每次新引擎（<c>UpdateRange</c> 在方法体里）：引擎会缓存计划，提到 Setup 量的是"第二次读缓存"。</summary>
    [Benchmark(Baseline = true, Description = "UpdateRange1k（1000 行并档，P1-8 共享书写器后）")]
    public Task<BulkWriteReport> UpdateRange1k() => _write.UpdateRange(_rows).ExecuteBulkAsync();
}

/// <summary>基准名 <c>ChangeTrackerDetect10k</c>（§12.8"基准名对照"里最后一格，v0.17 补上）。
/// <b>名字写 10k 而形状是 1000 只，与 <see cref="BulkInsertBench"/> 同一个取舍</b>：那两半在 §12.8 里各写了一个数，
/// 取行数一致的那一份是为了让 BDN 报告与门禁比的是同一次会话规模（名字保留原样，理由同那一格）。
/// <para><b>被测窗口里没有 ADO</b>：把 1000 行读进会话发生在 <see cref="Setup"/>，而 <c>DetectChanges</c>
/// 读的是实体属性与内存快照 —— 所以 §12.8"数字从哪来"那五条假驱动口径失真一条都沾不到这一格。
/// 反过来说它也<em>不在 §12.8 那张门禁表里</em>：那几行是 §12.8 原稿列的 CI 阻断项，变更跟踪不在其中，
/// 给它加一行是改规格而不是补实现。于是这一格的数只进 BDN 报告、<b>不进退出码</b> ——
/// "一次把 <c>DetectChanges</c> 做贵了的 PR 不会被 CI 拦住"这条缺口记在 §14 的 P1 余项。</para>
/// <para>v0.28 的第 11 行把这一条<em>收窄了一点而没有关掉</em>：那一格的地板腿（同一批实体一次都不弄脏）
/// 量的就是这一句里的"全员比一轮"，于是侦测变贵会在那一格的实测里显形 —— 但它只是<em>印出来</em>而没有钉，
/// 而且规模是 13 只而不是这里的 1 000 只。<b>两份读数不能直接换算</b>：地板腿 6 272 B ÷ 13 = 482 B/只，
/// 这里 507.84 KB ÷ 1 000 = 520 B/只，差的那 38 B/只最像的来源是<b>实体形状不同</b> —— 地板腿那 13 只由
/// <c>new WideRow { Id = i + 1 }</c> 造，两颗可空 <see cref="DateTime"/> 是 null 因而压根不装箱，
/// 而这里的数据由 <see cref="Harness.Table"/> 逐列灌值、可空列也有值。<b>这一句是给"为什么两份数不一样"
/// 一个方向，不是精确归因</b>（没逐列拆过；要拆就在 <see cref="Setup"/> 里把可空列留空重跑一场）。
/// 所以"没人拦"那句照旧成立，读法照旧是这一格进 BDN、不进退出码。</para>
/// <para><b>v0.39 那一格进表了，上面那两句从今天起读作历史</b>：§12.8 添了第 13 行
/// （<c>Gates.SessionScanFloor</c>，三枚钉 = 全员未变的一轮侦测、每只都脏的一轮侦测、1 000 只里一句写回的保存全程），
/// 于是"把 <c>DetectChanges</c> 做贵了的 PR 不会被 CI 拦住"那一句作废 —— 现在它会红，而红的是钉行那一位
/// （<c>RegressionFlag</c>），不是颜色。本方法继续存在的理由随之换掉一半：字节那一半由门禁接管，
/// 这里留着的只有 <b>µs</b> 那一列（时间类不钉，见 §12.8 那句"分配是确定量、时间是机器状态"）
/// 与"给 PR 看的前后对比"这一用途。两处的规模口径也不同源：这里 1 000 只由 <c>Harness.Table</c> 逐列灌值
/// （520 B/只），门禁那 1 000 只由 <c>Attach</c> 造（472 B/只，可空列全 null 不装箱），别互相换算。</para>
/// <para><b>两条方法比的是"有没有短路"</b>：<see cref="DetectClean"/> 是全员未变的一轮，
/// <see cref="DetectEveryEntityDirty"/> 是每只实体都有一列被改过的一轮。§8.2 那句"hash 短路，
/// 未变的实体不进列比较"没接线，所以两轮的字节数<em>相同</em>就是"没短路"的见证，
/// 而 <see cref="DetectClean"/> 那个数同时是"把短路接上最多能省多少"的上界。
/// 2026-09-22 实测：两轮各 <b>507.84 KB</b>（520 B/只，全部是每只 20 颗值类型列的装箱，逐列算得与实测对上）、
/// <c>Alloc Ratio 1.00</c>，243.3 / 252.4 µs（第二场 249.5 / 257.3 µs，分配数逐字相同）。
/// 改值写在被测量之内（一列 <c>int</c> 赋值不分配）：<c>DetectChanges</c> 不动快照，
/// 若把"脏"做成 setup 里一次性的动作，第一次迭代之后每一轮量的就都是同一个已判过脏的状态，
/// 与真实用法里"每次保存前有人改过"不是同一件事。</para></summary>
[MemoryDiagnoser]
public class ChangeTrackerBench : BenchBase
{
    /// <summary>与 <see cref="BulkInsertBench" /> 同档（1000），理由见类注释。</summary>
    const int TrackedRows = 1_000;

    DbContext _session = null!;

    WideRow[] _tracked = null!;

    public override void Setup()
    {
        base.Setup();

        var table = Harness.Table(Generated, typeof(WideRow), TrackedRows);

        _session = new DbContext(Harness.Orm(_ => table, Generated));
        _tracked = [.. _session.Set<WideRow>().ToList()];

        // 会话没收进 1000 只的话，两轮 DetectChanges 量的都是空转，而空转报出来的 0 B 读起来正像达标。
        if (_session.ChangeTracker.Count != TrackedRows)
            throw new InvalidOperationException(
                $"只跟踪到 {_session.ChangeTracker.Count} 只，预期 {TrackedRows} 只：这一格量的东西不存在，别把它的数字拿去算账。");
    }

    [Benchmark(Baseline = true, Description = "ChangeTrackerDetect10k（1000 只已跟踪实体的一轮 DetectChanges，全员未变）")]
    public int DetectClean() => _session.ChangeTracker.DetectChanges();

    [Benchmark(Description = "同一档，每只实体都有一列被改过（对照：没有 hash 短路 ⇒ 两轮同价）")]
    public int DetectEveryEntityDirty()
    {
        // 取负数：快照里的 Qty1 是行号（≥ 0），所以这一句在第一次之后每轮都仍然"脏"。
        for (var i = 0; i < _tracked.Length; i++) _tracked[i].Qty1 = -i - 1;

        return _session.ChangeTracker.DetectChanges();
    }
}
/// <summary><see cref="MaterializeBench.SelectSimpleDto"/> 的形状：三个槽位、两种类型（含一个会走
/// <c>ValueConverter</c> 的 <c>decimal</c>）。与 <see cref="Line"/> 分开写而不是复用，是因为这两条基准
/// 的表不同、槽位类型分布也不同，合成一个类型就让"只差投影这一步"这句对照失效了。</summary>
public sealed record Triple(int Id, int CustomerId, decimal Amount);

/// <summary>P1-5 / P1-6 写侧批处理基准（2026-11-30 性能批）。被测窗口只含 <c>SaveChanges</c> 那一段：
/// 读进行会话发生在 <see cref="Rebuild"/>（<c>IterationSetup</c>），BDN 不计入。返回值取报告的
/// <c>StatementCount</c>（ORM 自己的语句计数，公开面，比驱动计数器更稳），它本身就是判据：
/// <para><b><see cref="DeleteBatch"/> 是 P1-5 的战果线</b>：1000 行摘除在 P1-5 之前是 1000 句逐行
/// <c>DELETE</c>；之后同一张无并发令牌、单列主键的表按 <c>InListParameterBudget</c> 切成若干句
/// <c>WHERE 键 IN (…)</c>。这一列读得出"塌成几句"——是条数（确定量），不是时间。SQL Server 预算下
/// 1000 颗单列键一句装得下，读数应为个位数。</para>
/// <para><b><see cref="UpdateSameMask"/> 走 P1-6 的文本复用路</b>：同掩码 1000 行（只动 <c>Qty1</c>）
/// → 一句 UPDATE 文本发射一次、逐行只填参数表。语句数仍 = 行数（合批不改往返，<c>StatementCount</c>
/// 不动，这一格同时是"没把逐行 UPDATE 误合"的回归闸），省的是逐行的 AST 走树 + 文本生成——与
/// <c>InsertEngine</c> 的 <c>WriteTextCache</c> 同一技术（那条已由 BDN 见证 −32.5%，见 P1-2/插入记录），
/// 此处省额落在 <see cref="MemoryDiagnoser"/> 的字节列。</para></summary>
[MemoryDiagnoser]
public class SaveChangesBatchBench
{
    const int Batch = 1_000;

    DataTable _table = null!;
    IEntitySchemaRegistry _generated = null!;
    DbContext _session = null!;
    List<WideRow> _rows = null!;

    [GlobalSetup]
    public void BuildFixture()
    {
        var provider = Harness.Provider(_ => null);

        _generated = Harness.Generated(provider);
        _table = Harness.Table(_generated, typeof(WideRow), Batch);
    }

    [IterationSetup]
    public void Rebuild()
    {
        // 每轮一只新会话：SaveChanges 会把 Added/Modified 结算掉、把 Deleted 摘出，复用同一只会话量的是空转。
        // 用 Attach 造"库里已有、键确定"的行（Id=i+1）：假结果集那一片的 Id 是 0，SaveChanges 的键闸会先拒。
        _session = new DbContext(Harness.Orm(_ => _table, _generated));
        _rows = new List<WideRow>(Batch);

        for (var i = 0; i < Batch; i++)
            _rows.Add(_session.Attach(new WideRow { Id = i + 1 }));
    }

    [Benchmark(Baseline = true, Description = "SaveChanges-Update-同掩码 1000 行（P1-6 文本复用路，值=语句数=1000 回归闸）")]
    public int UpdateSameMask()
    {
        for (var i = 0; i < _rows.Count; i++)
            _rows[i].Qty1 = i + 1;   // 每行唯一值、同一列 → 一个掩码桶 1000 行 → 命中复用门

        return _session.SaveChanges().StatementCount;
    }

    [Benchmark(Description = "SaveChanges-Delete-1000 行（P1-5 IN 合批，值=合批后实际语句数）")]
    public int DeleteBatch()
    {
        foreach (var row in _rows)
            _session.Remove(row);

        return _session.SaveChanges().StatementCount;
    }
}
