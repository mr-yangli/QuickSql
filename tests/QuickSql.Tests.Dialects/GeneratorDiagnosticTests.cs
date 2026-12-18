using Microsoft.CodeAnalysis;
using QuickSql.Generators;
using QuickSql.Metadata;
using QuickSql.Providers;
using QuickSql.Schema;
using QuickSql.TestInfra;
using Xunit;

namespace QuickSql.Tests.Dialects;

/// <summary>编译期诊断的断言口。把坏形状写成<b>源码字符串</b>，在内存里 <c>CSharpCompilation</c> 一颗一次性程序集，
/// 用 <see cref="CompileTimeProbe"/> 直接驱动 <see cref="EntityContractGenerator"/>，收它的诊断。
/// 那些源文本不进任何一次真实构建，所以这里的类型可以是坏的。
///
/// <para><b>哪些话术要与运行期对齐</b>：成员名换不成列那两句（QuickSql002 / QuickSql004）编译期拦一遍、
/// 漏网的在 <see cref="EntityContractFactory"/> 收尾再拦一遍，两处说的是同一个理由——那两条用例拿运行期
/// 收尾的异常文本做逐字比对。运行期那一半不再经过反射解析器：事实（ColumnFacts / IndexFacts）在这里手拼，
/// 直接交给收尾器，于是"两侧字符串相等"量的是话术本身，而不是又一条解析链。</para>
///
/// <para><b>QuickSql003 是 Error</b>：QuickSql 没有反射兜底，带 [Table] 却不满足生成条件的实体在运行期
/// 必然被拒绝，所以它在编译期就是错。对生成的源码不可见的嵌套类型（private / protected）与嵌在泛型
/// 类型里的实体也在这一格：读写口是同程序集里另一处源码对成员的直接访问，看不见的就是编不过。
/// 有基类不在那一格——那一格以前是为了对齐反射侧的列序，没有反射侧之后
/// 基类的列排在前面照常生成（下面有一组用例钉列序、同名隐藏、类挂注解继承与 override 沿用基类注解）。</para>
///
/// <para><see cref="Every_negative_sample_is_valid_c_sharp_before_the_generator_is_queried"/>
/// 是这一档的反虚证：源文本自己若有 CS 错，生成器可以一条诊断都不出，那"零诊断"就成了假绿。
/// 全程不连库：<c>NoDriverFactory</c> 一被碰到就抛（§13.1）。</para></summary>
public sealed class GeneratorDiagnosticTests
{
    static readonly IDbProvider Provider = SqlServer.Provider(SqlServer.NoDriverFactory.Instance);

    // ---------- QuickSql001：同层互斥 ----------

    [Fact]
    public void A_conflicting_length_pair_reds_and_emits_no_source()
    {
        var run = CompileTimeProbe.Probe(ConflictingLengthsSource);
        var red = Assert.Single(run.Errors);

        Assert.Equal("QuickSql001", red.Id);
        Assert.Equal(DiagnosticSeverity.Error, red.Severity);

        // 话术逐字钉住：它点名了两颗注解各自的宽度，"取更严的那条"那种静默收口不许回来。
        Assert.Equal("属性 'Code' 的同一层元数据来源互斥：[StringLength(10)] vs [MaxLength(20)]。QuickSql 不自动取更严的那条。", red.GetMessage());

        // 测试名后半句承诺的那一半：报错时不许留下一份编不过的产出。这条断言从前只在名字里。
        Assert.Empty(run.AddedSources);
    }

    // ---------- QuickSql002 / QuickSql004：成员名换不成列 ----------

    [Fact]
    public void An_index_naming_an_unmapped_member_reds_with_the_startup_message_verbatim()
    {
        var red = Assert.Single(CompileTimeProbe.Probe(IndexOnUnmappedMemberSource).Errors);

        var thrown = Checks.Raised<QuickSqlException>(() => Finish(
            table: "QuickSqlUnmappedIndex",
            columns: [Column("Id")],
            indexes: [new IndexFacts(null, ["Nobody"], Unique: false)]));

        Assert.Equal("QuickSql002", red.Id);
        Assert.Equal(DiagnosticSeverity.Error, red.Severity);
        Assert.Equal(thrown.Message, red.GetMessage());

        // 索引那条落在实体上（消息里只有索引名，没有可落的成员），与下面 QuickSql004 落在属性上
        // 是一对形状差 —— 位置也是断言的一部分，否则"说清楚了"这句没有验收。
        Assert.Contains("class IndexOnUnmappedMember", CompileTimeProbe.TextAt(red), StringComparison.Ordinal);
    }

    [Fact]
    public void A_foreign_key_naming_an_unmapped_member_reds_with_the_startup_message_verbatim()
    {
        var red = Assert.Single(CompileTimeProbe.Probe(BadForeignKeySource).Errors);

        var thrown = Checks.Raised<QuickSqlException>(() => Finish(
            table: "QuickSqlBadFk",
            columns: [Column("Id")],
            relationships:
            [
                new RelationshipFacts
                {
                    MemberName = "Partner",
                    TargetType = typeof(Customer),
                    ForeignKeyMembers = ["Nobody"],
                    Layer = MetadataLayer.DataAccessAnnotation,
                    Note = "[ForeignKey(\"Nobody\")]",
                },
            ]));

        Assert.Equal("QuickSql004", red.Id);
        Assert.Equal(thrown.Message, red.GetMessage());

        // 同一条判据落在更准的位置上：外键那句指回写错了的那个属性，而不是整只实体。
        var at = CompileTimeProbe.TextAt(red);

        Assert.Contains("Partner", at, StringComparison.Ordinal);
        Assert.DoesNotContain("class BadFk", at, StringComparison.Ordinal);
    }

    // ---------- QuickSql003：不满足生成条件的形状是 Error ----------

    [Fact]
    public void An_entity_without_a_parameterless_constructor_reds_with_the_reason_and_the_way_out()
    {
        var red = Assert.Single(CompileTimeProbe.Probe(NoParameterlessCtorEntitySource).Errors);

        Assert.Equal("QuickSql003", red.Id);
        Assert.Equal(DiagnosticSeverity.Error, red.Severity);
        Assert.Contains("没有无参构造器", red.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("无参构造器（public / protected / internal 都可以", red.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("没有反射兜底", red.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("class NoParameterlessCtorEntity", CompileTimeProbe.TextAt(red), StringComparison.Ordinal);
    }

    [Fact]
    public void Protected_constructor_and_non_public_setters_are_accepted_and_get_generated_accessors()
    {
        var run = CompileTimeProbe.Probe(ProtectedAbpStyleEntitySource);

        Assert.Empty(run.Diagnostics);

        var source = run.Text("QuickSqlGeneratedProtectedAbpStyleEntity.g.cs");

        Assert.Contains("UnsafeAccessorKind.Constructor", source, StringComparison.Ordinal);
        Assert.Contains("UnsafeAccessorKind.Method", source, StringComparison.Ordinal);
        Assert.Contains("GeneratedSetterAccess.Create<", source, StringComparison.Ordinal);
        Assert.Contains("Name = \"set_Version\"", source, StringComparison.Ordinal);
    }

    [Fact]
    public void An_init_only_property_reds_the_whole_entity()
    {
        var run = CompileTimeProbe.Probe(RestrictedWriteEntitySource("public string? Code { get; init; } = \"\";"));

        var red = Assert.Single(run.Errors);

        Assert.Equal("QuickSql003", red.Id);
        Assert.Contains("Code 是 init-only", red.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("用 [NotMapped] 把它排除出列", red.GetMessage(), StringComparison.Ordinal);

        // 报错时不产出那颗实体的事实，也不产出共用取数口：否则被挡住的仍是一份编不过的源码。
        Assert.Empty(run.AddedSources);
    }

    [Fact]
    public void An_entity_without_a_mappable_property_reds()
    {
        var red = Assert.Single(CompileTimeProbe.Probe(NoColumnEntitySource).Errors);

        Assert.Equal("QuickSql003", red.Id);
        Assert.Contains("没有可映射的公共属性", red.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("摘掉 [Table]", red.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_generic_entity_reds()
    {
        var red = Assert.Single(CompileTimeProbe.Probe(GenericEntitySource).Errors);

        Assert.Equal("QuickSql003", red.Id);
        Assert.Contains("泛型实体", red.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_private_nested_entity_reds_because_generated_code_cannot_see_it()
    {
        var run = CompileTimeProbe.Probe(PrivateNestedEntitySource);

        var red = Assert.Single(run.Errors);

        Assert.Equal("QuickSql003", red.Id);
        Assert.Contains("对生成的源码不可见", red.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("public 或 internal", red.GetMessage(), StringComparison.Ordinal);

        // 报错时不产出那颗实体的事实：产出的读写口引用着一个它看不见的类型，必然编不过。
        Assert.DoesNotContain("QuickSqlGeneratedOuter_Inner.g.cs", run.AddedSources);
    }

    [Fact]
    public void An_entity_nested_in_a_generic_container_is_refused_as_a_generic_entity()
    {
        // 嵌在 Holder<T> 里的 Inner 自己也带着那颗类型参数，所以它落在"泛型实体"那一格 —— 生成的 typeof
        // 写不出 Open 类型，与顶层泛型实体是同一种编不过。
        var red = Assert.Single(CompileTimeProbe.Probe(GenericContainerSource).Errors);

        Assert.Equal("QuickSql003", red.Id);
        Assert.Contains("泛型实体", red.GetMessage(), StringComparison.Ordinal);
    }

    // ---------- 生成器不能把自己的产出带走 ----------

    /// <summary>hintName 在一个生成器里必须全局唯一，而撞名的代价不是一颗实体没产出：Roslyn 当场抛，
    /// 整批作废，本程序集所有实体一起失去元数据，现场只留一条 CS8785。两个命名空间里的同名实体是
    /// 合法的 C#，而反射兜底在的时候它由 G2 接走，看不见这条坑。没撞名的那颗必须逐字保持原文件名。</summary>
    [Fact]
    public void Two_entities_with_the_same_name_in_different_namespaces_both_generate()
    {
        var run = CompileTimeProbe.Probe(SameNameAcrossNamespacesSource);

        Assert.Empty(run.Diagnostics);

        Assert.DoesNotContain("QuickSqlGeneratedDup.g.cs", run.AddedSources);
        Assert.Equal(2, run.AddedSources.Count(static name => name.StartsWith("QuickSqlGeneratedDup-", StringComparison.Ordinal)));
        Assert.Contains("QuickSqlGeneratedBystander.g.cs", run.AddedSources);
    }

    /// <summary>C# 的 required 是"构造时必须赋值"那一格语言约束，生成的读写口写的却是字面 <c>new T()</c>。
    /// 从前它落进 .g.cs 变成一条 CS9035——报错位置在生成文件里，消费方看不出是自己那颗实体招的。
    /// 兜底撤了之后这一形没有下家，所以在编译期点名拒绝，并把两条出路一起说清。</summary>
    [Fact]
    public void A_required_member_reds_instead_of_breaking_the_generated_source()
    {
        var run = CompileTimeProbe.Probe(RequiredMemberSource);

        var red = Assert.Single(run.Errors);

        Assert.Equal("QuickSql003", red.Id);
        Assert.Contains("带着 required 成员 Code", red.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("[Required] 表达必填", red.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("[SetsRequiredMembers]", red.GetMessage(), StringComparison.Ordinal);
        Assert.Empty(run.AddedSources);
    }

    /// <summary>基类上的 required 同样挡：<c>new T()</c> 要满足整条链，不是只满足声明处。
    /// 那颗基类自己没挂 [Table]，生成器不会单独走它，所以漏了链条就等于漏了形状。</summary>
    [Fact]
    public void A_required_member_on_a_base_class_reds_the_entity_too()
    {
        var run = CompileTimeProbe.Probe(InheritedRequiredMemberSource);

        var red = Assert.Single(run.Errors);

        Assert.Equal("QuickSql003", red.Id);
        Assert.Contains("带着 required 成员 Code", red.GetMessage(), StringComparison.Ordinal);
        Assert.Empty(run.AddedSources);
    }

    /// <summary>那颗豁免是点名用的：构造器自己声明"这一形给全了"，就不该被上面那道门一起挡下。
    /// 少了这一颗反证，"required 就拒"读起来像是不认豁免。</summary>
    [Fact]
    public void A_parameterless_constructor_marked_sets_required_members_still_generates()
    {
        var run = CompileTimeProbe.Probe(SetsRequiredMembersSource);

        Assert.Empty(run.Diagnostics);
        Assert.Contains("QuickSqlGeneratedWaivedLine.g.cs", run.AddedSources);
    }

    /// <summary>file 修饰符把类型圈在当前这一个文件里，生成的读写口住在同程序集的另一个文件，
    /// 引用不到它。符号层的可见性那一道门它过得去（<c>DeclaredAccessibility</c> 是 internal 档），
    /// 所以从前是安静产出一份编不过的源码、落成一整片 CS0234。</summary>
    [Fact]
    public void A_file_local_entity_reds_because_generated_code_cannot_name_it()
    {
        var run = CompileTimeProbe.Probe(FileLocalEntitySource);

        var red = Assert.Single(run.Errors);

        Assert.Equal("QuickSql003", red.Id);
        Assert.Contains("file-local", red.GetMessage(), StringComparison.Ordinal);
        Assert.Empty(run.AddedSources);
    }

    /// <summary>override 上只写了一颗 [Column]，不许把基类的 [Required] 整批带走。旧的"全有或全无"读法
    /// 在这一形上静默丢必填尺子，而反射侧读的是 inherit:true 的两层合并。逐颗按注解类型合并之后：
    /// 派生说过的听派生，派生没说的听基类。</summary>
    [Fact]
    public void An_override_with_its_own_attribute_keeps_the_base_required()
    {
        var run = CompileTimeProbe.Probe(OverrideWithOwnAttributeSource);

        Assert.Empty(run.Diagnostics);

        var facts = run.Text("QuickSqlGeneratedRelinedLine.g.cs");

        Assert.Contains("ColumnName = \"renamed_code\",", facts, StringComparison.Ordinal);
        Assert.Contains("NullableNote = \"[Required]\"", facts, StringComparison.Ordinal);
    }

    /// <summary>基类挂了 [Table] 而派生没挂：触发器看不见那颗派生，QuickSql003 也管不到它（003 只管
    /// "带了 [Table] 却生成不了"那一族），于是它既不生成也不报错，要等到运行期第一次解析才撞注册表。
    /// 走 Warning 而不是 Error：继承一颗实体而根本不打算入库的领域子类是合法写法，Error 没有消音的余地。
    /// 同一份源里陪跑两颗该静默的形（自己挂了 [Table] 的、抽象的），所以这一颗断言同时是那条边界的正证。</summary>
    [Fact]
    public void A_derived_entity_without_its_own_table_attribute_warns()
    {
        var run = CompileTimeProbe.Probe(DerivedWithoutTableSource);

        var warn = Assert.Single(run.Diagnostics);

        Assert.Equal("QuickSql008", warn.Id);
        Assert.Equal(DiagnosticSeverity.Warning, warn.Severity);
        Assert.Contains("自己没有 [Table]", warn.GetMessage(), StringComparison.Ordinal);

        // 落点在那颗派生自己的声明上，而不是基类：要动的是它，不是基类那颗注解。
        Assert.Contains("class LooseLine", CompileTimeProbe.TextAt(warn), StringComparison.Ordinal);

        // 三颗实体各得各的产出，008 不牵连生成。
        Assert.Contains("QuickSqlGeneratedTightLine.g.cs", run.AddedSources);
        Assert.Contains("QuickSqlGeneratedTaggedLine.g.cs", run.AddedSources);
    }

    // ---------- QuickSql007：默认值不在字面量档 ----------

    /// <summary>值域那一格在生成期就判：收不下的默认值只拒它自己那一格，其余各列照常生成。
    /// 与 <c>DefaultValueTests</c> 那两颗收尾期的拒绝是一对 —— 那边量的是生成器放得过去的坏形状。</summary>
    [Fact]
    public void A_default_value_outside_the_literal_domain_reds_and_the_rest_of_the_entity_still_generates()
    {
        var run = CompileTimeProbe.Probe(NonLiteralDefaultSource);

        var red = Assert.Single(run.Errors);

        Assert.Equal("QuickSql007", red.Id);
        Assert.Equal(DiagnosticSeverity.Error, red.Severity);
        Assert.Contains("常量字面量档", red.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("DateTime", red.GetMessage(), StringComparison.Ordinal);

        // 落点是被拒的那一列（成员声明上），而那一颗实体的其余产出照旧在。
        Assert.Equal("CreatedAt", CompileTimeProbe.TextAt(red));
        Assert.Contains("QuickSqlGeneratedDatedRow.g.cs", run.AddedSources);
    }

    // ---------- 第三族：应用给值的并发列靠构造器实参声明 ----------

    /// <summary>这一格曾经只读具名实参，而 <c>[ConcurrencyToken(true)]</c> 给的是构造器实参 —— 于是第三族
    /// 在生成的那一份上悄悄缺席，症状是"非整型并发列没有可用的令牌维护方式"。读取器换了来源之后
    /// 它才在 <c>ConcurrencyTokenTests</c> 里现形，这里把实参的来路钉住。</summary>
    [Fact]
    public void The_constructor_argument_of_a_concurrency_token_declares_the_app_set_family()
    {
        var run = CompileTimeProbe.Probe(AppSetTokenSource);

        Assert.Empty(run.Diagnostics);

        var facts = run.Text("QuickSqlGeneratedStampedLine.g.cs");

        // 两颗都是并发列，只有构造器实参是 true 的那一颗进第三族。
        Assert.Equal(2, Count(facts, "IsConcurrencyToken = true,"));
        Assert.Equal(1, Count(facts, "AppSetsValue = true,"));
    }

    // ---------- 有基类：照常生成 ----------

    [Fact]
    public void An_entity_with_a_base_class_is_generated_with_base_columns_first()
    {
        var run = CompileTimeProbe.Probe(DerivedEntitySource);

        Assert.Empty(run.Diagnostics);

        // 列序是「基类的列先建、派生类的列后建」：从产出的事实里按出现先后读。
        var facts = run.Text("QuickSqlGeneratedShipmentLine.g.cs");
        var id = facts.IndexOf("MemberName = \"Id\"", StringComparison.Ordinal);
        var carrier = facts.IndexOf("MemberName = \"Carrier\"", StringComparison.Ordinal);

        Assert.True(id >= 0 && carrier > id, "基类列必须排在派生列之前");
    }

    [Fact]
    public void A_derived_member_hiding_a_base_member_wins_and_the_base_one_is_dropped()
    {
        var run = CompileTimeProbe.Probe(HidingMemberSource);

        Assert.Empty(run.Diagnostics);

        var facts = run.Text("QuickSqlGeneratedHidingLine.g.cs");

        // 同名成员只留最派生的那一个声明，且它就是那一列（不会出现两列同名）。
        Assert.Equal(1, Count(facts, "MemberName = \"Code\""));
        Assert.Contains("ClrType = typeof(global::System.Int64)", facts, StringComparison.Ordinal);
    }

    [Fact]
    public void Class_level_attributes_on_a_base_class_flow_to_the_derived_entity()
    {
        var run = CompileTimeProbe.Probe(InheritedAttributeSource);

        Assert.Empty(run.Diagnostics);

        var facts = run.Text("QuickSqlGeneratedAuditedOrder.g.cs");

        // 基类上的 [Index] 与 [Description] 对派生实体生效：基类挂注解的那些列本来就是它的列。
        // 表备注是 TableInfo 的第五颗位置参数，所以这里钉的是那一句实参的尾巴。
        Assert.Contains("\"CreatedAt\"", facts, StringComparison.Ordinal);
        Assert.Contains("IndexFacts(null, [\"CreatedAt\"]", facts, StringComparison.Ordinal);
        Assert.Contains(", \"审计过的订单\")", facts, StringComparison.Ordinal);
    }

    [Fact]
    public void An_override_without_attributes_keeps_the_attributes_of_the_declaration_it_overrides()
    {
        var run = CompileTimeProbe.Probe(OverrideInheritsAttributeSource);

        Assert.Empty(run.Diagnostics);

        var facts = run.Text("QuickSqlGeneratedStrictLine.g.cs");

        // 基类写了 [StringLength(16)]，override 自己一个注解都没挂：长度不该在半路丢掉。
        Assert.Contains("MaxChars = 16", facts, StringComparison.Ordinal);
        Assert.Contains("[StringLength(16)]", facts, StringComparison.Ordinal);
    }

    [Fact]
    public void The_lookup_registers_itself_through_a_module_initializer()
    {
        var run = CompileTimeProbe.Probe(CleanEntitySource);

        var lookup = run.Text("QuickSqlGeneratedMetadata.g.cs");

        // 登记是自动的：取数口与实体清单由模块初始化器交进进程级的登记表，调用方不必手递。
        Assert.Contains("[global::System.Runtime.CompilerServices.ModuleInitializerAttribute]", lookup, StringComparison.Ordinal);
        Assert.Contains("GeneratedEntityRegistry.Register(TryGet, Types)", lookup, StringComparison.Ordinal);
        Assert.Contains("typeof(global::CompileTimeSamples.CleanOrder)", lookup, StringComparison.Ordinal);
    }

    // ---------- QuickSql006：抽象实体不可实例化 ----------

    [Fact]
    public void An_abstract_entity_with_a_public_parameterless_constructor_reds_and_emits_no_source()
    {
        var run = CompileTimeProbe.Probe(AbstractEntitySource);

        var error = Assert.Single(run.Errors);

        Assert.Equal("QuickSql006", error.Id);
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Contains("抽象类", error.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("`new T()`", error.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("class AbstractEntity", CompileTimeProbe.TextAt(error), StringComparison.Ordinal);

        // 错误之外不能再产出实体事实或共用 lookup，
        // 否则被诊断挡住的仍是一份包含 `new AbstractEntity()` 的无效源码。
        Assert.DoesNotContain(run.Diagnostics, static d => d.Id == "QuickSql003");
        Assert.Empty(run.AddedSources);
    }

    // ---------- 反虚证 ----------

    [Fact]
    public void A_clean_entity_draws_no_diagnostic_and_does_draw_code()
    {
        var run = CompileTimeProbe.Probe(CleanEntitySource);

        Assert.Empty(run.Diagnostics);

        // 「零诊断」单独一条量不出「驱动根本没跑起来」，所以同一场里必须看到产出。
        // 产出的文件名不是类名，是 EntityFactsBuilder.GeneratedName 那套 QuickSqlGenerated{类型链}。
        Assert.Contains("QuickSqlGeneratedCleanOrder.g.cs", run.AddedSources);
        Assert.Contains("QuickSqlGeneratedMetadata.g.cs", run.AddedSources);
    }

    [Theory]
    [InlineData(ConflictingLengthsSource)]
    [InlineData(IndexOnUnmappedMemberSource)]
    [InlineData(BadForeignKeySource)]
    [InlineData(NoParameterlessCtorEntitySource)]
    [InlineData(ProtectedAbpStyleEntitySource)]
    [InlineData(NoColumnEntitySource)]
    [InlineData(GenericEntitySource)]
    [InlineData(PrivateNestedEntitySource)]
    [InlineData(GenericContainerSource)]
    [InlineData(NonLiteralDefaultSource)]
    [InlineData(AppSetTokenSource)]
    [InlineData(DerivedEntitySource)]
    [InlineData(HidingMemberSource)]
    [InlineData(InheritedAttributeSource)]
    [InlineData(OverrideInheritsAttributeSource)]
    [InlineData(SameNameAcrossNamespacesSource)]
    [InlineData(RequiredMemberSource)]
    [InlineData(InheritedRequiredMemberSource)]
    [InlineData(SetsRequiredMembersSource)]
    [InlineData(FileLocalEntitySource)]
    [InlineData(DerivedWithoutTableSource)]
    [InlineData(OverrideWithOwnAttributeSource)]
    [InlineData(AbstractEntitySource)]
    [InlineData(CleanEntitySource)]
    public void Every_negative_sample_is_valid_c_sharp_before_the_generator_is_queried(string source)
    {
        // 上面那几条的红绿全都不出「生成器压根没跑」这个解释，除非源文本本身是合法 C#。
        // 缺 using、属性名拼错、别名对不上，都会先在这里红，而不是变成一条安静的零诊断。
        Assert.Empty(CompileTimeProbe.Probe(source).CsErrors);
    }

    // ---------- 运行期那一半：手拼事实，直接交给收尾器 ----------

    static ColumnFacts Column(string member) => new()
    {
        MemberName = member,
        ClrType = typeof(int),
        ColumnName = member,
        ColumnNameLayer = MetadataLayer.Convention,
        ColumnNameNote = "约定：属性名",
        MaxChars = null,
        LengthNote = "未声明，交给 provider 默认",
        IsNullable = false,
        NullableNote = "值类型非 Nullable ⇒ 非空列",
        IsPrimary = member == "Id",
    };

    static EntityContract Finish(string table, IReadOnlyList<ColumnFacts> columns,
        IReadOnlyList<IndexFacts>? indexes = null, IReadOnlyList<RelationshipFacts>? relationships = null)
        => EntityContractFactory.Build(typeof(GeneratorDiagnosticTests), new TableInfo(null, table), columns,
            indexes ?? [], relationships ?? [], Provider.Types);

    /// <summary>索引同名不同形那一格由收尾器拒：<see cref="MetadataConflictException"/> 带着索引名与
    /// 两条来源。编译期不拦它——同名同形是"两层声明了同一件事"、要留高优先级那条，只有不同形才是错，
    /// 而那判据在 <c>EntityContractFactory.Add</c>。这一格从前钉在 <c>MetadataEquivalenceTests</c>，
    /// 对拍册删掉、读数搬进黄金样本时把它落在了船上：产品里仍会抛，测试侧一条引用都没有。</summary>
    [Fact]
    public void Two_indexes_sharing_a_name_over_different_members_refuse_at_startup()
    {
        var raised = Checks.Raised<MetadataConflictException>(() => Finish("QuickSqlIndexClash",
            [Column("Id"), Column("Code")],
            [new IndexFacts("IX_clash", ["Id"], Unique: false), new IndexFacts("IX_clash", ["Code"], Unique: false)]));

        // 消息的主语是索引名而不是属性名：这一形的冲突落在索引上。
        Assert.Equal("IX_clash", raised.MemberName);

        // 两条来源都要在，且后到的那一条说"被声明为"、先登记的那一条说"又被声明为"——
        // 只给一句的人分不出是谁改了谁。
        Assert.Equal(2, raised.Sources.Count);
        Assert.Contains("(Code)", raised.Sources[0], StringComparison.Ordinal);
        Assert.Contains("(Id)", raised.Sources[1], StringComparison.Ordinal);
    }

    /// <summary>同名同形不是冲突：那是注解层与生成层各说了一遍同一件事，留最后那条。
    /// 少了这颗反证，上面那条拒绝读起来像"索引名重复就抛"。</summary>
    [Fact]
    public void Two_indexes_sharing_a_name_over_the_same_members_are_not_a_conflict()
    {
        var contract = Finish("QuickSqlIndexTwin",
            [Column("Id"), Column("Code")],
            [new IndexFacts("IX_twin", ["Code"], Unique: false), new IndexFacts("IX_twin", ["Code"], Unique: true)]);

        var index = Assert.Single(contract.Indexes, static candidate => candidate.Name == "IX_twin");
        Assert.Equal(IndexKind.Unique, index.Kind);
    }

    static int Count(string text, string needle)
    {
        var count = 0;

        for (var at = text.IndexOf(needle, StringComparison.Ordinal); at >= 0; at = text.IndexOf(needle, at + 1, StringComparison.Ordinal))
            count++;

        return count;
    }

    // ---------- 源文本 ----------
    //
    // 类名与本项目那几个真类型不必相同（消息里带名字，但这里没有运行期真类型要对拍），
    // 不过仍然全部放进 CompileTimeSamples 命名空间：简单名相同而全名不同，不与真类型撞。

    const string ConflictingLengthsSource = CompileTimeProbe.Header + """
        [Table("ConflictingLengths")]
        public class ConflictingLengths
        {
            public int Id { get; set; }

            [Da.StringLength(10)]
            [Da.MaxLength(20)]
            public string? Code { get; set; }
        }
        """;

    const string IndexOnUnmappedMemberSource = CompileTimeProbe.Header + """
        [Table("QuickSqlUnmappedIndex")]
        [Index("Nobody")]
        public class IndexOnUnmappedMember
        {
            public int Id { get; set; }
        }
        """;

    const string BadForeignKeySource = CompileTimeProbe.Header + """
        [Table("QuickSqlBadFk")]
        public class BadFk
        {
            public int Id { get; set; }

            [DaSchema.ForeignKey("Nobody")]
            public Customer? Partner { get; set; }
        }
        """;

    const string PrivateCtorEntitySource = CompileTimeProbe.Header + """
        [Table("QuickSqlPrivateCtor")]
        public class PrivateCtorEntity
        {
            private PrivateCtorEntity() { }

            public int Id { get; set; }
        }
        """;

    const string NoParameterlessCtorEntitySource = CompileTimeProbe.Header + """
        [Table("QuickSqlNoParameterlessCtor")]
        public class NoParameterlessCtorEntity
        {
            public NoParameterlessCtorEntity(int id) { }

            public int Id { get; set; }
        }
        """;

    const string ProtectedAbpStyleEntitySource = CompileTimeProbe.Header + """
        public abstract class SampleAbpBase<TKey>
        {
            protected SampleAbpBase() { }

            public virtual TKey Id { get; protected set; } = default!;
        }

        [Table("QuickSqlProtectedAbpStyle")]
        public class ProtectedAbpStyleEntity : SampleAbpBase<System.Guid>
        {
            protected ProtectedAbpStyleEntity() { }

            public virtual string? Name { get; protected internal set; }

            public virtual string? PrivateNote { get; private set; }

            public virtual int Version { get; protected set; }
        }
        """;

    static string RestrictedWriteEntitySource(string codeMember) => CompileTimeProbe.Header + """
        [Table("QuickSqlRestrictedWrite")]
        public class RestrictedWriteEntity
        {
            public int Id { get; set; }

        """ + "    " + codeMember + "\n}\n";

    const string NoColumnEntitySource = CompileTimeProbe.Header + """
        [Table("QuickSqlNoColumn")]
        public class NoColumnEntity
        {
            public int Id => 1;

            public string? Computed => "x";
        }
        """;

    const string GenericEntitySource = CompileTimeProbe.Header + """
        [Table("QuickSqlGenericHolder")]
        public class GenericHolder<T>
        {
            public int Id { get; set; }

            public T? Payload { get; set; }
        }
        """;

    const string PrivateNestedEntitySource = CompileTimeProbe.Header + """
        public static class Outer
        {
            [Table("QuickSqlPrivateNested")]
            private sealed class Inner
            {
                public int Id { get; set; }
            }
        }
        """;

    const string GenericContainerSource = CompileTimeProbe.Header + """
        public class Holder<T>
        {
            [Table("QuickSqlGenericNested")]
            public sealed class Inner
            {
                public int Id { get; set; }
            }
        }
        """;

    const string NonLiteralDefaultSource = CompileTimeProbe.Header + """
        [Table("QuickSqlDatedRow")]
        public class DatedRow
        {
            public int Id { get; set; }

            [DefaultValue(typeof(System.DateTime), "2026-01-01")]
            public System.DateTime CreatedAt { get; set; }
        }
        """;

    const string AppSetTokenSource = CompileTimeProbe.Header + """
        [Table("QuickSqlStampedLine")]
        public class StampedLine
        {
            public int Id { get; set; }

            [ConcurrencyToken]
            public int Version { get; set; }

            [ConcurrencyToken(true)]
            public System.DateTime? CheckedAt { get; set; }
        }
        """;

    const string DerivedEntitySource = CompileTimeProbe.Header + """
        public class ShipmentLineBase
        {
            public int Id { get; set; }
        }

        [Table("QuickSqlShipmentLine")]
        public class ShipmentLine : ShipmentLineBase
        {
            public string? Carrier { get; set; }
        }
        """;

    const string HidingMemberSource = CompileTimeProbe.Header + """
        public class HidingLineBase
        {
            public string? Code { get; set; }
        }

        [Table("QuickSqlHidingLine")]
        public class HidingLine : HidingLineBase
        {
            public new long Code { get; set; }
        }
        """;

    const string InheritedAttributeSource = CompileTimeProbe.Header + """
        [Description("审计过的订单")]
        [Index("CreatedAt")]
        public class AuditedBase
        {
            public int Id { get; set; }

            public System.DateTime CreatedAt { get; set; }
        }

        [Table("QuickSqlAuditedOrder")]
        public class AuditedOrder : AuditedBase
        {
            public string? Number { get; set; }
        }
        """;

    const string OverrideInheritsAttributeSource = CompileTimeProbe.Header + """
        public abstract class StrictLineBase
        {
            public int Id { get; set; }

            [Da.StringLength(16)]
            public abstract string? Code { get; set; }
        }

        [Table("QuickSqlStrictLine")]
        public class StrictLine : StrictLineBase
        {
            public override string? Code { get; set; } = "";
        }
        """;

    const string DerivedWithoutTableSource = CompileTimeProbe.Header + """
        [Table("QuickSqlTightLine")]
        public class TightLine
        {
            public int Id { get; set; }
        }

        [Table("QuickSqlTaggedLine")]
        public class TaggedLine : TightLine
        {
            public string? Tag { get; set; }
        }

        public abstract class DraftLine : TightLine
        {
            public string? Draft { get; set; }
        }

        public class LooseLine : TightLine
        {
            public string? Loose { get; set; }
        }
        """;

    const string SameNameAcrossNamespacesSource = CompileTimeProbe.Usings + """
        namespace QuickSql.Samples.First { [Table("QuickSqlDupFirst")] public class Dup { public int Id { get; set; } } }

        namespace QuickSql.Samples.Second { [Table("QuickSqlDupSecond")] public class Dup { public int Id { get; set; } } }

        namespace QuickSql.Samples.Third { [Table("QuickSqlBystander")] public class Bystander { public int Id { get; set; } } }
        """;

    const string RequiredMemberSource = CompileTimeProbe.Header + """
        [Table("QuickSqlRequiredLine")]
        public class RequiredLine
        {
            public int Id { get; set; }

            public required string Code { get; set; }
        }
        """;

    const string InheritedRequiredMemberSource = CompileTimeProbe.Header + """
        public class RequiredBase
        {
            public int Id { get; set; }

            public required string Code { get; set; } = "";
        }

        [Table("QuickSqlInheritedRequiredLine")]
        public class InheritedRequiredLine : RequiredBase
        {
            public string? Note { get; set; }
        }
        """;

    const string SetsRequiredMembersSource = CompileTimeProbe.Header + """
        [Table("QuickSqlWaivedLine")]
        public class WaivedLine
        {
            [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
            public WaivedLine() { }

            public int Id { get; set; }

            public required string Code { get; set; } = "";
        }
        """;

    const string FileLocalEntitySource = CompileTimeProbe.Header + """
        [Table("QuickSqlFileLocalLine")]
        file class FileLocalLine
        {
            public int Id { get; set; }
        }
        """;

    const string OverrideWithOwnAttributeSource = CompileTimeProbe.Header + """
        public abstract class RelinedLineBase
        {
            public int Id { get; set; }

            [Da.Required]
            public abstract string Code { get; set; }
        }

        [Table("QuickSqlRelinedLine")]
        public class RelinedLine : RelinedLineBase
        {
            [DaSchema.Column("renamed_code")]
            public override string Code { get; set; } = "";
        }
        """;

    const string AbstractEntitySource = CompileTimeProbe.Header + """
        [Table("QuickSqlAbstractEntity")]
        public abstract class AbstractEntity
        {
            public AbstractEntity() { }

            public int Id { get; set; }
        }
        """;

    const string CleanEntitySource = CompileTimeProbe.Header + """
        [Table("QuickSqlCleanOrder")]
        public class CleanOrder
        {
            public int Id { get; set; }

            [Da.Required]
            [Da.StringLength(64)]
            public string? Name { get; set; }
        }
        """;
}
