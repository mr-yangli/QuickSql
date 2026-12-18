using System.ComponentModel.DataAnnotations.Schema;

namespace QuickSql.TestInfra;

/// <summary>靶子：<b>只读计算属性不许成列</b>。这颗实体是消费侧那颗真红抄来的形状 ——
/// ABP/DDD 的聚合上普遍挂着 <c>public bool NeedsGrading =&gt; Type == … &amp;&amp; Score == null;</c>
/// 一类"从已存的列算出来的"成员：它有公共 getter、类型又可映射（<c>bool</c>），
/// 旧那一版因此把它当成一列收进契约，于是<em>读取器</em>建到它就在赋值那一步抛
/// <c>Expression must be writeable</c> —— 症状不是"这一列读不出来"，而是整个列表接口 500。
///
/// <para>判据是"有没有写口"：计算属性没有 setter，既落不回值也不是数据。
/// <c>{ get; protected set; }</c> 与 <c>{ get; private set; }</c> 自 12.0.0 起已由生成器支持（生成
/// <c>[UnsafeAccessor]</c> 或表达式委托）；<c>{ get; init; }</c> 仍由 QuickSql003 编译期拒绝，
/// 不属于这颗靶子。计算属性没有写口，始终跳过，不进任何契约。</para></summary>
[Table("QuickSqlComputedMemberRow")]
public class ComputedMemberRow
{
    public long Id { get; set; }

    public int Type { get; set; }

    public string Name { get; set; } = "";

    /// <summary>没有写口的计算属性  不是列。</summary>
    public bool RequiresManualGrading => Type == 7;

    /// <summary>另一形计算属性：返回可空值类型也不许成列。</summary>
    public int? Doubled => Type * 2;
}
