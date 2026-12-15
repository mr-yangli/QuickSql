using QuickSql.Metadata;
using System.Data.Common;

namespace QuickSql.Schema;

/// <summary>源生成器把一个实体的编译期事实装进这里，运行期只补 provider 那一半（EntityContractFactory）
/// 与实例化生成的 schema/validator。带 CreateSchema 工厂而不是让注册表按 Type 反射构造，是为了守住
/// 全链路 0 反射——这里没有任何 MakeGenericType。QuickSql 的元数据只有这一个来源，没有反射兜底。</summary>
public sealed record GeneratedEntityMetadata(
    Type ClrType,
    TableInfo Table,
    IReadOnlyList<ColumnFacts> Columns,
    IReadOnlyList<IndexFacts> Indexes,
    IReadOnlyList<SkipIndexFacts> SkipIndexes,
    IReadOnlyList<RelationshipFacts> Relationships,
    Func<EntityContract, object> CreateSchema,
    Func<EntityContract, object> CreateValidator,
    StableFacts? Stable = null);

/// <summary>按运行期 Type 取生成事实。生成器产出的查询方法形状就是这个委托：返回 false = 这个类型不在
/// 这一份事实册里（它没被生成）。每一份产出过实体事实的程序集各有一颗，由模块初始化器登记进
/// <see cref="GeneratedEntityRegistry"/>；显式持有它的调用方也可以直接递给注册表。</summary>
public delegate bool GeneratedEntityLookup(Type clrType, out GeneratedEntityMetadata? metadata);

/// <summary>生成的 schema 顺带把"装箱形态的行读取器"静态交出来。
/// IEntitySchemaRegistry.ReadDelegate 要的是按 Type 取的非泛型口；生成侧有这一条就不必在运行期装箱。</summary>
public interface IBoxedEntityTypeSchema
{
    Func<DbDataReader, ReadPlan, object> BoxedReader { get; }
}

/// <summary>校验侧的非泛型口：跟踪器里存的是 object，而它不该以"反射调泛型方法"为代价。</summary>
public interface IBoxedEntityValidator
{
    void Validate(object entity, List<ValidationFailure> failures);
}

/// <summary>按列序读一颗实体成员值的非泛型口。它单独一颗，而不是挂进 <see cref="IBoxedEntityTypeSchema"/>：
/// 那一颗还捎着 <c>BoxedReader</c>。生成的 schema 按列序存着编译期写死的强转，取出来直接调就是
/// 零反射、零动态代码。
/// ordinal 与 <see cref="IEntityTypeSchema{T}.GetValue"/> 同一把尺子：<c>EntityContract.Columns</c> 的下标。</summary>
public interface IBoxedEntityAccessor
{
    object? GetValue(object entity, int ordinal);
}
