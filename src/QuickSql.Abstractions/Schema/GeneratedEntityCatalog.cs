namespace QuickSql.Schema;

/// <summary>跨程序集的 G1 事实聚合目录：源生成器按编译期产出实体事实，一份程序集一颗取数口
/// （<c>QuickSqlGeneratedMetadata.TryGet</c>），而多程序集宿主——模块库各自带实体——要的是一颗能吃下
/// 全部生成物的 lookup。这一颗就是那道接缝：每份生成物在自己的模块初始化里把事实条目登记进来
/// （见 <c>EntityFactsWriter.RenderLookup</c> 产出的 <c>Facts</c> / <c>Register</c> / <c>[ModuleInitializer]</c>），
/// 读侧把它们串成一条 <see cref="GeneratedEntityLookup"/> 链，另交一份合并后的类型清单给结构同步。
///
/// <para><b>为什么是"有人来报"而不是"扫一遍"</b>：目录全程没有 <c>Assembly.GetReferencedAssemblies</c>、
/// <c>Type.GetType</c>、<c>MakeGenericType</c>——那正是 G1 相对 G2 的全部内容，一旦在这里反射，"静态保证"
/// 就只剩下注册表那一格了。代价随之而来且要说在明处：<b>没登过场的程序集不在册上</b>。这一格是可修的，
/// 而修法不是反射：模块库在自己的组装根里调一次 <c>QuickSqlGeneratedMetadata.Register()</c>
/// （同一来源重登记是替换，幂等），或让宿主先摸一次那座程序集的任一类型。</para>
///
/// <para><b>线程安全</b>：写侧一把锁串行（不同模块的模块初始化可以由不同线程各自首次触碰而并发跑到这里），
/// 读侧一次易失读拿到冻结的段数组与清单，登记之后整条读路无锁。写侧先换段、后换清单（两次易失写，
/// 后一道把前一道释放出去），所以"清单里有这颗类型而链答不出"那种半截状态读不到——清单永远是链的子集。</para>
///
/// <para><b>重复登记的处置：报错，不按序取胜。</b>同一颗 CLR 类型由两个来源各报一份事实时当场抛。
/// 理由是这一格没有"取哪一份都对"的序：两份事实的表名与列清单可以不同，取胜次序取决于程序集名的字典序，
/// 而那是改名重构会动的东西——建出来的表跟着换姓，症状推迟到第一次写入或第一次同步。报错只在启动期付一次，
/// 消息点得出是哪两个来源、往哪走。同一来源重登记则相反，是替换（幂等）：模块初始化跑过一次、
/// 宿主又显式调一次 <c>Register</c> 是合法组合，而同一座程序集对同一颗类型只可能有一份生成事实。</para>
///
/// <para><b>一座程序集、两份装载</b>：来源键是程序集名，所以同一颗程序集被装进两个 <c>AssemblyLoadContext</c>
/// 时，后登的那一份替换掉前一份（实测：目录里仍只有一个来源，链只对后一座的 <see cref="Type"/> 颗答得出）。
/// 插件热装载与多副本宿主要让每座装载报自己的来源名（<c>Register($"{程序集}#{装载标记}", 事实)</c>）或各建一颗目录；
/// 而旧副本已经卸载之后的重登记，正是"同来源替换"这一格的正当用途。</para>
///
/// <para><b>不做的事</b>：不裁掉被 Fluent 配置过的实体、不换算列名、不管表名撞车——那些判据住在注册表与
/// 收尾器里（各写一份就会漂），目录只管"哪颗类型由哪座程序集在哪一刻报过"。</para>
/// </summary>
public sealed class GeneratedEntityCatalog
{
    /// <summary>进程级默认目录：生成物的模块初始化登记进这一颗，宿主不另建时就把这一颗交给注册口。</summary>
    public static GeneratedEntityCatalog Shared { get; } = new();

    /// <summary>一座程序集的登记段。登记那一刻抄的是<em>条目数组</em>（不是条目内部的列清单）：
    /// 调用方之后往自己那份 List 里增删、换条目，都不该动到已经在册的账——在册的事实与建出来的表得是同一份。</summary>
    sealed class Segment(string source, GeneratedEntityMetadata[] facts)
    {
        public readonly string Source = source;
        public readonly GeneratedEntityMetadata[] Facts = facts;
    }

    readonly object _gate = new();
    readonly Dictionary<string, Segment> _bySource = new(StringComparer.Ordinal);

    /// <summary>类型 → 来源。冲突判据与"同来源重登记先摘旧格"都读这一颗，只在锁内碰。</summary>
    readonly Dictionary<Type, string> _owner = [];

    volatile Segment[] _segments = [];
    volatile IReadOnlyList<Type> _types = [];
    readonly GeneratedEntityLookup _lookup;

    public GeneratedEntityCatalog() => _lookup = Find;

    /// <summary>合并后的取数口：按来源名序逐段走各自的事实数组，比到第一条命中即交回。
    /// 形状与生成物自己那颗 <c>TryGet</c> 同族（一串引用相等比较），没有字典、没有反射。
    /// 它是活读：登记在构造注册表之后才登场的程序集，下一次问就答得出。</summary>
    public GeneratedEntityLookup Lookup => _lookup;

    /// <summary>合并后的实体类型清单：去重、按类型全名序（<c>StringComparer.Ordinal</c>）。
    /// 这把尺子与生成器排 <c>AllTypes</c> 时同源，所以单来源目录交回的次序与今天逐字一致（离线册
    /// <c>A_single_source_merged_list_equals_the_emitted_all_types_list_verbatim</c> 拿整册生成实体核过），
    /// 而跨来源合并的建表次序与程序集的装载次序无关——同步脚本因此可复现。</summary>
    public IReadOnlyList<Type> Types => _types;

    /// <summary>在册的清单是否为空。没有生成物挂进编译时它就是 true，此时目录是一条空链：
    /// 每一颗类型都答 false，注册表因此逐条退回兜底档（混合档）或拒绝（G1-only 档）。</summary>
    public bool IsEmpty => _types.Count == 0;

    /// <summary>已登记的来源名，序与取数口走链的次序一致。给诊断与测试盘点用。</summary>
    public IReadOnlyList<string> Sources
    {
        get
        {
            var segments = _segments;
            var names = new string[segments.Length];
            for (var i = 0; i < segments.Length; i++)
                names[i] = segments[i].Source;
            return names;
        }
    }

    /// <summary>登一座程序集的生成事实。同名 <c>source</c> 再登记一次是替换（摘掉旧条目占的格、按新清单重占），
    /// 所以一份筛过的清单可以覆盖上一份全量的；不同 <c>source</c> 抢同一颗类型则当场抛——判据见类型注释。
    /// 抛的那一刻账一点没动（先整段判冲突、后整段改归属），失败的登记留不下"占着格却不在册"的幽灵来源。</summary>
    public void Register(string source, IReadOnlyList<GeneratedEntityMetadata> facts)
    {
        ArgumentException.ThrowIfNullOrEmpty(source);
        ArgumentNullException.ThrowIfNull(facts);

        var snapshot = new GeneratedEntityMetadata[facts.Count];
        for (var i = 0; i < facts.Count; i++)
            snapshot[i] = facts[i] ?? throw new ArgumentException(
                $"来源「{source}」的清单第 {i} 格是 null：G1 事实册里不能有洞。", nameof(facts));

        lock (_gate)
        {
            // 两遍走：先整段判冲突、后整段改账。反过来写的代价是"抛在半路"——_owner 里留下
            // 一个从未登记成功的来源占着的格，而那份幽灵归属会让后来者撞在一颗不存在的事实上。
            foreach (var fact in snapshot)
                if (_owner.TryGetValue(fact.ClrType, out var owner) && owner != source)
                    throw new InvalidOperationException(
                        $"实体 {Key(fact.ClrType)} 由两份生成物分别报在「{owner}」与「{source}」名下，聚合目录拒绝合并：同一颗 CLR 类型只能有一份 G1 事实，" +
                        $"而两份事实的表名与列清单可以不同——按来源名序取胜等于让建出来的表跟着程序集改名一起变。" +
                        $"出路三选一：① 让其中一座不再为它生成（实体只住一处）；② 给后登的那座一份筛过的清单；③ 各自用一颗 new GeneratedEntityCatalog() 而不是共用这一颗。");

            if (_bySource.TryGetValue(source, out var previous))
                foreach (var fact in previous.Facts)
                    if (_owner.TryGetValue(fact.ClrType, out var owner) && owner == source)
                        _owner.Remove(fact.ClrType);

            foreach (var fact in snapshot)
                _owner[fact.ClrType] = source;

            _bySource[source] = new Segment(source, snapshot);

            var segments = new Segment[_bySource.Count];
            _bySource.Values.CopyTo(segments, 0);
            Array.Sort(segments, static (a, b) => string.CompareOrdinal(a.Source, b.Source));

            // 先段后清单：读侧若拿到了新清单，那条链一定也已经答得出清单里的每一颗。
            _segments = segments;
            _types = Merge(segments);
        }
    }

    bool Find(Type clrType, out GeneratedEntityMetadata? metadata)
    {
        metadata = null;

        var segments = _segments;

        for (var i = 0; i < segments.Length; i++)
        {
            var facts = segments[i].Facts;

            for (var j = 0; j < facts.Length; j++)
                if (facts[j].ClrType == clrType)
                {
                    metadata = facts[j];
                    return true;
                }
        }

        return false;
    }

    static IReadOnlyList<Type> Merge(Segment[] segments)
    {
        var seen = new HashSet<Type>();
        var list = new List<Type>();

        foreach (var segment in segments)
            foreach (var fact in segment.Facts)
                if (seen.Add(fact.ClrType))
                    list.Add(fact.ClrType);

        list.Sort(static (a, b) => string.CompareOrdinal(Key(a), Key(b)));

        return list.AsReadOnly();
    }

    /// <summary>排序键。泛型类型参数那一格 <c>FullName</c> 是 null，退到 <c>Name</c> 只为让这把尺子是全函数——
    /// 目录不判"这颗类型配不配当实体"，那是生成器（QuickSql003）与注册表的事。</summary>
    static string Key(Type clrType) => clrType.FullName ?? clrType.Name;
}
