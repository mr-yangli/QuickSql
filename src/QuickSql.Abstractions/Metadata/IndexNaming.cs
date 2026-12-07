using System.Security.Cryptography;
using System.Text;

namespace QuickSql.Metadata;

/// <summary>
/// 生成契约层的索引名，并保证它落在所有受支持服务器的标识符上限之内。
/// </summary>
/// <remarks>
/// <para>
/// 规则原本是 <c>IX_表_列1_列2…</c> 一路拼下去，没有任何长度约束。四列以上的复合索引很容易越过上限：
/// MySQL 到 64 就 <c>Identifier name is too long</c> 直接拒建（结构同步整张表装不上），PostgreSQL 到 63
/// 会被截断——截断更坏，因为库里存的名字与契约算出的名字从此不一致，结构比对就认为"这条索引不存在"。
/// </para>
/// <para>
/// 上限取各家最严的一档做成<b>全局一个数</b>，而不是按 provider 各给一个：同一实体在不同服务器上必须
/// 得到同一个索引名，否则结构比对（<c>StructureDiff</c> 按名字配对）与黄金样本、跨库迁移脚本都会分叉。
/// 63 = PostgreSQL 的 <c>NAMEDATALEN-1</c>；MySQL 是 64，SQL Server 128，Oracle 家族 12.2+ 也是 128。
/// </para>
/// <para>
/// 短的照旧原样返回（绝大多数情况，零影响）；只有超长的才截断，且<b>按成员边界裁</b>再挂全名哈希——
/// 目的是别产出 <c>…_ProviderN_a1b2c3d4</c> 这种把列名切掉半截、看起来像拼错的名字。哈希取整条声明
/// （表名 + 有序列名 + 唯一位），所以"前几个成员相同、只在尾列分岔"的近邻索引不会撞名。
/// </para>
/// </remarks>
public static class IndexNaming
{
    /// <summary>可用的最长索引名：各家上限里最严的那一档（PostgreSQL）。</summary>
    public const int MaxLength = 63;

    /// <summary>哈希后缀的十六进制位数。同一张表上索引数量级远小于 43 亿的生日界，够用且有富余。</summary>
    public const int HashLength = 8;

    /// <summary>
    /// 该索引应该用的名字。
    /// </summary>
    /// <param name="entityName">契约里的实体名（表名的来源）。</param>
    /// <param name="memberNames">参与索引的成员名，顺序有意义。</param>
    /// <returns>长度恒 ≤ <see cref="MaxLength"/>，且对同一输入恒定不变。</returns>
    public static string Name(string entityName, IReadOnlyList<string> memberNames)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityName);
        ArgumentNullException.ThrowIfNull(memberNames);

        var full = "IX_" + entityName + "_" + string.Join("_", memberNames);
        if (full.Length <= MaxLength)
        {
            return full;
        }

        // 哈希必须在裁之前算，且算的是完整声明：裁完之后再说"这两条一样"就晚了。
        var hash = Hash(full);
        var budget = MaxLength - hash.Length - 1;

        var builder = new StringBuilder("IX_", MaxLength);
        var room = budget - builder.Length;
        builder.Append(entityName.Length <= room ? entityName : entityName[..room]);
        foreach (var member in memberNames)
        {
            // 分隔符只在真的放得下一个完整成员时补，否则头部会留下双下划线那种脏名字。
            if (builder.Length + 1 + member.Length > budget)
            {
                break;
            }

            builder.Append('_').Append(member);
        }

        var head = builder.ToString().TrimEnd('_');
        return head.Length + hash.Length + 1 <= MaxLength
            ? head + "_" + hash
            : head[..Math.Max(3, budget - hash.Length - 1)] + "_" + hash;
    }

    static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..HashLength].ToLowerInvariant();
}
