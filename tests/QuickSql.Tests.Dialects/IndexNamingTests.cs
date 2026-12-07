using QuickSql.Metadata;
using Xunit;

namespace QuickSql.Tests.Dialects;

/// <summary>
/// 索引名生成长度纪律的见证。这条规则的失败方式很不友好：MySQL 直接拒建（整张表装不上），
/// PostgreSQL 悄悄截断（此后结构比对永远认为那条索引不存在），两者都要到真实服务器上才现形。
/// </summary>
public sealed class IndexNamingTests
{
    [Fact]
    public void Short_names_pass_through_untouched()
    {
        // 绝大多数索引走这一支：逐字不变，现役库与新库因此同名，不产生任何漂移。
        Assert.Equal(
            "IX_QuickSqlOrder_CreatedAt",
            IndexNaming.Name("QuickSqlOrder", ["CreatedAt"]));
        Assert.Equal(
            "IX_AtriumUser_OwnerKey_NormalizedUserName",
            IndexNaming.Name("AtriumUser", ["OwnerKey", "NormalizedUserName"]));
    }

    [Fact]
    public void The_boundary_is_inclusive()
    {
        // "IX_"(3) + 表名(20) + "_"(1) + 列名(39) = 恰好 63
        var exactly = "IX_" + new string('T', 20) + "_" + new string('C', 39);
        Assert.Equal(IndexNaming.MaxLength, exactly.Length);
        Assert.Equal(exactly, IndexNaming.Name(new string('T', 20), [new string('C', 39)]));

        var oneOver = "IX_" + new string('T', 20) + "_" + new string('C', 40);
        var shortened = IndexNaming.Name(new string('T', 20), [new string('C', 40)]);
        Assert.Equal(64, oneOver.Length);
        Assert.True(shortened.Length <= IndexNaming.MaxLength, $"{shortened.Length} > {IndexNaming.MaxLength}");
        Assert.NotEqual(oneOver, shortened);
    }

    [Fact]
    public void Long_composites_fit_and_keep_whole_member_words()
    {
        var name = IndexNaming.Name(
            "AtriumPermissionGrant",
            ["OwnerKey", "ProviderName", "ResourceId", "PermissionName"]);

        Assert.True(name.Length <= IndexNaming.MaxLength, name);
        // 表名 + 尽可能多的完整列名 + 哈希后缀：不许出现切掉半截的列名，那看起来像拼错。
        Assert.StartsWith("IX_AtriumPermissionGrant_", name);
        // 裁出来的头部不许有双下划线（曾经真的产出过 IX_Table__Column_hash 这种名字）。
        Assert.DoesNotContain("__", name);
        var head = name[..name.LastIndexOf('_')];
        string[] allowed = ["OwnerKey", "ProviderName", "ResourceId", "PermissionName"];
        var parts = head["IX_".Length..].Split('_');
        Assert.Equal("AtriumPermissionGrant", parts[0]);
        foreach (var part in parts[1..])
        {
            Assert.Contains(part, allowed);
        }
    }

    [Fact]
    public void The_rule_is_deterministic_and_separates_near_neighbours()
    {
        var members = new[] { "OwnerKey", "ProviderName", "ResourceId", "PermissionName", "ExtraColumnThatIsLong" };
        var again = IndexNaming.Name("Grant", members);
        Assert.Equal(again, IndexNaming.Name("Grant", members));

        // 只差最后一个成员的近邻，前缀完全一样：区分必须落在哈希上，而不是靠运气。
        var sibling = new[] { "OwnerKey", "ProviderName", "ResourceId", "PermissionName", "ExtraColumnThatIsLate" };
        Assert.NotEqual(again, IndexNaming.Name("Grant", sibling));
    }

    [Fact]
    public void Even_an_absurd_table_name_stays_inside_the_limit()
    {
        var name = IndexNaming.Name(new string('T', 200), [new string('C', 200), new string('D', 200)]);
        Assert.True(name.Length <= IndexNaming.MaxLength, name);
        Assert.StartsWith("IX_", name);
        Assert.EndsWith(name[^IndexNaming.HashLength..], name);
    }
}
