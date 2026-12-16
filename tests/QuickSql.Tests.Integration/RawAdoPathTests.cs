using QuickSql.TestInfra;
using Xunit;

namespace QuickSql.Tests.Integration;

/// <summary>原生 SQL 出口（<c>orm.Ado.QueryAsync&lt;T&gt;</c>）在<b>真库</b>上的那一半（§5.7 / §13.2）。
///
/// <para>为什么必须单独跑一次：装配那一层离线有见证（<c>RawAdoTests</c> 那批按名装配、大小写折叠、
/// 未匹配列保留默认），可它打的是替身驱动 <c>RawReader</c>——那条路<b>量不到</b>"真库交回的列名与
/// CLR 类型是不是这套装配假设的那一副"：<c>decimal(18,4)</c> 回来是不是 <c>decimal</c>、NULL 是不是
/// 走 <c>DBNull</c> 而不是缺列、占位符前缀按本家方言写出去能不能挂上参数。这三件都在这一层。</para>
///
/// <para>那颗 <see cref="InternalCtorRow"/> 是这一本的由头：G2 退场之前它钉在
/// <c>NonPublicConstructorPathTests</c>，量的是"物化用的无参构造不问可见性"。那一册随反射侧一起删了，
/// 而公开出口本身从此在全仓没有一次真调用——样本程序调它，样本不是断言。</para>
///
/// <para>两笔都只读现有种子（<see cref="Database.Tag"/> 那一批订单），不建表、不写行，所以换任何一家
/// 目标库都不需要额外夹具；标识符与占位符前缀都向本家方言现问，不写死（写死 @ 在虚谷那颗驱动上会
/// 把参数当成未知变量，见 <c>DefaultValuePathTests</c> 的同款注释）。</para></summary>
public class RawAdoPathTests
{
    static QuickSqlOrm Orm => Database.Orm;

    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static string Q(string name) => Database.Provider.CodeFirst.Identifiers.Quote(name);

    static string P(string name) => Database.Provider.Dialect.ParameterPrefix + name;

    /// <summary>三列形状按主键升序取回，与 <see cref="Database.Orders"/> 逐行对位。</summary>
    static string OrderShapeSql(string columns)
        => $"SELECT {columns} FROM {Q("QuickSqlOrder")} WHERE {Q(nameof(Order.Note))} = {P("note")} ORDER BY {Q(nameof(Order.Id))}";

    /// <summary>种子里第二、四条的 <c>CustomerName</c> 本身就是 NULL，所以这一跑同时是"NULL 走 DBNull
    /// 落回可空属性"的见证，不需要再造一颗空行。</summary>
    [Fact]
    public async Task The_raw_exit_accepts_a_shape_with_an_internal_parameterless_constructor()
    {
        Database.Ready();

        var rows = await Orm.Ado.QueryAsync<InternalCtorRow>(
            OrderShapeSql($"{Q(nameof(InternalCtorRow.Id))}, {Q(nameof(InternalCtorRow.CustomerName))}, {Q(nameof(InternalCtorRow.Amount))}"),
            new { note = Database.Tag },
            Ct);

        Assert.Equal(Database.Orders.Length, rows.Count);

        for (var i = 0; i < rows.Count; i++)
        {
            Assert.Equal(Database.Orders[i].CustomerName, rows[i].CustomerName);
            Assert.Equal(Database.Orders[i].Amount, rows[i].Amount);
            Assert.True(rows[i].Id > 0);
        }

        Assert.Contains(rows, static row => row.CustomerName is null);
    }

    /// <summary>标量档读第 0 列：驱动交回的是 <c>decimal(18,4)</c> 那颗类型，收口要落回 <c>decimal</c>
    /// 而不是先装箱成 <c>object</c> 再猜。总和比对（不比次序）是这一格最少够用的断言。</summary>
    [Fact]
    public async Task The_raw_exit_reads_a_scalar_shape_from_the_first_column()
    {
        Database.Ready();

        var amounts = await Orm.Ado.QueryAsync<decimal>(
            OrderShapeSql(Q(nameof(Order.Amount))),
            new { note = Database.Tag },
            Ct);

        Assert.Equal(Database.Orders.Length, amounts.Count);
        Assert.Equal(Database.Orders.Sum(static seed => seed.Amount), amounts.Sum());
    }

    /// <summary>物化用的无参构造<b>不问可见性</b>——这一形是 G2 退场后唯一还留在树上的来路
    /// （生成侧的 <c>new T()</c> 要求 public，那是 QuickSql003 管的另一格），所以它必须在真库上看得见一次。</summary>
    internal sealed class InternalCtorRow
    {
        internal InternalCtorRow()
        {
        }

        public int Id { get; set; }

        public string? CustomerName { get; set; }

        public decimal Amount { get; set; }
    }
}
