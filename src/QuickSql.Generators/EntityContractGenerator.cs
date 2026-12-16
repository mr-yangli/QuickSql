using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace QuickSql.Generators;

/// <summary>解析链的编译期实现（§12.7 A）。触发条件是实体带系统的 [Table]
/// （System.ComponentModel.DataAnnotations.Schema）——QuickSql 的元数据只有这一个来源，没有反射兜底：
/// 带 [Table] 却不满足生成条件的实体在这里当场报 QuickSql003（Error），不存在「运行期退回」那条路；
/// 没带 [Table] 的类型生成器看不见，它被当实体用时在第一次解析那一刻被注册表拒绝。
/// 每一份产出过事实的程序集还各得一颗 [ModuleInitializer]，把取数口与实体清单登记进
/// <c>QuickSql.Schema.GeneratedEntityRegistry</c>（与 ProviderRegistrationGenerator 同一手法）。</summary>
[Generator(LanguageNames.CSharp)]
public sealed class EntityContractGenerator : IIncrementalGenerator
{
    const string DataSchemaTable = "System.ComponentModel.DataAnnotations.Schema.TableAttribute";

    /// <summary>把 C# 文档注释（/// summary）当成备注的最低优先档，默认关。
    /// 消费方开这一档要写两行：属性本身，加上 CompilerVisibleProperty 对 QuickSqlXmlDocComments 的
    /// Include——SDK 只把点名的属性折进 build_property. 那一份编辑器配置，光设属性生成器读不到。
    /// 键名公开是给测试抄的：抄一份字符串进测试，改这一处就成静默假绿。</summary>
    public const string XmlDocCommentsOption = "build_property.QuickSqlXmlDocComments";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // 选项走管道而不是实例字段：生成器实例在 IDE 里跨编译复用，存字段会让上一次的读数
        // 留在下一次编译上，而增量缓存按输入算、根本不会重算那一条——症状是"改了开关而产出不动"。
        var xmlDocComments = context.AnalyzerConfigOptionsProvider
            .Select(static (provider, _) => Read(provider.GlobalOptions, XmlDocCommentsOption));

        var outcomes = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                DataSchemaTable,
                static (node, _) => node is TypeDeclarationSyntax { AttributeLists.Count: > 0 },
                static (capture, _) => capture)
            .Combine(xmlDocComments)
            .Select(static (both, _) => EntityFactsBuilder.Build(both.Left, both.Right))
            .Collect();

        context.RegisterSourceOutput(outcomes, static (spc, batch) =>
        {
            var models = new List<EntityModel>();

            // partial 的两半各挂一颗 [Table] 时，ForAttributeWithMetadataName 会把两部分都交回来：
            // 同一个符号、两份一模一样的模型。合成一份，否则第二次 AddSource 撞在下面那颗 hintName 上。
            var collected = new HashSet<string>(StringComparer.Ordinal);

            foreach (var outcome in batch)
            {
                foreach (var diagnostic in outcome.Diagnostics)
                    spc.ReportDiagnostic(diagnostic);

                if (outcome.Model is not { } model || !collected.Add(model.Entity))
                    continue;

                models.Add(model);
            }

            // hintName 在一个生成器里必须全局唯一，而撞名的代价不是一颗实体没产出——是 Roslyn 当场抛，
            // 整批作废，本程序集所有实体一起失去元数据（现场只留一条 CS8785）。生成类名靠各自的命名空间
            // 隔开，hintName 不隔：两个命名空间里的同名 [Table] 实体（合法的 C#）撞在同一颗名字上。
            // 只在真撞上的时候才挂后缀：没撞的名字与今天逐字相同，钉文件名的那批用例不必跟着改。
            HashSet<string>? clashing = null;
            var named = new HashSet<string>(StringComparer.Ordinal);

            foreach (var model in models)
                if (!named.Add(model.Name))
                    (clashing ??= []).Add(model.Name);

            foreach (var model in models)
                spc.AddSource(HintName(model, clashing) + ".g.cs", EntityFactsWriter.Render(model));

            if (models.Count > 0)
                spc.AddSource("QuickSqlGeneratedMetadata.g.cs", EntityFactsWriter.RenderLookup(models));
        });

        // QuickSql008 走独立管道：那颗判定要看整棵继承树，而 Roslyn 没有公开的"取一颗类型的派生类型"口。
        // 挂在上面那条路上就得每颗实体各扫一遍类型树（O(实体数 × 类型数)），扫一次是 O(类型数)。
        // 这条管道按编译整体算，不吃增量缓存——上面那条今天同样不吃（变换交回的是
        // GeneratorAttributeSyntaxContext），所以它没有引入新的重算面，只有新的遍历面。
        context.RegisterSourceOutput(
            context.CompilationProvider.Select(static (compilation, token) => EntityFactsBuilder.DerivedWithoutTable(compilation, token)),
            static (spc, diagnostics) =>
            {
                foreach (var diagnostic in diagnostics)
                    spc.ReportDiagnostic(diagnostic);
            });
    }

    /// <summary>撞名那一档的后缀取实体全名的稳定哈希：它跟着符号走，所以加一颗不相干的实体、
    /// 换一次编译顺序都不会让已有的名字改名。</summary>
    static string HintName(EntityModel model, HashSet<string>? clashing)
        => model.Name + (clashing is null || !clashing.Contains(model.Name) ? "" : "-" + StableHash(model.Entity));

    /// <summary>FNV-1a 64 位。生成器跑在 netstandard2.0 上，不愿为了一颗名字引入密码学依赖。</summary>
    static string StableHash(string text)
    {
        var hash = 14695981039346656037UL;

        foreach (var ch in text)
            hash = (hash ^ ch) * 1099511628211UL;

        return hash.ToString("x16");
    }

    /// <summary>开关读数：只有写着 true 才算开。缺键、空串、写成 1/yes 一律当关——
    /// 这一档会把源码里的开发期注释搬进库的备注，误开的代价比误关大，所以不接受"看起来像真"的写法。</summary>
    static bool Read(AnalyzerConfigOptions options, string key)
        => options.TryGetValue(key, out var value) && value is { Length: > 0 } && bool.TryParse(value, out var enabled) && enabled;
}

/// <summary>诊断。messageFormat 一律是 {0}：话术由 EntityFactsBuilder 现拼。
/// 与运行期收尾（EntityContractFactory）共用的那几句拒绝，两处文本对齐——
/// 同一件事编译期拦一遍、漏网的在收尾再拦一遍，两句说的是同一个理由。</summary>
static class QuickSqlDiagnostics
{
    public static readonly DiagnosticDescriptor MetadataConflict = Define(
        "QuickSql001", "同一层元数据来源互斥", DiagnosticSeverity.Error);

    public static readonly DiagnosticDescriptor IndexMemberUnmapped = Define(
        "QuickSql002", "索引引用了未映射的属性", DiagnosticSeverity.Error);

    /// <summary>带 [Table] 却不满足生成条件。没有反射兜底，所以这是错而不是提示：
    /// 那颗实体在运行期第一次被解析时必然被拒绝，晚说不如编译期说。</summary>
    public static readonly DiagnosticDescriptor NotGenerated = Define(
        "QuickSql003", "实体不满足源生成的条件", DiagnosticSeverity.Error);

    /// <summary>与 QuickSql002 同一形状：现拼的消息与运行期 EntityContractFactory.MapToColumns
    /// 那句逐字相同，只是主语从索引换成引用导航。</summary>
    public static readonly DiagnosticDescriptor ForeignKeyMemberUnmapped = Define(
        "QuickSql004", "引用导航的外键指向了未映射的属性", DiagnosticSeverity.Error);

    /// <summary>与 QuickSql002 同一形状：现拼的消息与运行期 EntityContractFactory 收尾那一格
    /// 同源（同一张值域表）。</summary>
    public static readonly DiagnosticDescriptor DefaultValueNotLiteral = Define(
        "QuickSql007", "默认值不是常量字面量档", DiagnosticSeverity.Error);

    /// <summary>抽象类不能实例化，而物化器写死 `new T()`。</summary>
    public static readonly DiagnosticDescriptor AbstractMappedEntity = Define(
        "QuickSql006", "映射实体不能是抽象类", DiagnosticSeverity.Error);

    /// <summary>与 QuickSql002 同一形状：现拼的消息与运行期 EntityContractFactory.MapSkipIndexes
    /// 那两句逐字相同（缺表达式、引用了不是列的成员各一句）。</summary>
    public static readonly DiagnosticDescriptor SkipIndexDeclarationInvalid = Define(
        "QuickSql005", "跳过索引声明不完整", DiagnosticSeverity.Error);

    /// <summary>继承了带 [Table] 的基类而自己没有。不是 Error：继承一颗实体而根本不入库的领域子类
    /// 是合法写法，而 Error 没有消音的余地。QuickSql003 管的是"带了 [Table] 却生成不了"，
    /// 这一形连触发都碰不到，只能单独点名。</summary>
    public static readonly DiagnosticDescriptor DerivedWithoutTable = Define(
        "QuickSql008", "派生实体没有自己的 [Table]", DiagnosticSeverity.Warning);

    static DiagnosticDescriptor Define(string id, string title, DiagnosticSeverity severity)
        => new(id, title, "{0}", "QuickSql.Metadata", severity, isEnabledByDefault: true);
}
