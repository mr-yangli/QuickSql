using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;

namespace QuickSql.Materialization;

/// <summary>生成代码给「非公共 setter 且声明在泛型基类上」的列造写口用的兜底口（如 ABP 的
/// <c>Entity&lt;TKey&gt;.Id { get; protected set; }</c>）——<c>[UnsafeAccessor]</c> 不支持以泛型类型为
/// 目标，所以这一类只能走按成员名找 setter 再编译表达式树。只在实体确实带这种形状时生成器才会引用它；
/// 普通实体与 <c>[UnsafeAccessor]</c> 能覆盖的非泛型非公共 setter 都不经过这里。
/// 动态代码可用时编译成委托，Native AOT 下走表达式解释器。</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class GeneratedSetterAccess
{
    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "成员名由生成器在编译期固定；调用方生成代码用 [DynamicDependency] 保留目标属性的元数据。")]
    public static Action<T, TValue> Create<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.NonPublicProperties)] T, TValue>(string memberName)
        where T : class
    {
        var property = typeof(T).GetProperty(memberName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new QuickSqlException($"类型 {typeof(T).Name} 上找不到属性 {memberName}，无法生成非公共写口。");

        var setter = property.GetSetMethod(nonPublic: true)
            ?? throw new QuickSqlException($"类型 {typeof(T).Name} 的属性 {memberName} 没有 setter，无法生成写口。");

        var entity = Expression.Parameter(typeof(T), "entity");
        var value = Expression.Parameter(typeof(TValue), "value");

        var lambda = Expression.Lambda<Action<T, TValue>>(
            Expression.Call(entity, setter, Expression.Convert(value, property.PropertyType)),
            entity, value);

        return lambda.CompileAotSafe();
    }
}
