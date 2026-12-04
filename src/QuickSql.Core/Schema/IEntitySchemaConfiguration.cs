namespace QuickSql.Schema;

/// <summary>注册表暴露的有效解析选项；DbContext 复用它们，避免从原始 Options 重新推断。
/// 自定义 <see cref="IEntitySchemaRegistry"/> 可实现此接口，把自身实际采用的约定传给会话模型。</summary>
public interface IEntitySchemaConfiguration
{
    bool IntegralPrimaryKeyAutoIncrement { get; }
    int? DefaultStringLength { get; }
}
