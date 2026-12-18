using System.Data.Common;
using System.Runtime.CompilerServices;
using QuickSql.Metadata;
using QuickSql.Providers;

namespace QuickSql.Schema;

/// <summary>注册表的构造选项。校验只有两档可开：ContractOnly（生成的校验器，尺子来自列契约）与 Off。
/// DataAnnotations 与 Custom 两档没有实现——它们要读运行期的注解实例，那是反射档的事。</summary>
public sealed record EntitySchemaOptions(ValidationMode Mode = ValidationMode.ContractOnly);

/// <summary>能交出「全部生成实体」清单的注册表。结构同步在一张表都还没摸过的那一场靠它枚举。</summary>
public interface IGeneratedEntityTypes
{
    IReadOnlyCollection<Type> GeneratedTypes { get; }
}

/// <summary>实体元数据注册表——QuickSql 唯一的那一颗。实体事实由源生成器在编译期算好，这里只做两件事：
/// 让 EntityContractFactory 补上 provider 那一半，以及把生成的 schema/validator 缓存住（TypeTable：命中路径一次易失读
/// 加一次冻结表查找，没有锁）。命中时全程零反射、零表达式树、零 MakeGenericType，所以类上不带 RUC/RDC。
/// <para><b>没有反射兜底</b>：未命中当场抛 NotSupportedException，而不是静默退回任何解析。未命中的原因只有两类——
/// 那个类型没有标 [Table]（生成器看不见它），或者编译它的那个项目没把 QuickSql.Generators 挂作 Analyzer。
/// 带 [Table] 却不满足生成条件的形状（init-only 或无公共 get、没有无参构造器、泛型、抽象类）由 QuickSql003
/// 在编译期报错，运行期等不到它们。</para>
/// <para>取数口有两个来源：构造时显式递进来的那一份先问（测试替身、手工接线），其次是进程级的
/// <see cref="GeneratedEntityRegistry"/>——各程序集的模块初始化器自登记，默认入口不必手递。</para></summary>
public sealed class GeneratedEntitySchemaRegistry : IEntitySchemaRegistry, IGeneratedEntityTypes
{
    readonly GeneratedEntityLookup? _lookup;
    readonly ITypeMap _types;
    readonly bool _integralPrimaryKeyAutoIncrement;
    readonly int? _defaultStringLength;
    readonly TypeTable<EntityContract> _contracts = new();
    readonly TypeTable<object> _schemas = new();
    readonly TypeTable<object> _validators = new();
    readonly TypeTable<Func<DbDataReader, ReadPlan, object>> _readers = new();

    /// <summary>解析过哪些实体的账。RegisteredTypes 只透传这一份：启动期就调 SyncStructure 而一张表都没摸过时，
    /// 它是空的——那一场由 SchemaSyncer 改问 <see cref="GeneratedTypes"/>。</summary>
    readonly TypeTable<byte> _resolved = new();

    public GeneratedEntitySchemaRegistry(
        IDbProvider provider,
        GeneratedEntityLookup? lookup = null,
        EntitySchemaOptions? options = null,
        bool integralPrimaryKeyAutoIncrement = true,
        int? defaultStringLength = null)
    {
        ArgumentNullException.ThrowIfNull(provider);

        _types = provider.Types;
        _lookup = lookup;
        Options = options ?? new EntitySchemaOptions();
        _integralPrimaryKeyAutoIncrement = integralPrimaryKeyAutoIncrement;

        // 0 与负数是配置错误而不是"关掉"——关掉就是不设这一格；要某一列不受默认约束，在那一列上显式给非正数。
        _defaultStringLength = defaultStringLength is null or > 0
            ? defaultStringLength
            : throw new ArgumentOutOfRangeException(nameof(defaultStringLength), defaultStringLength,
                "DefaultStringLength 只收正整数：null 表示不设默认（维持未声明 ⇒ provider 大文本），" +
                "要某一列不受默认约束请显式给非正数（[QuickColumn(Length = -1)] 或 [StringLength(-1)]）。");
    }

    public EntitySchemaOptions Options { get; }

    /// <summary>解析过的实体类型。结构同步在「已经摸过几张表」的那一场按它枚举。</summary>
    public IReadOnlyCollection<Type> RegisteredTypes => _resolved.Keys;

    /// <summary>进程级登记的全部生成实体，不要求它们被摸过。</summary>
    public IReadOnlyCollection<Type> GeneratedTypes => GeneratedEntityRegistry.Types;

    public EntityContract Contract(Type clrType)
        => _contracts.GetOrAdd(clrType, static (type, self) => self.BuildContract(type), this);

    public EntityContract Contract<T>() where T : class => Contract(typeof(T));

    public IEntityTypeSchema<T> Schema<T>() where T : class
        => (IEntityTypeSchema<T>)_schemas.GetOrAdd(typeof(T), static (type, self) => self.BuildSchema(type), this);

    public IEntityValidator<T> Validator<T>() where T : class
    {
        if (Options.Mode == ValidationMode.Off)
            return NullValidator<T>.Instance;

        if (Options.Mode != ValidationMode.ContractOnly)
            throw new NotSupportedException(
                $"ValidationMode.{Options.Mode} 没有实现：那一档要读运行期的注解实例（ValidationAttribute.IsValid），" +
                "QuickSql 的校验器由源生成器产出，只有 ContractOnly 与 Off 两档。");

        return (IEntityValidator<T>)_validators.GetOrAdd(typeof(T), static (type, self) => self.BuildValidator(type), this);
    }

    /// <summary>读取器直接来自生成的 IBoxedEntityTypeSchema：没有「按 Type 反射装箱」那一步。</summary>
    public Func<DbDataReader, ReadPlan, object> ReadDelegate(Type clrType)
        => _readers.GetOrAdd(clrType, static (type, self) => ((IBoxedEntityTypeSchema)self.BuildSchema(type)).BoxedReader, this);

    /// <summary>按列序读值的非泛型口：交回生成的 schema（它的 GetValue 是编译期写死的强转）。
    /// 树形闭包与急切加载的回填都走这一颗。</summary>
    public IBoxedEntityAccessor Accessors(Type clrType)
        => (IBoxedEntityAccessor)_schemas.GetOrAdd(clrType, static (type, self) => self.BuildSchema(type), this);

    GeneratedEntityMetadata Facts(Type clrType)
    {
        if (_lookup is not null && _lookup(clrType, out var explicitFacts) && explicitFacts is not null)
            return explicitFacts;

        if (GeneratedEntityRegistry.TryGet(clrType, out var registered) && registered is not null)
            return registered;

        // 落空不等于"没有事实"，也可能只是"那座程序集还没被执行到"。实测（.NET 11 CoreCLR 与
        // Native AOT win-x64 两侧）：宿主只做 typeof(T) 或把 T 当泛型实参、不调方法、不读静态字段、
        // 不实例化，就足以触发那座程序集的 [ModuleInitializer]，正常路径上面两级已经命中。
        // 这里对它的模块强制跑一次构造器再重试只是主动兜底，不依赖运行期触发规则的细节——模块
        // 构造器一生只跑一次，重试幂等，热路径（上面两级命中）一个字节都不多付。
        // 跑完仍落空，才是真没有事实，下面那句的成因③随之改口（见该句）。
        try
        {
            RuntimeHelpers.RunModuleConstructor(clrType.Module.ModuleHandle);
        }
        catch (MissingFieldException)
        {
            // 那座程序集根本没有 [ModuleInitializer]（旧版生成物，或实体所在程序集没挂生成器）：
            // 这不是自愈的责任，交回下面那句统一口径。
        }

        if (GeneratedEntityRegistry.TryGet(clrType, out var replayed) && replayed is not null)
            return replayed;

        throw new NotSupportedException(
            $"实体 {clrType.Name} 不在生成事实册里：QuickSql 的元数据只来自源生成器，没有反射兜底。" +
            "三种常见原因：① 它没有标 [Table]（System.ComponentModel.DataAnnotations.Schema.TableAttribute）；" +
            "② 编译它的那个项目没把 QuickSql.Generators 挂作 Analyzer（NuGet 装法即挂进编译；仓库内源码引用要写 OutputItemType=\"Analyzer\"）；" +
            "③ 它所在的程序集连模块初始化都没跑过一次——本口已就地补跑一次仍没有事实，那就不是时机问题，" +
            "按 ① 或 ② 查。");
    }

    /// <summary>编译期事实 + provider 那一半 = 最终契约。</summary>
    EntityContract BuildContract(Type clrType)
    {
        var metadata = Facts(clrType);

        var contract = EntityContractFactory.Build(metadata.ClrType, metadata.Table, metadata.Columns, metadata.Indexes,
            metadata.Relationships, _types, _integralPrimaryKeyAutoIncrement, metadata.SkipIndexes, _defaultStringLength, metadata.Stable);

        _resolved.Add(clrType, 0);
        return contract;
    }

    object BuildSchema(Type clrType)
    {
        var metadata = Facts(clrType);

        return metadata.CreateSchema(Contract(metadata.ClrType));
    }

    object BuildValidator(Type clrType)
    {
        var metadata = Facts(clrType);

        return metadata.CreateValidator(Contract(metadata.ClrType));
    }

    sealed class NullValidator<T> : IEntityValidator<T> where T : class
    {
        public static readonly NullValidator<T> Instance = new();

        public ValidationMode Mode => ValidationMode.Off;

        public bool TryValidate(T entity, List<ValidationFailure> failures) => true;
    }
}
