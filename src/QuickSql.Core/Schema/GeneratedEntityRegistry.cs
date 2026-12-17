using System.Collections.ObjectModel;

namespace QuickSql.Schema;

/// <summary>进程级的生成事实登记表（§12.7 A）。源生成器在每一份产出过实体事实的程序集里附一颗
/// [ModuleInitializer]：那个模块被触达时把本程序集的取数口连同实体清单一并登记到这里。
/// <b>触达口径已实测（2026-12-16，.NET 11 CoreCLR ∶ 独立小程序集 ∶ 宿主只做 <c>typeof</c> 与把它当泛型实参,
/// 不调方法、不读静态字段、不实例化）：登记表在那之后即可命中</b>——即 <c>typeof</c> 足以触发模块初始化。
/// 取不到时 <c>GeneratedEntitySchemaRegistry.Facts</c> 还会就地补跑一次模块构造器再重试（幂等、只在要抛的
/// 路上跑），所以这条承诺不再单靠运行期语义。
/// 于是默认入口（<c>QuickSqlOrm.Create</c>、<c>AddQuickSqlOrm</c>、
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

    // 读方读 _entries 这一份快照；_types 是它全部条目的并集。换表时先换 entries 再换 types：
    // 唯一的跨字段消费者是「先枚举 Types、再逐型回去取事实」那一路（启动期的结构同步），
    // 看得见清单里的一颗，就必须看得见它那颗取数口。反过来发布会让那一趟枚举到一张还没登记的型，
    // 当场撞 NotSupportedException，整次同步被打断。
    static volatile Entry[] _entries = [];

    static volatile ReadOnlyCollection<Type> _types = Array.Empty<Type>().AsReadOnly();

    /// <summary>登记一份取数口与它覆盖的实体清单。模块初始化器一个模块只跑一次；这里再挡两道，因为
    /// 清单唯一的消费者（结构同步）按它逐张表动工：<b>同一来源重登记是替换（幂等）</b>，
    /// <b>两个来源抢同一颗型当场抛</b>（不按登记次序静默取胜）。全程零反射：只有委托身份与类型引用。</summary>
    public static void Register(GeneratedEntityLookup lookup, params Type[] types)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        ArgumentNullException.ThrowIfNull(types);

        lock (Gate)
        {
            Entry? sameSource = null;

            foreach (var existing in _entries)
            {
                // 同一颗型由<b>两个不同来源</b>各报一份事实 → 当场抛，不按登记顺序取胜。
                // 理由与备份线那颗目录一致：这一格没有"取哪一份都对"的序——两份事实的表名与列清单
                // 可以不同，取胜次序取决于程序集登记的先后，而那正是改名重构会动的东西；建出来的表
                // 跟着换姓，症状推迟到第一次写入或第一次同步才现形。
                if (existing.Lookup.Method == lookup.Method && ReferenceEquals(existing.Lookup.Target, lookup.Target))
                {
                    sameSource = existing;
                    continue;
                }

                foreach (var type in types)
                    foreach (var claimed in existing.Types)
                        if (claimed == type)
                            throw new InvalidOperationException(
                                $"实体 {type.FullName} 被两个来源同时登记进生成事实登记表：已登记的一方与本方。" +
                                "一颗 CLR 类型只属于一个程序集、只该有一份生成事实；同时出现两份说明有程序集" +
                                "把别人的实体报进了自己的清单（或手工登记时递错了取数口）。" +
                                "取哪一份取决于登记次序，而那是改名重构会动的东西，所以这里不当作可以静默裁决的冲突。");
            }

            // 同一来源重登记是<b>替换</b>（幂等）：模块初始化跑过一次之后，宿主在组装根再显式调一次
            // 是合法组合，而同一座程序集对同一颗类型只可能有一份生成事实。清单必须与已登记的那一份
            // 逐型相同——替换时先换 entries 再换 types，这中间读方可能拿着旧 Types 快照来取数；
            // 两份清单一旦不同，旧快照里就会有一颗在新 entries 里查不到的型，当场撞 NotSupportedException。
            if (sameSource is not null)
            {
                if (!SameTypeSet(sameSource.Types, types))
                    throw new InvalidOperationException(
                        "同一来源重登记携带的实体清单与已登记的那一份不同：模块初始化器报的是本程序集的全部生成实体，" +
                        "重登记必须是同一份清单（幂等替换）；换了清单说明调用方递错了取数口或手改了 Types。");

                var replaced = new Entry[_entries.Length];
                _entries.CopyTo(replaced, 0);
                replaced[Array.IndexOf(replaced, sameSource)] = new Entry(lookup, (Type[])types.Clone());
                _entries = replaced;
                RebuildTypes();
                return;
            }

            // 自己持有一份副本：生成物里那颗 Types 是 `public static readonly Type[]`——readonly 锁的是引用、
            // 不是元素，任何宿主都能写进去。下面的 RebuildTypes 每次登记都要重读各条目的清单，若不拷贝，
            // 一次外部改写就会进进程级清单（登记时刻已经过去的条目也会被连带改写）。
            var owned = (Type[])types.Clone();

            var entries = new Entry[_entries.Length + 1];
            _entries.CopyTo(entries, 0);
            entries[^1] = new Entry(lookup, owned);
            _entries = entries;
            RebuildTypes();
        }
    }

    static bool SameTypeSet(Type[] existing, Type[] incoming)
    {
        var left = new HashSet<Type>(existing);
        var right = new HashSet<Type>(incoming);

        return left.SetEquals(right);
    }

    /// <summary>清单 = 各条目所报类型的并集，按登记先后。逐型去重只是兜底（跨来源的重复在 Register
    /// 入口就已经抛了），这里保证的是"清单里不会同时躺着两颗一模一样的型"——Script 档按它逐张表动工。</summary>
    static void RebuildTypes()
    {
        var known = new HashSet<Type>();
        var list = new List<Type>();

        foreach (var entry in _entries)
            foreach (var type in entry.Types)
                if (known.Add(type))
                    list.Add(type);

        _types = list.AsReadOnly();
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

    /// <summary>已登记的全部实体类型：各程序集内按声明序，程序集之间按登记先后。交出去的是只读门面
    /// 而不是底层那张数组——进程级清单不该让调用方改得动。</summary>
    public static IReadOnlyCollection<Type> Types => _types;
}
