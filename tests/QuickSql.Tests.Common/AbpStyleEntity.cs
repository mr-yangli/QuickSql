namespace QuickSql.TestInfra;

/// <summary>ABP 风格的泛型基类：<c>Id</c> 等属性是 <c>protected set</c>，而声明类型是构造过的泛型
/// （<c>TKey</c> 被替换成具体类型后 <c>[UnsafeAccessor]</c> 不支持），供「泛型基类上的非公共 setter
/// 走表达式委托兜底」这一格做靶子。</summary>
public abstract class AbpStyleEntity<TKey> : AbpAuditedEntity
{
    protected AbpStyleEntity()
    {
    }

    public virtual TKey Id { get; protected set; } = default!;

    public virtual string? BaseCode { get; protected set; }
}
