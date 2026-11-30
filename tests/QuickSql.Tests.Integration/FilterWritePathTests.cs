using System.Globalization;
using QuickSql.TestInfra;
using QuickSql.Tracking;
using Xunit;

namespace QuickSql.Tests.Integration;

/// <summary>§10.7 约束 1 的最后一档（2026-11-30 裁决落地）在<b>真库</b>上的读数：
/// <c>SaveChanges</c> 三段（单行 UPDATE、合并 UPDATE、DELETE）的 WHERE 叠上注册的全局过滤器，
/// 被挡住的行算「行已不在」——不为 0 行开第三种成因。
///
/// <para><b>这一份为什么只能在集成层</b>：离线册的 <c>SqlServer.NoDriverFactory</c> 是碰一下就抛的探针，
/// <c>SaveChanges</c> 那条路执行不起来（链式的 <c>Explain()</c> 也看不见跟踪器自己拼的语句），
/// 所以"发出去的那一句库收不收、0 行之后库里那一行还在不在"只有这里判得动。
/// 分工与 <see cref="SoftDeletePathTests"/> 头注逐字同源。</para>
///
/// <para><b>每台 orm 都是自己那一台</b>（<see cref="Database.OrmWith"/>）：过滤器挂在实例上，
/// 注册写到共享的 <see cref="Database.Orm"/> 上会把同一场里别的用例的判据一起改掉。
/// 负样本（不注册过滤器时同一次外部改动照常保存）用独立的一台，要的正是"什么都没注册"这个现场。</para>
///
/// <para><b>冲突一律由会话之外的人制造</b>：<see cref="Database.Execute"/> 是裁判连接上的裸 ADO。
/// "被过滤器挡住"的现场是<em>读进来之后</em>把行移出过滤器范围（租户列换值 / 数量越线），
/// 令牌不动——于是 0 行只可能来自过滤器那一支，与"别人改过"分得开；
/// 取数一律走裁判连接（<see cref="Database.Rows"/>），不经 ORM 的读路径，
/// 否则"读不到"既可能是"行没了"也可能是"被筛掉了"，两件事共用一个读数。</para>
///
/// <para><b>靶表由用例自己按契约建</b>（<see cref="Database.EnsureTable(Type)"/>，幂等）：
/// <see cref="Ticket"/> 带租户列而无并发令牌（判安静档与合并档），
/// <see cref="InventoryItem"/> 带整型令牌（判冲突成因那一格）。
/// 每一批行带本次运行独占的标签前缀，写谓词只按标签或按自增键落点。</para></summary>
public sealed class FilterWritePathTests
{
    // 前缀刻意短：InventoryItem.Sku 只有 32 宽，tagged(n) + "/改" 必须装得下（标签口径与其余各册同形）。
    readonly string Batch = "quicksql-flt-" + Guid.NewGuid().ToString("N")[..8];

    static CancellationToken ct => TestContext.Current.CancellationToken;

    string tagged(int n) => $"{Batch}/{n}";

    /// <summary>注册了租户过滤器的 orm：范围外的行（TenantId != 3）在读侧与写侧都该被挡住。</summary>
    QuickSqlOrm tenant()
    {
        var orm = Database.OrmWith();
        orm.Filters.Add<Ticket>(t => t.TenantId == 3);
        return orm;
    }

    /// <summary>注册了数量过滤器的 orm：令牌冲突那一格要一张<em>带并发列</em>的表，Ticket 给不了。</summary>
    QuickSqlOrm stock()
    {
        var orm = Database.OrmWith();
        orm.Filters.Add<InventoryItem>(i => i.Quantity < 100);
        return orm;
    }

    async Task<int> SeedTicket(QuickSqlOrm orm, int n, int tenantId = 3)
        => (int) await orm.Insert(new Ticket { Title = tagged(n), TenantId = tenantId }).ExecuteIdentityAsync(ct);

    async Task<int> SeedItem(QuickSqlOrm orm, int n, int quantity = 1)
        => (int) await orm.Insert(new InventoryItem { Sku = tagged(n), Quantity = quantity }).ExecuteIdentityAsync(ct);

    static async Task<Ticket> LoadTicket(DbContext db, int id)
        => Assert.Single(await db.Set<Ticket>().Where(t => t.Id == id).ToListAsync(ct));

    static async Task<InventoryItem> LoadItem(DbContext db, int id)
        => Assert.Single(await db.Set<InventoryItem>().Where(i => i.Id == id).ToListAsync(ct));

    static List<SaveChangesOp> Ops(SaveChangesReport report, WriteOperation phase)
        => [.. report.Operations.Where(o => o.Operation == phase)];

    static Dictionary<string, string> StoredTicket(int id)
        => Assert.Single(Database.Rows(
            "SELECT [Id], [Title], [TenantId] FROM [dbo].[QuickSqlTicket] WHERE [Id] = @id", ("@id", id)));

    static Dictionary<string, string> StoredItem(int id)
        => Assert.Single(Database.Rows(
            "SELECT [Id], [Sku], [Quantity], [Version] FROM [dbo].[QuickSqlInventoryItem] WHERE [Id] = @id", ("@id", id)));

    static int Num(Dictionary<string, string> stored, string column)
        => int.Parse(stored[column], CultureInfo.InvariantCulture);

    /// <summary>会话之外把一行移出租户范围：令牌列不存在于这张表，0 行只可能来自过滤器。</summary>
    static void MoveOutside(int id)
        => Database.Execute("UPDATE [dbo].[QuickSqlTicket] SET [TenantId] = 4 WHERE [Id] = @id", ("@id", id));

    // ── 安静档：无并发列，被挡住的行 0 行进报告，不抛 ─────────────────

    [Fact]
    public async Task An_update_blocked_by_the_filter_reports_zero_rows_and_leaves_the_row_untouched()
    {
        Database.Ready();
        Database.EnsureTable(typeof(Ticket));

        var orm = tenant();
        var id = await SeedTicket(orm, 1);

        await using var db = new DbContext(orm);
        var ticket = await LoadTicket(db, id);

        MoveOutside(id);

        ticket.Title = tagged(1) + "/改";

        var op = Assert.Single(Ops(await db.SaveChangesAsync(ct), WriteOperation.Update));

        Assert.Equal(0, op.Rows);

        // 脏列只有 Title，TenantId 出现在语句里只可能来自过滤器那一支。
        Assert.Contains("TenantId", op.Sql, StringComparison.OrdinalIgnoreCase);

        var stored = StoredTicket(id);

        Assert.Equal(tagged(1), stored["Title"]);
        Assert.Equal(4, Num(stored, "TenantId"));
    }

    [Fact]
    public async Task A_delete_blocked_by_the_filter_reports_zero_rows_and_the_row_survives()
    {
        Database.Ready();
        Database.EnsureTable(typeof(Ticket));

        var orm = tenant();
        var id = await SeedTicket(orm, 2);

        await using var db = new DbContext(orm);
        var ticket = await LoadTicket(db, id);

        MoveOutside(id);

        db.Remove(ticket);

        var op = Assert.Single(Ops(await db.SaveChangesAsync(ct), WriteOperation.Delete));

        Assert.Equal(0, op.Rows);
        Assert.Contains("TenantId", op.Sql, StringComparison.OrdinalIgnoreCase);

        // 行还在：被挡住的是删除意图，不是行本身。
        Assert.Equal(tagged(2), StoredTicket(id)["Title"]);
    }

    [Fact]
    public async Task The_merged_update_carries_the_filter_and_writes_only_the_rows_inside_it()
    {
        Database.Ready();
        Database.EnsureTable(typeof(Ticket));

        var orm = tenant();
        var inside1 = await SeedTicket(orm, 3);
        var outside = await SeedTicket(orm, 4);
        var inside2 = await SeedTicket(orm, 5);

        await using var db = new DbContext(orm);
        var first = await LoadTicket(db, inside1);
        var moved = await LoadTicket(db, outside);
        var last = await LoadTicket(db, inside2);

        MoveOutside(outside);

        // 三行同掩码（只脏 Title）：合并档在 SupportsJoinedWrites 的家接管，其余退逐条——
        // 两条路的过滤器落点同形（AST 的 WHERE 末尾），判据按"库里谁动了"分，不按语句数分。
        first.Title = tagged(3) + "/改";
        moved.Title = tagged(4) + "/改";
        last.Title = tagged(5) + "/改";

        var op = Assert.Single(Ops(await db.SaveChangesAsync(ct), WriteOperation.Update));

        Assert.Equal(2, op.Rows);
        Assert.Contains("TenantId", op.Sql, StringComparison.OrdinalIgnoreCase);

        if (orm.Provider.Dialect.SupportsJoinedWrites)
            Assert.Equal(1, op.StatementCount);

        Assert.Equal(tagged(3) + "/改", StoredTicket(inside1)["Title"]);
        Assert.Equal(tagged(5) + "/改", StoredTicket(inside2)["Title"]);

        // 范围外那一行一个字节没动：合并那句的 WHERE 挡的是它，不是"整批一起丢"。
        Assert.Equal(tagged(4), StoredTicket(outside)["Title"]);
    }

    [Fact]
    public async Task An_in_filter_update_and_delete_save_normally_under_a_registered_filter()
    {
        Database.Ready();
        Database.EnsureTable(typeof(Ticket));

        var orm = tenant();
        var id = await SeedTicket(orm, 6);

        await using var db = new DbContext(orm);
        var ticket = await LoadTicket(db, id);

        ticket.Title = tagged(6) + "/改";

        Assert.Equal(1, Assert.Single(Ops(await db.SaveChangesAsync(ct), WriteOperation.Update)).Rows);
        Assert.Equal(tagged(6) + "/改", StoredTicket(id)["Title"]);

        db.Remove(ticket);

        Assert.Equal(1, Assert.Single(Ops(await db.SaveChangesAsync(ct), WriteOperation.Delete)).Rows);
        Assert.Empty(Database.Rows("SELECT [Id] FROM [dbo].[QuickSqlTicket] WHERE [Id] = @id", ("@id", id)));
    }

    // ── 冲突档：有并发列，0 行必须问一次，补查带同一把过滤器 ──────────

    [Fact]
    public async Task A_row_moved_out_of_the_filter_is_reported_as_gone_with_the_filter_clause()
    {
        Database.Ready();
        Database.EnsureTable(typeof(InventoryItem));

        var orm = stock();
        var id = await SeedItem(orm, 7);

        await using var db = new DbContext(orm);
        var item = await LoadItem(db, id);

        // 数量越线而令牌不动：WHERE 的令牌那一支仍然匹配，0 行只可能来自过滤器。
        Database.Execute("UPDATE [dbo].[QuickSqlInventoryItem] SET [Quantity] = 200 WHERE [Id] = @id", ("@id", id));

        item.Sku = tagged(7) + "/改";

        var failure = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(async () => await db.SaveChangesAsync(ct));

        Assert.Equal("update", failure.Operation);
        Assert.True(failure.RowIsGone);
        Assert.Null(failure.DatabaseValues);
        Assert.Contains("按主键补查也没有这一行：它被删掉了，或已不在全局过滤器的范围内。", failure.Message, StringComparison.Ordinal);
        Assert.Contains("库里已经没有这一行", failure.Message, StringComparison.Ordinal);

        // 脏列只有 Sku，Quantity 出现在语句里只可能来自过滤器那一支。
        Assert.Contains("Quantity", failure.Sql, StringComparison.OrdinalIgnoreCase);

        // 行物理上还在（裁判连接不经过滤器）：「行已不在」是过滤器口径下的成因归类，不是删行。
        var stored = StoredItem(id);

        Assert.Equal(200, Num(stored, "Quantity"));
        Assert.Equal(0, Num(stored, "Version"));

        db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task A_token_conflict_inside_the_filter_still_reports_changed_not_gone()
    {
        Database.Ready();
        Database.EnsureTable(typeof(InventoryItem));

        var orm = stock();
        var id = await SeedItem(orm, 8);

        await using var db = new DbContext(orm);
        var item = await LoadItem(db, id);

        // 别人改过：数量与令牌一起动，行仍在过滤器范围内——补查带同一把过滤器也查得到，
        // 成因必须是「它被别人改过」而不是被过滤器误归成「行已不在」。
        Database.Execute(
            "UPDATE [dbo].[QuickSqlInventoryItem] SET [Quantity] = 55, [Version] = [Version] + 1 WHERE [Id] = @id",
            ("@id", id));

        item.Sku = tagged(8) + "/改";

        var failure = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(async () => await db.SaveChangesAsync(ct));

        Assert.False(failure.RowIsGone);
        Assert.Contains("它被别人改过", failure.Message, StringComparison.Ordinal);
        Assert.NotNull(failure.DatabaseValues);
        Assert.Equal(1, Convert.ToInt32(failure.DatabaseValues["Version"], CultureInfo.InvariantCulture));
        Assert.Equal(55, Num(StoredItem(id), "Quantity"));

        db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task The_same_external_move_without_a_filter_saves_normally()
    {
        Database.Ready();
        Database.EnsureTable(typeof(InventoryItem));

        // 负样本：与上面那条逐字同形的外部改动，在没有注册过滤器的 orm 上照常保存——
        // 没有这一条，上面那条的 0 行就分不清是过滤器挡的还是令牌对不上。
        var orm = Database.OrmWith();
        var id = await SeedItem(orm, 9);

        await using var db = new DbContext(orm);
        var item = await LoadItem(db, id);

        Database.Execute("UPDATE [dbo].[QuickSqlInventoryItem] SET [Quantity] = 200 WHERE [Id] = @id", ("@id", id));

        item.Sku = tagged(9) + "/改";

        var op = Assert.Single(Ops(await db.SaveChangesAsync(ct), WriteOperation.Update));

        Assert.Equal(1, op.Rows);

        var stored = StoredItem(id);

        Assert.Equal(tagged(9) + "/改", stored["Sku"]);
        Assert.Equal(200, Num(stored, "Quantity"));
        Assert.Equal(1, Num(stored, "Version"));
    }
}