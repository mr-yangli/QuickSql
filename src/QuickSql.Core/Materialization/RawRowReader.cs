using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using QuickSql.Metadata;

namespace QuickSql.Materialization;

/// <summary>原生 SQL 的结果集 → CLR 对象：按列名对属性名装配。与 Materializer 那三条路（实体契约、投影槽位、
/// 标量直读）的分工是这一口没有模型可读：手写 SQL 交回来的列序与列名不在 QueryModel 里，只能按名字问。
/// 反射按型一次、名字对位按场次一次：属性清单与读写口的编译只在第一次见到 T 时发生（Plans 按型存），
/// 之后每次执行只带一张一次性对照表——这一口是报表出口，一句 SQL 套在循环里跑几百次是常态用法，
/// 每执行一次问一遍属性会把"加载可以反射、调用不行"在这一支上破掉。匹配规则：对不上任何属性的列忽略
/// （手写 SQL 常带辅助列），属性拿不到列的留默认值（那句 SQL 少选一列的正当结果），一颗属性都没对上时抛
/// （整行全默认值的对象是"看起来完全合理"的空壳）。形状要求「无参构造（可见性不限） + 可写属性（get 公共、setter 可见性不限）」；构造器 DTO 与
/// record 不支持——参数顺序在这一口没有对应物，低层口 AdoExecutor.QueryAsync 自己给委托才是那种形状的落点。</summary>
public static class RawRowReader
{
    static readonly ConcurrentDictionary<Type, object> Plans = new();

    /// <summary>给一句原生 SQL 造一行读取器：可直读的标量形状读第 0 列，其余按「无参构造 + 可写属性」装配。
    /// 每次执行调一次（AdoExecutor 那几个原生口就是这么用的），按型缓存的那一份只存与结果集无关的东西，
    /// 列序号活在返回的这张一次性对照表里。</summary>
    [RequiresUnreferencedCode("行出口按运行期类型找可写属性，并为每颗属性建一次读口。")]
    [RequiresDynamicCode("行出口用表达式树编译属性读口、写口与构造函数委托。")]
    public static Func<DbDataReader, T> Create<T>()
    {
        var target = typeof(T);
        var underlying = Nullable.GetUnderlyingType(target) ?? target;

        if (IsColumnShape(underlying))
            return reader => ValueConverter.Read<T>(reader, 0);

        if (target.IsValueType)
            throw new QuickSqlException(
                $"原生 SQL 的行出口不接 {target.Name} 这种形状：它既不是可直读第 0 列的标量，也不是可建实例的类型。" +
                "要那种形状请用低层口自己给 Func<DbDataReader, T>。");

        var plan = (Plan<T>) Plans.GetOrAdd(target, _ => new Plan<T>());

        // 每次执行一张一次性对照表：-2 表示"还没问"，-1 表示"问过而没有这一列"。
        var ordinals = new int[plan.Names.Length];
        Array.Fill(ordinals, Unbound);

        return reader => plan.Materialize(reader, ordinals);
    }

    const int Unbound = -2;

    /// <summary>按型存的那一份：只含与结果集无关的东西（属性清单、读口、写口、构造委托）。列序号不能进
    /// 这一份——同一个 T 可以被两句列序不同的 SQL 用，把序号存进按型缓存就是让第二句读到第一句的对位。</summary>
    sealed class Plan<T>
    {
        public string[] Names { get; }

        // P1-3 余项：一只委托 = 一颗属性的「按序号读 + 直接赋」，值从 ValueConverter.Read<TProp> 出来
        // 直接落进 typed 属性，不过 object。旧形状是 Func<…,object>（读口装箱）+ Action<object,object?>
        // （MemberAccessors.Setter 拆箱赋值），每行每列白付一次 box+unbox；报表出口一句 SQL 套循环跑几百次，
        // 这笔按行×列涨。合成一只 typed 委托后两半都没了。
        readonly Action<T, DbDataReader, int>[] columnSetters;
        readonly Func<T> factory;

        [RequiresUnreferencedCode("按运行期类型找无参构造与可写属性。")]
        [RequiresDynamicCode("把构造与属性读写编译成委托。")]
        public Plan()
        {
            var type = typeof(T);

            var constructor = MemberAccessors.ParameterlessConstructor(type)
                ?? throw new QuickSqlException(
                    $"{type.Name} 没有无参构造（公共与内部、受保护、私有都查过）：原生 SQL 的行出口只能装配「无参构造 + 可写属性」的形状。" +
                    "构造器 DTO 与 record 请走低层口自己给 Func<DbDataReader, T>（列序由 SQL 决定，参数顺序在这里没有对应物）。");

            var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.GetSetMethod(nonPublic: true) is not null && p.GetIndexParameters().Length == 0)
                .ToArray();

            if (properties.Length == 0)
                throw new QuickSqlException(
                    $"{type.Name} 上没有可写属性，结果集没有地方落。" +
                    "要么给属性加 setter（可见性不限），要么走低层口自己给 Func<DbDataReader, T>。");

            Names = [.. properties.Select(p => p.Name)];
            columnSetters = [.. properties.Select(ColumnSetter)];
            factory = Expression.Lambda<Func<T>>(Expression.New(constructor)).CompileAotSafe();
        }

        public T Materialize(DbDataReader reader, int[] ordinals)
        {
            if (ordinals[0] == Unbound)
                Bind(reader, ordinals);

            var row = factory();

            for (var i = 0; i < ordinals.Length; i++)
            {
                if (ordinals[i] >= 0)
                    columnSetters[i](row, reader, ordinals[i]);
            }

            return row;
        }

        void Bind(DbDataReader reader, int[] ordinals)
        {
            var columns = new string[reader.FieldCount];

            for (var i = 0; i < columns.Length; i++)
                columns[i] = reader.GetName(i);

            var matched = 0;

            for (var i = 0; i < Names.Length; i++)
            {
                // 先按原样找，再按忽略大小写找：库里回什么形状由建表时那一份引号决定，
                // 而属性名只有一份写法，两种都可能对得上（达梦折大写、MySQL 系原样）。
                var ordinal = Array.FindIndex(columns, c => c == Names[i]);

                if (ordinal < 0)
                    ordinal = Array.FindIndex(columns, c => string.Equals(c, Names[i], StringComparison.OrdinalIgnoreCase));

                ordinals[i] = ordinal;
                matched += ordinal >= 0 ? 1 : 0;
            }

            if (matched == 0)
                throw new QuickSqlException(
                    $"原生 SQL 的结果集里没有一列对得上 {typeof(T).Name} 的可写属性：" +
                    $"结果集是 [{string.Join("、", columns)}]，属性是 [{string.Join("、", Names)}]。" +
                    "整行默认值的对象不是结果，它只是一句选错了列名的 SQL。");
        }

        /// <summary>一颗属性的「按序号读 + 直接赋」委托：读口（<c>ValueConverter.Read&lt;TProp&gt;</c>）与
        /// 写口（typed 属性赋值）在同一棵表达式树里合成一只 <c>Action&lt;T, DbDataReader, int&gt;</c>，
        /// 值从读口出来直接落进属性、不经 object。泛型实例在建计划时闭一次、编译成委托，之后每行不再问类型。
        /// 属性来自 <c>GetProperties(Public|Instance)</c> 且已滤 <c>GetSetMethod(nonPublic: true) != null</c>，
        /// 写口直接调 <c>property.GetSetMethod(nonPublic: true)</c> 得到的 setter；<c>Expression.Call</c>
        /// 的实参类型与 <c>ValueConverter.Read&lt;TProp&gt;</c> 的返回类型同为 <c>property.PropertyType</c>，无隐式加宽。</summary>
        [RequiresDynamicCode("把 ValueConverter.Read<TProp> 与属性赋值合成一只 typed 委托。")]
        static Action<T, DbDataReader, int> ColumnSetter(PropertyInfo property)
        {
            // 非公共 setter（protected / internal / private 等，ABP 一类实体的常态）也收：表达式树里
            // 直接调那颗 setter（JIT 编译；AOT 下走解释执行）。连 setter 都没有的属性在 Plan 构造时已滤掉。
            var write = property.GetSetMethod(nonPublic: true)
                ?? throw new QuickSqlException($"{typeof(T).Name}.{property.Name} 没有可写 setter：原生 SQL 的行出口只能装配「无参构造 + 可写属性」的形状。");

            var read = typeof(ValueConverter)
                .GetMethod(nameof(ValueConverter.Read), BindingFlags.Public | BindingFlags.Static)!
                .MakeGenericMethod(property.PropertyType);

            var entity = Expression.Parameter(typeof(T), "entity");
            var reader = Expression.Parameter(typeof(DbDataReader), "reader");
            var ordinal = Expression.Parameter(typeof(int), "ordinal");

            var assign = Expression.Call(entity, write, Expression.Call(read, reader, ordinal));

            return Expression.Lambda<Action<T, DbDataReader, int>>(assign, entity, reader, ordinal).CompileAotSafe();
        }
    }

    /// <summary>一列能装下的 CLR 形状：源生成器那份可映射判定的同一闭合集合，多加一颗 byte[]
    /// （原生 SQL 常直接选 VARBINARY/BLOB 列；实体侧不认它是因为属性到列名的映射另有渠道，不是这里也要跟着挡）。
    /// 落在这族之外的一律走对象装配那条，struct 里"三个字段"的形状会撞在「没有无参构造/没有可写属性」
    /// 那句可读的报错上，而不是被当成标量去 Convert.ChangeType。</summary>
    static bool IsColumnShape(Type type)
        => type.IsPrimitive
           || type.IsEnum
           || type == typeof(string)
           || type == typeof(byte[])
           || type == typeof(decimal)
           || type == typeof(Guid)
           || type == typeof(DateTime)
           || type == typeof(DateTimeOffset)
           || type == typeof(DateOnly)
           || type == typeof(TimeOnly)
           || type == typeof(TimeSpan);
}
