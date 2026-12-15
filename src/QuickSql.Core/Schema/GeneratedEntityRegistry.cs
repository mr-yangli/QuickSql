namespace QuickSql.Schema;

/// <summary>进程级的生成事实登记表（§12.7 A）。源生成器在每一份产出过实体事实的程序集里附一颗
/// [ModuleInitializer]：那个模块第一次被碰到时（.NET 11 实测：连一次 <c>typeof</c> 都算），把本程序集的
/// 取数口连同实体清单一并登记到这里。于是默认入口（<c>QuickSqlOrm.Create</c>、<c>AddQuickSqlOrm</c>、
/// <c>new QuickSqlOrm(options)</c>）不必再让调用方手递取数口，实体分散在多个程序集时也各自到齐。
/// 这里只有静态委托与只读快照，没有「按名字找类型」那一步，trim/AOT 安全。
/// 读路径零锁：登记只发生在模块初始化那一次，读方拿到的是一次易失读下的不可变快照。</summary>
public static class GeneratedEntityRegistry
{
    sealed class Entry(GeneratedEntityLookup lookup, Type[] types)
    {
        public readonly GeneratedEntityLookup Lookup = lookup;

        public readonly Type[] Types = types;
    }

    static readonly Lock Gate = new();

    // 读方读 _entries 这一份快照；_types 是它全部条目的并集。换表时先换 types 再换 entries：
    // 读方看得见新 entries 就一定看得见新 types，反过来则可能枚举到一张还没并进去的清单。
    static volatile Entry[] _entries = [];

    static volatile Type[] _types = [];

    /// <summary>登记一份取数口与它覆盖的实体清单。模块初始化器一个模块只跑一次；这里再挡一道是因为
    /// 同一颗取数口被手工登记第二遍时清单会跟着长一倍，而清单的消费者（结构同步）按它逐张表动工。</summary>
    public static void Register(GeneratedEntityLookup lookup, params Type[] types)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        ArgumentNullException.ThrowIfNull(types);

        lock (Gate)
        {
            foreach (var existing in _entries)
            {
                if (existing.Lookup.Method == lookup.Method && ReferenceEquals(existing.Lookup.Target, lookup.Target))
                    return;
            }

            var entries = new Entry[_entries.Length + 1];
            _entries.CopyTo(entries, 0);
            entries[^1] = new Entry(lookup, types);

            var merged = new Type[_types.Length + types.Length];
            _types.CopyTo(merged, 0);
            types.CopyTo(merged, _types.Length);

            _types = merged;
            _entries = entries;
        }
    }

    /// <summary>按运行期 Type 取生成事实。命中即返回；未命中交回 false——那个实体不在任何已登记的程序集里，
    /// 或者它不满足生成条件（编译期 QuickSql003 已经点过名）。</summary>
    public static bool TryGet(Type clrType, out GeneratedEntityMetadata? metadata)
    {
        ArgumentNullException.ThrowIfNull(clrType);

        foreach (var entry in _entries)
        {
            if (entry.Lookup(clrType, out metadata))
                return true;
        }

        metadata = null;
        return false;
    }

    /// <summary>已登记的全部实体类型：各程序集内按声明序，程序集之间按登记先后。只读快照。</summary>
    public static IReadOnlyCollection<Type> Types => _types;
}
