using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace QuickSql.Generators;

/// <summary>解析链的编译期实现——QuickSql 元数据的唯一出处（§12.7 A）。层优先级与每层的 note 文本
/// 在反射兜底（G2）移除之前由两侧逐字段相等的对拍钉住，那一批读数冻结在
/// QuickSql.Tests.Dialects/golden/metadata/ 下，今天由 GeneratedContractTests 对着它比。
/// 每一句话术都进 origin，Explain() 与校验失败消息上看得见，所以改一句就是一处可见的行为变化。</summary>
sealed class BuildOutcome
{
    public EntityModel? Model;

    public List<Diagnostic> Diagnostics = [];
}

static class EntityFactsBuilder
{
    const string QuickSqlColumn = "QuickSql.Metadata.QuickColumnAttribute";
    const string QuickSqlIndex = "QuickSql.Metadata.IndexAttribute";

    const string QuickSqlClickHouseSkipIndex = "QuickSql.Metadata.ClickHouseSkipIndexAttribute";
    const string QuickSqlTDengineStable = "QuickSql.Metadata.TDengineStableAttribute";
    const string QuickSqlTDengineTag = "QuickSql.Metadata.TDengineTagAttribute";
    const string QuickSqlSplit = "QuickSql.Metadata.SplitTableAttribute";
    const string QuickSqlDataSource = "QuickSql.Metadata.DataSourceAttribute";
    const string QuickSqlConcurrency = "QuickSql.Metadata.ConcurrencyTokenAttribute";
    const string DataSchemaTable = "System.ComponentModel.DataAnnotations.Schema.TableAttribute";
    const string DataSchemaColumn = "System.ComponentModel.DataAnnotations.Schema.ColumnAttribute";
    const string DataNotMapped = "System.ComponentModel.DataAnnotations.Schema.NotMappedAttribute";
    const string DataForeignKey = "System.ComponentModel.DataAnnotations.Schema.ForeignKeyAttribute";
    const string QuickSqlNoCascade = "QuickSql.Metadata.NoCascadeAttribute";
    const string IEnumerable = "System.Collections.IEnumerable";
    const string DataRequired = "System.ComponentModel.DataAnnotations.RequiredAttribute";
    const string DataStringLength = "System.ComponentModel.DataAnnotations.StringLengthAttribute";
    const string DataMaxLength = "System.ComponentModel.DataAnnotations.MaxLengthAttribute";
    const string DataDisplay = "System.ComponentModel.DataAnnotations.DisplayAttribute";
    const string DataKey = "System.ComponentModel.DataAnnotations.KeyAttribute";
    const string ScDescription = "System.ComponentModel.DescriptionAttribute";
    const string ScDefaultValue = "System.ComponentModel.DefaultValueAttribute";
    const string SetsRequiredMembers = "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute";

    static readonly SymbolDisplayFormat Qualified = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    static readonly HashSet<string> MappedByName =
    [
        "System.Decimal", "System.Guid", "System.DateTime", "System.DateTimeOffset",
        "System.DateOnly", "System.TimeOnly", "System.TimeSpan",
    ];

    /// <summary>xmlDocComments 是整条链上唯一一颗只有编译器看得见的来源：源码里的 /// summary
    /// 不会进编译产物。它会把开发期注释搬进库的备注（列级同步照着它改 COMMENT），误开的代价比误关大，
    /// 所以默认关、且只在消费方点名后才生效——"开它"要是一次签字，不是一次顺带。</summary>
    public static BuildOutcome Build(GeneratorAttributeSyntaxContext context, bool xmlDocComments)
    {
        var outcome = new BuildOutcome();
        var entity = (INamedTypeSymbol)context.TargetSymbol;
        var at = context.TargetNode.GetLocation();

        if (entity.IsGenericType || entity.IsUnboundGenericType)
            return Blocked(outcome, entity, at, "是泛型实体", "泛型实体的列要等类型实参定了才算得出来；给它一个具体的非泛型实体类型");

        // file 修饰符把类型圈在当前这一个文件里，而生成的读写口住同程序集的另一个文件：产出的源码
        // 引用不到实体（CS0234）。可见性那一格它过得去（DeclaredAccessibility 是 internal 档），
        // 所以只能看语法：这个符号在本文件里有 `file` 那一颗修饰符。
        if (context.TargetNode is TypeDeclarationSyntax { Modifiers: var declarationModifiers }
            && declarationModifiers.IndexOf(SyntaxKind.FileKeyword) >= 0)
            return Blocked(outcome, entity, at, "是 file-local 类型", "把实体改成普通的 internal 类；file 只让当前文件看得见它，生成的读写口在另一个文件里");

        // 生成的读写口是同程序集里另一处源码对实体成员的直接访问：private/protected 的嵌套类型它看不见，
        // 产出的源码必然编译失败。
        if (!VisibleToGeneratedCode(entity))
            return Blocked(outcome, entity, at, "对生成的源码不可见", "把它和它的外层类型都声明成 public 或 internal");

        // 生成代码要造出实体实例（字面 `new T()` 或 `[UnsafeAccessor(Constructor)]`）：抽象类两者都造不出，
        // 不能把它当成普通的「不生成」放过去，否则产出的源码必然编译失败。
        // 静态类没有实例构造器，仍由下面既有的 QuickSql003 门槛拒绝，不扩大这条诊断的形状。
        if (entity.IsAbstract && !entity.IsStatic)
        {
            outcome.Diagnostics.Add(Diagnostic.Create(QuickSqlDiagnostics.AbstractMappedEntity, at,
                $"实体 {entity.Name} 是抽象类，生成的 `new T()` 无法实例化抽象类型；"
                + "请移除 [Table] 或改为具体实体。"));

            return outcome;
        }

        // 无参构造器不再要求 public：ABP 一类实体写 protected X()。生成代码够得着的（public / 同程序集
        // internal / protected internal）直接 new，够不着的用生成的 [UnsafeAccessor(Constructor)] 造实例。
        var parameterless = entity.InstanceConstructors
            .FirstOrDefault(static c => c.Parameters.IsEmpty);

        if (parameterless is null)
            return Blocked(outcome, entity, at, "没有无参构造器", "给它一个无参构造器（public / protected / internal 都可以；带参构造与工厂方法可以照留）");

        // required 是"构造时必须赋值"那一格语言约束：生成的那份字面 `new T()` 落在 CS9035，而错位在
        // .g.cs 里，消费方看不出是自己那颗实体招的。构造器自己挂 [SetsRequiredMembers] 是点名豁免
        // （作者已经保证这一形给全了），不挡。
        if (Find(parameterless.GetAttributes(), SetsRequiredMembers) is null && RequiredMembers(entity) is { Count: > 0 } lockedMembers)
            return Blocked(outcome, entity, at, "带着 required 成员 " + string.Join("、", lockedMembers),
                "去掉 required、用 [Required] 表达必填（它进校验尺子而不改构造形状），或给那颗无参构造器挂 [SetsRequiredMembers]");

        var newViaUnsafe = parameterless.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal);

        // [Table] 只认实体自己挂着的那一颗：生成器就是被它触发的，基类那一颗管不到派生类的表名。
        var dataTable = Find(entity.GetAttributes(), DataSchemaTable);
        var attributes = ClassAttributes(entity);

        var model = new EntityModel
        {
            Namespace = entity.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : "",
            Entity = TypeExpression(entity),
            EntityName = entity.Name,
            Name = GeneratedName(entity),
            NewViaUnsafe = newViaUnsafe,
            TableName = Text(dataTable, 0, "Name") ?? entity.Name,
            TableSchema = Text(dataTable, -1, "Schema"),
            // 表备注：[Description]（System.ComponentModel）在前，文档注释排最末——
            // 注解写过就轮不到它（与下面列备注同一条取向）。
            TableComment = Text(Find(attributes, ScDescription), 0, "Description") ?? (xmlDocComments ? SummaryOf(entity) : null),
            Split = SplitOf(attributes),
            Source = SourceOf(attributes),
        };

        var conflicts = false;
        var navigations = new List<IPropertySymbol>();

        foreach (var property in InheritedProperties(entity))
        {
            // 显式排除先判：一颗 [NotMapped] 打在导航属性上就只是"不映射",不是一条关系。
            if (IsExplicitlyIgnored(property))
                continue;

            // 没有写口 ⇒ 既落不回值也不是数据（public bool X => Type == … 那一形是算法）。
            if (property.SetMethod is null)
                continue;

            if (!IsColumnShape(property.Type))
            {
                // 两格导航都收，收在同一份列表里按声明序。
                if (IsReferenceNavigation(property.Type))
                    navigations.Add(property);
                else if (property.GetMethod is not null && CollectionElementOf(property.Type) is not null)
                    navigations.Add(property);

                continue;
            }

            var facts = ColumnOf(property, entity, model, outcome, at, ref conflicts, xmlDocComments);

            if (facts is not null)
                model.Columns.Add(facts);
        }

        // 关系要等列收齐（约定那一档问的是"这张表上有没有 XxxId 那一列",而导航属性常写在前面）。
        RelationshipsOf(navigations, entity, model, outcome, at, conflicts);

        IndexesOf(entity, model, outcome, at, conflicts);

        SkipIndexesOf(entity, model, outcome, at, conflicts);

        StableOf(entity, model);

        if (conflicts)
            // 报错时不产出模型，但诊断必须留着——丢掉它等于「编译不过却没人说为什么」。
            return outcome;

        if (model.Columns.Count == 0)
            return Blocked(outcome, entity, at, "没有可映射的公共属性", "至少给一个公共可读写的属性，或者摘掉 [Table]——没有列的实体建不出表");

        outcome.Model = model;

        return outcome;
    }

    /// <summary>基类挂了 [Table] 而派生类没挂（2026-12-16，经用户裁决走 Warning 而非 Error）。
    /// 触发器只认挂在类型自己那一颗的 [Table]，所以那颗派生既不生成、也不属于 QuickSql003 管的形状
    /// （003 只管"带了 [Table] 却生成不了"），要等到运行期第一次解析才撞注册表那句 NotSupportedException。
    /// 不报 Error：继承一颗实体而根本不打算入库的领域子类是合法写法，Error 没有消音的余地。
    /// 射程：扫当前编译单元的类型树，逐颗往上问基类——基类那颗 [Table] 从元数据里也读得出来，
    /// 所以基类在别的程序集照样点得到名（<c>RushOrder : Order</c> 就是这一形）。</summary>
    public static ImmutableArray<Diagnostic> DerivedWithoutTable(Compilation compilation, CancellationToken token)
    {
        var found = ImmutableArray.CreateBuilder<Diagnostic>();

        Scan(compilation.GlobalNamespace);

        return found.ToImmutable();

        void Scan(INamespaceSymbol ns)
        {
            foreach (var type in ns.GetTypeMembers())
                Walk(type);

            foreach (var child in ns.GetNamespaceMembers())
                Scan(child);
        }

        void Walk(INamedTypeSymbol type)
        {
            token.ThrowIfCancellationRequested();

            // 只点名"本可以当实体用"的那几形：抽象类与泛型类即使挂了 [Table] 也另有归宿（006 / 003），
            // 结构体与接口不可能是实体。
            if (type.TypeKind == TypeKind.Class && !type.IsAbstract && !type.IsGenericType
                && type.DeclaringSyntaxReferences is { Length: > 0 } syntax
                && Find(type.GetAttributes(), DataSchemaTable) is null
                && AnnotatedBase(type) is { } annotated)
                found.Add(Diagnostic.Create(
                    QuickSqlDiagnostics.DerivedWithoutTable, syntax[0].GetSyntax().GetLocation(),
                    $"实体 {type.Name} 继承了带 [Table] 的 {annotated.Name}，而自己没有 [Table]："
                    + "QuickSql 的元数据只认挂在类型自己那一颗，所以它不会被生成，被当实体用时在运行期第一次解析就被注册表拒绝。"
                    + "要让它入库就自己挂一颗 [Table]；确定它不是实体，就用 #pragma warning disable QuickSql008 闭掉这一条。"));

            foreach (var nested in type.GetTypeMembers())
                Walk(nested);
        }
    }

    static INamedTypeSymbol? AnnotatedBase(INamedTypeSymbol type)
    {
        for (var baseType = type.BaseType; baseType is { SpecialType: not SpecialType.System_Object }; baseType = baseType.BaseType)
        {
            // 基类在别的程序集也数得到：[Table] 在元数据里读得出来，而那颗待点名的派生本来就在当前编译单元里，
            // 扫类型树花的是当前这一棵的钱。真正的盲区只剩"基类在本树、派生在还没编译的下游程序集"，
            // 那一形由每个下游编译单元各自扫一遍覆盖。
            if (Find(baseType.GetAttributes(), DataSchemaTable) is not null)
                return baseType;
        }

        return null;
    }

    /// <summary>列与导航的成员来源：沿基类链收公共实例属性，最基类在前、同一层按声明序——
    /// 契约列序因此是「基类的列先建、派生类的列后建」。先自派生向基类走一遍是为了让同名成员以最派生的
    /// 声明为准（new 隐藏与 override 那两形），再翻回「基类在前」交出去。
    /// 有基类曾经是不生成的原因：那时要对齐反射侧的 MetadataToken 序；没有反射侧之后，这里是列序唯一的出处。</summary>
    static List<IPropertySymbol> InheritedProperties(INamedTypeSymbol entity)
    {
        var chain = new List<INamedTypeSymbol>();

        for (var type = entity; type is { SpecialType: not SpecialType.System_Object } && type.TypeKind == TypeKind.Class; type = type.BaseType)
            chain.Add(type);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        // 每一层各自收一份（层内保持声明序）：先按「自派生向基类」走，是为了让同名成员以最派生的声明为准。
        var levels = new List<List<IPropertySymbol>>();

        foreach (var type in chain)
        {
            var level = new List<IPropertySymbol>();

            foreach (var property in type.GetMembers().OfType<IPropertySymbol>())
            {
                if (property.DeclaredAccessibility != Accessibility.Public || property.IsStatic || property.IsIndexer)
                    continue;

                if (seen.Add(property.Name))
                    level.Add(property);
            }

            levels.Add(level);
        }

        // 只翻层级、不翻层内次序：交出去的是「最基类在前、同一层按声明序」。
        levels.Reverse();

        return [.. levels.SelectMany(static level => level)];
    }

    /// <summary>类挂注解的生效集合：实体自己声明的那一批在前，基类的按「自派生向基类」跟在后面；
    /// [AttributeUsage(Inherited = false)] 的那几颗不从基类带下来——与反射读注解时的继承规则同一形状。</summary>
    static List<AttributeData> ClassAttributes(INamedTypeSymbol entity)
    {
        var result = new List<AttributeData>(entity.GetAttributes());

        for (var type = entity.BaseType; type is { SpecialType: not SpecialType.System_Object } && type.TypeKind == TypeKind.Class; type = type.BaseType)
        {
            foreach (var attribute in type.GetAttributes())
            {
                if (IsInheritable(attribute))
                    result.Add(attribute);
            }
        }

        return result;
    }

    static bool IsInheritable(AttributeData attribute)
    {
        if (attribute.AttributeClass is not { } declared)
            return true;

        foreach (var usage in declared.GetAttributes())
        {
            if (Name(usage) != "System.AttributeUsageAttribute")
                continue;

            foreach (var pair in usage.NamedArguments)
            {
                if (pair.Key == "Inherited" && pair.Value.Value is false)
                    return false;
            }
        }

        return true;
    }

    /// <summary>属性注解的生效集合：逐颗按注解类型合并，最派生的声明那一份说话。override 上只写了
    /// [Column] 不许把基类的 [Required]/[Key]/[NotMapped] 整批带走——反射侧读的是 inherit:true
    /// 的两层合并，源生成侧要给出同一份结论，否则必填尺子在半路静默丢掉。派生一颗注解都没挂时
    /// 沿用被覆写那一层（基类写了 [Required] 而 override 只改访问器那一形，与合并后的结果相同）。
    /// [AttributeUsage(Inherited = false)] 的那几颗不从基类带下来，与 <see cref="ClassAttributes"/> 同规。</summary>
    static ImmutableArray<AttributeData> DeclaredAttributes(IPropertySymbol property)
    {
        if (property.OverriddenProperty is not { } overridden)
            return property.GetAttributes();

        var own = property.GetAttributes();
        var merged = own.ToList();
        var spoken = new HashSet<string>(StringComparer.Ordinal);

        foreach (var attribute in own)
            if (Name(attribute) is { } ownName)
                spoken.Add(ownName);

        foreach (var inherited in DeclaredAttributes(overridden))
            if (Name(inherited) is { } inheritedName && IsInheritable(inherited) && spoken.Add(inheritedName))
                merged.Add(inherited);

        return [.. merged];
    }

    /// <summary>构造时非赋不可的成员（C# 的 required）。基类上那几颗同样算：`new T()` 要满足整条链。
    /// 只报名字，豁免与拒绝都在调用点。</summary>
    static List<string> RequiredMembers(INamedTypeSymbol entity)
    {
        var names = new List<string>();

        for (var type = entity; type is { SpecialType: not SpecialType.System_Object }; type = type.BaseType)
        {
            if (type.TypeKind != TypeKind.Class)
                break;

            foreach (var member in type.GetMembers())
                if (member is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true })
                    names.Add(member.Name);
        }

        return names;
    }

    /// <summary>调用点已经判过"显式排除"与"这一格是不是列的形状"，所以这里只做逐层取值。</summary>
    static ColumnModel? ColumnOf(
        IPropertySymbol property, INamedTypeSymbol entity, EntityModel model, BuildOutcome outcome, Location entityLocation, ref bool conflicts, bool xmlDocComments)
    {
        var declared = DeclaredAttributes(property);
        var column = Find(declared, QuickSqlColumn);
        var dataColumn = Find(declared, DataSchemaColumn);
        var type = property.Type;

        var required = Find(declared, DataRequired);
        var stringLength = Find(declared, DataStringLength);
        var maxLength = Find(declared, DataMaxLength);

        // 同层冲突：StringLength 与 MaxLength 都在 DataAnnotations 层。取严格者会把
        // 「建表按 20、校验按 50」藏三个月，所以同样拒绝——只是拒绝发生在编译期。
        if (stringLength is not null && maxLength is not null)
        {
            outcome.Diagnostics.Add(Diagnostic.Create(QuickSqlDiagnostics.MetadataConflict, At(property, entityLocation),
                $"属性 '{property.Name}' 的同一层元数据来源互斥：[StringLength({Number(stringLength, 0, "MaximumLength") ?? 0})] vs [MaxLength({Number(maxLength, 0, "Length") ?? 0})]。QuickSql 不自动取更严的那条。"));

            conflicts = true;

            return null;
        }

        // 读口仍须公共（列值要按列序读出来）；写口不再限 public：ABP 一类实体写 protected / protected internal set，
        // 生成代码按 setter 的可达性选直接赋值、生成的 UnsafeAccessor 或表达式委托兜底。init 仍拒绝。
        if (property.GetMethod is not { DeclaredAccessibility: Accessibility.Public })
        {
            outcome.Diagnostics.Add(Diagnostic.Create(
                QuickSqlDiagnostics.NotGenerated, entityLocation,
                $"实体 {model.EntityName} 的属性 {property.Name} 没有公共读取口（get）："
                + "物化器与查询要按列序读属性。请把 get 放开为 public，或用 [NotMapped] 把它排除出列。"));

            conflicts = true;

            return null;
        }

        if (property.SetMethod is not { } setter || setter.IsInitOnly || IsInitOnly(property))
        {
            outcome.Diagnostics.Add(Diagnostic.Create(
                QuickSqlDiagnostics.NotGenerated, entityLocation,
                $"实体 {model.EntityName} 的属性 {property.Name} 是 init-only（或没有 set）："
                + "物化器按列序构造完成后要再赋值，init 写不了。请改成普通 set（protected / internal 等非公共 set 也可以），或用 [NotMapped] 把它排除出列。"));

            conflicts = true;

            return null;
        }

        var setterAccess = ClassifySetter(property, entity, out var setterDeclaringType);

        var name = property.Name;
        var declaredLength = Number(column, -1, "Length");

        var (columnName, columnNameLayer, columnNameNote) =
            Text(dataColumn, 0, "Name") is { } dataName ? (dataName, "DataAccessAnnotation", $"[Column(\"{dataName}\")]")
            : (name, "Convention", "约定：属性名");

        // 宽度的三态：写了的（含 0 与负数）原样进事实，"未声明"那一档才是 null。
        // 非正数 = 声明者明确说过"不要上限"，收尾时不吃 orm 的默认长度。
        var (lengthValue, lengthNote) =
            declaredLength is { } quick ? ((int?)quick, $"[QuickColumn(Length={quick})]")
            : stringLength is not null ? (Number(stringLength, 0, "MaximumLength") ?? 0, $"[StringLength({Number(stringLength, 0, "MaximumLength") ?? 0})]")
            : maxLength is not null ? (Number(maxLength, 0, "Length") ?? 0, $"[MaxLength({Number(maxLength, 0, "Length") ?? 0})]")
            : ((int?)null, "未声明，交给 provider 默认");

        var (isNullable, nullableNote, nullabilityDeclared) = NullableOf(type, property, column, required);

        // 没打标记就不写来源（那一格是 null）；名字约定：ConcurrencyStamp 直接认成应用给值的并发列。
        var tokenAttribute = Find(declared, QuickSqlConcurrency);
        var conventionToken = name == "ConcurrencyStamp";
        var concurrency = tokenAttribute is not null || conventionToken;

        // 应用给值那一族（第三族）：AppSetsValue 显式声明，或 ConcurrencyStamp 名字约定。
        var appSets = false;

        if (concurrency)
        {
            if (tokenAttribute is not null)
                // 第三族靠构造器实参声明（[ConcurrencyToken(true)]）；AppSetsValue 是只读属性，没有具名实参那一形。
                appSets = Argument(tokenAttribute, 0)?.Value is true;
            else
                appSets = conventionToken;
        }

        return new ColumnModel
        {
            Member = name,
            ClrType = TypeExpression(type),
            ColumnName = columnName,
            ColumnNameLayer = columnNameLayer,
            ColumnNameNote = columnNameNote,
            MaxChars = lengthValue,
            LengthNote = lengthNote,
            IsNullable = isNullable,
            NullableNote = nullableNote,
            NullabilityDeclared = nullabilityDeclared,
            IsPrimary = Tri(column, "IsPrimary") == 1 || Find(declared, DataKey) is not null,
            DeclaredIdentity = Tri(column, "IsIdentity") switch { 1 => true, 2 => false, _ => null },
            IsConcurrencyToken = concurrency,
            AppSetsValue = concurrency && appSets,
            ConcurrencyNote = concurrency ? "[ConcurrencyToken]" : null,
            Precision = Positive(Number(column, -1, "Precision")),
            Scale = Positive(Number(column, -1, "Scale")),
            StoreType = Text(dataColumn, -1, "TypeName"),
            // 备注的链：[Description] > [Display(Description)] > [Display(Name)]，
            // 文档注释接在链尾兜底：写过显式备注就不轮到它。
            Comment = Text(Find(declared, ScDescription), 0, "Description")
                      ?? Text(Find(declared, DataDisplay), -1, "Description")
                      ?? Text(Find(declared, DataDisplay), -1, "Name")
                      ?? (xmlDocComments ? SummaryOf(property) : null),
            // 默认值的字面量档在生成期先拦一遍：生成器物理上产不出"任意对象"的字面量；
            // 漏网的 DateTime/byte[]/枚举由运行期收尾那一格再拒一次，两处话术同源、判据同表。
            DefaultValue = DefaultValueOf(property, declared, outcome, entityLocation),
            IsString = Core(type).SpecialType == SpecialType.System_String,
            DirectArm = DirectArmOf(type),
            CanBeNull = !(type.IsValueType && !IsNullableValue(type)),
            Setter = setterAccess,
            SetterDeclaringType = setterDeclaringType,
        };
    }

    /// <summary>默认值那一格的生成期半边：字面量档（string/bool/整型/浮点/decimal）把值原样带回去，
    /// 其余档（生成器产不出字面量的对象、值域不要的 DateTime/byte[]/枚举）当场出 QuickSql007
    /// 并照常生成其余各格；漏网的那几种运行期收尾用同一张值域表再拒一次，两处话术点名同一个理由。</summary>
    static object? DefaultValueOf(
        IPropertySymbol property, IEnumerable<AttributeData> declared, BuildOutcome outcome, Location entityLocation)
    {
        if (Find(declared, ScDefaultValue) is not { } attribute)
            return null;

        var value = Argument(attribute, 0)?.Value;

        if (value is null)
            return null;

        if (value is not (string or bool or byte or sbyte or short or ushort or int or uint or long or ulong
            or float or double or decimal))
        {
            outcome.Diagnostics.Add(Diagnostic.Create(QuickSqlDiagnostics.DefaultValueNotLiteral, At(property, entityLocation),
                $"属性 '{property.Name}' 的 [DefaultValue] 是 {value.GetType().Name}：" +
                "默认值只收常量字面量档（string ∶ bool ∶ 整型 ∶ 浮点 ∶ decimal）。DateTime 会把首次建表那一刻冻进 DDL，" +
                "byte[] 没有字面量形，枚举的字面量形各家不同。"));

            return null;
        }

        return value;
    }

    /// <summary>这一列有没有直读臂。这里只出方法名，不出编号：
    /// 编号是运行期按驱动交回的实际类型落的，名单与臂本体在 ReadOps 那一个文件里，
    /// 两侧唯一的连接就是这个名字——名字写错是编译错误，挑错臂是编号对不上、静默退回装箱口，
    /// 所以能错的方向只有"没变快"。枚举不在名单里；byte[]、DateOnly、TimeOnly 等也不在
    /// （DbDataReader 对这几型没有"一次调用一个值"的原始访问器）。</summary>
    // 直读臂名单：GetTimeSpan 不在——第一版写了它，构建期编译失败撞出来的缺席，不是没想过。
    static string? DirectArmOf(ITypeSymbol type)
    {
        var arm = FullName(Core(type)) switch
        {
            "System.Boolean" => "Boolean",
            "System.Byte" => "Byte",
            "System.Int16" => "Int16",
            "System.Int32" => "Int32",
            "System.Int64" => "Int64",
            "System.Single" => "Single",
            "System.Double" => "Double",
            "System.Decimal" => "Decimal",
            "System.Char" => "Char",
            "System.DateTime" => "DateTime",
            "System.String" => "String",
            "System.Guid" => "Guid",
            _ => null,
        };

        if (arm is null)
            return null;

        // 可空值类型换一首臂：非空臂的返回类型是底层型，NULL 那一格由门给 default(T)，
        // 交给 DateTime? 成员就是静默摊平（0001-01-01 冒充"没有值"）；可空那一族的非直读分支
        // 是 Read<T?>，所以 NULL 仍是 null。字符串不换——string? 与 string 是同一个运行期类型。
        return IsNullableValue(type) ? "ReadNullable" + arm : "Read" + arm;
    }

    /// <summary>可空性的五档判定，自上而下第一个说话的赢：主键声明、自研属性、[Required]、值类型、C# 可空标注。
    /// 第三颗是"这句非空到底有没有人说过"——可空上下文之外（NullableAnnotation.None）说的是"我没表过态"，
    /// 它把必填尺子摘掉，而不改列的形状。</summary>
    static (bool, string, bool) NullableOf(ITypeSymbol type, IPropertySymbol property, AttributeData? column, AttributeData? required)
    {
        if (Tri(column, "IsPrimary") == 1)
            return (false, "[QuickColumn(IsPrimary=Yes)] ⇒ 非空", true);

        if (Tri(column, "IsNullable") is 1 or 2)
        {
            var nullable = Tri(column, "IsNullable") == 1;

            return (nullable, nullable
                ? required is not null
                    ? "WARN: [Required] 与 [QuickColumn(IsNullable=Yes)] 矛盾，按优先级取自研属性"
                    : "[QuickColumn(IsNullable=Yes)]"
                : "[QuickColumn(IsNullable=No)]", true);
        }

        if (required is not null)
            return (false, "[Required]", true);

        if (type.IsValueType && !IsNullableValue(type))
            return (false, "值类型非 Nullable ⇒ 非空列", true);

        // NullableAnnotation.None 是"可空上下文之外"那一格（#nullable disable、没带可空元数据的引用程序集）。
        if (property.NullableAnnotation == NullableAnnotation.None)
            return (false, "C# 没表过态（可空上下文之外）⇒ 建表按非空列，不落必填尺子", false);

        var annotated = IsNullableValue(type) || property.NullableAnnotation == NullableAnnotation.Annotated;

        return (annotated, annotated ? "C# 可空 ⇒ 可空列" : "C# 非空 ⇒ 非空列", true);
    }

    /// <summary>「被显式排除」= [NotMapped]（系统注解）。它在链条上排在类型判定之前，
    /// 所以打在导航属性上的那颗 [NotMapped] 只是"不映射"，不会被当成关系。</summary>
    static bool IsExplicitlyIgnored(IPropertySymbol property)
        => Find(DeclaredAttributes(property), DataNotMapped) is not null;

    /// <summary>能进列清单的形状：byte[] 单独放行，其余要落在可映射闭包里。</summary>
    static bool IsColumnShape(ITypeSymbol type)
        => type is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Byte } || IsMappable(type);

    /// <summary>引用导航 = 类类型、不是 string、不是集合形态（byte[] 与 List〈T〉都在这条上
    /// 落到"不可映射而跳过"）。判定不要求目标是实体：Uri 配 UriId 也会成一条边，
    /// 而这条边唯一的用法（写序）对没有跟踪档的类型天然无效。</summary>
    static bool IsReferenceNavigation(ITypeSymbol type)
    {
        var core = Core(type);

        return core.TypeKind == TypeKind.Class
               && core.SpecialType != SpecialType.System_String
               && !ImplementsEnumerable(core);
    }

    /// <summary>IEnumerable（非泛型那一颗）是所有集合形态的公共祖先，等价于问
    /// typeof(IEnumerable).IsAssignableFrom。自算闭包而不调 Compilation.GetSpecialType：
    /// 生成器手里没有 Compilation，而多引一份上下文只为这一问不值。</summary>
    static bool ImplementsEnumerable(ITypeSymbol type)
    {
        if (FullName(type) == IEnumerable)
            return true;

        // AllInterfaces 已经含继承来的那些，所以不必自己走基类链。
        foreach (var iface in type.AllInterfaces)
        {
            if (FullName(iface) == IEnumerable)
                return true;
        }

        return false;
    }

    static void RelationshipsOf(List<IPropertySymbol> navigations, INamedTypeSymbol entity, EntityModel model, BuildOutcome outcome, Location at, bool alreadyFailed)
    {
        if (alreadyFailed)
            return;

        foreach (var property in navigations)
        {
            var declared = ForeignKeyOf(property);
            var writable = IsWritable(property);
            var setterAccess = SetterAccess.Direct;
            var setterDeclaringType = "";
            if (writable)
                setterAccess = ClassifySetter(property, entity, out setterDeclaringType);
            // 集合那一格：外键成员在子端那张表上，这里换算不了也不该换算（子端契约此刻未必存在）。
            // 声明只带着成员名走，真到了级联要用那一刻才解，解不出就响。约定那一档同理不在编译期判。
            if (CollectionElementOf(property.Type) is { } child)
            {
                model.Relationships.Add(new RelationshipModel
                {
                    Member = property.Name,
                    TargetType = TypeExpression(child),
                    Members = [.. declared ?? []],
                    Layer = declared is null ? "Convention" : "DataAccessAnnotation",
                    Note = declared is null ? $"集合导航：{property.Name} ⇒ {child.Name}" : $"[ForeignKey(\"{string.Join(",", declared)}\")]",
                    IsCollection = true,
                    Cascade = !IsNoCascade(property, entity),
                    CollectionType = TypeExpression(property.Type),
                    CollectionWritable = writable,
                    CollectionAppendable = IsAppendableCollection(property.Type, child),
                    CollectionListCompatible = IsListAssignableCollection(property.Type, child),
                    Setter = setterAccess,
                    SetterDeclaringType = setterDeclaringType,
                    SetterValueType = TypeExpression(property.Type),
                });

                continue;
            }

            // 显式声明：写了却没那一列 = 配置错，编译期就得说。
            if (declared is not null)
            {
                foreach (var member in declared)
                {
                    if (!model.Columns.Any(c => c.Member == member))
                    {
                        outcome.Diagnostics.Add(Diagnostic.Create(QuickSqlDiagnostics.ForeignKeyMemberUnmapped, At(property, at),
                            $"引用导航 {property.Name} 引用了未映射的属性 {member}（可能被 [NotMapped] 排除）"));

                        return;
                    }
                }

                model.Relationships.Add(new RelationshipModel
                {
                    Member = property.Name,
                    TargetType = TypeExpression(Core(property.Type)),
                    Members = [.. declared],
                    Layer = "DataAccessAnnotation",
                    Note = $"[ForeignKey(\"{string.Join(",", declared)}\")]",
                    Writable = writable,
                    Setter = setterAccess,
                    SetterDeclaringType = setterDeclaringType,
                    SetterValueType = TypeExpression(property.Type),
                });

                continue;
            }

            // 约定：导航属性名 + "Id"。命不中就没有这条关系（不是错误）。
            var convention = property.Name + "Id";

            if (!model.Columns.Any(c => c.Member == convention))
                continue;

            model.Relationships.Add(new RelationshipModel
            {
                Member = property.Name,
                TargetType = TypeExpression(Core(property.Type)),
                Members = [convention],
                Layer = "Convention",
                Note = $"约定：{property.Name} ⇒ {convention}",
                Writable = writable,
                Setter = setterAccess,
                SetterDeclaringType = setterDeclaringType,
                SetterValueType = TypeExpression(property.Type),
            });
        }
    }

    /// <summary>集合导航的元素型：收下 IEnumerable（非泛型那一颗）又不是 string 的形状，
    /// 取它 IEnumerable〈T〉 的那个 T，只有类形态的才算子行（List〈string〉是标签、Dictionary 的元素
    /// 是结构体，给它们出一条边等于让 Add 在根本没有子行的地方找外键）。</summary>
    static ITypeSymbol? CollectionElementOf(ITypeSymbol type)
    {
        var core = Core(type);

        if (core.SpecialType == SpecialType.System_String || !ImplementsEnumerable(core))
            return null;

        foreach (var iface in core.AllInterfaces)
        {
            if (iface is { IsGenericType: true, OriginalDefinition.SpecialType: SpecialType.System_Collections_Generic_IEnumerable_T })
            {
                var element = iface.TypeArguments[0];

                return element.TypeKind == TypeKind.Class && element.SpecialType != SpecialType.System_String ? element : null;
            }
        }

        return null;
    }

    /// <summary>集合声明类型可不可追加：实现 ICollection&lt;TChild&gt;（即有 Add(TChild)）。
    /// ICollection&lt;T&gt; 一定有 Add(T)，List/Collection/IList/ICollection 都实现它故判 true；
    /// IEnumerable/IReadOnlyList/数组不实现故判 false。自定义 Add 但不实现 ICollection&lt;T&gt; 的罕见形状
    /// 判 false，那一档不带生成的集合委托、缝合走 MemberAccessors 的启动期编译委托（行为不变）——
    /// 保守是为了不在生成期镜像错形状。</summary>
    static bool IsAppendableCollection(ITypeSymbol type, ITypeSymbol element)
    {
        if (IsICollectionOf(type, element))
            return true;

        foreach (var iface in type.AllInterfaces)
            if (IsICollectionOf(iface, element))
                return true;

        return false;
    }

    /// <summary>声明形态本身不可追加、但能直接接住 List&lt;TChild&gt; 的标准只读集合接口
    /// （IEnumerable / IReadOnlyCollection / IReadOnlyList）。数组与自定义只读类不在此列：
    /// List&lt;T&gt; 赋不过去，仍走 MemberAccessors 的反射退路按原口径报错。</summary>
    static bool IsListAssignableCollection(ITypeSymbol type, ITypeSymbol element)
        => Core(type) is INamedTypeSymbol { IsGenericType: true } named
           && named.ContainingNamespace?.ToDisplayString() == "System.Collections.Generic"
           && named.MetadataName is "IEnumerable`1" or "IReadOnlyCollection`1" or "IReadOnlyList`1"
           && SymbolEqualityComparer.Default.Equals(named.TypeArguments[0], element);

    static bool IsICollectionOf(ITypeSymbol type, ITypeSymbol element)
        => type is INamedTypeSymbol { IsGenericType: true, ConstructedFrom.SpecialType: SpecialType.System_Collections_Generic_ICollection_T } named
           && SymbolEqualityComparer.Default.Equals(named.TypeArguments[0], element);

    /// <summary>[NoCascade] 的两档：打在实体上这一张表的导航都不带人（基类挂的那一颗对继承来的导航同样算数），
    /// 打在那根集合导航上只有它不带。级联缺省为开，所以这里只判退出。</summary>
    static bool IsNoCascade(IPropertySymbol property, INamedTypeSymbol entity)
        => Find(DeclaredAttributes(property), QuickSqlNoCascade) is not null
           || Find(ClassAttributes(entity), QuickSqlNoCascade) is not null;

    static string[]? ForeignKeyOf(IPropertySymbol property)
        => Find(DeclaredAttributes(property), DataForeignKey) is { } declared ? Split(Text(declared, 0, "Name")) : null;

    /// <summary>逗号分隔 = 复合外键。空串按"没声明"处理。
    /// netstandard2.0 没有 StringSplitOptions.TrimEntries，所以逐条 Trim。</summary>
    static string[]? Split(string? names)
    {
        if (names is null || names.Length == 0)
            return null;

        var members = names.Split(',').Select(static name => name.Trim()).Where(static name => name.Length > 0).ToArray();

        return members.Length > 0 ? members : null;
    }

    /// <summary>非 init 的写口：生成代码按可达性选路径（直接赋值 / UnsafeAccessor / 表达式委托兜底）。
    /// init 由编译器把着不许事后赋值；元数据程序集里的 init 在语法树上没有身影，符号自己带着那一格。</summary>
    static bool IsWritable(IPropertySymbol property)
        => property.SetMethod is { IsInitOnly: false } && !IsInitOnly(property);

    /// <summary>生成代码写这颗属性的路径：
    /// ① public，或 internal / protected internal 且 setter 声明在实体自己的程序集里 ⇒ 直接赋值；
    /// ② 其余可达性（protected、private、private protected、跨程序集的 internal 等）且声明类型不是泛型
    ///    ⇒ 生成的 [UnsafeAccessor]；
    /// ③ 声明类型是泛型（如 Entity&lt;TKey&gt;.Id，[UnsafeAccessor] 不支持泛型目标）⇒ 表达式委托兜底。</summary>
    static SetterAccess ClassifySetter(IPropertySymbol property, INamedTypeSymbol entity, out string declaringType)
    {
        var setter = property.SetMethod!;
        var declaring = property.ContainingType;
        declaringType = TypeExpression(declaring);

        if (setter.DeclaredAccessibility == Accessibility.Public)
            return SetterAccess.Direct;

        if (setter.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedOrInternal
            && SymbolEqualityComparer.Default.Equals(setter.ContainingAssembly, entity.ContainingAssembly))
            return SetterAccess.Direct;

        return IsGeneric(declaring) ? SetterAccess.Reflected : SetterAccess.Unsafe;
    }

    static bool IsGeneric(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.ContainingType)
            if (current.IsGenericType)
                return true;

        return false;
    }

    static void IndexesOf(INamedTypeSymbol entity, EntityModel model, BuildOutcome outcome, Location at, bool alreadyFailed)
    {
        if (alreadyFailed)
            return;

        foreach (var index in ClassAttributes(entity).Where(a => Name(a) == QuickSqlIndex))
        {
            // EF 同形：构造参数就是成员名单，没有名字那一格——索引名一律留给运行期按约定给
            // （表名没模板用表名，分表用类名）。下面这句诊断里的名字只是照那条约定拼出来给人看的。
            var members = Texts(index, 0);
            var indexName = (model.TableName.Contains('{') ? entity.Name : model.TableName)
                            + "_" + string.Join("_", members);

            foreach (var member in members)
            {
                if (!model.Columns.Any(c => c.Member == member))
                {
                    // 编译期只能是错，不能默默少一个索引。
                    outcome.Diagnostics.Add(Diagnostic.Create(QuickSqlDiagnostics.IndexMemberUnmapped, at,
                        $"索引 IX_{indexName} 引用了未映射的属性 {member}（可能被 [NotMapped] 排除）"));

                    return;
                }
            }

            model.Indexes.Add(new IndexModel
            {
                Members = [.. members],
                Unique = Bool(index, "IsUnique"),
                Clustered = Bool(index, "Clustered"),
                Descending = Bool(index, "Descending"),
            });
        }
    }

    /// <summary>跳过索引声明抄进模型：类挂在前、列挂按属性次序在后。
    /// 只抄声明：成员 → 列换算、约定名、撞名判定全在运行期那一份实现里。两件事编译期就要红
    /// （与运行期收尾同一句话）：类挂没写表达式（那一档没有"缺省成员"可言）与
    /// 声明打在没进列清单的属性上（漏映射：导航、[NotMapped] 都算）。</summary>
    static void SkipIndexesOf(INamedTypeSymbol entity, EntityModel model, BuildOutcome outcome, Location at, bool alreadyFailed)
    {
        if (alreadyFailed)
            return;

        foreach (var declared in ClassAttributes(entity).Where(a => Name(a) == QuickSqlClickHouseSkipIndex))
            if (Named(declared, "Expression")?.Value is not string { Length: > 0 } expression)
            {
                outcome.Diagnostics.Add(Diagnostic.Create(QuickSqlDiagnostics.SkipIndexDeclarationInvalid, at,
                    $"实体 {entity.Name} 有一颗表级跳过索引声明但没有表达式："
                    + "类挂的那一路没有\"缺省成员\"可言，请把表达式写进声明（属性挂那一档才默认用自己的列）"));
            }
            else
            {
                AddSkipIndex(declared, model, null, expression);
            }

        foreach (var property in InheritedProperties(entity))
        foreach (var declared in DeclaredAttributes(property).Where(a => Name(a) == QuickSqlClickHouseSkipIndex))
        {
            if (!model.Columns.Any(c => c.Member == property.Name))
            {
                outcome.Diagnostics.Add(Diagnostic.Create(QuickSqlDiagnostics.SkipIndexDeclarationInvalid, at,
                    $"跳过索引引用了不是列的成员 {property.Name}（实体 {entity.Name}，可能被 [NotMapped] 排除）"));

                continue;
            }

            AddSkipIndex(declared, model, property.Name, Named(declared, "Expression")?.Value as string);
        }
    }

    static void AddSkipIndex(AttributeData declared, EntityModel model, string? member, string? expression)
    {
        model.SkipIndexes.Add(new SkipIndexModel
        {
            Member = member,
            // 列挂且没写表达式 = 就是那颗列：写手不写 Expression 那一格，交缺省 null，
            // 换算（成员 → 列名）留给运行期的同一份实现。
            Expression = expression,
            Name = Named(declared, "Name")?.Value as string,
            Kind = EnumExpression(declared, 0),
            Granularity = Number(declared, -1, "Granularity") ?? 0,
            SetMaxRows = Number(declared, -1, "SetMaxRows") ?? 0,
            NgramSize = Number(declared, -1, "NgramSize") ?? 0,
            BucketSize = Number(declared, -1, "BucketSize") ?? 0,
            HashFunctions = Number(declared, -1, "HashFunctions") ?? 0,
            Seed = Number(declared, -1, "Seed") ?? 0,
        });
    }

    /// <summary>超级表声明抄进模型：类特性给 Subtable 模板、属性特性按次序给 TAG 成员名
    ///（TAGS 子句的列序就是它）。只抄声明：成员 → 列换算、占位符校验全在运行期 EntityContractFactory
    /// 那一份——TAG 引用了不是列的成员是收口那句话，编译期不再另立一份诊断（与 SkipIndex 的编译期拦截不同档）。</summary>
    static void StableOf(INamedTypeSymbol entity, EntityModel model)
    {
        var stable = ClassAttributes(entity).FirstOrDefault(a => Name(a) == QuickSqlTDengineStable);

        if (stable is null)
            return;

        var tagMembers = new List<string>();

        foreach (var property in InheritedProperties(entity))
        {
            if (DeclaredAttributes(property).Any(a => Name(a) == QuickSqlTDengineTag))
                tagMembers.Add(property.Name);
        }

        model.Stable = new StableModel
        {
            Subtable = Named(stable, "Subtable")?.Value as string,
            TagMembers = tagMembers,
        };
    }

    /// <summary>源码里写的 init 只在语法树上有身影（符号上那一格由 setter.IsInitOnly 另问），所以回到语法树问一句。</summary>
    static bool IsInitOnly(IPropertySymbol property)
        => property.DeclaringSyntaxReferences.Any(static reference
            => reference.GetSyntax(default) is PropertyDeclarationSyntax { AccessorList: { } accessors }
               && accessors.Accessors.Any(static accessor => accessor.IsKind(SyntaxKind.InitAccessorDeclaration)));

    /// <summary>属性自己的位置更好定位；合成成员没有位置时退回实体。</summary>
    static Location At(ISymbol symbol, Location fallback) => symbol.Locations.FirstOrDefault() ?? fallback;

    /// <summary>取那一格 summary 作备注（只在开关开着时被调用）。自己扫前导 trivia，
    /// 不走 GetDocumentationCommentXml：csc 批编译没装 DocumentationProvider，同一段注释
    /// 在真实 MSBuild 编译里交回空串——"注释在、备注为空、构建还全绿"正是这一档最不能有的失效形状。
    /// 筛子是 kind 与前缀两把并起来，单用一把都缺一档；只截 summary 段来解析、畸形交回 null 而不是抛：
    /// 编译器已有 CS1570 那句，再说一遍只是把一条警告升成一次构建失败。</summary>
    static string? SummaryOf(ISymbol symbol)
    {
        var node = symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(default);

        if (node is null)
            return null;

        var source = new StringBuilder();

        foreach (var trivia in node.GetLeadingTrivia())
        {
            var text = trivia.ToString();

            // 相邻两行 /// 是两条 trivia，中间那个换行不属于任何一条；这里补一个分隔，否则
            // 「上一句」与「下一句」会粘成「上一句下一句」（下面的 Fold 会把一段空白折成一个空格）。
            if (text.StartsWith("///", StringComparison.Ordinal) || text.StartsWith("/**", StringComparison.Ordinal)
                || trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia)
                || trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia))
                source.Append(text).Append(' ');
        }

        // 注释外框（/// 与 /* */ 那一圈、以及多行注释里的 HTML 包壳）不是 XML，摘掉才谈得上解析。
        var body = source.ToString().Replace("///", "").Replace("<!--", "").Replace("-->", "")
                         .Replace("/**", "").Replace("*/", "");

        var from = body.IndexOf("<summary>", StringComparison.Ordinal);

        if (from < 0)
            return null;

        var to = body.IndexOf("</summary>", from, StringComparison.Ordinal);

        if (to < 0)
            return null;

        try
        {
            // 截的那一段必须连着关标签：只取到 </summary> 之前就是 XDocument 眼里的"标签没合上"，
            // 一句写得好好的备注会被 XmlException 判成畸形。
            var fragment = body.Substring(from, to - from + "</summary>".Length);

            return Fold(XDocument.Parse(fragment).Root!.Value);
        }
        catch (XmlException)
        {
            return null;
        }
    }
    /// <summary>折成一行并去首尾空：注释按 C# 惯例是换行缩进写的，而备注要落进一条 COMMENT ON 的
    /// 字符串字面量里——换行留在库里，读回比对就永远差那一格。全空的 summary 与只有 inheritdoc
    /// 而没有 summary 的那一种都交回 null = 没声明，而不是空串。</summary>
    static string? Fold(string text)
    {
        var builder = new StringBuilder(text.Length);
        var pending = false;

        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                // 只在已经有内容时才记"欠一个空格"：注释首行紧跟在 summary 标签之后的那段换行不该变成前导空格。
                pending = builder.Length > 0;
                continue;
            }

            if (pending)
            {
                builder.Append(' ');
                pending = false;
            }

            builder.Append(ch);
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    /// <summary>带 [Table] 却不生成。没有反射兜底，所以这是 Error：那颗实体在运行期第一次被解析时
    /// 必然被拒绝，不如在编译期把原因与出路一起说清。</summary>
    static BuildOutcome Blocked(BuildOutcome outcome, INamedTypeSymbol entity, Location location, string reason, string fix)
    {
        outcome.Diagnostics.Add(Diagnostic.Create(
            QuickSqlDiagnostics.NotGenerated, location,
            $"实体 {entity.Name} {reason}，生成不了它的映射。QuickSql 的元数据只来自源生成器，没有反射兜底。{fix}。"));

        return outcome;
    }

    /// <summary>实体连同它的每一层外层类型，至少要让同程序集的代码看得见。生成的读写口就住在那个程序集里，
    /// 而它不是实体的嵌套类型——private、protected、private protected 挡得住它的，同样挡得住这些口。</summary>
    static bool VisibleToGeneratedCode(INamedTypeSymbol entity)
    {
        for (ISymbol? current = entity; current is not null; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal))
                return false;
        }

        return true;
    }

    static string GeneratedName(INamedTypeSymbol entity)
    {
        var chain = new List<string>();

        for (ISymbol? current = entity; current is not null; current = current.ContainingType)
            chain.Insert(0, current.Name);

        return "QuickSqlGenerated" + string.Join("_", chain);
    }

    static string TypeExpression(ITypeSymbol type)
        => type switch
        {
            IArrayTypeSymbol array => TypeExpression(array.ElementType) + "[]",
            INamedTypeSymbol { IsGenericType: true, ConstructedFrom.SpecialType: SpecialType.System_Nullable_T } nullable
                => "global::System.Nullable<" + TypeExpression(nullable.TypeArguments[0]) + ">",
            _ => "global::" + type.ToDisplayString(Qualified),
        };

    static bool IsNullableValue(ITypeSymbol type)
        => type is INamedTypeSymbol { IsGenericType: true, ConstructedFrom.SpecialType: SpecialType.System_Nullable_T };

    static ITypeSymbol Core(ITypeSymbol type) => IsNullableValue(type) ? ((INamedTypeSymbol)type).TypeArguments[0] : type;

    /// <summary>默认格式的 ToDisplayString 把内建类型写成关键字（decimal），那份名单是按全名匹配的，
    /// 于是 decimal 会被判成导航属性并静默少一列。用 Qualified 格式是为了拿到 System.Decimal。</summary>
    static string FullName(ITypeSymbol type) => type.ToDisplayString(Qualified);

    static bool IsMappable(ITypeSymbol type)
    {
        var core = Core(type);

        return core.SpecialType switch
        {
            SpecialType.System_String or SpecialType.System_Boolean or SpecialType.System_Byte or SpecialType.System_SByte
                or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32
                or SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Single or SpecialType.System_Double
                or SpecialType.System_Char or SpecialType.System_IntPtr or SpecialType.System_UIntPtr => true,
            _ => core.TypeKind == TypeKind.Enum || MappedByName.Contains(FullName(core)),
        };
    }

    static string? Name(AttributeData attribute) => attribute.AttributeClass is { } cls ? FullName(cls) : null;

    /// <summary>[SplitTable] 的抄本。档名存的是可直接落进代码的表达式而不是成员名，
    /// 因为写注解的人也可以写 (SplitKind)99——那种值不该在生成期被咽掉：让它在运行期撞到
    /// SplitRouting 那句「未知的分片档」，与反射路径同一句话（而不是靠这里再校一遍）。</summary>
    static SplitModel? SplitOf(IEnumerable<AttributeData> attributes)
    {
        var split = Find(attributes, QuickSqlSplit);

        if (split is null)
            return null;

        return new SplitModel
        {
            Kind = EnumExpression(split, 0),
            Member = Text(split, 1, "Field") ?? "",
            Buckets = (int)(Number(split, -1, "Buckets") ?? 0),
        };
    }

    /// <summary>[DataSource] 的抄本：只抄集群名那一个字符串，没打注解才是 null。
    /// 打了注解却交出空值（[DataSource(null)]）要落成 "" 而不是 null：空的集群名是运行期收口那句
    /// 「名字是空的」的来路；在这里咽成 null 就成了"当没声明而照跑、语句发往缺省集群"。</summary>
    static string? SourceOf(IEnumerable<AttributeData> attributes)
    {
        var source = Find(attributes, QuickSqlDataSource);

        return source is null ? null : Text(source, 0, "Cluster") ?? "";
    }

    /// <summary>把枚举实参写成 global::…SplitKind.Month；按数值找不到成员名时退回强制转换。
    /// 前缀在这里加、不在写手那里加：三种退路（成员名、(枚举)数值、default）里只有前两种
    /// 该带 global::，把它们各自写成完整形态，写手那一格就只管抄。</summary>
    static string EnumExpression(AttributeData attribute, int position)
    {
        var argument = Argument(attribute, position);

        if (argument?.Value is null)
            return "default";

        // 两次 .Value：第一颗摘掉 TypedConstant? 的可空壳，第二颗才是实参那颗装箱的整数
        // （枚举实参在 Roslyn 里存的就是底层整数值，与 Tri 同一件事）。
        var raw = Convert.ToInt64(argument.Value.Value);

        if (argument?.Type is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType)
        {
            foreach (var member in enumType.GetMembers().OfType<IFieldSymbol>())
                if (member.HasConstantValue && member.ConstantValue is not null && Convert.ToInt64(member.ConstantValue) == raw)
                    return "global::" + FullName(enumType) + "." + member.Name;

            return "(global::" + FullName(enumType) + ")" + raw;
        }

        return raw.ToString();
    }

    static AttributeData? Find(IEnumerable<AttributeData> attributes, string metadataName)
        => attributes.FirstOrDefault(a => Name(a) == metadataName);

    static TypedConstant? Argument(AttributeData? attribute, int position)
        => attribute is not null && position >= 0 && attribute.ConstructorArguments.Length > position ? attribute.ConstructorArguments[position] : null;

    static TypedConstant? Named(AttributeData? attribute, string name)
        => attribute?.NamedArguments.FirstOrDefault(kv => kv.Key == name).Value;

    /// <summary>先按位置读构造参数，读不到再按名字读命名参数——[Column("x")] 与
    /// [Column(Name = "x")] 两种写法因此走同一条判定。</summary>
    static string? Text(AttributeData? attribute, int position, string name)
        => Argument(attribute, position)?.Value as string ?? Named(attribute, name)?.Value as string;

    static int? Number(AttributeData? attribute, int position, string name)
        => (int?)Argument(attribute, position)?.Value ?? (int?)Named(attribute, name)?.Value;

    static bool Bool(AttributeData? attribute, string name) => (bool)(Named(attribute, name)?.Value ?? false);

    /// <summary>自研属性的三态：Unset=0 / Yes=1 / No=2。枚举实参在 TypedConstant 里就是底层整数。</summary>
    static int Tri(AttributeData? attribute, string name) => (int)(Named(attribute, name)?.Value ?? 0);

    static List<string> Texts(AttributeData attribute, int position)
        => Argument(attribute, position) is { Kind: TypedConstantKind.Array } array
            ? [.. array.Values.Select(v => (string?)v.Value ?? "")]
            : [];

    static int? Positive(int? value) => value > 0 ? value : null;
}
