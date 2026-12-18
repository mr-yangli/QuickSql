namespace QuickSql.Generators;

/// <summary>生成代码给属性 setter 赋值的方式：<c>Direct</c> 是直接赋值；<c>Unsafe</c> 走生成的
/// <c>[UnsafeAccessor]</c> 方法（声明类型非泛型、生成代码够不着）；<c>Reflected</c> 走
/// <c>GeneratedSetterAccess</c> 的表达式委托（声明类型是泛型，<c>[UnsafeAccessor]</c> 不支持）。</summary>
enum SetterAccess
{
    Direct,
    Unsafe,
    Reflected,
}
