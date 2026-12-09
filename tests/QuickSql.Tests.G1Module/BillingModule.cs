using QuickSql.Schema;

namespace QuickSql.TestModules.Billing;

/// <summary>模块库自己的组装根面：真实宿主里这就是 <c>AddBillingModule(...)</c> 那一颗。
/// 它在离线册里还兼一个身份——摸一次它的静态成员，本汇编的模块初始化就跑起来，生成物那份自登记
/// 随之落进 <see cref="GeneratedEntityCatalog.Shared"/>（"只写 <c>typeof(...)</c> 不够"那一格，
/// 与 <c>ProviderRegistrationTests</c> 记的是同一个坑）。</summary>
public static class BillingModule
{
    /// <summary>本模块的实体。模块自己知道有哪些，宿主无须在组装根里逐颗列——那是反射档的形状。</summary>
    public static IReadOnlyList<Type> Entities => [typeof(InvoiceRow), typeof(InvoiceLineRow)];

    /// <summary>把本模块的生成事实铺进跨程序集聚合目录：缺省那颗进程级 <see cref="GeneratedEntityCatalog.Shared"/>，
    /// 另给一颗就只铺进那一颗。幂等（同一来源重登记是替换），所以"模块初始化已经跑过 + 宿主再调一次"不撞。
    /// 这一颗存在的全部理由是一座模块库不会自己登场：没人碰过它的任何类型，它的模块初始化就还没跑。</summary>
    public static void AddG1Facts(GeneratedEntityCatalog? catalog = null)
        => QuickSql.Generated.QuickSqlGeneratedMetadata.Register(catalog);
}
