using QuickSql.Metadata;
using QuickSql.Providers;
using QuickSql.Sql;
using QuickSql.Sql.Ast;
using QuickSql.Values;

namespace QuickSql.Tests.Integration;

/// <summary>把 provider 的删索引/删列发射能力各掰成"不接"的转发包装（结构同步计划层的半套计划见证）。
/// 内层仍是真 provider，其余每一格原样转发，只有 <see cref="ICodeFirstDialect.TryEmitDropIndex"/> 与
/// <see cref="ICodeFirstDialect.TryEmitDropColumn"/> 可以被挡回 false——用于钉住：
/// 写不出其中一句时，计划层不能生成"只删索引不删列"或"不删索引只删列"的半套计划。</summary>
sealed class DropEmitterProvider(IDbProvider inner, bool canDropColumn, bool canDropIndex) : IDbProvider
{
    public DbKind Kind => inner.Kind;

    public DbCapabilities Capabilities => inner.Capabilities;

    public IConnectorFactory Connectors => inner.Connectors;

    public ISqlDialect Dialect => inner.Dialect;

    public ITypeMap Types => inner.Types;

    public IValueBinder Values => inner.Values;

    public IExpressionRules Expressions => inner.Expressions;

    public ICodeFirstDialect CodeFirst { get; } = new Emitter(inner.CodeFirst, canDropColumn, canDropIndex);

    public ISchemaReader Schema => inner.Schema;

    public IKeyStrategy Keys => inner.Keys;

    public IConcurrencyStrategy Concurrency => inner.Concurrency;

    public IChangeGuard ChangeGuard => inner.ChangeGuard;

    public IBulkStrategy? Bulk => inner.Bulk;

    sealed class Emitter(ICodeFirstDialect inner, bool canDropColumn, bool canDropIndex) : ICodeFirstDialect
    {
        public IdentifierPolicy Identifiers => inner.Identifiers;

        public void EmitCreateTable(SqlWriter writer, EntityContract contract) => inner.EmitCreateTable(writer, contract);

        public void EmitAddColumn(SqlWriter writer, TableInfo table, ColumnContract column) => inner.EmitAddColumn(writer, table, column);

        public void EmitAlterColumnPrecision(SqlWriter writer, TableInfo table, ColumnContract column) => inner.EmitAlterColumnPrecision(writer, table, column);

        public bool TryEmitColumnComment(SqlWriter writer, TableInfo table, ColumnContract column) => inner.TryEmitColumnComment(writer, table, column);

        public bool TryEmitTableComment(SqlWriter writer, TableInfo table, string? comment) => inner.TryEmitTableComment(writer, table, comment);

        public void EmitCreateIndex(SqlWriter writer, TableInfo table, IndexContract index) => inner.EmitCreateIndex(writer, table, index);

        public bool TryEmitDropIndex(SqlWriter writer, TableInfo table, SchemaIndex index)
            => canDropIndex && inner.TryEmitDropIndex(writer, table, index);

        public bool TryEmitDropColumn(SqlWriter writer, TableInfo table, SchemaColumn column)
            => canDropColumn && inner.TryEmitDropColumn(writer, table, column);
    }
}
