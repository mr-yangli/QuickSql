using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using QuickSql.TestInfra;

namespace QuickSql.Tests.Dialects;

/// <summary>ABP <c>IdentityRole</c> 那种写法的实体：protected 无参构造器、protected/protected internal/private
/// setter、public setter，以及从另一个程序集的泛型/非泛型基类继承来的 protected set 属性。</summary>
[Table("QuickSqlAbpStyleRole")]
public class AbpStyleRole : AbpStyleEntity<Guid>
{
    protected AbpStyleRole()
    {
    }

    public AbpStyleRole(Guid id, string name)
    {
        Id = id;
        Name = name;
    }

    [StringLength(32)]
    public virtual string Name { get; protected internal set; } = "";

    public virtual Guid? TenantId { get; protected set; }

    public virtual int EntityVersion { get; protected set; }

    public virtual string? PrivateNote { get; private set; }

    public virtual bool IsPublic { get; set; }
}
