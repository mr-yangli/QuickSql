using System.Data.Common;
using QuickSql.Metadata;

namespace QuickSql.Execution;

public sealed partial class AdoExecutor
{
    /// <summary>测缺省集群 main 的主库：连通并跑通探测句为 true，否则为 false。
    /// 每次用配置串新开一条连接、调 OnConnectionOpened、执行方言探测句后归还；不借环境事务或会话连接，也不经过 AOP。</summary>
    public async Task<bool> TestConnectionAsync(CancellationToken ct = default)
    {
        if (!Provider.Connectors.TryEnsureLoaded(out var failure))
            throw new DriverNotAvailableException(Provider.Kind.ToString().ToLowerInvariant(), failure);

        ct.ThrowIfCancellationRequested();

        var connection = Provider.Connectors.CreateConnection(_sources.PrimaryConnectionString(DataSourceRouting.DefaultCluster));
        Exception? failureCause = null;

        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            OnConnectionOpened?.Invoke(connection);

            using var command = Provider.Connectors.CreateCommand(connection);
            command.CommandText = Provider.Dialect.ConnectionProbeSql;
            command.CommandTimeout = CommandTimeoutSeconds;
            await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            failureCause = exception;
        }
        finally
        {
            try
            {
                await ConnectionRelease.ReleaseAsync(connection).ConfigureAwait(false);
            }
            catch (Exception releaseFailure)
            {
                failureCause ??= releaseFailure;
            }
        }

        return failureCause is null;
    }
}
