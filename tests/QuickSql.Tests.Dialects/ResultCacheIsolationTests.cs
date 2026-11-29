using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using QuickSql.Aop;
using QuickSql.Metadata;
using QuickSql.Metadata.Fluent;
using QuickSql.Providers;
using QuickSql.Query;
using QuickSql.Schema;
using QuickSql.Sql;
using QuickSql.TestInfra;
using QuickSql.Values;
using Xunit;

namespace QuickSql.Tests.Dialects;

public sealed class ResultCacheIsolationTests
{
    [Fact]
    public async Task Same_caller_key_separates_parameters_and_returns_an_independent_list()
    {
        var cache = new RecordingCache();
        var probe = new ReadProbe();
        var orm = BuildOrm(cache, probe);
        var firstQuery = orm.Select<Order>()
            .Where(o => o.CustomerId == 11)
            .Select(o => o.CustomerId)
            .WithCache("same", TimeSpan.FromMinutes(1));

        var first = await firstQuery.ToListAsync(TestContext.Current.CancellationToken);
        var other = await orm.Select<Order>()
            .Where(o => o.CustomerId == 22)
            .Select(o => o.CustomerId)
            .WithCache("same", TimeSpan.FromMinutes(1))
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal([11], first);
        Assert.Equal([22], other);
        Assert.Equal(2, probe.Sends);

        first.Clear();
        var hit = await firstQuery.ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal([11], hit);
        Assert.Equal(2, probe.Sends);
        Assert.Equal(2, cache.Items.Count);
    }

    [Fact]
    public async Task Same_caller_key_separates_projection_and_paging_shapes()
    {
        var cache = new RecordingCache();
        var probe = new ReadProbe();
        var orm = BuildOrm(cache, probe);

        var id = await orm.Select<Order>().Select(o => o.CustomerId)
            .WithCache("shape", TimeSpan.FromMinutes(1)).ToListAsync(TestContext.Current.CancellationToken);
        var amount = await orm.Select<Order>().Select(o => o.Amount)
            .WithCache("shape", TimeSpan.FromMinutes(1)).ToListAsync(TestContext.Current.CancellationToken);
        var one = await orm.Select<Order>().OrderBy(o => o.Id).Take(1)
            .WithCache("shape", TimeSpan.FromMinutes(1)).ToListAsync(TestContext.Current.CancellationToken);
        var two = await orm.Select<Order>().OrderBy(o => o.Id).Take(2)
            .WithCache("shape", TimeSpan.FromMinutes(1)).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal([7], id);
        Assert.Equal([7.5m], amount);
        Assert.Single(one);
        Assert.Single(two);
        Assert.Equal(4, probe.Sends);
        Assert.Equal(4, cache.Items.Count);
    }

    [Fact]
    public async Task The_same_cached_chain_rereads_global_filter_values()
    {
        var cache = new RecordingCache();
        var probe = new ReadProbe();
        var orm = BuildOrm(cache, probe);
        var tenant = 7;

        orm.Filters.Add<Order>(o => o.CustomerId == tenant);

        var query = orm.Select<Order>().Select(o => o.CustomerId)
            .WithCache("tenant", TimeSpan.FromMinutes(1));

        Assert.Equal([7], await query.ToListAsync(TestContext.Current.CancellationToken));

        tenant = 8;

        Assert.Equal([8], await query.ToListAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, probe.Sends);
        Assert.Equal(2, cache.Items.Count);
    }

    [Fact]
    public async Task Include_many_child_filters_are_fresh_in_each_execution()
    {
        var cache = new RecordingCache();
        var probe = new ReadProbe();
        var orm = BuildOrm(cache, probe);
        var tenant = 7;

        orm.Filters.Add<ShelfSlot>(s => s.RackKey == tenant);

        var query = orm.Select<Rack>().IncludeMany(r => r.Slots!);

        var first = await query.ToListAsync(TestContext.Current.CancellationToken);

        tenant = 8;

        var second = await query.ToListAsync(TestContext.Current.CancellationToken);

        Assert.Single(first);
        Assert.Single(first[0].Slots!);
        Assert.Single(second);
        Assert.Single(second[0].Slots!);
        Assert.Equal(4, probe.Sends);
        Assert.Contains("WHERE [t0].[RackKey] IN (@p0) AND [t0].[RackKey] = @p1", probe.Statements[1]);
        Assert.Contains("WHERE [t0].[RackKey] IN (@p0) AND [t0].[RackKey] = @p1", probe.Statements[3]);
        Assert.Equal([7, 7], probe.Values[1]);
        Assert.Equal([7, 8], probe.Values[3]);
    }

    [Fact]
    public async Task Cached_include_many_rereads_child_filter_values()
    {
        var cache = new RecordingCache();
        var probe = new ReadProbe();
        var orm = BuildOrm(cache, probe);
        var tenant = 7;

        orm.Filters.Add<ShelfSlot>(s => s.RackKey == tenant);

        var query = orm.Select<Rack>().IncludeMany(r => r.Slots!)
            .WithCache("include-many-tenant", TimeSpan.FromMinutes(1));

        Assert.Single(await query.ToListAsync(TestContext.Current.CancellationToken));

        tenant = 8;

        Assert.Single(await query.ToListAsync(TestContext.Current.CancellationToken));
        Assert.Equal(4, probe.Sends);
        Assert.Equal(2, cache.Items.Count);
        Assert.Equal([7, 7], probe.Values[1]);
        Assert.Equal([7, 8], probe.Values[3]);

        tenant = 7;

        Assert.Single(await query.ToListAsync(TestContext.Current.CancellationToken));
        Assert.Equal(4, probe.Sends);
    }

    [Fact]
    public async Task Cached_split_include_rereads_child_filter_values()
    {
        var cache = new RecordingCache();
        var probe = new ReadProbe();
        var orm = BuildOrm(cache, probe);
        var tenant = 7;

        orm.Filters.Add<Customer>(c => c.Id == tenant);

        var query = orm.Select<Order>().Include(o => o.Customer).AsSplitQuery()
            .WithCache("split-include-tenant", TimeSpan.FromMinutes(1));

        Assert.Single(await query.ToListAsync(TestContext.Current.CancellationToken));

        tenant = 8;

        Assert.Single(await query.ToListAsync(TestContext.Current.CancellationToken));
        Assert.Equal(4, probe.Sends);
        Assert.Equal(2, cache.Items.Count);
        Assert.Equal([7, 7], probe.Values[1]);
        Assert.Equal([7, 8], probe.Values[3]);
    }

    [Fact]
    public async Task A_shared_cache_separates_equal_SQL_from_different_data_sources()
    {
        var cache = new RecordingCache();
        var probe = new ReadProbe();
        var firstOrm = BuildOrm(cache, probe, "Server=first;Database=QuickSql;");
        var secondOrm = BuildOrm(cache, probe, "Server=second;Database=QuickSql;");

        await firstOrm.Select<Order>().Select(o => o.CustomerId)
            .WithCache("data-source", TimeSpan.FromMinutes(1)).ToListAsync(TestContext.Current.CancellationToken);
        await secondOrm.Select<Order>().Select(o => o.CustomerId)
            .WithCache("data-source", TimeSpan.FromMinutes(1)).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, probe.Sends);
        Assert.Equal(2, cache.Items.Count);
    }

    [Fact]
    public async Task A_shared_cache_separates_split_include_relationship_mappings()
    {
        var cache = new RecordingCache();
        var probe = new ReadProbe();
        var firstOrm = BuildOrm(cache, probe);
        var reflected = new EntitySchemaRegistry(new ContractResolver(SqlServer.Provider(SqlServer.NoDriverFactory.Instance)));
        var secondOrm = BuildOrm(cache, probe, schemas: new ContractOverrideRegistry(reflected, typeof(Order), contract =>
        {
            var relationships = contract.Relationships.Select(relationship => relationship.MemberName == "Customer"
                ? relationship with { MemberNames = ["State"], ColumnNames = ["State"] }
                : relationship).ToArray();

            return new EntityContract(contract.ClrType, contract.Table, contract.Columns, contract.Indexes,
                relationships, contract.Collections, contract.SkipIndexes, contract.Stable);
        }));

        await firstOrm.Select<Order>().Include(o => o.Customer).AsSplitQuery()
            .WithCache("split-relationship", TimeSpan.FromMinutes(1)).ToListAsync(TestContext.Current.CancellationToken);
        await secondOrm.Select<Order>().Include(o => o.Customer).AsSplitQuery()
            .WithCache("split-relationship", TimeSpan.FromMinutes(1)).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(probe.Statements[0], probe.Statements[2]);
        Assert.Equal(4, probe.Sends);
        Assert.Equal(2, cache.Items.Count);
    }

    [Fact]
    public async Task A_shared_cache_separates_split_include_target_table_mappings()
    {
        var cache = new RecordingCache();
        var probe = new ReadProbe();
        var firstOrm = BuildOrm(cache, probe, model: CustomerTable("QuickSqlCustomer"));
        var secondOrm = BuildOrm(cache, probe, model: CustomerTable("QuickSqlCustomerArchive"));

        await firstOrm.Select<Order>().Include(o => o.Customer).AsSplitQuery()
            .WithCache("split-target-table", TimeSpan.FromMinutes(1)).ToListAsync(TestContext.Current.CancellationToken);
        await secondOrm.Select<Order>().Include(o => o.Customer).AsSplitQuery()
            .WithCache("split-target-table", TimeSpan.FromMinutes(1)).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(probe.Statements[0], probe.Statements[2]);
        Assert.NotEqual(probe.Statements[1], probe.Statements[3]);
        Assert.Equal(4, probe.Sends);
        Assert.Equal(2, cache.Items.Count);
    }

    [Fact]
    public async Task A_shared_cache_separates_include_many_child_table_mappings()
    {
        var cache = new RecordingCache();
        var probe = new ReadProbe();
        var firstModel = new ModelConfiguration();
        var secondModel = new ModelConfiguration();
        firstModel.Entity<ShelfSlot>().ToTable("QuickSqlShelfSlot");
        secondModel.Entity<ShelfSlot>().ToTable("QuickSqlShelfSlotArchive");
        var firstOrm = BuildOrm(cache, probe, model: firstModel);
        var secondOrm = BuildOrm(cache, probe, model: secondModel);

        await firstOrm.Select<Rack>().IncludeMany(r => r.Slots!)
            .WithCache("include-many-child-table", TimeSpan.FromMinutes(1)).ToListAsync(TestContext.Current.CancellationToken);
        await secondOrm.Select<Rack>().IncludeMany(r => r.Slots!)
            .WithCache("include-many-child-table", TimeSpan.FromMinutes(1)).ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(probe.Statements[0], probe.Statements[2]);
        Assert.NotEqual(probe.Statements[1], probe.Statements[3]);
        Assert.Equal(4, probe.Sends);
        Assert.Equal(2, cache.Items.Count);
    }

    [Fact]
    public async Task Split_include_child_filters_are_applied_and_can_be_ignored()
    {
        var cache = new RecordingCache();
        var probe = new ReadProbe();
        var orm = BuildOrm(cache, probe);

        orm.Filters.Add<Customer>(c => c.City != null);

        var rows = await orm.Select<Order>().Include(o => o.Customer).AsSplitQuery()
            .ToListAsync(TestContext.Current.CancellationToken);
        var ignored = await orm.Select<Order>().Include(o => o.Customer).AsSplitQuery()
            .IgnoreQueryFilters().ToListAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(Assert.Single(rows).Customer);
        Assert.NotNull(Assert.Single(ignored).Customer);
        Assert.Contains("WHERE [t0].[Id] IN (@p0) AND [t0].[City] IS NOT NULL", probe.Statements[1]);
        Assert.Contains("WHERE [t0].[Id] IN (@p0)", probe.Statements[3]);
        Assert.DoesNotContain("City", probe.Statements[3][probe.Statements[3].IndexOf(" WHERE ", StringComparison.Ordinal)..], StringComparison.Ordinal);
    }

    [Fact]
    public void A_mandatory_include_many_child_filter_refuses_ignore_before_execution()
    {
        var orm = BuildOrm(new RecordingCache(), new ReadProbe());

        orm.Filters.Add<ShelfSlot>(s => s.RackKey == 7, mandatory: true);

        var failure = Assert.Throws<QuickSqlException>(
            () => orm.Select<Rack>().IncludeMany(r => r.Slots!).IgnoreQueryFilters().ToSql());

        Assert.Contains("mandatory", failure.Message, StringComparison.Ordinal);
        Assert.Contains("ShelfSlot", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_mandatory_include_many_reference_filter_refuses_ignore_before_execution()
    {
        var orm = BuildOrm(new RecordingCache(), new ReadProbe());

        orm.Filters.Add<IncludeReferenceTarget>(t => t.Label != null, mandatory: true);

        var failure = Assert.Throws<QuickSqlException>(
            () => orm.Select<IncludeReferenceRoot>()
                .IncludeMany(r => r.Children!)
                .ThenInclude(c => c.Target!)
                .IgnoreQueryFilters()
                .ToSql());

        Assert.Contains("mandatory", failure.Message, StringComparison.Ordinal);
        Assert.Contains("IncludeReferenceTarget", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tracking_queries_bypass_result_cache()
    {
        var cache = new RecordingCache();
        var probe = new ReadProbe();
        var orm = BuildOrm(cache, probe);
        await using var db = orm.CreateDbContext<CacheContext>();
        var query = db.Set<Order>().Where(o => o.CustomerId == 7)
            .WithCache("tracked", TimeSpan.FromMinutes(1));

        await query.ToListAsync(TestContext.Current.CancellationToken);
        await query.ToListAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, probe.Sends);
        Assert.Empty(cache.Items);
    }

    static QuickSqlOrm BuildOrm(RecordingCache cache, ReadProbe probe, string? connectionString = null,
        ModelConfiguration? model = null, IEntitySchemaRegistry? schemas = null)
    {
        var options = new QuickSqlOrmOptions
        {
            Provider = new ProbeProvider(SqlServer.Provider(SqlServer.NoDriverFactory.Instance), probe),
            ConnectionString = connectionString ?? SqlServer.OfflineConnectionString,
            Model = model,
            Aop = new QuickSqlAop { Cache = cache },
        };

        return schemas is null ? new QuickSqlOrm(options) : new QuickSqlOrm(options, schemas);
    }

    static ModelConfiguration CustomerTable(string name)
    {
        var model = new ModelConfiguration();
        model.Entity<Customer>().ToTable(name);
        return model;
    }

    public sealed class CacheContext(QuickSqlOrm orm) : DbContext(orm);

    sealed class ContractOverrideRegistry(IEntitySchemaRegistry inner, Type overriddenType,
        Func<EntityContract, EntityContract> overrideContract) : IEntitySchemaRegistry
    {
        public IEntityTypeSchema<T> Schema<T>() where T : class => inner.Schema<T>();
        public IEntityValidator<T> Validator<T>() where T : class => inner.Validator<T>();
        public EntityContract Contract<T>() where T : class => Contract(typeof(T));

        public EntityContract Contract(Type clrType)
            => clrType == overriddenType ? overrideContract(inner.Contract(clrType)) : inner.Contract(clrType);

        public Func<DbDataReader, ReadPlan, object> ReadDelegate(Type clrType) => inner.ReadDelegate(clrType);
        public IBoxedEntityAccessor Accessors(Type clrType) => inner.Accessors(clrType);
        public IReadOnlyCollection<Type> RegisteredTypes => inner.RegisteredTypes;
    }

    sealed class RecordingCache : ICacheAdapter
    {
        public Dictionary<(string Key, Type Type), object> Items { get; } = [];

        public bool TryGet<T>(string key, out T? value)
        {
            if (Items.TryGetValue((key, typeof(T)), out var stored))
            {
                value = (T)stored;
                return true;
            }

            value = default;
            return false;
        }

        public void Set<T>(string key, T value, TimeSpan ttl) => Items[(key, typeof(T))] = value!;
    }

    sealed class ReadProbe
    {
        public int Sends { get; private set; }
        public List<string> Statements { get; } = [];
        public List<object?[]> Values { get; } = [];

        public void Sent(string sql, IEnumerable<ProbeParameter> parameters)
        {
            Sends++;
            Statements.Add(sql);
            Values.Add(parameters.Select(p => p.Value).ToArray());
        }
    }

    sealed class ProbeProvider(IDbProvider inner, ReadProbe probe) : IDbProvider
    {
        public DbKind Kind => inner.Kind;
        public DbCapabilities Capabilities => inner.Capabilities;
        public IConnectorFactory Connectors { get; } = new ProbeConnectors(probe);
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
    }

    sealed class ProbeConnectors(ReadProbe probe) : IConnectorFactory
    {
        public DbConnection CreateConnection(string connectionString) => new ProbeConnection(probe);
        public DbCommand CreateCommand(DbConnection connection) => new ProbeCommand(probe, connection);
        public bool TryEnsureLoaded(out string? failure)
        {
            failure = null;
            return true;
        }
    }

    sealed class ProbeConnection(ReadProbe probe) : DbConnection
    {
        ConnectionState _state;

        [AllowNull] public override string ConnectionString { get; set; } = SqlServer.OfflineConnectionString;
        public override string Database => "cache-probe";
        public override string DataSource => "probe";
        public override string ServerVersion => "0";
        public override ConnectionState State => _state;
        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
        public override void Close() => _state = ConnectionState.Closed;
        public override void Open() => _state = ConnectionState.Open;
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => new ProbeCommand(probe, this);
    }

    sealed class ProbeCommand(ReadProbe probe, DbConnection connection) : DbCommand
    {
        ProbeParameters? _parameters;

        [AllowNull] public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; } = CommandType.Text;
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get => connection; set => throw new NotSupportedException(); }
        protected override DbTransaction? DbTransaction { get; set; }
        protected override DbParameterCollection DbParameterCollection => _parameters ??= new ProbeParameters();
        public override void Cancel() { }
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new ProbeParameter();
        public override int ExecuteNonQuery() => throw new NotSupportedException();
        public override object? ExecuteScalar() => throw new NotSupportedException();

        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
            => Task.FromResult(Read());

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => Read();

        DbDataReader Read()
        {
            probe.Sent(CommandText, _parameters?.Items ?? []);
            var table = new DataTable();
            var id = Convert.ToInt32(_parameters?.Items.FirstOrDefault()?.Value ?? 7);

            if (CommandText.Contains("FROM [QuickSqlStorageRack]", StringComparison.Ordinal))
            {
                table.Columns.Add("Id", typeof(int));
                table.Columns.Add("Label", typeof(string));
                table.Rows.Add(id, "rack");
            }
            else if (CommandText.Contains("FROM [QuickSqlShelfSlot", StringComparison.Ordinal))
            {
                table.Columns.Add("Id", typeof(int));
                table.Columns.Add("RackKey", typeof(int));
                table.Columns.Add("Bin", typeof(string));
                table.Rows.Add(71, id, "A-01");
            }
            else if (CommandText.Contains("FROM [QuickSqlCustomer", StringComparison.Ordinal))
            {
                table.Columns.Add("Id", typeof(int));
                table.Columns.Add("Name", typeof(string));
                table.Columns.Add("City", typeof(string));
                table.Columns.Add("Remark", typeof(string));
                table.Rows.Add(id, "customer", "上海", "cache");
            }
            else if (CommandText.StartsWith("SELECT [t0].[Amount]", StringComparison.Ordinal))
            {
                table.Columns.Add("Amount", typeof(decimal));
                table.Rows.Add(id + 0.5m);
            }
            else if (CommandText.StartsWith("SELECT [t0].[CustomerId]", StringComparison.Ordinal))
            {
                table.Columns.Add("CustomerId", typeof(int));
                table.Rows.Add(id);
            }
            else
            {
                table.Columns.Add("Id", typeof(int));
                table.Columns.Add("CustomerName", typeof(string));
                table.Columns.Add("CustomerId", typeof(int));
                table.Columns.Add("Amount", typeof(decimal));
                table.Columns.Add("State", typeof(int));
                table.Columns.Add("CreatedAt", typeof(DateTime));
                table.Columns.Add("PaidAt", typeof(DateTime));
                table.Columns.Add("Note", typeof(string));
                table.Rows.Add(id, "cache", id, id + 0.5m, (int)OrderState.Paid, new DateTime(2026, 1, 1), DBNull.Value, "cache");
            }

            return table.CreateDataReader();
        }
    }

    sealed class ProbeParameter : DbParameter
    {
        public override DbType DbType { get; set; }
        public override ParameterDirection Direction { get; set; } = ParameterDirection.Input;
        public override bool IsNullable { get; set; }
        [AllowNull] public override string ParameterName { get; set; } = string.Empty;
        public override int Size { get; set; }
        [AllowNull] public override string SourceColumn { get; set; } = string.Empty;
        public override bool SourceColumnNullMapping { get; set; }
        [AllowNull] public override object? Value { get; set; }
        public override void ResetDbType() { }
    }

    sealed class ProbeParameters : DbParameterCollection
    {
        public List<ProbeParameter> Items { get; } = [];
        public override int Count => Items.Count;
        public override object SyncRoot => Items;
        public override int Add(object value)
        {
            Items.Add((ProbeParameter)value);
            return Items.Count - 1;
        }
        public override void AddRange(Array values)
        {
            foreach (var value in values)
                Items.Add((ProbeParameter)value!);
        }
        public override void Clear() => Items.Clear();
        public override bool Contains(object value) => Items.Contains((ProbeParameter)value);
        public override bool Contains(string value) => Items.Any(p => p.ParameterName == value);
        public override void CopyTo(Array array, int index) => ((ICollection)Items).CopyTo(array, index);
        public override IEnumerator GetEnumerator() => Items.GetEnumerator();
        public override int IndexOf(object value) => Items.IndexOf((ProbeParameter)value);
        public override int IndexOf(string parameterName) => Items.FindIndex(p => p.ParameterName == parameterName);
        public override void Insert(int index, object value) => Items.Insert(index, (ProbeParameter)value);
        public override void Remove(object value) => Items.Remove((ProbeParameter)value);
        public override void RemoveAt(int index) => Items.RemoveAt(index);
        public override void RemoveAt(string parameterName) => Items.RemoveAll(p => p.ParameterName == parameterName);
        protected override DbParameter GetParameter(int index) => Items[index];
        protected override DbParameter GetParameter(string parameterName) => Items.First(p => p.ParameterName == parameterName);
        protected override void SetParameter(int index, DbParameter value) => Items[index] = (ProbeParameter)value;
        protected override void SetParameter(string parameterName, DbParameter value)
        {
            var index = IndexOf(parameterName);
            if (index < 0) Add(value);
            else Items[index] = (ProbeParameter)value;
        }
    }
}
