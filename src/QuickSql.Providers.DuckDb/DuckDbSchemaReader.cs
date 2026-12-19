using QuickSql.Metadata;
using QuickSql.Providers.PostgreSqlBase;
using System.Data.Common;

namespace QuickSql.Providers.DuckDb;

/// <summary>DuckDB 叶子用的读侧：除删列依赖那一格外全走 PG 血统。那一格不查
/// <c>pg_constraint</c> / <c>pg_depend</c>（本家只兼容了一部分 PG 目录视图，没有实测读数证明
/// 那段查询在 DuckDB 上能跑；保守退回 null = 没读这一格，不让一次目录查询失败把整趟同步撞死）。
/// 普通索引仍由血统那份 <c>IndexesSql</c> 读回来，删列前的依赖索引照旧处理。</summary>
sealed class DuckDbSchemaReader : PostgreSqlSchemaReader
{
    protected override Task<IReadOnlyList<SchemaColumnBlocker>?> ReadColumnDropBlockersAsync(
        DbConnection connection,
        string schema,
        TableInfo table,
        CancellationToken ct)
        => Task.FromResult<IReadOnlyList<SchemaColumnBlocker>?>(null);
}
