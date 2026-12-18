namespace QuickSql.TestInfra;

/// <summary>ABP 风格的非泛型基类：无参构造器与非公共 setter 都在基类上，且本类在另一个程序集里。
/// 供「继承来的非公共 setter 走 [UnsafeAccessor]」这一格做靶子。</summary>
public abstract class AbpAuditedEntity
{
    protected AbpAuditedEntity()
    {
    }

    public virtual DateTime CreationTime { get; protected set; }
}
