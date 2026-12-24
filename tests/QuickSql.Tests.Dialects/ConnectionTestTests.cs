using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using QuickSql.Aop;
using QuickSql.Providers;
using QuickSql.Sql;
using QuickSql.TestInfra;
using QuickSql.Values;
using Xunit;

namespace QuickSql.Tests.Dialects;

/// <summary>连接测试（<see cref="QuickSqlOrm.TestConnectionAsync(CancellationToken)"/>）的离线册：
/// 不发一句真 SQL，驱动出口换成记账桩。判的是探测文本取方言、新开连接与 OnConnectionOpened、
/// 成功 true 失败 false、驱动缺失仍抛、取消传播以及不经过 AOP。</summary>
public sealed class ConnectionTestTests
{
    const string MainPrimary = "main-primary-secret";

    static QuickSqlOrm Build(
        ProbeState state,
        IDbProvider? inner = null,
        QuickSqlAop? aop = null,
        Action<DbConnection>? onOpened = null,
        string connectionString = MainPrimary,
        int commandTimeoutSeconds = 30)
        => new(new QuickSqlOrmOptions
        {
            Provider = new ProbeProvider(inner ?? SqlServer.Provider(SqlServer.NoDriverFactory.Instance), state),
            ConnectionString = connectionString,
            Aop = aop ?? new QuickSqlAop(),
            OnConnectionOpened = onOpened,
            CommandTimeoutSeconds = commandTimeoutSeconds,
        });

    [Fact]
    public void Each_dialect_names_its_probe_sql()
    {
        static ISqlDialect Dialect(IDbProvider provider) => provider.Dialect;

        var factory = SqlServer.NoDriverFactory.Instance;

        // Oracle 血统与虚谷认 FROM dual；GBase 8s 没有无 FROM 的 SELECT，借 systables 单行源。
        Assert.Equal("SELECT 1 FROM dual", Dialect(Oracle.Provider(factory)).ConnectionProbeSql);
        Assert.Equal("SELECT 1 FROM dual", Dialect(Dameng.Provider(factory)).ConnectionProbeSql);
        Assert.Equal("SELECT 1 FROM dual", Dialect(ShenTong.Provider(factory)).ConnectionProbeSql);
        Assert.Equal("SELECT 1 FROM dual", Dialect(Xugu.Provider(factory)).ConnectionProbeSql);
        Assert.Equal("SELECT 1 FROM systables WHERE tabid = 1", Dialect(Gbase8s.Provider(factory)).ConnectionProbeSql);

        // 其余方言继承 DialectBase 的缺省 SELECT 1。
        Assert.Equal("SELECT 1", Dialect(SqlServer.Provider(factory)).ConnectionProbeSql);
        Assert.Equal("SELECT 1", Dialect(MySql.Provider(factory)).ConnectionProbeSql);
        Assert.Equal("SELECT 1", Dialect(PostgreSql.Provider(factory)).ConnectionProbeSql);
        Assert.Equal("SELECT 1", Dialect(Sqlite.Provider(factory)).ConnectionProbeSql);
        Assert.Equal("SELECT 1", Dialect(TDengine.Provider(factory)).ConnectionProbeSql);
    }

    [Fact]
    public async Task A_successful_test_opens_a_fresh_connection_and_runs_the_dialect_probe()
    {
        var state = new ProbeState();
        var callbackStates = new List<ConnectionState>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var token = cts.Token;

        var orm = Build(
            state,
            inner: Xugu.Provider(SqlServer.NoDriverFactory.Instance),
            onOpened: connection => callbackStates.Add(connection.State),
            commandTimeoutSeconds: 17);

        var succeeded = await orm.TestConnectionAsync(token);

        Assert.True(succeeded);
        Assert.Equal([MainPrimary], state.ConnectionStrings);
        Assert.Equal(["SELECT 1 FROM dual"], state.ProbeTexts);
        Assert.Equal([17], state.ProbeTimeouts);
        Assert.Equal(1, state.OpenCalls);
        Assert.Equal(1, state.CloseCalls);
        Assert.Equal(1, state.DisposeCalls);
        Assert.Equal([ConnectionState.Open], callbackStates);
        Assert.Equal(token, state.LastOpenToken);
        Assert.Equal(token, state.LastProbeToken);

        // 每测一次都是新开一条：第二次调用再创建并归还一条，不复用上一颗。
        Assert.True(await orm.TestConnectionAsync(token));
        Assert.Equal([MainPrimary, MainPrimary], state.ConnectionStrings);
        Assert.Equal(2, state.OpenCalls);
        Assert.Equal(2, state.CloseCalls);
        Assert.Equal(2, state.DisposeCalls);
        Assert.Equal(2, callbackStates.Count);
    }

    [Fact]
    public async Task An_open_failure_returns_false_and_connection_is_released()
    {
        var state = new ProbeState { OpenFailure = new InvalidOperationException("打开失败") };
        var callbackCalls = 0;
        var orm = Build(state, onOpened: _ => callbackCalls++);

        var succeeded = await orm.TestConnectionAsync(TestContext.Current.CancellationToken);

        Assert.False(succeeded);
        Assert.Equal([MainPrimary], state.ConnectionStrings);
        Assert.Empty(state.ProbeTexts);
        Assert.Equal(0, callbackCalls);
        Assert.Equal(1, state.OpenCalls);
        Assert.Equal(1, state.CloseCalls);
        Assert.Equal(1, state.DisposeCalls);
    }

    [Fact]
    public async Task A_probe_failure_returns_false_after_the_connection_is_released()
    {
        var state = new ProbeState { ProbeFailure = new InvalidOperationException("probe 被库拒绝") };
        var orm = Build(state);

        var succeeded = await orm.TestConnectionAsync(TestContext.Current.CancellationToken);

        Assert.False(succeeded);
        Assert.Equal(["SELECT 1"], state.ProbeTexts);
        Assert.Equal(1, state.CloseCalls);
        Assert.Equal(1, state.DisposeCalls);
    }

    [Fact]
    public async Task A_callback_failure_returns_false_and_the_probe_is_never_sent()
    {
        var state = new ProbeState();
        var orm = Build(state, onOpened: _ => throw new InvalidOperationException("回调设置连接会话失败"));

        var succeeded = await orm.TestConnectionAsync(TestContext.Current.CancellationToken);

        Assert.False(succeeded);
        Assert.Empty(state.ProbeTexts);
        Assert.Equal(1, state.OpenCalls);
        Assert.Equal(1, state.CloseCalls);
        Assert.Equal(1, state.DisposeCalls);
    }

    [Fact]
    public async Task A_cancelled_token_propagates_and_no_connection_is_opened()
    {
        var state = new ProbeState();
        var orm = Build(state);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await orm.TestConnectionAsync(cts.Token));

        Assert.Empty(state.ConnectionStrings);
        Assert.Equal(0, state.OpenCalls);
        Assert.Empty(state.ProbeTexts);
    }

    [Fact]
    public async Task Missing_driver_throws_before_any_connection_is_created()
    {
        var state = new ProbeState { DriverFailure = "没找到驱动的程序集" };
        var orm = Build(state);

        var error = await Assert.ThrowsAsync<DriverNotAvailableException>(
            async () => await orm.TestConnectionAsync(TestContext.Current.CancellationToken));

        Assert.Equal("sqlserver", error.DriverKey);
        Assert.Contains("没找到驱动的程序集", error.Message);
        Assert.Empty(state.ConnectionStrings);
        Assert.Equal(0, state.OpenCalls);
        Assert.Equal(1, state.EnsureLoadedCalls);
    }

    [Fact]
    public async Task The_probe_runs_without_any_aop_hooks()
    {
        var state = new ProbeState();
        var triggered = new List<string>();
        var aop = new QuickSqlAop
        {
            Executing = _ => triggered.Add("Executing"),
            Executed = _ => triggered.Add("Executed"),
            Error = _ => triggered.Add("Error"),
            SlowQuery = _ => triggered.Add("SlowQuery"),
            CommandTerminating = _ =>
            {
                triggered.Add("CommandTerminating");
                return true;
            },
        };

        var succeeded = await Build(state, aop: aop).TestConnectionAsync(TestContext.Current.CancellationToken);

        Assert.True(succeeded);
        Assert.Empty(triggered);
        Assert.Equal(["SELECT 1"], state.ProbeTexts);
    }

    sealed class ProbeState
    {
        public List<string> ConnectionStrings { get; } = [];

        public List<string> ProbeTexts { get; } = [];

        public List<int> ProbeTimeouts { get; } = [];

        public int EnsureLoadedCalls { get; set; }

        public int OpenCalls { get; set; }

        public int CloseCalls { get; set; }

        public int DisposeCalls { get; set; }

        public string? DriverFailure { get; set; }

        public Exception? OpenFailure { get; set; }

        public Exception? ProbeFailure { get; set; }

        public CancellationToken? LastOpenToken { get; set; }

        public CancellationToken? LastProbeToken { get; set; }
    }

    sealed class ProbeProvider(IDbProvider inner, ProbeState state) : IDbProvider
    {
        public DbKind Kind => inner.Kind;
        public DbCapabilities Capabilities => inner.Capabilities;
        public IConnectorFactory Connectors { get; } = new ProbeConnectors(state);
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

    sealed class ProbeConnectors(ProbeState state) : IConnectorFactory
    {
        public DbConnection CreateConnection(string connectionString)
        {
            state.ConnectionStrings.Add(connectionString);
            return new ProbeConnection(state, connectionString);
        }

        public DbCommand CreateCommand(DbConnection connection) => new ProbeCommand(state, connection);

        public bool TryEnsureLoaded(out string? failure)
        {
            state.EnsureLoadedCalls++;
            failure = state.DriverFailure;
            return failure is null;
        }
    }

    sealed class ProbeConnection(ProbeState state, string connectionString) : DbConnection
    {
        ConnectionState _state = ConnectionState.Closed;

        [AllowNull] public override string ConnectionString { get; set; } = connectionString;
        public override string Database => "probe-db";
        public override string DataSource => "probe-server";
        public override string ServerVersion => "probe-version";
        public override ConnectionState State => _state;

        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
        public override void Close()
        {
            state.CloseCalls++;
            _state = ConnectionState.Closed;
        }

        public override void Open()
        {
            state.OpenCalls++;
            _state = ConnectionState.Open;
        }

        public override Task OpenAsync(CancellationToken cancellationToken)
        {
            state.OpenCalls++;
            state.LastOpenToken = cancellationToken;
            cancellationToken.ThrowIfCancellationRequested();

            if (state.OpenFailure is { } failure)
                throw failure;

            _state = ConnectionState.Open;
            return Task.CompletedTask;
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();

        protected override DbCommand CreateDbCommand() => new ProbeCommand(state, this);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                state.DisposeCalls++;
                _state = ConnectionState.Closed;
            }

            base.Dispose(disposing);
        }
    }

    sealed class ProbeCommand(ProbeState state, DbConnection? connection) : DbCommand
    {
        DbParameterCollection? _parameters;

        [AllowNull] public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; } = CommandType.Text;
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }

        protected override DbConnection? DbConnection { get => connection; set => _ = value; }
        protected override DbParameterCollection DbParameterCollection => _parameters ??= new ProbeParameters();
        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel()
        {
        }

        public override void Prepare()
        {
        }

        protected override DbParameter CreateDbParameter() => new ProbeParameter();

        public override int ExecuteNonQuery() => throw new NotSupportedException("连接测试只走 ExecuteScalarAsync");

        public override object? ExecuteScalar() => throw new NotSupportedException("连接测试只走 ExecuteScalarAsync");

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
            => throw new NotSupportedException("连接测试只走 ExecuteScalarAsync");

        public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
        {
            state.ProbeTexts.Add(CommandText);
            state.ProbeTimeouts.Add(CommandTimeout);
            state.LastProbeToken = cancellationToken;
            cancellationToken.ThrowIfCancellationRequested();

            if (state.ProbeFailure is { } failure)
                return Task.FromException<object?>(failure);

            return Task.FromResult<object?>(1);
        }
    }

    sealed class ProbeParameter : DbParameter
    {
        public override DbType DbType { get; set; } = DbType.Object;
        public override ParameterDirection Direction { get; set; } = ParameterDirection.Input;
        public override bool IsNullable { get; set; }

        [AllowNull] public override string ParameterName { get; set; } = string.Empty;
        public override int Size { get; set; }

        [AllowNull] public override string SourceColumn { get; set; } = string.Empty;
        public override bool SourceColumnNullMapping { get; set; }
        public override object? Value { get; set; }

        public override void ResetDbType() => DbType = DbType.Object;
    }

    sealed class ProbeParameters : DbParameterCollection
    {
        readonly List<DbParameter> _items = [];

        public override int Count => _items.Count;

        public override object SyncRoot { get; } = new();

        public override int Add(object value)
        {
            _items.Add((DbParameter) value);
            return _items.Count - 1;
        }

        public override void AddRange(Array values)
        {
            foreach (var value in values)
                _items.Add((DbParameter) value!);
        }

        public override void Clear() => _items.Clear();

        public override bool Contains(object value) => _items.Contains((DbParameter) value);

        public override bool Contains(string value) => IndexOf(value) >= 0;

        public override void CopyTo(Array array, int index) => _items.ToArray().CopyTo(array, index);

        public override IEnumerator GetEnumerator() => _items.GetEnumerator();

        public override int IndexOf(object value) => _items.IndexOf((DbParameter) value);

        public override int IndexOf(string parameterName) => _items.FindIndex(p => p.ParameterName == parameterName);

        public override void Insert(int index, object value) => _items.Insert(index, (DbParameter) value);

        public override void Remove(object value) => _items.Remove((DbParameter) value);

        public override void RemoveAt(int index) => _items.RemoveAt(index);

        public override void RemoveAt(string parameterName) => RemoveAt(IndexOf(parameterName));

        protected override DbParameter GetParameter(int index) => _items[index];

        protected override DbParameter GetParameter(string parameterName) => _items[IndexOf(parameterName)];

        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;

        protected override void SetParameter(string parameterName, DbParameter value) => _items[IndexOf(parameterName)] = value;
    }
}
