using System.ComponentModel.DataAnnotations.Schema;
using System.Data.Common;
using System.Globalization;
using System.Text;
using QuickSql.Metadata;
using QuickSql.Metadata.Fluent;
using QuickSql.Providers;
using QuickSql.Sql;
using QuickSql.Values;
using Xunit;

namespace QuickSql.Tests.Integration;

/// <summary>DbContext.OnModelCreating 的会话模型必须贯穿读侧补载与 SaveChanges 写侧。</summary>
public sealed class ContextModelPathTests
{
    const string GlobalParent = "QuickSqlCtxGlobalParent";
    const string GlobalChild = "QuickSqlCtxGlobalChild";
    const string MappedChild = "QuickSqlCtxMappedChild";
    const string GlobalCollectionParent = "QuickSqlCtxGlobalCollectionParent";
    const string GlobalCollectionChild = "QuickSqlCtxGlobalCollectionChild";
    const string MappedCollectionChild = "QuickSqlCtxMappedCollectionChild";
    const string GlobalItem = "QuickSqlCtxGlobalItem";
    const string MappedItem = "QuickSqlCtxMappedItemUnique";
    const string GlobalKeyItem = "QuickSqlCtxGlobalKeyItem";
    const string MappedKeyItem = "QuickSqlCtxMappedKeyItem";

    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static QuickSqlOrm Orm => Database.Orm;

    [Fact]
    public async Task Load_reference_navigation_uses_the_context_table()
    {
        Database.Ready();
        Database.EnsureTable(typeof(ContextParent));
        Database.EnsureTable(typeof(ContextChild));
        using var context = new RenamingContext(Orm);
        EnsureMappedTable<ContextChild>(context);
        Clear(GlobalParent, GlobalChild, MappedChild);

        Database.Execute($"INSERT INTO [{GlobalParent}] ([Id], [ChildId]) VALUES (@Id, @ChildId)", ("@Id", 1), ("@ChildId", 1));
        Database.Execute($"INSERT INTO [{GlobalChild}] ([Id], [Name]) VALUES (@Id, @Name)", ("@Id", 1), ("@Name", "global"));
        Database.Execute($"INSERT INTO [{MappedChild}] ([Id], [Name]) VALUES (@Id, @Name)", ("@Id", 1), ("@Name", "context"));

        var parent = new ContextParent { Id = 1, ChildId = 1 };
        context.Attach(parent);
        context.Set<ContextParent>().Load(p => p.Child!);

        Assert.NotNull(parent.Child);
        Assert.Equal("context", parent.Child.Name);
    }

    [Fact]
    public async Task Load_collection_navigation_uses_the_context_table()
    {
        Database.Ready();
        Database.EnsureTable(typeof(ContextCollectionParent));
        Database.EnsureTable(typeof(ContextCollectionChild));
        using var context = new RenamingContext(Orm);
        EnsureMappedTable<ContextCollectionChild>(context);
        Clear(GlobalCollectionParent, GlobalCollectionChild, MappedCollectionChild);

        Database.Execute($"INSERT INTO [{GlobalCollectionParent}] ([Id]) VALUES (@Id)", ("@Id", 1));
        Database.Execute($"INSERT INTO [{GlobalCollectionChild}] ([Id], [ContextCollectionParentId], [Name]) VALUES (@Id, @ContextCollectionParentId, @Name)", ("@Id", 1), ("@ContextCollectionParentId", 1), ("@Name", "global"));
        Database.Execute($"INSERT INTO [{MappedCollectionChild}] ([Id], [ContextCollectionParentId], [Name]) VALUES (@Id, @ContextCollectionParentId, @Name)", ("@Id", 1), ("@ContextCollectionParentId", 1), ("@Name", "context"));

        var parent = new ContextCollectionParent { Id = 1 };
        context.Attach(parent);
        context.Set<ContextCollectionParent>().Load(p => p.Children!);

        Assert.NotNull(parent.Children);
        Assert.Equal("context", Assert.Single(parent.Children).Name);
    }

    [Fact]
    public async Task Load_reference_navigation_applies_global_filters()
    {
        Database.Ready();
        Database.EnsureTable(typeof(ContextParent));
        Database.EnsureTable(typeof(ContextChild));
        var orm = new QuickSqlOrm(new QuickSqlOrmOptions
        {
            Provider = Database.Provider,
            ConnectionString = Database.ConnectionString,
        });
        orm.Filters.Add<ContextChild>(c => c.Name != "hidden");
        using var context = new RenamingContext(orm);
        EnsureMappedTable<ContextChild>(context);
        Clear(GlobalParent, GlobalChild, MappedChild);

        Database.Execute($"INSERT INTO [{GlobalChild}] ([Id], [Name]) VALUES (@Id, @Name)", ("@Id", 1), ("@Name", "hidden"));
        Database.Execute($"INSERT INTO [{MappedChild}] ([Id], [Name]) VALUES (@Id, @Name)", ("@Id", 1), ("@Name", "context-visible"));
        Database.Execute($"INSERT INTO [{MappedChild}] ([Id], [Name]) VALUES (@Id, @Name)", ("@Id", 2), ("@Name", "hidden"));
        var visibleParent = new ContextParent { Id = 1, ChildId = 1 };
        var hiddenParent = new ContextParent { Id = 2, ChildId = 2 };
        context.Attach(visibleParent);
        context.Attach(hiddenParent);

        context.Set<ContextParent>().Load(p => p.Child!);

        Assert.NotNull(visibleParent.Child);
        Assert.Equal("context-visible", visibleParent.Child.Name);
        Assert.Null(hiddenParent.Child);
    }

    [Fact]
    public async Task Load_collection_navigation_applies_global_filters()
    {
        Database.Ready();
        Database.EnsureTable(typeof(ContextCollectionParent));
        Database.EnsureTable(typeof(ContextCollectionChild));
        var orm = new QuickSqlOrm(new QuickSqlOrmOptions
        {
            Provider = Database.Provider,
            ConnectionString = Database.ConnectionString,
        });
        orm.Filters.Add<ContextCollectionChild>(c => c.Name != "hidden");
        using var context = new RenamingContext(orm);
        EnsureMappedTable<ContextCollectionChild>(context);
        Clear(GlobalCollectionParent, GlobalCollectionChild, MappedCollectionChild);

        Database.Execute($"INSERT INTO [{GlobalCollectionParent}] ([Id]) VALUES (1)");
        Database.Execute($"INSERT INTO [{GlobalCollectionChild}] ([Id], [ContextCollectionParentId], [Name]) VALUES (@Id, @ParentId, @Name)", ("@Id", 1), ("@ParentId", 1), ("@Name", "global-visible"));
        Database.Execute($"INSERT INTO [{GlobalCollectionChild}] ([Id], [ContextCollectionParentId], [Name]) VALUES (@Id, @ParentId, @Name)", ("@Id", 2), ("@ParentId", 1), ("@Name", "hidden"));
        Database.Execute($"INSERT INTO [{MappedCollectionChild}] ([Id], [ContextCollectionParentId], [Name]) VALUES (@Id, @ParentId, @Name)", ("@Id", 1), ("@ParentId", 1), ("@Name", "context-visible"));
        Database.Execute($"INSERT INTO [{MappedCollectionChild}] ([Id], [ContextCollectionParentId], [Name]) VALUES (@Id, @ParentId, @Name)", ("@Id", 2), ("@ParentId", 1), ("@Name", "hidden"));
        var parent = new ContextCollectionParent { Id = 1 };
        context.Attach(parent);

        context.Set<ContextCollectionParent>().Load(p => p.Children!);

        Assert.NotNull(parent.Children);
        Assert.Equal("context-visible", Assert.Single(parent.Children).Name);
    }

    [Fact]
    public async Task IncludeMany_uses_the_context_child_table()
    {
        Database.Ready();
        Database.EnsureTable(typeof(ContextCollectionParent));
        Database.EnsureTable(typeof(ContextCollectionChild));
        using var context = new RenamingContext(Orm);
        EnsureMappedTable<ContextCollectionChild>(context);
        Clear(GlobalCollectionParent, GlobalCollectionChild, MappedCollectionChild);

        Database.Execute($"INSERT INTO [{GlobalCollectionParent}] ([Id]) VALUES (@Id)", ("@Id", 1));
        Database.Execute($"INSERT INTO [{GlobalCollectionChild}] ([Id], [ContextCollectionParentId], [Name]) VALUES (@Id, @ContextCollectionParentId, @Name)", ("@Id", 1), ("@ContextCollectionParentId", 1), ("@Name", "global"));
        Database.Execute($"INSERT INTO [{MappedCollectionChild}] ([Id], [ContextCollectionParentId], [Name]) VALUES (@Id, @ContextCollectionParentId, @Name)", ("@Id", 1), ("@ContextCollectionParentId", 1), ("@Name", "context"));

        var rows = await context.Set<ContextCollectionParent>()
            .IncludeMany(p => p.Children!)
            .ToListAsync(Ct);

        var parent = Assert.Single(rows);
        Assert.NotNull(parent.Children);
        Assert.Equal("context", Assert.Single(parent.Children).Name);
    }

    [Fact]
    public async Task Collection_navigation_subqueries_use_the_context_child_table()
    {
        Database.Ready();
        Database.EnsureTable(typeof(ContextCollectionParent));
        Database.EnsureTable(typeof(ContextCollectionChild));
        using var context = new RenamingContext(Orm);
        EnsureMappedTable<ContextCollectionChild>(context);
        Clear(GlobalCollectionParent, GlobalCollectionChild, MappedCollectionChild);

        Database.Execute($"INSERT INTO [{GlobalCollectionParent}] ([Id]) VALUES (1)");
        Database.Execute($"INSERT INTO [{GlobalCollectionParent}] ([Id]) VALUES (2)");
        Database.Execute($"INSERT INTO [{GlobalCollectionChild}] ([Id], [ContextCollectionParentId], [Name]) VALUES (@Id, @ParentId, @Name)", ("@Id", 1), ("@ParentId", 1), ("@Name", "global"));
        Database.Execute($"INSERT INTO [{MappedCollectionChild}] ([Id], [ContextCollectionParentId], [Name]) VALUES (@Id, @ParentId, @Name)", ("@Id", 2), ("@ParentId", 2), ("@Name", "context"));

        var anyRows = await context.Set<ContextCollectionParent>()
            .Where(p => p.Children!.Any())
            .ToListAsync(Ct);
        var countRows = await context.Set<ContextCollectionParent>()
            .Where(p => p.Children!.Count() > 0)
            .ToListAsync(Ct);

        Assert.Equal(2, Assert.Single(anyRows).Id);
        Assert.Equal(2, Assert.Single(countRows).Id);
    }

    [Fact]
    public async Task Global_filter_collection_subquery_uses_the_context_child_table()
    {
        Database.Ready();
        Database.EnsureTable(typeof(ContextCollectionParent));
        Database.EnsureTable(typeof(ContextCollectionChild));
        var orm = new QuickSqlOrm(new QuickSqlOrmOptions
        {
            Provider = Database.Provider,
            ConnectionString = Database.ConnectionString,
        });
        orm.Filters.Add<ContextCollectionParent>(p => p.Children!.Any());
        using var context = new RenamingContext(orm);
        EnsureMappedTable<ContextCollectionChild>(context);
        Clear(GlobalCollectionParent, GlobalCollectionChild, MappedCollectionChild);

        Database.Execute($"INSERT INTO [{GlobalCollectionParent}] ([Id]) VALUES (1)");
        Database.Execute($"INSERT INTO [{GlobalCollectionParent}] ([Id]) VALUES (2)");
        Database.Execute($"INSERT INTO [{GlobalCollectionChild}] ([Id], [ContextCollectionParentId], [Name]) VALUES (@Id, @ParentId, @Name)", ("@Id", 1), ("@ParentId", 1), ("@Name", "global"));
        Database.Execute($"INSERT INTO [{MappedCollectionChild}] ([Id], [ContextCollectionParentId], [Name]) VALUES (@Id, @ParentId, @Name)", ("@Id", 2), ("@ParentId", 2), ("@Name", "context"));

        var rows = await context.Set<ContextCollectionParent>().ToListAsync(Ct);

        Assert.Equal(2, Assert.Single(rows).Id);
    }

    [Fact]
    public async Task SaveChanges_insert_update_delete_use_the_context_table_and_columns()
    {
        Database.Ready();
        Database.EnsureTable(typeof(ContextItem));
        using var context = new RenamingContext(Orm);
        EnsureMappedTable<ContextItem>(context);
        Clear(GlobalItem, MappedItem);

        var item = new ContextItem { Name = "inserted" };
        context.Add(item);
        await context.SaveChangesAsync(Ct);

        Assert.True(item.Id > 0);
        Assert.Equal(0, Count(GlobalItem));
        Assert.Equal(1, Count(MappedItem));
        Assert.Equal("inserted", Scalar($"SELECT [ItemName] AS Value FROM [{MappedItem}]"));

        item.Name = "updated";
        await context.SaveChangesAsync(Ct);
        Assert.Equal("updated", Scalar($"SELECT [ItemName] AS Value FROM [{MappedItem}]"));

        context.Remove(item);
        await context.SaveChangesAsync(Ct);
        Assert.Equal(0, Count(MappedItem));
    }

    [Fact]
    public async Task SaveChanges_insert_respects_the_application_key_option()
    {
        Database.Ready();
        Database.EnsureTable(typeof(ContextKeyItem));
        var orm = new QuickSqlOrm(new QuickSqlOrmOptions
        {
            Provider = Database.Provider,
            ConnectionString = Database.ConnectionString,
            IntegralPrimaryKeyAutoIncrement = false,
        });
        using var context = new RenamingContext(orm);
        EnsureMappedTable<ContextKeyItem>(context);
        Clear(GlobalKeyItem, MappedKeyItem);

        var item = new ContextKeyItem { Id = 123, Name = "app-key" };
        context.Add(item);
        await context.SaveChangesAsync(Ct);

        Assert.Equal(0, Count(GlobalKeyItem));
        Assert.Equal(1, Count(MappedKeyItem));
        var row = Assert.Single(Database.Rows($"SELECT [Id], [Name] FROM [{MappedKeyItem}]"));
        Assert.Equal("123", row["Id"]);
        Assert.Equal("app-key", row["Name"]);
    }

    [Fact]
    public async Task Unique_constraint_columns_use_the_context_contract()
    {
        Assert.SkipUnless(Database.Family is not Database.Target.Xugu,
            "完整性异常分类当前只在 sqlserver/postgresql/mysql/sqlite 四族实现；虚谷未接，本用例无法验证约束列回查。");
        Database.Ready();
        Database.EnsureTable(typeof(ContextItem));
        using var context = new RenamingContext(Orm);
        EnsureMappedTable<ContextItem>(context);
        var constraintName = context.Set<ContextItem>().Explain().Ast.From!.Ref.Contract!
            .Indexes.Single().Name;
        Clear(GlobalItem, MappedItem);

        var provider = new NamedConstraintProvider(Database.Provider, constraintName);
        var orm = new QuickSqlOrm(new QuickSqlOrmOptions
        {
            Provider = provider,
            ConnectionString = Database.ConnectionString,
        });
        using var writing = new RenamingContext(orm);
        writing.Add(new ContextItem { Name = "duplicate" });
        await writing.SaveChangesAsync(Ct);
        writing.Add(new ContextItem { Name = "duplicate" });

        var error = await Assert.ThrowsAsync<UniqueConstraintException>(async () => await writing.SaveChangesAsync(Ct));
        Assert.Equal(["ItemName"], error.Columns);
    }

    static void EnsureMappedTable<T>(DbContext context) where T : class
    {
        var contract = context.Set<T>().Explain().Ast.From!.Ref.Contract!;
        if (Database.HasTable(contract.Table))
            return;

        var writer = new SqlWriter(new StringBuilder(), Orm.Provider.Dialect.ParameterPrefix);
        Orm.Provider.CodeFirst.EmitCreateTable(writer, contract);

        using var connection = Orm.Provider.Connectors.CreateConnection(Database.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = writer.ToSqlString();
        command.ExecuteNonQuery();
    }

    static void Clear(params string[] tables)
    {
        foreach (var table in tables)
            Database.Execute($"DELETE FROM [{table}]");
    }

    static int Count(string table)
        => Convert.ToInt32(Assert.Single(Database.Rows($"SELECT COUNT(*) AS Cnt FROM [{table}]"))["Cnt"], CultureInfo.InvariantCulture);

    static string Scalar(string sql)
        => Assert.Single(Database.Rows(sql))["Value"];

    sealed class NamedConstraintProvider(IDbProvider inner, string constraintName) : IDbProvider
    {
        public DbKind Kind => inner.Kind;
        public DbCapabilities Capabilities => inner.Capabilities;
        public IConnectorFactory Connectors => inner.Connectors;
        public ISqlDialect Dialect => inner.Dialect;
        public ITypeMap Types => inner.Types;
        public IValueBinder Values => inner.Values;
        public IExpressionRules Expressions => inner.Expressions;
        public ICodeFirstDialect CodeFirst => inner.CodeFirst;
        public ISchemaReader Schema => inner.Schema;
        public IKeyStrategy Keys => inner.Keys;
        public IConcurrencyStrategy Concurrency => inner.Concurrency;
        public IChangeGuard ChangeGuard => inner.ChangeGuard;
        public IBulkStrategy? Bulk => inner.Bulk;
        public bool CanCreateDatabase => inner.CanCreateDatabase;

        public Task EnsureDatabaseExistsAsync(string connectionString, CancellationToken ct = default)
            => inner.EnsureDatabaseExistsAsync(connectionString, ct);

        public IntegrityViolation? ClassifyIntegrityError(DbException error)
        {
            var violation = inner.ClassifyIntegrityError(error);
            return violation is { Kind: IntegrityKind.Unique }
                ? new IntegrityViolation(IntegrityKind.Unique, constraintName)
                : violation;
        }
    }

    public sealed class RenamingContext(QuickSqlOrm orm) : DbContext(orm)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<ContextChild>().ToTable(MappedChild);
            modelBuilder.Entity<ContextCollectionChild>().ToTable(MappedCollectionChild);
            modelBuilder.Entity<ContextItem>(e =>
            {
                e.ToTable(MappedItem);
                e.Property(i => i.Name).HasColumnName("ItemName");
            });
            modelBuilder.Entity<ContextKeyItem>().ToTable(MappedKeyItem);
        }
    }

    [Table(GlobalParent)]
    public sealed class ContextParent
    {
        [QuickColumn(IsPrimary = TriState.Yes, IsIdentity = TriState.No)]
        public int Id { get; set; }
        public int ChildId { get; set; }
        public ContextChild? Child { get; set; }
    }

    [Table(GlobalChild)]
    public sealed class ContextChild
    {
        [QuickColumn(IsPrimary = TriState.Yes, IsIdentity = TriState.No)]
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    [Table(GlobalCollectionParent)]
    public sealed class ContextCollectionParent
    {
        [QuickColumn(IsPrimary = TriState.Yes, IsIdentity = TriState.No)]
        public int Id { get; set; }
        public List<ContextCollectionChild>? Children { get; set; }
    }

    [Table(GlobalCollectionChild)]
    public sealed class ContextCollectionChild
    {
        [QuickColumn(IsPrimary = TriState.Yes, IsIdentity = TriState.No)]
        public int Id { get; set; }
        public int ContextCollectionParentId { get; set; }
        public string Name { get; set; } = "";
    }

    [Table(GlobalItem)]
    [Index(nameof(ContextItem.Name), IsUnique = true)]
    public sealed class ContextItem
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }

    [Table(GlobalKeyItem)]
    public sealed class ContextKeyItem
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
    }
}
