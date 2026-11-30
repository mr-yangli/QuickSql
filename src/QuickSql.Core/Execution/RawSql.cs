using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using QuickSql.Sql;

namespace QuickSql.Execution;

/// <summary>原生 SQL 侧的「文本 + 参数对象」→ DialectSql。文本一颗不动：这一口的全部前提是
/// "这句话是你自己写的"，所以这里只做参数命名，不做占位符改写、语法校验、补引号——
/// 任何一件做了，用户写的 SQL 就不再是他写的那一句。</summary>
public static class RawSql
{
    /// <summary>原生 SQL 在 AOP 与日志里的操作名。表清单恒空：这一口的文本可以碰任何表，
    /// ExecutionTag 那个槽位说的只有"链式模型知道自己在动哪几张表"，这里没有模型。</summary>
    public static ExecutionTag Tag { get; } = new("raw", []);

    /// <summary>参数这一侧的 trim 代价，AdoExecutor 那几个转发口的标注复用的是同一句话。</summary>
    internal const string ParameterMessage = "参数对象按运行期类型取公共属性与属性值。";

    /// <summary>参数名 = parameterPrefix + 属性名，与生成 SQL 那条路的口径一致：文本里的占位符由 SQL 作者写，
    /// 名字由属性名给，两边必须同形。位置式占位符（GBase 8s 的 ?）没有名字可挂，当场抛——
    /// 按属性名编号会造出驱动收不到的名字，症状是"参数没绑上"那种看不出原因的错。</summary>
    [RequiresUnreferencedCode(ParameterMessage)]
    public static DialectSql ToDialectSql(string sql, object? args, char parameterPrefix)
    {
        ArgumentNullException.ThrowIfNull(sql);

        if (parameterPrefix is '?')
            throw new QuickSqlException(
                "这一家的占位符是位置式的 ?，参数没有名字可挂：原生 SQL 口在这里不接参数对象。" +
                "要带参数请用低层口自己造 DialectSql（AdoExecutor.QueryAsync<T>(DialectSql, …)），按 ? 的顺序排参数。");

        if (args is null)
            return new DialectSql(sql, []);

        if (args is CancellationToken token)
            throw CancellationTokenAsArgument(token);

        var shape = ShapeOf(args.GetType());

        if (shape.RawCount == 0)
            throw new QuickSqlException(
                $"原生 SQL 的参数对象 {args.GetType().Name} 上没有公共实例属性：参数是从属性名取名字的，" +
                "所以这里要么给一个匿名对象（new { id = 1 }），要么干脆不传参数。");

        var parameters = new List<AdoParameter>(shape.Usable.Length);

        foreach (var property in shape.Usable)
        {
            var value = property.GetValue(args);

            // 一颗 CancellationToken 躺在参数对象里，唯一可信的解释是"ct 传错了位置"：当参数绑出去，
            // 得到的是两条属性的盒子，而库里收到的是一句缺参数的语句。
            if (value is CancellationToken inner)
                throw CancellationTokenAsArgument(inner);

            parameters.Add(new AdoParameter(parameterPrefix + property.Name, value, System.Data.DbType.Object, 0));
        }

        // 索引器不算参数：唯一"属性"是索引器的对象在这里会交回一张空参数表、语句照发，而库侧等到
        // 绑参时才炸"少参数"。判空必须在过滤之后，而不是沿用上面那颗"没有公共实例属性"的原始检查。
        if (parameters.Count == 0)
            throw new QuickSqlException(
                $"原生 SQL 的参数对象 {args.GetType().Name} 上没有可用的公共实例属性（索引器不算）：参数是从属性名取名字的，" +
                "所以这里要么给一个匿名对象（new { id = 1 }），要么干脆不传参数。");

        return new DialectSql(sql, parameters);
    }

    /// <summary>参数对象的属性形状按运行期 Type 缓存：GetProperties 与「滤掉索引器」这两步反射扫描
    /// 每执行重付一遍是纯浪费——匿名类型在同一处调用点是同一个运行期 Type，形状恒定。缓存里只存
    /// 元数据（属性句柄与原始计数），值仍每执行 GetValue（值各不相同，缓存不得）。RawCount 与 Usable
    /// 分开存是为了守住两颗不同的报错：「没有公共实例属性」与「只有索引器」消息不一样，合并会丢判据。</summary>
    static readonly ConcurrentDictionary<Type, ArgsShape> Shapes = new();

    [RequiresUnreferencedCode(ParameterMessage)]
    static ArgsShape ShapeOf(Type type)
    {
        if (Shapes.TryGetValue(type, out var cached))
            return cached;

        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        var usable = new List<PropertyInfo>(properties.Length);

        foreach (var property in properties)
        {
            if (property.GetIndexParameters().Length == 0)
                usable.Add(property);
        }

        var shape = new ArgsShape(properties.Length, [.. usable]);
        Shapes[type] = shape;

        return shape;
    }

    readonly record struct ArgsShape(int RawCount, PropertyInfo[] Usable);

    static QuickSqlException CancellationTokenAsArgument(CancellationToken token) => new(
        $"参数对象里出现了一颗 CancellationToken（{token.GetType().Name}）：那多半是把 ct 传到了 args 的位置上。" +
        "原生 SQL 口的签名是 (sql, args, ct)，取消令牌请用 ct: 命名传。");
}
