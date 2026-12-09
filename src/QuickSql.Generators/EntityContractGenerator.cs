using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace QuickSql.Generators;

/// <summary>解析链的编译期实现（G1 级）。触发条件是实体带系统的 [Table]
/// （System.ComponentModel.DataAnnotations.Schema）——「标注过」正是 G1 与 G2 的分界线。
/// 没标注、有基类、属性不可公开写的实体不产出代码，运行期由 GeneratedEntitySchemaRegistry
/// 逐条退回 G2（并按 QuickSql003 说明为什么没走 G1）。</summary>
[Generator(LanguageNames.CSharp)]
public sealed class EntityContractGenerator : IIncrementalGenerator
{
    const string DataSchemaTable = "System.ComponentModel.DataAnnotations.Schema.TableAttribute";

    /// <summary>把 C# 文档注释（/// summary）当成备注的最低优先档，默认关。
    /// 消费方开这一档要写两行：属性本身，加上 CompilerVisibleProperty 对 QuickSqlXmlDocComments 的
    /// Include——SDK 只把点名的属性折进 build_property. 那一份编辑器配置，光设属性生成器读不到。
    /// 键名公开是给测试抄的：抄一份字符串进测试，改这一处就成静默假绿。</summary>
    public const string XmlDocCommentsOption = "build_property.QuickSqlXmlDocComments";

    /// <summary>AOT 严格档，默认关：开了之后 QuickSql003（实体不走 G1）从 Info 升为 Warning——
    /// trim/AOT 宿主把「没被生成」当成要在编译期看见的事，而不是运行期才发现的退回。
    /// 消费方开法与 XmlDocComments 同一颗：属性 QuickSqlAotStrict=true 加 CompilerVisibleProperty Include。
    /// 只升 Warning 不升 Error：G2 兜底仍是合法路径（JIT 宿主），要不要红由消费方的
    /// TreatWarningsAsErrors 自己裁，生成器不替它做主。</summary>
    public const string AotStrictOption = "build_property.QuickSqlAotStrict";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // 选项走管道而不是实例字段：生成器实例在 IDE 里跨编译复用，存字段会让上一次的读数
        // 留在下一次编译上，而增量缓存按输入算、根本不会重算那一条——症状是"改了开关而产出不动"。
        var xmlDocComments = context.AnalyzerConfigOptionsProvider
            .Select(static (provider, _) => Read(provider.GlobalOptions, XmlDocCommentsOption));

        var aotStrict = context.AnalyzerConfigOptionsProvider
            .Select(static (provider, _) => Read(provider.GlobalOptions, AotStrictOption));

        // 程序集名要进自登记那一句当来源键（聚合目录按它排链序、报冲突时点名是谁和谁抢）。走管道而不是
        // 实例字段，与上面两颗开关同一条理由。空名兜底也不是装饰：来源键为空的那一颗，目录在登记当场就抛，
        // 而抛在模块初始化里等于让宿主启动崩。
        var assemblyName = context.CompilationProvider
            .Select(static (compilation, _) => compilation.AssemblyName is { Length: > 0 } name ? name : "(unnamed)");

        var outcomes = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                DataSchemaTable,
                static (node, _) => node is TypeDeclarationSyntax { AttributeLists.Count: > 0 },
                static (capture, _) => capture)
            .Combine(xmlDocComments.Combine(aotStrict))
            .Select(static (both, _) => EntityFactsBuilder.Build(both.Left, both.Right.Left, both.Right.Right))
            .Collect();

        context.RegisterSourceOutput(outcomes.Combine(assemblyName), static (spc, both) =>
        {
            var models = new List<EntityModel>();

            foreach (var outcome in both.Left)
            {
                foreach (var diagnostic in outcome.Diagnostics)
                    spc.ReportDiagnostic(diagnostic);

                if (outcome.Model is not { } model)
                    continue;

                models.Add(model);
                spc.AddSource(model.Name + ".g.cs", EntityFactsWriter.Render(model));
            }

            if (models.Count > 0)
                spc.AddSource("QuickSqlGeneratedMetadata.g.cs", EntityFactsWriter.RenderLookup(models, both.Right));
        });
    }

    /// <summary>开关读数：只有写着 true 才算开。缺键、空串、写成 1/yes 一律当关——
    /// 这一档会把源码里的开发期注释搬进库的备注，误开的代价比误关大，所以不接受"看起来像真"的写法。</summary>
    static bool Read(AnalyzerConfigOptions options, string key)
        => options.TryGetValue(key, out var value) && value is { Length: > 0 } && bool.TryParse(value, out var enabled) && enabled;
}

/// <summary>诊断。messageFormat 一律是 {0}：话术由 EntityFactsBuilder 现拼，
/// 因为要与反射侧 MetadataConflictException 的消息逐字对齐——两处各写一份模板就谈不上「一致」。</summary>
static class QuickSqlDiagnostics
{
    public static readonly DiagnosticDescriptor MetadataConflict = Define(
        "QuickSql001", "同一层元数据来源互斥", DiagnosticSeverity.Error);

    public static readonly DiagnosticDescriptor IndexMemberUnmapped = Define(
        "QuickSql002", "索引引用了未映射的属性", DiagnosticSeverity.Error);

    /// <summary>与 QuickSql002 同一形状：现拼的消息与反射侧 EntityContractFactory.MapToColumns
    /// 那句逐字相同，只是主语从索引换成引用导航。</summary>
    public static readonly DiagnosticDescriptor ForeignKeyMemberUnmapped = Define(
        "QuickSql004", "引用导航的外键指向了未映射的属性", DiagnosticSeverity.Error);

    /// <summary>与 QuickSql002 同一形状：现拼的消息与反射侧 EntityContractFactory 收尾那一格
    /// 同源（同一张值域表），所以两条路径拒的是同一批形状。</summary>
    public static readonly DiagnosticDescriptor DefaultValueNotLiteral = Define(
        "QuickSql007", "默认值不是常量字面量档", DiagnosticSeverity.Error);

    /// <summary>不是错：G2 接得住，只是这一条路径上没有「编译期零反射」的待遇。</summary>
    public static readonly DiagnosticDescriptor NotGenerated = Define(
        "QuickSql003", "实体不走 G1，退回反射解析", DiagnosticSeverity.Info);

    /// <summary>QuickSql003 的 AOT 严格档（QuickSqlAotStrict=true）：同一颗 ID 升 Warning，
    /// 让 trim/AOT 宿主在编译期就看见「这颗实体没被生成」。</summary>
    public static readonly DiagnosticDescriptor NotGeneratedStrict = Define(
        "QuickSql003", "实体不走 G1，退回反射解析（AOT 严格档）", DiagnosticSeverity.Warning);

    /// <summary>与 QuickSql002 同一形状：现拼的消息与反射侧 EntityContractFactory.MapSkipIndexes
    /// 那两句逐字相同（缺表达式、引用了不是列的成员各一句）。</summary>
    public static readonly DiagnosticDescriptor SkipIndexDeclarationInvalid = Define(
        "QuickSql005", "跳过索引声明不完整", DiagnosticSeverity.Error);

    /// <summary>抽象类不能实例化，而 G1 的物化器写死 `new T()`；这是不可生成而非可退回的形状。</summary>
    public static readonly DiagnosticDescriptor AbstractMappedEntity = Define(
        "QuickSql006", "映射实体不能是抽象类", DiagnosticSeverity.Error);

    static DiagnosticDescriptor Define(string id, string title, DiagnosticSeverity severity)
        => new(id, title, "{0}", "QuickSql.Metadata", severity, isEnabledByDefault: true);
}
