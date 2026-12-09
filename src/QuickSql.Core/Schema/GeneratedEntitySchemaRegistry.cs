using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using QuickSql.Metadata;
using QuickSql.Metadata.Fluent;
using QuickSql.Providers;

namespace QuickSql.Schema;

/// <summary>G1 注册表：实体事实由源生成器在编译期算好，这里只做两件事——让 EntityContractFactory 补上
/// provider 那一半，以及把生成的 schema/validator 缓存住（TypeTable：命中路径一次易失读加一次冻结表查找，
/// 没有锁）。命中时全程零反射、零表达式树、零 MakeGenericType。未命中的实体（没标注 [Table]、有基类、
/// 或被 Fluent 配置过）逐条退回 EntitySchemaRegistry，所以这是「按实体混合」而不是「整库二选一」；
/// Fluent 那条退回是硬要求：Fluent 压在注解之上，而生成器看不到运行期的 ModelConfiguration，
/// 让它接管就会把高优先层的配置静默吃掉。也正因为这个兜底口在，标注才打在类上——
/// 想在 trim/AOT 下拿到「0 动态代码」，条件不是换注册表而是每个实体都被生成过，
/// 那件事由 QuickSql003 诊断保证，不是由这里默默假设。</summary>
[RequiresUnreferencedCode("G1 未命中的实体退回反射解析：按运行期 Type 走属性与注解（§12.7 A 的 G2 级）。")]
[RequiresDynamicCode("G1 未命中的实体退回 G2，而 G2 的读取器是表达式树编译出来的。")]
public sealed class GeneratedEntitySchemaRegistry : IEntitySchemaRegistry, IEntitySchemaConfiguration
{
    readonly GeneratedEntityLookup _lookup;
    readonly EntitySchemaRegistry _fallback;
    readonly ITypeMap _types;
    readonly TypeTable<EntityContract> _contracts = new();
    readonly TypeTable<object> _schemas = new();
    readonly TypeTable<object> _validators = new();
    readonly TypeTable<Func<DbDataReader, ReadPlan, object>> _readers = new();

    /// <summary>G1 侧"解析过哪些实体"的账。RegisteredTypes 若只透传兜底那一份，纯 G1 库上
    /// SchemaSyncer 就枚举不到任何一张生成表，SyncStructureAsync 静默交回 Empty
    /// （启动期"先 Sync 后写"的顺序下症状是运行期"表不存在"）。登记放在只跑一次的工厂里，命中路径零额外成本。</summary>
    readonly TypeTable<byte> _g1Types = new();

    /// <summary>生成器交来的编译期实体清单（QuickSqlGeneratedMetadata.AllTypes）。给了它，同步就覆盖
    /// 每一张生成表而不用运行期先触一遍；不给就退回"解析过谁算谁"的惰性账。被 Fluent 配置过的实体
    /// 照旧进册——这一档它们走兜底解析，兜底认得 Fluent。</summary>
    readonly IReadOnlyList<Type>? _generatedTypes;

    /// <summary>跨程序集聚合目录（吃目录而不是吃一份清单时才有）。存的是目录本身而不是它的清单快照：
    /// 模块库可以在本注册表构造之后才登场（生成物的自登记由首次触碰那座程序集触发），存快照就会把
    /// 晚到的那座永久锁在册外——它该进的那张表就进不了下一次同步（症状见上面 _g1Types 那颗账）。</summary>
    readonly GeneratedEntityCatalog? _catalog;

    public IReadOnlyCollection<Type> RegisteredTypes
    {
        get
        {
            if ((_catalog?.Types ?? _generatedTypes) is not { Count: > 0 } generated)
                return _g1Types.Count == 0
                    ? _fallback.RegisteredTypes
                    : [.. _g1Types.Keys, .. _fallback.RegisteredTypes];

            var result = new List<Type>(generated.Count);

            // 查重走集合而不是 List.Contains：跨程序集目录把在册量从"一座程序集"放大到"全宿主"，
            // 而这一颗每次 ContractByTableName 与每趟同步都要读。清单自身的重复语义不动（照原样进 result）。
            var seen = new HashSet<Type>(generated);

            foreach (var type in generated)
                result.Add(type);

            foreach (var type in _g1Types.Keys)
                if (seen.Add(type))
                    result.Add(type);

            foreach (var type in _fallback.RegisteredTypes)
                if (seen.Add(type))
                    result.Add(type);

            return result;
        }
    }
    readonly bool _integralPrimaryKeyAutoIncrement;
    readonly int? _defaultStringLength;

    public GeneratedEntitySchemaRegistry(IDbProvider provider, GeneratedEntityLookup lookup, EntitySchemaOptions? options = null, ModelConfiguration? model = null,
        bool integralPrimaryKeyAutoIncrement = true, int? defaultStringLength = null)
        : this(provider, lookup, generatedTypes: null, options, model, integralPrimaryKeyAutoIncrement, defaultStringLength)
    {
    }

    /// <summary>带编译期实体清单的构造（<c>QuickSqlGeneratedMetadata.AllTypes</c>）。第三颗参数没有缺省值：
    /// 实测两种写法各破一格——给它缺省值，任何"用具名参数调用而没点名 generatedTypes"的既有调用（如
    /// <c>model: model</c>）会在两个重载之间撞 CS0121；不给缺省值，按位置传 null 字面量的调用撞 CS0121。
    /// 具名那一格在本仓与 DI 里是常态，位置 null 那一格本仓一个都没有，所以取这一版。</summary>
    public GeneratedEntitySchemaRegistry(IDbProvider provider, GeneratedEntityLookup lookup, IReadOnlyList<Type>? generatedTypes,
        EntitySchemaOptions? options = null, ModelConfiguration? model = null,
        bool integralPrimaryKeyAutoIncrement = true, int? defaultStringLength = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(lookup);

        _types = provider.Types;
        _lookup = lookup;
        Options = options ?? new EntitySchemaOptions();
        _integralPrimaryKeyAutoIncrement = integralPrimaryKeyAutoIncrement;
        _defaultStringLength = defaultStringLength;
        _generatedTypes = generatedTypes;
        Resolver = new ContractResolver(provider, model, integralPrimaryKeyAutoIncrement, defaultStringLength);
        _fallback = new EntitySchemaRegistry(Resolver, Options);
    }

    /// <summary>吃跨程序集聚合目录的构造（<c>GeneratedEntityCatalog.Shared</c>）：取数口是目录那条链、清单是
    /// 目录那份合并清单，两颗都活读，所以晚于本构造器登场的模块库也进得来。只加这一颗重载，
    /// 既有签名一字不动——给既有构造器追加可选形参会换掉方法签名，已编译的消费方升级后是
    /// <c>MissingMethodException</c>。null 目录在 <see cref="CatalogOf"/> 里抛 ArgumentNullException。</summary>
    public GeneratedEntitySchemaRegistry(IDbProvider provider, GeneratedEntityCatalog catalog, EntitySchemaOptions? options = null,
        ModelConfiguration? model = null, bool integralPrimaryKeyAutoIncrement = true, int? defaultStringLength = null)
        : this(provider, CatalogOf(catalog), generatedTypes: null, options, model, integralPrimaryKeyAutoIncrement, defaultStringLength)
    {
        _catalog = catalog;
    }

    /// <summary>目录那一条链。先判 null 再取：基构造器里的实参会在派生构造器体之前求值，
    /// 少了这一颗量具，null 目录红成 NullReferenceException 而不是指得出参数名的那一句。</summary>
    static GeneratedEntityLookup CatalogOf(GeneratedEntityCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return catalog.Lookup;
    }

    /// <summary>退回口用的解析器。G1 命中的实体不会经过它。</summary>
    public ContractResolver Resolver { get; }

    public EntitySchemaOptions Options { get; }

    public bool IntegralPrimaryKeyAutoIncrement => _integralPrimaryKeyAutoIncrement;
    public int? DefaultStringLength => _defaultStringLength;

    public EntityContract Contract(Type clrType)
        => Find(clrType) is null
            ? _fallback.Contract(clrType)
            : _contracts.GetOrAdd(clrType, static (type, self) => self.BuildContract(type), this);

    public EntityContract Contract<T>() where T : class => Contract(typeof(T));

    public IEntityTypeSchema<T> Schema<T>() where T : class
        => Find(typeof(T)) is null
            ? _fallback.Schema<T>()
            : (IEntityTypeSchema<T>)_schemas.GetOrAdd(typeof(T), static (type, self) => self.BuildSchema(type), this);

    public IEntityValidator<T> Validator<T>() where T : class
        => GeneratedValidator(typeof(T)) is null
            ? _fallback.Validator<T>()
            : (IEntityValidator<T>)_validators.GetOrAdd(typeof(T), static (type, self) => self.BuildValidator(type), this);

    /// <summary>命中 G1 时读取器直接来自生成的 IBoxedEntityTypeSchema：
    /// 反射装箱那一步（EntitySchemaRegistry 里的 MakeGenericMethod）在这条路径上不存在。</summary>
    public Func<DbDataReader, ReadPlan, object> ReadDelegate(Type clrType)
        => Find(clrType) is null
            ? _fallback.ReadDelegate(clrType)
            : _readers.GetOrAdd(clrType, static (type, self) => ((IBoxedEntityTypeSchema)self.BuildSchema(type)).BoxedReader, this);

    /// <summary>按列序读值那一颗在两侧同形：G1 交回生成的 schema（它的 GetValue 是编译期写死的强转），
    /// G2 交回启动期编译好的委托表。树形闭包与急切加载的回填都走这一颗，热路径上不再有按名字反射读成员这一步。</summary>
    public IBoxedEntityAccessor Accessors(Type clrType)
        => Find(clrType) is null
            ? _fallback.Accessors(clrType)
            : (IBoxedEntityAccessor)_schemas.GetOrAdd(clrType, static (type, self) => self.BuildSchema(type), this);

    GeneratedEntityMetadata? Find(Type clrType)
        => _lookup(clrType, out var metadata) && Resolver.Configuration.Find(clrType) is null ? metadata : null;

    /// <summary>只有 ValidationMode.ContractOnly 档有生成的校验器：再往上一档要读注解实例
    /// （ValidationAttribute.IsValid），那是运行期的东西，交给反射兜底路径。</summary>
    Func<EntityContract, object>? GeneratedValidator(Type clrType)
        => Options.Mode == ValidationMode.ContractOnly && Find(clrType) is { CreateValidator: { } create } ? create : null;

    /// <summary>编译期事实 + provider 那一半 = 最终契约。与 G2 共用这一个收尾器，
    /// 所以「生成路径与反射路径逐字段相等」不是巧合，而是同一段代码的两个输入。</summary>
    EntityContract BuildContract(Type clrType)
    {
        var metadata = Find(clrType)!;

        var contract = EntityContractFactory.Build(metadata.ClrType, metadata.Table, metadata.Columns, metadata.Indexes,
            metadata.Relationships, _types, _integralPrimaryKeyAutoIncrement, metadata.SkipIndexes, _defaultStringLength, metadata.Stable);

        _g1Types.Add(clrType, 0);
        return contract;
    }

    object BuildSchema(Type clrType)
    {
        var metadata = Find(clrType)!;

        return metadata.CreateSchema(Contract(metadata.ClrType));
    }

    object BuildValidator(Type clrType)
    {
        var metadata = Find(clrType)!;

        return metadata.CreateValidator!(Contract(metadata.ClrType));
    }
}
