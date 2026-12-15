using QuickSql.Metadata;

namespace QuickSql.Schema;

/// <summary>集合导航上点名的外键成员，换算成子端的列名。三处反推外键的路（DbSet.Load、IncludeMany、
/// 子查询里的集合导航）共用这一颗：同一根边不许在几条路径上得到几个答案，否则"级联插得进去、Load 捞不上来"
/// 会把级联删除那条出路（先捞进会话再删）走成死路。</summary>
internal static class DeclaredForeignKeys
{
    /// <summary>第二档：把集合导航上点名的外键成员（[ForeignKey] 的第二档）换算成子端的列名；
    /// 这根导航没有点名就返回 null，调用方照旧走第一、第三档——这一格不替配置错误编一个"没有声明"。</summary>
    internal static IReadOnlyList<string>? ResolveDeclaredFkColumns(EntityContract parent, EntityContract child, string memberName)
    {
        var declared = DeclaredFkMembers(parent, memberName);

        if (declared.Count == 0)
            return null;

        var keys = parent.PrimaryKey;

        if (declared.Count != keys.Length)
            throw new QuickSqlException(
                $"{child.ClrType.Name} 到 {parent.ClrType.Name} 的导航 {memberName} 点了 {declared.Count} 个外键成员，" +
                $"而父实体有 {keys.Length} 个主键列，数量不匹配 —— 复合主键要逐列点名。");

        var columns = new List<string>(declared.Count);

        foreach (var member in declared)
        {
            if (!child.ByMember.TryGetValue(member, out var column))
                throw new QuickSqlException(
                    $"{child.ClrType.Name} 上没有名为 {member} 的列（{parent.ClrType.Name}.{memberName} 点名的外键成员）：" +
                    "外键成员点了名而子端没有那一列，是配置错误。");

            columns.Add(column.ColumnName);
        }

        return columns;
    }

    /// <summary>那一根集合边上点名的外键成员。
    /// 找不到那一根边（导航没被契约收录）就给空串，调用方照旧走第一、第三档。</summary>
    static IReadOnlyList<string> DeclaredFkMembers(EntityContract parent, string memberName)
    {
        foreach (var edge in parent.Collections)
            if (edge.MemberName == memberName)
                return edge.DeclaredForeignKeyMembers;

        return [];
    }
}
