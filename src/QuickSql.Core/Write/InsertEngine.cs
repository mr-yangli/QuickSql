using System.Data;
using System.Globalization;
using System.Text;
using System.Diagnostics.CodeAnalysis;
using QuickSql.Aop;
using QuickSql.Execution;
using QuickSql.Metadata;
using QuickSql.Providers;
using QuickSql.Schema;
using QuickSql.Sql;
using QuickSql.Sql.Ast;

namespace QuickSql.Write;

/// <summary>插入链（L3 多值语句 + 客户端分块）。分两段跑：取值段（列合成 → AuditValue → 契约校验）一次，
/// 发射段（分块 → 方言 → CudBuilding → ParameterBinding）按出口形态各一次。分开是因为三个出口（不回填 /
/// 只回填自增键 / 连并发列一起回填）产出的文本不同，而取值段的副作用（钩子写实体、校验拒绝）必须只发生一次
/// ——否则 CreatedAt 会被填两个不同的时间。值级钩子按构建次数触发而不是按执行次数（同一条语句先 ToSql() 再
/// 执行会构建两次，ParameterBinding 因此过两遍，钩子必须幂等）；AuditValue 更严——它只可能跑一次。</summary>
sealed class InsertEngine<T> : IInsert<T> where T : class
{
    readonly QuickSqlOrm _orm;
    readonly T[] _rows;
    readonly IEntitySchemaRegistry? _schemas;
    readonly Func<string, EntityContract?>? _contractByTable;

    Preparation? _preparation;
    InsertPlan? _plain;
    InsertPlan? _withKeys;
    InsertPlan? _withGenerated;

    // 批量阶梯的三格请求。null 不是"没决定"，是"这条出口自己的默认"：ExecuteAffrowsAsync 默认文本层，
    // ExecuteBulkAsync 默认 Auto（判据落在下面的 Decide / ExecuteAffrowsAsync）。
    BulkMethod? _requested;
    FallbackPolicy _fallback = FallbackPolicy.DegradeAndLog;
    int? _rowsPerRoundTrip;

    public InsertEngine(QuickSqlOrm orm, T[] rows, IEntitySchemaRegistry? schemas = null)
    {
        _orm = orm;
        _rows = rows;
        _schemas = schemas;
        _contractByTable = schemas is null ? null : table => QuickSqlOrm.ContractByTableName(schemas, table);
    }

    // ── 离线出口（不连库） ────────────────────────────────────────

    public InsertPlan Explain() => Plan(Backfill.None);

    public InsertPlan ExplainKeys() => Plan(Backfill.Keys);

    /// <summary>「库里给的那些列」= 自增列 ∪ 并发列（跟踪器的回填集）。并发列的值不进列清单、只进 WHERE，
    /// 插完不读回来，手里的值就永远是空的，下一次保存必假冲突。</summary>
    public InsertPlan ExplainGenerated() => Plan(Backfill.Generated);

    public string ToSql() => Plan(Backfill.None).ToSql();

    public string ToSql(out IReadOnlyList<AdoParameter> parameters)
    {
        var plan = Plan(Backfill.None);

        if (!plan.IsSingleStatement)
            throw new QuickSqlException($"分块后没有单一参数表（{plan.Reason}）。取 Explain().Chunks[i].Sql.Parameters。");

        parameters = plan.Chunks[0].Sql.Parameters;

        return plan.Chunks[0].Sql.Text;
    }

    public string ToLogSql() => Plan(Backfill.None).ToLogSql();

    // ── 批量阶梯 ────────────────────────────────────────────

    public IInsert<T> WithBulk(BulkMethod method, FallbackPolicy fallback = FallbackPolicy.DegradeAndLog, int? rowsPerRoundTrip = null)
    {
        if (rowsPerRoundTrip is { } requested && requested < 1)
            throw new QuickSqlException($"rowsPerRoundTrip={requested}：每块至少 1 行。要到阶梯最底那一档请传 {BulkMethod.SingleRow}，不是把这块压到 0。");

        _requested = method;
        _fallback = fallback;
        _rowsPerRoundTrip = rowsPerRoundTrip;

        // 每块行数是发射段的输入，改过它，缓存里那三份文本就过期了。取值段那份不动——
        // AuditValue 只许跑一次（与上面抬头的两段之分同一条理由）。
        _plain = _withKeys = _withGenerated = null;

        return this;
    }

    [RequiresUnreferencedCode("判「这一家有没有装载通道」靠一次按类型名的反射查找（IBulkStrategy.ResolveCopyChannel 的抬头）：被裁剪的驱动会让这一颗报出与完整运行时不同的层。")]
    [RequiresDynamicCode("与 RequiresUnreferencedCode 同一条：反射解析装载类需要运行时生成代码。")]
    public BulkReport ExplainBulk(BulkMethod? requested = null)
        => Decide(Prepare(), requested ?? _requested ?? BulkMethod.Auto).Report;

    // ── 执行出口 ──────────────────────────────────────────────────────

    /// <summary>默认出口：不调 WithBulk 时走<b>钩子感知 Auto</b>（v11.0.0 改判，原"钉死文本层"裁决由用户推翻）——
    /// 没有订阅 CudBuilding / ParameterBinding 两个改写钩子时按 Auto 选层（量多走装载通道、量少多值语句），
    /// 订阅了任一颗就钉回文本层：那两位一个改整句、一个改逐颗参数，装载通道不产文本也不产参数，放过去等于静默失效。
    /// AuditValue 不在闸里：它在取值段跑、L1 读的是同一份 Cells，不被绕开；CommandTerminating 闸门通道照常过
    /// （AdoExecutor.CopyAsync 的 BeforeExecute）。点名 MultiValue/SingleRow 照旧钉文本；点名 Auto/CopyChannel
    /// 仍当场拒——那一档要的是层报告，int 装不下，请走 ExecuteBulkAsync。
    /// 改判的代价明账：这条出口从此可能走到装载通道，修剪税按方法收（签名上的两颗标注），与 ExecuteBulkAsync 同一条纪律。
    /// SaveChanges 的插入不走这一颗的默认档：跟踪器的报告要回放语句文本，走内部文本出口 ExecuteAffrowsTextAsync。</summary>
    [RequiresUnreferencedCode("默认档钩子感知 Auto 转调装载通道（ResolveCopyChannel 那次按类型名的反射查找）；订阅改写钩子或点名文本档时走不到，但税按方法收而不是按实际走的那一层收。")]
    [RequiresDynamicCode("与 RequiresUnreferencedCode 同一条：反射解析装载类需要运行时生成代码。")]
    public Task<int> ExecuteAffrowsAsync(CancellationToken ct = default)
    {
        if (_requested is BulkMethod.Auto or BulkMethod.CopyChannel)
            throw new QuickSqlException(
                $"ExecuteAffrowsAsync 走不了 {_requested}：那一档要的是「走了哪一层、几次往返、为什么」，而它的返回值只是一颗行数。" +
                "装载通道请用 ExecuteBulkAsync；只压每块行数或按请求逐条请用 WithBulk(MultiValue/SingleRow, rowsPerRoundTrip: …)。");

        if (_requested is null && _orm.Aop.CudBuilding is null && _orm.Aop.ParameterBinding is null)
        {
            var preparation = Prepare();

            // 量少不建决策：文本层往返没到门槛时 Auto 的落点必然是文本层（通道在不在场都一样），
            // 不为它白付一颗 BulkReport + Reason；0 列交文本层抛那句正经的（这里除零不得）。
            // 门槛判据与 Decide 共用同一颗 Trips，离线看到的层与执行走的那一层没有第二套判据。
            if (preparation.Columns.Length > 0 && Trips(preparation, BulkMethod.MultiValue) >= BulkLadder.AutoCopyRoundTrips)
            {
                var decision = Decide(preparation, BulkMethod.Auto);

                if (decision.Channel is not null)
                    return WriteChannelAffrowsAsync(decision, preparation, ct);
            }
        }

        return ExecuteAffrowsTextAsync(ct);
    }

    [RequiresUnreferencedCode("转调装载通道执行段（WriteChannelAsync 那颗标注的镜像）。")]
    [RequiresDynamicCode("与 RequiresUnreferencedCode 同一条：反射调用装载类需要运行时生成代码。")]
    async Task<int> WriteChannelAffrowsAsync(BulkDecision decision, Preparation preparation, CancellationToken ct)
        => (await WriteChannelAsync(decision, preparation, Tag(), ct).ConfigureAwait(false)).Written;

    /// <summary>文本层出口本体（不带修剪税）：SaveChanges 的插入档直调这一颗——它的报告要回放 plan 的语句文本，
    /// 装载通道没有文本可回放；链式默认出口在钩子在场 / 量少 / 点名文本档时也落这里。
    /// v11.0.0 起走执行路快路径：文本与值无关（纯占位符）按 (表, 契约, 块宽, 回填档, namer) 缓存，
    /// 每批只从 Cells 直登记 facts，不再建每格 ParameterValue AST record 与重走 Emit（Explain/回放路照旧全量）。</summary>
    internal async Task<int> ExecuteAffrowsTextAsync(CancellationToken ct = default)
    {
        var preparation = Prepare();
        var traces = new List<HookTrace>(preparation.Traces);
        var (chunks, _) = ExecPlan(preparation, Backfill.None, traces);
        var tag = Tag();
        var affrows = 0;

        await SendAtomicallyAsync(chunks, tag.Cluster, async () =>
        {
            foreach (var chunk in chunks)
                affrows += await _orm.Ado.NonQueryAsync(chunk.Sql, tag, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return affrows;
    }

    [RequiresUnreferencedCode("转调装载通道：驱动自家的批量类不在 DbProviderFactory 的抽象面上，只能按类型名找（接口那一句标注的镜像，IL2046 要求两边一致）。")]
    [RequiresDynamicCode("与 RequiresUnreferencedCode 同一条：反射解析装载类需要运行时生成代码。")]
    public async Task<BulkReport> ExecuteBulkAsync(CancellationToken ct = default)
    {
        var preparation = Prepare();
        var decision = Decide(preparation, _requested ?? BulkMethod.Auto);
        var report = decision.Report;
        var tag = Tag();

        // 留痕在动手之前：降级之后那句写还可能失败，而"它退到哪一层"正是排查那一半要用的信息。
        // DegradeSilently 走不到这里（纯优化路径不必声张）。
        if (report.Degraded && _fallback == FallbackPolicy.DegradeAndLog && _orm.Aop.BulkDegraded is { } degraded)
            _orm.Aop.Observe(() => degraded(new BulkDegradedEvent(report.Requested, report.Method, report.RowCount, report.Reason)));

        if (decision.Channel is not null)
        {
            var (copied, width, trips) = await WriteChannelAsync(decision, preparation, tag, ct).ConfigureAwait(false);

            return report with { ChunkSize = width, RoundTrips = trips };
        }

        // 文本层：把决策里的估算换成执行段的实数（块宽与块数由 ChunkMath/ExecPlan 算，与 Build 同一颗公式）。
        var traces = new List<HookTrace>(preparation.Traces);
        var (chunks, chunkWidth) = ExecPlan(preparation, Backfill.None, traces);

        report = report with { ChunkSize = chunkWidth, RoundTrips = chunks.Count };

        var written = 0;

        await SendAtomicallyAsync(chunks, tag.Cluster, async () =>
        {
            foreach (var chunk in chunks)
                written += await _orm.Ado.NonQueryAsync(chunk.Sql, tag, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return report;
    }

    /// <summary>装载通道的执行段，两条出口共用（ExecuteBulkAsync 要宽与往返进报告，默认出口只要行数）：
    /// 分表时一片一次递交（目标表一次一个，混不了两片的行），"几次往返"逐片取整再相加。
    /// 通道报回的数与递交的数不等 = 部分写入——少报的数比少一列危险（绿着交出看着合法的结果），所以抛而不是改小报告。</summary>
    [RequiresUnreferencedCode("转调装载通道：CopyAsync 与通道自身的 WriteAsync 都带按类型名反射的税（接口那一句标注的镜像）。")]
    [RequiresDynamicCode("与 RequiresUnreferencedCode 同一条：反射调用装载类需要运行时生成代码。")]
    async Task<(int Written, int Width, int Trips)> WriteChannelAsync(
        BulkDecision decision, Preparation preparation, ExecutionTag tag, CancellationToken ct)
    {
        var channel = decision.Channel!;
        var batches = CopyRequests(preparation);
        var width = 0;
        var trips = 0;
        var written = 0;

        foreach (var batch in batches)
        {
            // rowsPerRoundTrip 在装载通道这一档说的是"一次递交几行"，与文本层同一个旋钮、
            // 同一条只压不抬：这里没有参数预算那道界，上限只有这一片的行数本身。
            var slice = _rowsPerRoundTrip is { } cap && cap < batch.Rows.Count ? cap : batch.Rows.Count;

            width = Math.Max(width, slice);
            trips += (batch.Rows.Count + slice - 1) / slice;

            for (var first = 0; first < batch.Rows.Count; first += slice)
                written += await _orm.Ado
                    .CopyAsync(channel, Slice(batch, first, slice), tag, ct)
                    .ConfigureAwait(false);
        }

        if (written != decision.Report.RowCount)
            throw new QuickSqlException(
                $"{_orm.Provider.Kind} 的装载通道报回 {written}/{decision.Report.RowCount} 行：这一家的批量入口给不出「进了几行」，" +
                "不能假设这一批完整落库（§12.1 那句「失败不能定位到行」在这一格里就是整批不可信）。");

        return (written, width, trips);
    }

    /// <summary>批量阶梯今天能落的三档，由这一颗纯函数选：不建文本、不碰连接、不发钩子
    /// （ExplainBulk 与 ExecuteBulkAsync 共用它，"离线看到的层"与"执行走的那一层"没有第二套判据可漂移）。
    /// 装载通道那一条分支必须在建文本之前定下来（否则 CudBuilding 为一句丢掉的分块语句白跑一遍）；
    /// 文本层那两档的往返次数由 Build 算，BulkReport 先带公式估算、执行时由实数覆写。</summary>
    [RequiresUnreferencedCode("调用 IBulkStrategy.ResolveCopyChannel() 那一次按类型名的反射查找：税从这里往上冒到两条公开出口（ExplainBulk / ExecuteBulkAsync）。")]
    [RequiresDynamicCode("与 RequiresUnreferencedCode 同一条：反射解析装载类需要运行时生成代码。")]
    BulkDecision Decide(Preparation preparation, BulkMethod requested)
    {
        RequireColumns(preparation);

        var provider = _orm.Provider;
        var rows = _rows.Length;

        if (rows == 0)
            return new BulkDecision(new BulkReport(requested, BulkMethod.MultiValue, 0, 0, 0, false,
                "0 行：一层都不必选。不建文本、不取连接，执行直接返回 0。"), null);

        if (requested is BulkMethod.Auto or BulkMethod.CopyChannel)
        {
            var channel = provider.Bulk?.ResolveCopyChannel();
            var refusal = Refusal(provider, channel, preparation.Columns, WriteConnectionString(preparation));

            if (refusal is null)
            {
                // Auto 的请求特征里带一颗行数门槛：按文本层（"不切要付多少"的那一层）分块后要发的
                // 语句数到了 BulkLadder.AutoCopyRoundTrips 才换装载通道，没到就留在多值语句——
                // 通道整批 DataTable 加逐格装箱的固定钱，几条语句以内多值语句（ArrayPool + 单事务）
                // 更省。显式点名 CopyChannel 的不看这一条：请求特征是 Auto 才有的概念，点名 3 行也走。
                // 没达标不算降级也不留痕：Auto 没承诺过任何一层（下面 refusal 那条裁决的同一句），
                // 措辞同样写"取第一档满足条件的层"，不写"退回"。
                var textTrips = Trips(preparation, BulkMethod.MultiValue);

                if (requested == BulkMethod.Auto && textTrips < BulkLadder.AutoCopyRoundTrips)
                    return new BulkDecision(TextReport(preparation, requested, BulkMethod.MultiValue, degraded: false) with
                    {
                        Reason = $"{provider.Kind} 的装载通道在场，但 {rows} 行 × {preparation.Columns.Length} 列按文本层只要 {textTrips} 次往返" +
                                 $"（门槛 {BulkLadder.AutoCopyRoundTrips}）：量少，多值语句更省——Auto 取阶梯上第一档满足条件的层。{TextReason(preparation, BulkMethod.MultiValue)}",
                    }, null);

                // 装载通道这一档没有参数预算那道界，所以 _rowsPerRoundTrip 的上限就是这批的行数；
                // 不压时一次递交（执行段用同一组数）。
                var width = _rowsPerRoundTrip is { } cap && cap < rows ? cap : rows;
                var trips = CopyTrips(preparation, width);

                return new BulkDecision(new BulkReport(requested, BulkMethod.CopyChannel, rows, trips, width, false,
                    (requested == BulkMethod.Auto
                        ? $"{rows} 行 × {preparation.Columns.Length} 列按文本层要 {textTrips} 次往返（≥ {BulkLadder.AutoCopyRoundTrips}）：量多，走 {provider.Kind} 的装载通道（§12.1 的 L1）："
                        : $"{rows} 行走 {provider.Kind} 的装载通道（§12.1 的 L1）：") +
                    "不发 SQL 文本、不走参数，" +
                    (preparation.Groups is { Count: > 1 } shardGroups
                        ? $"分 {shardGroups.Count} 张片、共 {trips} 次递交（一片一次递交，跨片不合并）。"
                        : trips == 1 ? "一次递交。" : $"分 {trips} 次递交、每次 {width} 行（块宽是请求压下来的）。") +
                    "通道内部怎么分批是驱动的事，对上层是一次递交一块；改写类钩子（CudBuilding / ParameterBinding）在这一档不适用。"), channel);
            }

            // 请求过装载通道而拿不到：Never 不许退（那是唯一能防住静默逐条的手段）。
            // Auto 不算降级——它没有承诺过任何一层，取到阶梯上第一档满足条件的层就是它的定义，
            // 留痕位也不派发。
            if (requested == BulkMethod.CopyChannel)
            {
                if (_fallback == FallbackPolicy.Never)
                    throw new QuickSqlException($"请求了 {provider.Kind} 的装载通道而它不可用：{refusal}。FallbackPolicy.Never 不允许退回文本层。");

                return new BulkDecision(TextReport(preparation, requested, BulkMethod.MultiValue, degraded: true) with
                {
                    Reason = $"{refusal} → 退回 L3 多值语句。{TextReason(preparation, BulkMethod.MultiValue)}",
                }, null);
            }

            // 不降级不等于不解释：那句拒绝要进 Reason。现场缺的常常是一颗连接串参数
            // （MySQL 血统的 AllowLoadLocalInfile 就是第一颗），Reason 里点名拒的是哪一层、为什么。
            // 措辞用"取第一档满足条件的层"，不用"退回"——那个词只属于承诺过而没拿到的档。
            return new BulkDecision(TextReport(preparation, requested, BulkMethod.MultiValue, degraded: false) with
            {
                Reason = $"{refusal} → Auto 取阶梯上第一档满足条件的层。{TextReason(preparation, BulkMethod.MultiValue)}",
            }, null);
        }

        return new BulkDecision(TextReport(preparation, requested, requested, degraded: false), null);
    }

    /// <summary>这一家能不能整批进装载通道的判据，交回的是话而不是布尔：拒绝的理由要进 BulkReport.Reason
    /// 给现场读，也要进 Never 那句异常，两处同一份文本。null = 可以进。连接串闸门交回的话由通道自己编
    /// （哪颗参数放行哪一家的装载是驱动侧的事实，内核不认识任何一家的连接串键名）；这一句读的是在册那条
    /// 主库串——判宽了装载当场抛（驱动的话，可行动），判窄了退 L3（慢而不错）。</summary>
    static string? Refusal(IDbProvider provider, IBulkCopyChannel? channel, ColumnContract[] columns, string connectionString)
    {
        if (channel is null)
            return $"{provider.Kind} 没有可用的装载通道（IBulkStrategy.ResolveCopyChannel() 交回 null：这一家没接，或这一支驱动里没有装载类）";

        // 一列不合格就整批退回，不是把那一列从通道里省掉：省一列等于那一列的值不进库，那是丢写。
        foreach (var column in columns)
            if (!channel.SupportsColumn(column))
                return $"{column.ColumnName}（CLR {column.ClrType.Name}）不在 {provider.Kind} 装载通道收下的类型里";

        return channel.UnavailableBecauseOf(connectionString);
    }

    /// <summary>写侧那一条串：装载通道落在哪座集群，闸门就问哪一座的主库串
    /// （写永远是主库那一格，判据在 AdoExecutor.RentAsync 一处，不另立一套）。</summary>
    string WriteConnectionString(Preparation preparation)
        => _orm.Sources.PrimaryConnectionString(DataSourceRouting.ClusterOf(preparation.Contract.Table));

    BulkReport TextReport(Preparation preparation, BulkMethod requested, BulkMethod method, bool degraded)
        => new(requested, method, _rows.Length, Trips(preparation, method), ChunkRows(preparation, method), degraded, TextReason(preparation, method));

    string TextReason(Preparation preparation, BulkMethod method)
    {
        var provider = _orm.Provider;
        var budget = provider.Bulk?.ParameterBudget ?? StatementEmitter.ConservativeParameterBudget;
        var rows = _rows.Length;

        if (method == BulkMethod.SingleRow)
            return $"{rows} 行按请求逐条（L5）：{rows} 次往返。语义与批量一致（§12.4 的等价性），代价是往返。";

        var statementRows = ChunkRows(preparation, method);

        return $"{rows} 行 × {preparation.Columns.Length} 列，参数预算 {budget} → 每块 {statementRows} 行（{Trips(preparation, method)} 块），L3 多值语句。" +
               (statementRows < StatementEmitter.RowsPerStatement(budget, preparation.Columns.Length)
                   ? " 每块行数是请求压下来的（WithBulk 的 rowsPerRoundTrip），不是预算算出来的。"
                   : string.Empty);
    }

    /// <summary>每块几行——Build 里那一句的同一个公式，两处不许各写一遍算式：都由这一个出口取。
    /// SingleRow 不是第二套逐条实现，就是把块宽定成 1：一行一块 = 一次改写 = 一次往返，分岔点在 Build 之下。</summary>
    int ChunkRows(Preparation preparation, BulkMethod method)
    {
        if (method == BulkMethod.SingleRow)
            return 1;

        var budget = _orm.Provider.Bulk?.ParameterBudget ?? StatementEmitter.ConservativeParameterBudget;

        return Math.Min(StatementEmitter.RowsPerStatement(budget, preparation.Columns.Length), _rowsPerRoundTrip ?? int.MaxValue);
    }

    /// <summary>往返次数。分表时逐片取整再相加：三片各 7 行、块宽 10 是 3 次而不是一次——
    /// 一块的 VALUES 只进得了一张表，跨片合并那"半块"没有能落的目标。</summary>
    int Trips(Preparation preparation, BulkMethod method)
    {
        var width = ChunkRows(preparation, method);

        if (preparation.Groups is not { } groups)
            return (_rows.Length + width - 1) / width;

        var trips = 0;

        foreach (var (_, rows) in groups)
            trips += (rows.Length + width - 1) / width;

        return trips;
    }

    /// <summary>装载通道的递交次数：不分表就是 ceil(总行数 / 块宽)；分表时逐片取整再相加（一次递交只有一个目标表）。
    /// Decide 的估算与 ExecuteBulkAsync 的实数共用这一颗，离线看到的层与执行走的那一层没有第二套判据。</summary>
    int CopyTrips(Preparation preparation, int width)
    {
        if (preparation.Groups is not { } groups)
            return (_rows.Length + width - 1) / width;

        var trips = 0;

        foreach (var (_, rows) in groups)
            trips += (rows.Length + width - 1) / width;

        return trips;
    }

    /// <summary>递给装载通道的那一批，分表时一片一份（一次递交只有一个目标表，混不了两片的行）；
    /// 非分表实体只产出一颗。</summary>
    List<BulkCopyRequest> CopyRequests(Preparation preparation)
    {
        if (preparation.Groups is not { } groups)
            return [CopyRequestFor(preparation, preparation.Contract.Table, null)];

        var requests = new List<BulkCopyRequest>(groups.Count);

        foreach (var group in groups)
            requests.Add(CopyRequestFor(preparation, group.Table, group.Rows));

        return requests;
    }

    /// <summary>CopyRequests 的产物：列清单照文本层（自增列与并发列都不进，理由与 Prepare 那两条 continue
    /// 同一条），每格过 IValueBinder 那一扇门。目标表名由方言 EmitTableName 产，COPY 落的那一张与 INSERT 写的必然是同一张。</summary>
    BulkCopyRequest CopyRequestFor(Preparation preparation, TableInfo table, int[]? ordinals)
    {
        var binder = _orm.Provider.Values;
        var columns = preparation.Columns;
        var count = ordinals?.Length ?? preparation.Cells.Length;
        var payload = new object?[count][];

        // 归一值直取（NormalizeValue），不再为取 .Value 每格 new 一颗 AdoParameter——
        // 1000×30 = 30000 颗临时 record ≈ 1.4 MB，是 L1 相对 SqlSugar Fastest 多出的分配主项，本版削掉。
        // 名字数组也省了：装载通道按列序号映射（DataTable 列名取自 ColumnContract），不需要 c{column} 假名。
        for (var row = 0; row < payload.Length; row++)
        {
            var source = preparation.Cells[ordinals is null ? row : ordinals[row]];
            var cells = new object?[columns.Length];

            for (var column = 0; column < columns.Length; column++)
                cells[column] = binder.NormalizeValue(source[column], columns[column]);

            payload[row] = cells;
        }

        return new BulkCopyRequest(DestinationTable(preparation, table), columns, payload);
    }

    /// <summary>把已算好的那一批切出第 first 行起的 width 行。切的是行数组，不重走取值与归一：
    /// 每片只算一次，格子值与列清单在几次递交之间是同一份——"行序就是入参顺序"靠这一点才成立。</summary>
    static BulkCopyRequest Slice(BulkCopyRequest batch, int first, int width)
    {
        var count = Math.Min(width, batch.Rows.Count - first);
        var rows = new object?[count][];

        for (var row = 0; row < count; row++)
            rows[row] = batch.Rows[first + row];

        return batch with { Rows = rows };
    }

    string DestinationTable(Preparation preparation, TableInfo table)
    {
        var dialect = _orm.Provider.Dialect;
        var writer = new SqlWriter(new StringBuilder(table.Name.Length + 8), dialect.ParameterPrefix);

        dialect.EmitTableName(writer, table);

        return writer.ToSqlString();
    }

    /// <summary>0 列的插入只剩 DEFAULT VALUES 一种写法，本版本未接入。两个读者（文本层建语句之前、
    /// 装载通道选层之前）都要问——"零列的 COPY"恰好是能绿着把 0 个字段写进 N 行的形状，不能比文本层更晚红。</summary>
    static void RequireColumns(Preparation preparation)
    {
        if (preparation.Columns.Length == 0)
            throw new QuickSqlException($"{preparation.Table} 的每一列都不进列清单（自增列或并发列），插入只剩 DEFAULT VALUES 这一种写法，本版本未接入（§12.3）。");
    }

    /// <summary>决策 + 决策依据的那一个通道对象。Channel 只在 method == CopyChannel 时非 null：
    /// "能不能用"与"用它"是同一次判定的两个产物，执行时不再取第二次 ResolveCopyChannel（那一取会看到另一个实例）。</summary>
    sealed record BulkDecision(BulkReport Report, IBulkCopyChannel? Channel);


    public async Task<long> ExecuteIdentityAsync(CancellationToken ct = default)
    {
        var preparation = Prepare();
        var keys = preparation.Keys;

        if (_rows.Length != 1)
            throw new QuickSqlException($"ExecuteIdentityAsync 只用于单行插入（当前 {_rows.Length} 行）：多行请用 ExecuteReturnKeysAsync 一次拿全。");

        if (keys.Length == 0)
            throw new QuickSqlException($"{preparation.Table} 没有自增列，回填不出标识值。主键是客户端生成的话直接用 ExecuteAffrowsAsync。");

        if (keys.Length > 1)
            throw new QuickSqlException($"{preparation.Table} 有 {keys.Length} 个自增列，一份 long 装不下：请用 ExecuteReturnKeysAsync 拿实体。");

        // 整数性在这里判，而不是读回来再判：读回来才发现类型不对时，行已经写进库了。
        var member = Nullable.GetUnderlyingType(keys[0].ClrType) ?? keys[0].ClrType;

        if (member != typeof(long) && member != typeof(int) && member != typeof(short) && member != typeof(byte))
            throw new QuickSqlException($"自增列 {keys[0].MemberName} 是 {member.Name}，不是整数：ExecuteIdentityAsync 的返回类型是 long，请改用 ExecuteReturnKeysAsync。");

        await ExecuteReturnKeysAsync(ct).ConfigureAwait(false);

        return Convert.ToInt64(preparation.Schema.GetValue(_rows[0], preparation.KeyOrdinals[0]), CultureInfo.InvariantCulture);
    }

    public Task<List<T>> ExecuteReturnKeysAsync(CancellationToken ct = default)
    {
        var preparation = Prepare();

        if (preparation.Keys.Length == 0)
            throw new QuickSqlException($"{preparation.Table} 没有自增列：没有键可回填。要受影响行数请用 ExecuteAffrowsAsync。");

        var traces = new List<HookTrace>(preparation.Traces);
        var (chunks, _) = ExecPlan(preparation, Backfill.Keys, traces);

        return ReadBackAsync(preparation, preparation.KeyOrdinals, chunks, ct);
    }

    /// <summary>把「值归库管的那几列」读回实体。rowversion 支持已移除，这一档今天与
    /// <see cref="ExecuteReturnKeysAsync"/> 只差在公开入口：没有库生成的并发令牌可回读。</summary>
    public Task ExecuteGeneratedAsync(CancellationToken ct = default)
    {
        var preparation = Prepare();

        if (preparation.GeneratedOrdinals.Length == 0)
            throw new QuickSqlException($"{preparation.Table} 既没有自增列也没有并发列：没有任何一列的值归库管，回填那一档无事可做。");

        var traces = new List<HookTrace>(preparation.Traces);
        var (chunks, _) = ExecPlan(preparation, Backfill.Generated, traces);

        return ReadBackAsync(preparation, preparation.GeneratedOrdinals, chunks, ct);
    }

    /// <summary>回填的那一段。ordinals 已经按 Returning 的列序排好，
    /// 回包的第 column 列直接落进实体的对应槽位，不需要再查一次名字。</summary>
    async Task<List<T>> ReadBackAsync(Preparation preparation, int[] ordinals, IReadOnlyList<ExecChunk> chunks, CancellationToken ct)
    {
        var expected = ordinals.Length;
        var tag = Tag();

        await SendAtomicallyAsync(chunks, tag.Cluster, async () =>
        {
            foreach (var chunk in chunks)
            {
                var rowOrdinals = chunk.RowOrdinals;
                var first = chunk.FirstRow;
                var backfilled = 0;

                await _orm.Ado.WriteWithResultAsync(chunk.Sql, tag, (reader, index) =>
                {
                    if (index == 0 && reader.FieldCount != expected)
                        throw new QuickSqlException($"{_orm.Provider.Kind} 的回填结果集有 {reader.FieldCount} 列，期望 {expected} 列：发射层与键策略对不上，不能假设回填可用。");

                    // 回包第 index 行 ↔ 这一块的第 index 行（回填映射的全部内容）。
                    // 分表时那一块行在入参数组里不连续，块自带那份下标表；不分表时是 null，
                    // 走 FirstRow + 行号（不多一次数组分配）。
                    var entity = _rows[rowOrdinals is null ? first + index : rowOrdinals[index]];

                    for (var column = 0; column < expected; column++)
                        preparation.Schema.SetValue(entity, ordinals[column], reader.GetValue(column));

                    backfilled++;
                }, ct).ConfigureAwait(false);

                // 上面那句列数检查只在"至少回来一行"时才走得到：有的驱动执行成功、行也真进去了，
                // 回包却是 FIELDS=0 ROWS=0，实体上的自增列留在 default。少一行比少一列更危险：
                // 少一列当场红，少几行是绿着把错值交出去，调用方拿到的是"看着合法"的 0 而不是异常。
                if (backfilled != chunk.RowCount)
                    throw new QuickSqlException(
                        $"{_orm.Provider.Kind} 的插入执行成功却只回填了 {backfilled}/{chunk.RowCount} 行：" +
                        "这一家的回填形态没有把键发回客户端，不能假设回填可用。虚谷实测：语句收下、行进去了、结果集是空的。");
            }
        }, ct).ConfigureAwait(false);

        return [.. _rows];
    }

    /// <summary>多块的原子收口：三条同时成立才自开一条事务——块数 &gt; 1（单块本来就是一次原子提交），
    /// 外面没有环境事务（<see cref="QuickSqlTransaction.For"/> 在场时块经 RentAsync 的环境支自动并进
    /// 那条事务的连接，再套一颗只会多出一次保存点），provider 声明了事务位（"事务可选"条款与
    /// DbContext.SaveChangesAsync 同一句：没声明就走 autocommit 直发）。事务钉的集群就是块的 tag
    /// 所带的集群（RentAsync 的环境支对不上集群会当场拒，所以两处必须是同一个出处）。
    /// <para><b>这一颗收的是两笔账</b>：一是语义——以前多块各自 autocommit，中途失败半批已提交、
    /// 半批丢失（§12.4 第 8 项"跨块不是原子的"那一格），现在整批一次提交、失败整批回滚；
    /// 二是价格——活库三方对照（docs/quicksql/plan-cross-orm-bench.md §4.4）量出 1000 行 × 29 列在
    /// SQLite 上 604 ms，主项就是 334 次各自 autocommit 的提交价（每次 ~1.8 ms 日志 fsync），
    /// 合成一条提交后那一笔只付一次。兜底回滚走 <c>RollbackQuiet</c>（SaveChangesCore 同一式）：
    /// 回滚自己可能抛（锁冲突、连接断了），不能让它把 SQL 异常换掉。
    /// 提交本身是同步口（<see cref="QuickSqlTransaction"/> 按 AsyncLocal 传播的约束不设 async 成员，
    /// 类头注有记）：这一笔在异步路径上付的是一次线程池阻塞，每批一次而不是每块一次；
    /// 要 async 提交属改公开形状那一类，判据可回答那天再立编号，重开条件记在设计册 §12.4。</para></summary>
    async Task SendAtomicallyAsync(IReadOnlyList<ExecChunk> chunks, string cluster, Func<Task> send, CancellationToken ct)
    {
        if (chunks.Count <= 1 || QuickSqlTransaction.For(_orm.Ado) is not null
            || !TransactionCapability.Declared(_orm.Provider))
        {
            await send().ConfigureAwait(false);
            return;
        }

        using var tran = _orm.Ado.BeginTransaction(cluster, IsolationLevel.ReadCommitted);

        try
        {
            await send().ConfigureAwait(false);
            tran.Commit();
        }
        catch
        {
            tran.RollbackQuiet();

            throw;
        }
    }

    // ── 构建 ──────────────────────────────────────────────────────────

    InsertPlan Plan(Backfill backfill)
    {
        // 三条分支各自缓存一份，而不是 ref 三元链套一个 switch：编译器不接受嵌套的 ref 条件运算符，
        // 换成按枚举下标取的数组等于给每条链多一次分配。
        if (backfill == Backfill.None)
            return _plain ??= Build(Prepare(), backfill);

        return backfill == Backfill.Keys
            ? _withKeys ??= Build(Prepare(), backfill)
            : _withGenerated ??= Build(Prepare(), backfill);
    }

    /// <summary>取值段：列合成 → 钩子填充 → 契约校验 → 行 × 列的实参值。只跑一次。</summary>
    Preparation Prepare()
    {
        if (_preparation is { } done)
            return done;

        var registry = _schemas ?? _orm.Schemas;
        var contract = registry.Contract<T>();
        var schema = registry.Schema<T>();
        var validator = registry.Validator<T>();
        var audit = _orm.Aop.AuditValue;

        var columns = new List<ColumnContract>(contract.Columns.Length);
        var ordinals = new List<int>(contract.Columns.Length);
        var keys = new List<ColumnContract>();
        var keyOrdinals = new List<int>();

        for (var ordinal = 0; ordinal < contract.Columns.Length; ordinal++)
        {
            var column = contract.Columns[ordinal];

            // 自增列不进列清单：它的值由库决定，写进去只会得到一个"填的数被忽略"的错。
            // 要显式写自增列是 IDENTITY_INSERT 那条路（本版本未接）。
            if (column.IsIdentity)
            {
                keys.Add(column);
                keyOrdinals.Add(ordinal);

                continue;
            }

            // 并发列（非 AppSetsValue）不进列清单：整型 Version 由 ORM 在 UPDATE 里 +1，
            // 初始值由列默认值（建议 0）给；它也不进 AuditValue 与契约校验——一列不写出去，就没有可校验的值。
            // 应用给值那一族（AppSetsValue，如 ABP 的 ConcurrencyStamp）例外：新值由应用生成、要随行写出去，
            // 所以进列清单、也进 AuditValue 与校验。
            if (column.IsConcurrencyToken && !column.AppSetsValue)
                continue;

            columns.Add(column);
            ordinals.Add(ordinal);
        }

        // 回填集只有自增列：rowversion 支持已移除，并发令牌全是应用自维护的，不需要语句后回读。
        ColumnContract[] keyColumns = [.. keys];
        int[] identityOrdinals = [.. keyOrdinals];

        var traces = new List<HookTrace>();
        var cells = new object?[_rows.Length][];
        var failures = new List<ValidationFailure>();
        var rowFailures = new List<ValidationFailure>();
        var step = 0;

        for (var row = 0; row < _rows.Length; row++)
        {
            var entity = _rows[row] ?? throw new QuickSqlException($"第 {row} 行是 null：插入集合里不能有 null 实体。");

            cells[row] = new object?[columns.Count];

            // 顺序是「先填充、后校验」：租户列这类 NOT NULL 列正是靠 AuditValue 补上的，
            // 反过来会把钩子刚填好的值判成缺，或把本该由钩子补的列静默放过。
            for (var column = 0; column < columns.Count; column++)
            {
                var ordinal = ordinals[column];
                var value = schema.GetValue(entity, ordinal);

                // 未订阅即零成本：不订阅就不构造事件对象。
                if (audit is null)
                {
                    cells[row][column] = value;
                    continue;
                }

                var @event = new AuditValueEvent(entity, columns[column], value, "insert", written => schema.SetValue(entity, ordinal, written));

                // 改写类钩子的异常直接向上失败：吞掉等于写出一份"填充没发生"的行。
                audit(@event);

                if (@event.WasSet)
                {
                    traces.Add(new HookTrace(step++, "AuditValue", HookCategory.Rewrite, $"{columns[column].MemberName} = {StatementEmitter.Text(value)}", $"{columns[column].MemberName} = {StatementEmitter.Text(@event.CurrentValue)}"));
                    value = @event.CurrentValue;
                }

                cells[row][column] = value;
            }

            if (validator.Mode == ValidationMode.Off)
                continue;

            rowFailures.Clear();

            if (validator.TryValidate(entity, rowFailures))
                continue;

            // 单行时不加行号：那时"哪一行"没有意义，消息文本已经点了成员与列。
            foreach (var failure in rowFailures)
                failures.Add(_rows.Length == 1 ? failure : failure with { Message = $"[第 {row} 行] {failure.Message}" });
        }

        if (failures.Count > 0)
            throw new ValidationFailedException(
                $"{_rows.Length} 行插入被拒绝：{failures.Count} 项违反库契约（ValidationMode.{validator.Mode}）。整批先校验后执行，一行都没写进库。",
                failures);

        return _preparation = new Preparation(
            contract,
            schema,
            [.. columns],
            [.. ordinals],
            keyColumns,
            identityOrdinals,
            keyColumns,
            identityOrdinals,
            cells,
            traces)
        {
            Groups = SplitGroups(contract, schema),
        };
    }

    /// <summary>分表实体把整批按目标片分组（片内保留入参顺序的行下标，片的先后按各片首行第一次出现的先后），
    /// 非分表实体交回 null = "整批同一张表，照旧按连续区间切块"。算在取值段而不是发射段：分片键的读数
    /// 要在 AuditValue 之后定格，发射段再读就可能读到钩子改过的与没改过的两份值，同一批行进了不同的片。
    /// 分片键为空的那一行当场抛：一条都不写，不把行静默送进"本月"那张表。</summary>
    List<(TableInfo Table, int[] Rows)>? SplitGroups(EntityContract contract, IEntityTypeSchema<T> schema)
    {
        if (contract.Table.Split is not { } split)
            return null;

        var ordinal = Array.IndexOf(contract.Columns, contract.ByMember[split.MemberName]);
        var groups = new List<(TableInfo Table, List<int> Rows)>();
        var index = new Dictionary<TableInfo, int>();

        for (var row = 0; row < _rows.Length; row++)
        {
            var table = SplitRouting.Resolve(contract.Table, split, schema.GetValue(_rows[row], ordinal));

            if (index.TryGetValue(table, out var at))
                groups[at].Rows.Add(row);
            else
            {
                index[table] = groups.Count;
                groups.Add((table, [row]));
            }
        }

        return [.. groups.ConvertAll(g => (g.Table, g.Rows.ToArray()))];
    }

    /// <summary>发射段：按参数预算的公式分块，每块一份独立 AST + DialectSql + 参数表。</summary>
    InsertPlan Build(Preparation preparation, Backfill backfill)
    {
        var provider = _orm.Provider;
        var dialect = provider.Dialect;
        var columns = preparation.Columns;
        var budget = provider.Bulk?.ParameterBudget ?? StatementEmitter.ConservativeParameterBudget;
        var traces = new List<HookTrace>(preparation.Traces);
        var step = traces.Count;

        if (_rows.Length == 0)
            return new InsertPlan([], 0, columns.Length, 0, budget, "0 行：不产生任何语句，执行直接返回 0。", traces) { Provider = provider };

        RequireColumns(preparation);

        var cm = ChunkMath(preparation, backfill);
        var rowsPerStatement = cm.RowsPerStatement;
        var returning = cm.Returning;
        var postRead = cm.PostRead;
        var degraded = cm.Degraded;

        // 参数预算先留十分之一的余量（文本里还有表名/列名/OUTPUT），再除以每行参数个数，至少 1 行。
        // 请求把块宽压下来或按请求逐条，都走同一个出口取数（见 ChunkRows）。
        var budgetRows = StatementEmitter.RowsPerStatement(budget, columns.Length);

        var chunks = new List<InsertChunk>((_rows.Length + rowsPerStatement - 1) / rowsPerStatement);

        // 建一段文本：不分表时是"连续的这几行"（ordinals 为 null，回填按 FirstRow + 行号对回去），
        // 分表时是"这一张片的那几行"，下标不连续，块自带那份下标表。
        // 两条路共用同一段发射与钩子代码——差别只在表位给哪张表、哪几行进这一块。
        void EmitChunk(TableInfo table, int[]? ordinals, int first, int count)
        {
            var ast = new InsertStatement
            {
                Table = new TableRef(0, QuickSqlOrm.AliasAt(0), table, preparation.Contract),
                Columns = columns,
                Rows = ordinals is null
                    ? RowsOf(preparation.Cells, first, count, columns)
                    : RowsOf(preparation.Cells, ordinals, columns),

                // 回读形不发 RETURNING：键不是这条 INSERT 的结果集，是同一句命令尾巴上那条 SELECT 的。
                Returning = postRead ? [] : returning,
            };

            var writer = new SqlWriter(new StringBuilder(EstimateLength(columns, count)), count * columns.Length, dialect.ParameterPrefix, dialect.ParameterNamer);
            dialect.Emit(in ast, writer);

            if (postRead)
            {
                writer.Append(" ; ");
                provider.Keys.EmitPostStatementKeyRead(writer, returning[0]);
            }

            var emitted = new DialectSql(writer.ToSqlString(), writer.Parameters);
            var sql = StatementEmitter.ApplyBinding(_orm, StatementEmitter.ApplyCud(_orm, emitted, "insert", traces, ref step), traces, ref step);

            chunks.Add(new InsertChunk(ordinals is null ? first : ordinals[0], count, ast, sql) { RowOrdinals = ordinals });
        }

        if (preparation.Groups is null)
        {
            for (var first = 0; first < _rows.Length; first += rowsPerStatement)
                EmitChunk(preparation.Contract.Table, null, first, Math.Min(rowsPerStatement, _rows.Length - first));
        }
        else
        {
            foreach (var (table, rows) in preparation.Groups)
                for (var first = 0; first < rows.Length; first += rowsPerStatement)
                {
                    var count = Math.Min(rowsPerStatement, rows.Length - first);
                    EmitChunk(table, rows[first..(first + count)], 0, count);
                }
        }

        var reason = degraded
            ? $"{_rows.Length} 行 × {columns.Length} 列：{provider.Kind} 无批量 RETURNING 而这次要回填 → 退到 L5 逐条（{_rows.Length} 块）" +
              (postRead ? "，每块句尾接语句后回读（键在同一句命令里带回，§14 的那颗口子）" : "，而这一家连语句后回读也没有：构建到 EmitReturning 即拒") +
              $"。语义与批量一致（§12.4 的等价性），代价是 {_rows.Length} 次往返。"
            : $"{_rows.Length} 行 × {columns.Length} 列，参数预算 {budget} → 每块 {rowsPerStatement} 行（{chunks.Count} 块），L3 多值语句。";

        if (_requested == BulkMethod.SingleRow)
            reason += " 块宽 1 是按请求来的（WithBulk(SingleRow)），不是这一家给不出批量。";
        else if (_rowsPerRoundTrip is { } cap && cap < budgetRows && !degraded)
            reason += $" 块宽 {rowsPerStatement} 是请求压下来的（预算允许 {budgetRows} 行）。";

        if (preparation.Groups is { Count: > 1 } shards)
            reason += $" 这批行分布在 {shards.Count} 张片上：块按片切，跨片不共用一条语句（一条 INSERT 只有一个目标表）。";

        if (chunks.Count > 1)
        {
            // 文案按 provider 的实际行为分支，不写一句两可的：声明了事务位的家，执行段真的包一条
            // 事务整批提交（SendAtomicallyAsync 与这里的判据是同一颗 TransactionCapability.Declared）；
            // 没声明的家（ClickHouse、TDengine）逐块 autocommit，中途失败半批已提交——行为诚实条款
            // 在这一格与 §12.4 的台账说同一句话。
            reason += TransactionCapability.Declared(provider)
                ? " 跨块由执行段包一条事务整批提交，中途失败整批回滚（§12.4 第 8 项；环境事务在场时并入在场那条）。"
                : " 跨块不是原子的（§12.4 第 8 项）：这一家未声明事务位，逐块 autocommit 直发，中途失败半批已提交；要整批原子就包 §6 的事务。";
        }

        return new InsertPlan(chunks, _rows.Length, columns.Length, rowsPerStatement, budget, reason, traces) { Provider = provider };
    }

    readonly record struct Chunking(int RowsPerStatement, ColumnContract[] Returning, bool PostRead, bool Degraded, Backfill Backfill);

    /// <summary>分块数学：Build 与执行路快路径共用同一颗，两处不许各算一遍。
    /// 回填集为空就没有那一档：带 Returning 的文本会生成一条「看着像在回填」的普通 INSERT；
    /// 执行口自己会拒（ReadBackAsync 之前先查），但离线口是给人审阅用的，读到一条假 OUTPUT 就已经误导。</summary>
    Chunking ChunkMath(Preparation preparation, Backfill backfill)
    {
        var provider = _orm.Provider;

        RequireColumns(preparation);

        ColumnContract[] returning = backfill switch
        {
            Backfill.None => [],
            Backfill.Keys => Require(preparation.Keys, "没有自增列：回填主键那一档根本没有东西可回。主键由调用方自己生成的话直接用 Explain()/ExecuteAffrowsAsync。"),
            _ => Require(preparation.Generated, "既没有自增列也没有并发列：没有任何一列的值归库管，回填那一档无事可做。"),
        };

        var budget = provider.Bulk?.ParameterBudget ?? StatementEmitter.ConservativeParameterBudget;
        var rowsPerStatement = ChunkRows(preparation, _requested ?? BulkMethod.MultiValue);
        var degraded = false;

        // L3 → L5 的那一跳：没有批量 RETURNING/OUTPUT 的库要回填，只能逐条。
        // SQL Server 走不到（SupportsBulkKeyRetrieval = true），达梦/Oracle 系必然走到。
        if (backfill != Backfill.None && !provider.Keys.SupportsBulkKeyRetrieval)
        {
            rowsPerStatement = 1;
            degraded = true;
        }

        // 逐条之后键落在哪里：资格收窄到三件同时成立——这一家没有批量 RETURNING、声明了"语句后回读"、
        // 而回填集恰好是一颗自增列。并发列与多颗键不在回读句给得出的东西里，照旧走拒绝路径，不假装覆盖。
        var postRead = degraded && provider.Keys.SupportsPostStatementKeyRead && returning is [{ IsIdentity: true }];

        return new Chunking(rowsPerStatement, returning, postRead, degraded, backfill);
    }

    /// <summary>执行路计划：CudBuilding 在场时走全量 Build（整句改写钩子要看得见真发射，缓存绕开）；
    /// 否则文本按 WriteTextKey 缓存、每批只从 Cells 直登记 facts——省掉每格 ParameterValue AST record
    /// 与整遍 Emit 走树（v11.0.0 第二笔写侧分配杠杆；Explain/ToSql/回放路照旧全量 Build，门禁②不动）。</summary>
    (List<ExecChunk> Chunks, int RowsPerStatement) ExecPlan(
        Preparation preparation, Backfill backfill, List<HookTrace> traces)
    {
        var cm = ChunkMath(preparation, backfill);

        if (_rows.Length == 0)
            return ([], cm.RowsPerStatement);

        if (_orm.Aop.CudBuilding is not null)
        {
            var plan = Plan(backfill);

            return ([.. plan.Chunks.Select(static c => new ExecChunk(c.FirstRow, c.RowCount, c.RowOrdinals, c.Sql))], plan.RowsPerStatement);
        }

        return (ExecChunks(preparation, cm, traces), cm.RowsPerStatement);
    }

    List<ExecChunk> ExecChunks(Preparation preparation, Chunking cm, List<HookTrace> traces)
    {
        var provider = _orm.Provider;
        var dialect = provider.Dialect;
        var binder = provider.Values;
        var columns = preparation.Columns;
        var rowsPerStatement = cm.RowsPerStatement;
        var step = traces.Count;
        var chunks = new List<ExecChunk>((_rows.Length + rowsPerStatement - 1) / rowsPerStatement);

        if (_orm.WriteTextCache.Count > 256)
            _orm.WriteTextCache.Clear();

        void One(TableInfo table, int[]? ordinals, int first, int count)
        {
            var key = new WriteTextKey(table, preparation.Contract, count, cm.Backfill, cm.PostRead, dialect.ParameterNamer, dialect.ParameterPrefix);
            var text = _orm.WriteTextCache.GetOrAdd(key, _ => EmitTextOnce(preparation, table, ordinals, first, count, cm));

            // 丢文本的书写器共享同一张参数表：编号纪律（NextParameterName 长在表上）与缓存文本里的占位符同源。
            var parameters = new ParameterTable(count * columns.Length + (cm.PostRead ? 1 : 0));
            var scratch = new SqlWriter(new StringBuilder(), parameters, dialect.ParameterPrefix, dialect.ParameterNamer);

            for (var row = 0; row < count; row++)
            {
                var source = preparation.Cells[ordinals is null ? first + row : ordinals[row]];

                for (var column = 0; column < columns.Length; column++)
                {
                    var name = scratch.NextParameterName();
                    scratch.AppendParameter(name, binder.FactsOf(name, source[column], columns[column]), columns[column]);
                }
            }

            if (cm.PostRead)
                provider.Keys.EmitPostStatementKeyRead(scratch, cm.Returning[0]);

            var sql = StatementEmitter.ApplyBinding(_orm, new DialectSql(text, parameters), traces, ref step);

            chunks.Add(new ExecChunk(first, count, ordinals, sql));
        }

        if (preparation.Groups is null)
        {
            for (var first = 0; first < _rows.Length; first += rowsPerStatement)
                One(preparation.Contract.Table, null, first, Math.Min(rowsPerStatement, _rows.Length - first));
        }
        else
        {
            foreach (var (table, rows) in preparation.Groups)
                for (var first = 0; first < rows.Length; first += rowsPerStatement)
                {
                    var count = Math.Min(rowsPerStatement, rows.Length - first);
                    One(table, rows[first..(first + count)], 0, count);
                }
        }

        return chunks;
    }

    /// <summary>缓存 miss 时的一次性发射：AST + writer 走老路一遍，只取文本（参数随 writer 丢弃）。
    /// 缓存路保证 CudBuilding 未订阅（订阅走全量），ApplyBinding 不改文本，故两钩子都不在这里过。</summary>
    string EmitTextOnce(Preparation preparation, TableInfo table, int[]? ordinals, int first, int count, Chunking cm)
    {
        var dialect = _orm.Provider.Dialect;
        var columns = preparation.Columns;

        var ast = new InsertStatement
        {
            Table = new TableRef(0, QuickSqlOrm.AliasAt(0), table, preparation.Contract),
            Columns = columns,
            Rows = ordinals is null
                ? RowsOf(preparation.Cells, first, count, columns)
                : RowsOf(preparation.Cells, ordinals, columns),
            Returning = cm.PostRead ? [] : cm.Returning,
        };

        var writer = new SqlWriter(new StringBuilder(EstimateLength(columns, count)), count * columns.Length, dialect.ParameterPrefix, dialect.ParameterNamer);
        dialect.Emit(in ast, writer);

        if (cm.PostRead)
        {
            writer.Append(" ; ");
            _orm.Provider.Keys.EmitPostStatementKeyRead(writer, cm.Returning[0]);
        }

        return writer.ToSqlString();
    }

    ColumnContract[] Require(ColumnContract[] columns, string whyEmpty)
        => columns.Length > 0 ? columns : throw new QuickSqlException($"{Prepare().Table} {whyEmpty}");

    /// <summary>每格都参数化；ParameterBinding 的回放在 StatementEmitter.ApplyBinding，三条写链共用一份。
    /// 不分表走这一颗，一块不给它多分配一个下标数组（为分表把连续区间物化成 int[] 是让整批调用方替它付钱）。</summary>
    static IReadOnlyList<IReadOnlyList<SqlExpression?>> RowsOf(object?[][] cells, int first, int count, ColumnContract[] columns)
    {
        var rows = new IReadOnlyList<SqlExpression?>[count];

        for (var row = 0; row < count; row++)
        {
            var source = cells[first + row];
            var values = new SqlExpression?[columns.Length];

            // 每一格都是参数：这一版不产生 DEFAULT 格（那要走"部分列插入"）。
            // 值为 null 也照样参数化成 NULL，而不是让那一格落 DEFAULT——有默认值约束的列上这两者不同。
            for (var column = 0; column < columns.Length; column++)
                values[column] = new ParameterValue(source[column], columns[column]);

            rows[row] = values;
        }

        return rows;
    }

    /// <summary>分表那一块：行在入参数组里不连续（按月切表时相邻两行可以隔三个月），按那一份下标表取行，
    /// 其余与上面那颗相同。内层不抽共享方法：总共三行，抽取要为每次分块多走一层调用与一个数组。</summary>
    static IReadOnlyList<IReadOnlyList<SqlExpression?>> RowsOf(object?[][] cells, int[] ordinals, ColumnContract[] columns)
    {
        var rows = new IReadOnlyList<SqlExpression?>[ordinals.Length];

        for (var row = 0; row < rows.Length; row++)
        {
            var source = cells[ordinals[row]];
            var values = new SqlExpression?[columns.Length];

            for (var column = 0; column < columns.Length; column++)
                values[column] = new ParameterValue(source[column], columns[column]);

            rows[row] = values;
        }

        return rows;
    }

    /// <summary>只用于 StringBuilder 的预容量：每颗参数按 "@p123, " 估 7 个字符。</summary>
    static int EstimateLength(ColumnContract[] columns, int rows)
    {
        var length = 96 + rows * (columns.Length * 7 + 4);

        foreach (var column in columns)
            length += column.ColumnName.Length + 3;

        return length;
    }

    /// <summary>集群从契约的表位算：写侧永远是主库那一格，所以这里只带名字，不带角色——
    /// 那个结论由 AdoExecutor.RentAsync 一处下，两处各下一遍就会漂移。</summary>
    ExecutionTag Tag()
    {
        var table = Prepare().Contract.Table;

        return new ExecutionTag("insert", [table.Name], DataSourceRouting.ClusterOf(table))
        {
            ContractByTable = _contractByTable,
        };
    }

    /// <summary>取值段的产物。Cells 已经是 AuditValue 之后的值，
    /// 所以三个出口共用它 = 同一份数据、几种文本。</summary>
    sealed record Preparation(
        EntityContract Contract,
        IEntityTypeSchema<T> Schema,
        ColumnContract[] Columns,
        int[] Ordinals,
        ColumnContract[] Keys,
        int[] KeyOrdinals,
        ColumnContract[] Generated,
        int[] GeneratedOrdinals,
        object?[][] Cells,
        IReadOnlyList<HookTrace> Traces)
    {
        /// <summary>分表实体的目标片分组，null = 不分表（整批同一张表，切块照旧走连续区间）。
        /// 片的内容是那几行在入参数组里的下标，一个块装的行可以不连续，回填仍按 InsertChunk.RowOrdinals 对得回去。
        /// 在取值段一次算完：发射段、装载通道、往返次数估算三处都要分组，而分片键值刚被 AuditValue 填过——
        /// 三处各读各的就会给出三份可能不同的分片答案。</summary>
        public IReadOnlyList<(TableInfo Table, int[] Rows)>? Groups { get; init; }

        public string Table => Contract.Table.Name;
    }
}

/// <summary>发射段要不要带 Returning，以及带哪几列。三档而不是布尔：「回填主键」（公开口那一档）与
/// 「回填库里给的那些列」（跟踪器那一档）是两件事，只有后者在 OUTPUT 里多出并发列一列。
/// 顶层 internal：文本缓存键（WriteTextKey）要拿它当维度，嵌套私有 enum 够不着。</summary>
internal enum Backfill
{
    None,

    /// <summary>只有自增列。</summary>
    Keys,

    /// <summary>rowversion 支持移除后与 <see cref="Keys"/> 同集：只回填自增列，保留这一档是为了公开口不破。</summary>
    Generated,
}

/// <summary>执行路的一块：只要文本 + 参数表 + 行映射，不要 AST（AST 是 Explain/回放路的产物，
/// 执行路不读它；公开 InsertChunk.Ast 形状因此一字不动）。</summary>
internal sealed record ExecChunk(int FirstRow, int RowCount, int[]? RowOrdinals, DialectSql Sql);

/// <summary>文本缓存键：文本与值无关（纯占位符 + 表名/列名 + 回填尾巴），只随这些维度变。
/// 契约用引用相等（同一只 orm 内稳定）；列清单每批是新数组但由契约确定性派生，故不进键。</summary>
internal sealed record WriteTextKey(
    TableInfo Table, EntityContract Contract, int Width, Backfill Backfill, bool PostRead,
    Func<int, string>? Namer, char Prefix);
