using System.Collections.ObjectModel;

namespace QuickSql.Schema;

/// <summary>进程级的生成事实登记表（§12.7 A）。源生成器在每一份产出过实体事实的程序集里附一颗
/// [ModuleInitializer]：那个模块被执行到时（口径：调一次它的任一成员；"只 <c>typeof</c> 算不算"这一形
/// 本仓没有用例钉过，别拿它当保证，见 plan-g2-exit §1.3），把本程序集的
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

    // 读方读 _entries 这一份快照；_types 是它全部条目的并集。换表时先换 entries 再换 types：
    // 唯一的跨字段消费者是「先枚举 Types、再逐型回去取事实」那一路（启动期的结构同步），
    // 看得见清单里的一颗，就必须看得见它那颗取数口。反过来发布会让那一趟枚举到一张还没登记的型，
    // 当场撞 NotSupportedException，整次同步被打断。
    static volatile Entry[] _entries = [];

    static volatile ReadOnlyCollection<Type> _types = Array.Empty<Type>().AsReadOnly();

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

            // 清单按「型」去重，不是按「委托」去重：一颗 Type 只属于一个程序集，所以同一颗型被第二份
            // 取数口再带一遍只有两种来路——同一份事实登记了两遍（手工包一层 lambda 就绕过上面那道委托
            // 身份判据），或者根本不该发生。判据只看委托身份时前一种会把清单撑出重复项，而唯一的消费者
            // 按它逐张表动工：Script 档会重复发同一句 CREATE TABLE。
            var known = new HashSet<Type>(_types);
            var fresh = new List<Type>(types.Length);

            foreach (var type in types)
                if (known.Add(type))
                    fresh.Add(type);

            _entries = entries;

            if (fresh.Count > 0)
            {
                var merged = new Type[_types.Count + fresh.Count];
                _types.CopyTo(merged, 0);
                fresh.CopyTo(merged, _types.Count);
                _types = merged.AsReadOnly();
            }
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

    /// <summary>已登记的全部实体类型：各程序集内按声明序，程序集之间按登记先后。交出去的是只读门面
    /// 而不是底层那张数组——进程级清单不该让调用方改得动。</summary>
    public static IReadOnlyCollection<Type> Types => _types;
}
