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
        var red = Assert.Single(CompileTimeProbe.Probe(ConflictingLengthsSource).Errors);

        Assert.Equal("QuickSql001", red.Id);
        Assert.Equal(DiagnosticSeverity.Error, red.Severity);

        // 话术逐字钉住：它点名了两颗注解各自的宽度，"取更严的那条"那种静默收口不许回来。
        Assert.Equal("属性 'Code' 的同一层元数据来源互斥：[StringLength(10)] vs [MaxLength(20)]。QuickSql 不自动取更严的那条。", red.GetMessage());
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
    public void A_non_public_parameterless_constructor_reds_with_the_reason_and_the_way_out()
    {
        var red = Assert.Single(CompileTimeProbe.Probe(PrivateCtorEntitySource).Errors);

        Assert.Equal("QuickSql003", red.Id);
        Assert.Equal(DiagnosticSeverity.Error, red.Severity);
        Assert.Contains("没有公共无参构造器", red.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("public 的无参构造器", red.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("没有反射兜底", red.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("class PrivateCtorEntity", CompileTimeProbe.TextAt(red), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("public string? Code { get; protected set; } = \"\";")]
    [InlineData("public string? Code { get; private set; } = \"\";")]
    [InlineData("public string? Code { get; init; } = \"\";")]
    public void A_write_path_that_is_not_publicly_writable_reds_the_whole_entity(string codeMember)
    {
        var run = CompileTimeProbe.Probe(RestrictedWriteEntitySource(codeMember));

        var red = Assert.Single(run.Errors);

        Assert.Equal("QuickSql003", red.Id);
        Assert.Contains("Code 不是公共可读写的", red.GetMessage(), StringComparison.Ordinal);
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
    [InlineData(PrivateCtorEntitySource)]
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
