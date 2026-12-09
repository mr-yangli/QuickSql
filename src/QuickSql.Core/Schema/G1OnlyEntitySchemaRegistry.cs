using System.Data.Common;
using QuickSql.Metadata;
using QuickSql.Metadata.Fluent;
using QuickSql.Providers;

namespace QuickSql.Schema;

/// <summary>G1-only 注册表：只认源生成器在编译期产出的实体事实，没有 G2 反射兜底——
/// 未命中（实体没被生成、或被 Fluent 配置过）当场抛 NotSupportedException，而不是静默退回反射。
/// 这是「trim/AOT 下 0 动态代码」的静态保证口：整条链零反射、零表达式树、零 MakeGenericType，
/// 所以类上不带 RUC/RDC（对照 GeneratedEntitySchemaRegistry：兜底口在，标注就得在）。
/// 前提由 QuickSql003 诊断在编译期点名：没标注 [Table]、有基类、无公共无参构造、
/// 含 init/受限 set 属性的实体不走 G1，这一档对它们直接拒绝。
/// Fluent 覆写同样拒绝：生成器看不见运行期的 ModelConfiguration，让它接管会把高优先层的配置静默吃掉。
/// 校验只有 ContractOnly（生成的契约尺子）与 Off 两档；DataAnnotations/Custom 要读运行期注解实例，
/// 那是反射档的事，要用请换带兜底的注册表。</summary>
public sealed class G1OnlyEntitySchemaRegistry : IEntitySchemaRegistry, IEntitySchemaConfiguration
{
    readonly GeneratedEntityLookup _lookup;
    readonly ITypeMap _types;
    readonly ModelConfiguration? _model;
    readonly bool _integralPrimaryKeyAutoIncrement;
    readonly int? _defaultStringLength;
    readonly TypeTable<EntityContract> _contracts = new();
    readonly TypeTable<object> _schemas = new();
    readonly TypeTable<object> _validators = new();
    readonly TypeTable<Func<DbDataReader, ReadPlan, object>> _readers = new();

    /// <summary>与 GeneratedEntitySchemaRegistry 的 _g1Types 同一颗账：SchemaSyncer 靠
    /// RegisteredTypes 枚举要同步的表，只透传"解析过哪些"会让启动期 Sync 静默交回 Empty。</summary>
    readonly TypeTable<byte> _registered = new();

    /// <summary>生成器交来的编译期实体清单（QuickSqlGeneratedMetadata.AllTypes）。这一档没有兜底，
    /// 所以清单里解析不了的（被 Fluent 配置过）不能进册——SyncStructure 与 ContractByTableName
    /// 都会对在册的每一只调 Contract，那一只会当场抛。其余照单全收，不必运行期先触一遍。</summary>
    readonly IReadOnlyList<Type>? _generatedTypes;

    /// <summary>跨程序集聚合目录（吃目录而非吃清单时才有）。存目录本身、每次读它的清单：模块库的自登记
    /// 由首次触碰那座程序集触发，可能晚于本构造器；存快照就把晚到的那座锁在册外，只能靠调用方
    /// 在同步前把它的实体逐颗触一遍——那正是反射档才该有的形状。</summary>
    readonly GeneratedEntityCatalog? _catalog;

    public G1OnlyEntitySchemaRegistry(
        IDbProvider provider,
        GeneratedEntityLookup lookup,
        EntitySchemaOptions? options = null,
        ModelConfiguration? model = null,
        bool integralPrimaryKeyAutoIncrement = true,
        int? defaultStringLength = null)
        : this(provider, lookup, generatedTypes: null, options, model, integralPrimaryKeyAutoIncrement, defaultStringLength)
    {
    }

    /// <summary>带编译期实体清单的构造（<c>QuickSqlGeneratedMetadata.AllTypes</c>）。第三颗参数没有缺省值：
    /// 实测两种写法各破一格——给它缺省值，任何"用具名参数调用而没点名 generatedTypes"的既有调用（如
    /// <c>model: model</c>）会在两个重载之间撞 CS0121；不给缺省值，按位置传 null 字面量的调用撞 CS0121。
    /// 具名那一格在本仓与 DI 里是常态，位置 null 那一格本仓一个都没有，所以取这一版。</summary>
    public G1OnlyEntitySchemaRegistry(
        IDbProvider provider,
        GeneratedEntityLookup lookup,
        IReadOnlyList<Type>? generatedTypes,
        EntitySchemaOptions? options = null,
        ModelConfiguration? model = null,
        bool integralPrimaryKeyAutoIncrement = true,
        int? defaultStringLength = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(lookup);

        _types = provider.Types;
        _lookup = lookup;
        _model = model;
        Options = options ?? new EntitySchemaOptions();
        _integralPrimaryKeyAutoIncrement = integralPrimaryKeyAutoIncrement;
        _defaultStringLength = defaultStringLength;
        _generatedTypes = generatedTypes;
    }

    /// <summary>吃跨程序集聚合目录的构造（<c>GeneratedEntityCatalog.Shared</c>）：取数口是目录那条链，
    /// 在册清单是目录那份合并清单，两颗都活读——晚于本构造器登记的模块库照样进得来（判据见 _catalog 注释）。
    /// 只加这一颗重载，既有签名一字不动：追加可选形参会换掉方法签名，已编译的消费方升级后是
    /// <c>MissingMethodException</c>。Fluent 那一格照旧被剔出册——目录管的是"谁报过哪颗类型"，
    /// 覆写优先层归本档自己判。</summary>
    public G1OnlyEntitySchemaRegistry(
        IDbProvider provider,
        GeneratedEntityCatalog catalog,
        EntitySchemaOptions? options = null,
        ModelConfiguration? model = null,
        bool integralPrimaryKeyAutoIncrement = true,
        int? defaultStringLength = null)
        : this(provider, CatalogOf(catalog), generatedTypes: null, options, model, integralPrimaryKeyAutoIncrement, defaultStringLength)
    {
        _catalog = catalog;
    }

    /// <summary>目录那条链。先判 null 再取：基构造器里的实参在派生构造器体之前求值，少了这一颗量具，
    /// null 目录红成 NullReferenceException 而不是指得出参数名的那一句。</summary>
    static GeneratedEntityLookup CatalogOf(GeneratedEntityCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return catalog.Lookup;
    }

    public EntitySchemaOptions Options { get; }

    public bool IntegralPrimaryKeyAutoIncrement => _integralPrimaryKeyAutoIncrement;
    public int? DefaultStringLength => _defaultStringLength;

    public IReadOnlyCollection<Type> RegisteredTypes
    {
        get
        {
            if ((_catalog?.Types ?? _generatedTypes) is not { Count: > 0 } generated)
                return _registered.Keys;

            var result = new List<Type>(generated.Count);
            var seen = new HashSet<Type>();

            foreach (var type in generated)
                if (CanResolve(type) && seen.Add(type))
                    result.Add(type);

            foreach (var type in _registered.Keys)
                if (seen.Add(type))
                    result.Add(type);

            return result;
        }
    }

    /// <summary>进册的判据与 <see cref="Facts"/> 的拒绝判据是同一对——两处各写一份就会漂成
    /// "同步看得见它、解析却拒它"那种半截绿。</summary>
    bool CanResolve(Type clrType) => !IsFluent(clrType) && Generated(clrType) is not null;

    bool IsFluent(Type clrType) => _model?.Find(clrType) is not null;

    GeneratedEntityMetadata? Generated(Type clrType) => _lookup(clrType, out var metadata) ? metadata : null;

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
                $"G1-only 注册表不提供 ValidationMode.{Options.Mode}：那一档要读运行期注解实例（ValidationAttribute.IsValid），是反射档。" +
                "请用 ContractOnly（契约尺子，校验器由生成器产出）或 Off，或换 GeneratedEntitySchemaRegistry / EntitySchemaRegistry。");

        return (IEntityValidator<T>)_validators.GetOrAdd(typeof(T), static (type, self) => self.BuildValidator(type), this);
    }

    public Func<DbDataReader, ReadPlan, object> ReadDelegate(Type clrType)
        => _readers.GetOrAdd(clrType, static (type, self) => ((IBoxedEntityTypeSchema)self.BuildSchema(type)).BoxedReader, this);

    public IBoxedEntityAccessor Accessors(Type clrType)
        => (IBoxedEntityAccessor)_schemas.GetOrAdd(clrType, static (type, self) => self.BuildSchema(type), this);

    /// <summary>取事实册，未命中即抛。Fluent 先判：配置过的实体即使被生成过也拒——
    /// 与 GeneratedEntitySchemaRegistry.Find 同一条判据，只是那一颗退回 G2，这一颗拒绝。</summary>
    GeneratedEntityMetadata Facts(Type clrType)
    {
        if (IsFluent(clrType))
            throw new NotSupportedException(
                $"实体 {clrType.Name} 有 Fluent 配置（ModelConfiguration），G1-only 注册表拒绝接管：生成器看不见运行期覆写，" +
                "接管就会把高优先层的配置静默吃掉。请去掉该实体的 Fluent 配置，或换 GeneratedEntitySchemaRegistry（G1 优先、G2 兜底）。");

        return Generated(clrType)
               ?? throw new NotSupportedException(
                   $"实体 {clrType.Name} 不在 G1 生成事实册里（QuickSql003）：可能没标注 [Table]、有基类、无公共无参构造器、" +
                   "含 init/受限 set 属性或是泛型实体。G1-only 注册表没有反射兜底：请让实体满足 G1 条件（编译期 QuickSql003 诊断会点名原因），" +
                   "或换 GeneratedEntitySchemaRegistry / EntitySchemaRegistry（反射档，trim/AOT 下带 RUC/RDC 税）。");
    }

    /// <summary>编译期事实 + provider 那一半 = 最终契约。与 G2/G1 混合档共用同一个收尾器，
    /// 「生成路径与反射路径逐字段相等」在这里同样是同一段代码的两个输入。</summary>
    EntityContract BuildContract(Type clrType)
    {
        var metadata = Facts(clrType);

        var contract = EntityContractFactory.Build(metadata.ClrType, metadata.Table, metadata.Columns, metadata.Indexes,
            metadata.Relationships, _types, _integralPrimaryKeyAutoIncrement, metadata.SkipIndexes, _defaultStringLength, metadata.Stable);

        _registered.Add(clrType, 0);
        return contract;
    }

    object BuildSchema(Type clrType)
    {
        return Facts(clrType).CreateSchema(Contract(clrType));
    }

    object BuildValidator(Type clrType)
    {
        var metadata = Facts(clrType);

        return metadata.CreateValidator?.Invoke(Contract(clrType))
               ?? throw new NotSupportedException(
                   $"实体 {clrType.Name} 的生成事实里没有校验器工厂：G1-only 注册表的 ContractOnly 档要求生成器产出校验器。" +
                   "请确认 QuickSql.Generators 已作为 Analyzer 挂进编译且该实体走了 G1。");
    }

    sealed class NullValidator<T> : IEntityValidator<T> where T : class
    {
        public static readonly NullValidator<T> Instance = new();

        public ValidationMode Mode => ValidationMode.Off;

        public bool TryValidate(T entity, List<ValidationFailure> failures) => true;
    }
}