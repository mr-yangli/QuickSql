# 02 · 实体定义

> 本篇解决：一张表怎么映射成一个类——特性标注、默认约定、主键与自增策略、并发令牌、导航关系，以及"不用连库就能查看映射结果"的契约读取。

实体映射只有一条路：**特性标注**（`[Table]` / `[Column]` / `[QuickColumn]` 等）。Fluent 配置 API 已整条线移除；其他篇若仍提到 Fluent 优先级、层序 `Fluent(4)` 等，均为历史记录，不再描述当前行为。

## 1. 特性标注

### 1.1 直接用系统注解

能表达 "名字、类型名、排除、主键、必填、长度、备注" 这些语义的一律复用系统注解，不自造：

```csharp
using System.ComponentModel;                 // Description
using System.ComponentModel.DataAnnotations; // Table/Column/Key/Required/...
using System.ComponentModel.DataAnnotations.Schema;

[Table("Orders", Schema = "app")]            // 表名与模式；[Description("订单主表")] 给表加备注
public class Order
{
    [Key] public int Id { get; set; }                 // 主键；整型 Id 约定自增（见 §3）
    [Required] public string CustomerName { get; set; } = "";
    [StringLength(64)] public string Code { get; set; } = "";
    [Column("Amt", TypeName = "decimal(18,4)")]       // 列名与 provider 原生类型名
    public decimal Amount { get; set; }
    [NotMapped] public bool NeedsGrading => State == OrderState.New;   // 排除（只读计算属性本来也不会成列）
    [Description("下单时间")] public DateTime CreatedAt { get; set; }  // 列备注
}
```

| 系统注解 | 语义 |
| --- | --- |
| `[Table("名", Schema = "模式")]` | 表名 / 模式名 |
| `[Column("列名")]` / `[Column(TypeName = "nvarchar(max)")]` | 列名 / 原生存储类型名（直通 DDL 与参数绑定） |
| `[NotMapped]` | 不映射 |
| `[Key]` | 主键 |
| `[Required]` | 非空列（NOT NULL） |
| `[StringLength(n)]` / `[MaxLength(n)]` | 字符串长度 |
| `[Description("备注")]`（`System.ComponentModel`） | 表/列备注（DDL 里写得出的家会发出去） |

> 命名空间提醒：自研特性在 `QuickSql.Metadata`，系统注解在 `System.ComponentModel.DataAnnotations(.Schema)`。只 `using QuickSql;` 拿不到它们。

### 1.2 自研特性（系统注解表达不了的语义）

| 特性 | 挂在哪 | 语义 |
| --- | --- | --- |
| `[QuickColumn(Length=64, Precision=18, Scale=4)]` | 属性/字段 | 尺寸与三态：`IsNullable` / `IsPrimary` / `IsIdentity`（`TriState.Unset/Yes/No`）。`[Required]` 只有"非空"一个方向、`[Key]` 管不到"值谁给"，这三态补的就是那个缺口 |
| `[Index(nameof(CreatedAt))]` | 类 | 索引：`IsUnique`、`Clustered`、`Descending`。不给索引名，名字按 `IX_{表}_{列}` 生成（与 EF Core `[Index]` 同一版形状） |
| `[SplitTable(SplitKind.Month, nameof(OccurredAt))]` | 类 | 分表声明（见 [12 篇](12-split-tables-and-sharding.md)），只有注解一条路 |
| `[DataSource("report")]` | 类 | 实体住哪座具名集群（分库见 [12 篇](12-split-tables-and-sharding.md)），注解里只有集群名没有连接串 |
| `[ConcurrencyToken]` / `[ConcurrencyToken(true)]` | 属性 | 乐观锁列：不进 `INSERT`/`SET`，进 `WHERE` 与回读。带 `true` 时新值由**应用**负责给（如 ABP `ConcurrencyStamp` 风格，见 §3.3） |
| `[NoCascade]` | 类或集合导航属性 | 关闭级联（会话摘行不再连带删子行） |
| `[ForeignKey("列名")]`（集合导航上） | 属性 | 集合边的外键成员（见 §5） |

ClickHouse 专属：`[ClickHouseSkipIndex(SkipIndexKind.MinMax, ...)]`，属性或类上可叠。

## 2. 默认约定

不写任何特性时：

| 规则 | 说明 |
| --- | --- |
| 整型主键 `Id` | 主键 + 自增（`[Key]` 在不在都认；客户端生成主键见 §3.4） |
| C# 可空性 | `string?` ⇒ 可空列；非空 ⇒ `NOT NULL`。可空上下文之外（`#nullable disable`、无元数据的外部程序集）按"未表态"处理，**不**强行当非空 |
| 无长度字符串 | 用 provider 默认（SQL Server 落 `NVARCHAR(MAX)`）；配了 `DefaultStringLength` 时按它落宽度 |
| 导航属性 | 不成列（引用类型 + 集合属性被识别为关系，见 §5） |
| 只有 getter 的成员 | 不是列（判据是"有没有写口"）。**写口是谁的也算**：列要的是 public get + 可赋值 set；`set` 可以是 public、`internal`、`protected internal`、`protected`、`private protected` 或 `private`（ABP 一类实体写 `{ get; protected set; }` / `{ get; protected internal set; }` 照常映射；生成器对够不着的 setter 生成 `[UnsafeAccessor]`，声明在泛型基类上的走缓存表达式委托）。`{ get; init; }` 仍由 QuickSql003 编译期拒绝（物化器按列序构造后再赋值），出路是改成普通 set 或用 `[NotMapped]` 排除出列 |
| 无参构造器 | **任意可见性的无参构造器都可以**（public / protected / internal / private protected / private，ABP 的 `protected X()` 照常映射）：够得着的直接 `new T()`，够不着的由生成器用 `[UnsafeAccessor(Constructor)]` 造实例，运行时类型就是实体本身。只有带参构造器、没有无参构造器时才报 QuickSql003（带参构造与工厂方法可以照留） |
| C# `required` 成员 | 同样编译期拒绝（`new T()` 满足不了"构造时必须赋值"）。必填请用 DataAnnotations 的 `[Required]` 表达——它进校验尺子而不改构造形状；确实要锁构造的实体，可以给那颗无参构造器挂 `[SetsRequiredMembers]`，那是生成器认的点名豁免 |

### 2.1 字符串宽度的四态

宽度只有"声明得出来"和"没声明"两档时，一张没写注解的实体在 SQL Server 上全是 `NVARCHAR(MAX)`。
想让"没写长度的列"统一落一个宽度、又不想逐列打注解时，配 orm 级的缺省宽度：

```csharp
var orm = new QuickSqlOrm(new QuickSqlOrmOptions
{
    Provider = provider,
    ConnectionString = connectionString,
    DefaultStringLength = 255,     // null（缺省）= 维持旧行为
});

// DI 同一颗（注册表是 Singleton，注册时定好）
services.AddQuickSqlOrm(DbKind.SqlServer, connectionString, o => o.DefaultStringLength = 255);
```

四态的分界（与 `[StringLength]` / `[MaxLength]` / `[QuickColumn(Length)]` 都按这条走）：

| 声明 | 落什么 | 吃 `DefaultStringLength` 吗 |
| --- | --- | --- |
| 什么都不写 | provider 大文本型（SQL Server `NVARCHAR(MAX)`、PG `text`、**虚谷 `CLOB`**）/ 或配置的宽度 | 吃 |
| `[StringLength(50)]`、`[QuickColumn(Length = 50)]` | `NVARCHAR(50)` | 不吃（显式赢） |
| `[QuickColumn(Length = -1)]`、`[StringLength(-1)]` | 大文本型 | 不吃（显式无宽度） |
| `[Column(TypeName = "nvarchar(max)")]` | 原样点名的那一型 | 不吃（形状已由声明者钉死） |

两点要说清：① 非正数这一态是"这一列明确不要上限"，公告内容、合同正文这类列在配了全局宽度后必须显式标它
（写这一格请用 `[QuickColumn(Length = -1)]`：DA 那颗 `[StringLength(-1)]` 虽然构造得出来，但它自己的
`IsValid` 会抛，而 `ValidationMode.DataAnnotations` 这一档已经随反射侧一起移除，没有"运行期读注解实例"的校验管线了）；
② `0` 与负数是**配置侧**的错误，构造 orm 时抛 `ArgumentOutOfRangeException`
（关掉默认就是不设这一格，而不是设 0）。

## 3. 主键与自增

### 3.1 三种主键来源

1. **库给值（自增）**：`int`/`long` 主键约定自增；插入后按各家能力回填（见 [03 篇键回填表](03-insert.md#4-自增键回填)）。
2. **应用给值**：`Guid` 主键、雪花 `long` 等——写进实体直接插入即可。约定档用 `GeneratedEntitySchemaRegistry` 的 `integralPrimaryKeyAutoIncrement: false` 关掉"整型主键 ⇒ 自增"，关掉后 `ExplainKeys()` 会当场点名"没有自增列"而不是静默回空。
3. **显式声明**：`[QuickColumn(IsIdentity = TriState.Yes/No)]` 永远赢过约定，真自增表不需要为开关改声明。

### 3.2 并发令牌（乐观锁）

列标 `[ConcurrencyToken]` 后：`UPDATE`/`DELETE` 的 `WHERE` 带上它的旧值；冲突时（命中 0 行）`SaveChanges` 抛 `DbUpdateConcurrencyException`，链式更新返回受影响行数 0。

两族写法：

```csharp
[ConcurrencyToken] public int Version { get; set; }   // 整型：ORM 在 UPDATE 里发 Version = Version + 1
[ConcurrencyToken(true)] public string ConcurrencyStamp { get; set; } = "";  // 应用给值：新值在实体上，随行写进 SET
public string ConcurrencyStamp { get; set; } = "";    // 名字约定：成员名恰为 ConcurrencyStamp 时自动升档（ABP IHasConcurrencyStamp 零注解接入）
```

- **整型族**：不进 `INSERT` 列清单、也不接受调用方手写 `SET`；ORM 每次更新自动发 `Version = Version + 1`，并把实体上的值同步 +1。列请配默认值 0（`[DefaultValue(0)]`）。
- **应用给值族**：新值在实体上，进 `SET` 与 `INSERT`；`WHERE` 仍比快照旧值，`SaveChanges` 不会替你生成新值。
- 非整型又没标 `AppSetsValue` 的令牌没有可用的维护方式，`ChangeTracker` 构造时直接抛 `QuickSqlException`。
- **`rowversion` / “值归库给”的并发令牌支持已移除**：SQL Server 也不再接受 `[Column(TypeName = "rowversion")]`，请改用上面的整型或应用给值族。

## 4. Fluent API（已移除）

`QuickSql.Metadata.Fluent` 整条线（`ModelConfiguration`、`PropertyBuilder`）、`QuickSqlOrmOptions.Model` 与 `OnModelCreating` / `ModelBuilder` 均已移除。映射请只用 `[Table]` / `[Column]` / `[QuickColumn]` 等注解（见 §1）；同一层重复声明同一事实仍抛 `MetadataConflictException`（编译期诊断 `QuickSql001`）。其他篇若仍提到 Fluent 优先级或层序中的 `Fluent(4)`，均为历史记录。

## 5. 导航与外键

```csharp
[Table("Customers")]
public class Customer
{
    [Key] public int Id { get; set; }
    public string Name { get; set; } = "";
    public List<Order> Orders { get; set; } = new();      // 集合导航
}

[Table("Orders")]
public class Order
{
    [Key] public int Id { get; set; }
    public int CustomerId { get; set; }                    // 外键列
    public Customer? Customer { get; set; }                // 引用导航
    [ForeignKey("Sku")] public List<OrderItem> Items { get; set; } = new();  // 集合边显式指外键
}
```

- **外键解析三档**（每层各判一次）：子实体上指向父类型的回指引用导航 → 集合成员上的 `[ForeignKey("列名")]` → 约定 `{父类型名}Id`。三档都命不中当场抛（编译期诊断 `QuickSql004`），不猜。
- 导航属性不成列；链式查询里读引用导航的成员会自动补 `LEFT JOIN`（见 [07 篇](07-joins-and-navigation.md)）。
- 集合导航默认级联（会话摘行连带删子行），`[NoCascade]` 退出（见 [09 篇](09-dbcontext-and-tracking.md)）。

## 6. 源生成器（唯一元数据来源）

装了 `QuickSql.Generators` 后，带 `[Table]` 的实体在**编译期**生成契约（物化零反射）。NuGet 装法即挂进编译（包内自带 `analyzers/dotnet/cs`）；仓库内源码引用要按分析器挂载：

```xml
<ProjectReference Include="..\src\QuickSql.Generators\QuickSql.Generators.csproj"
                  OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
```

- 元数据只来自源生成器，没有反射兜底：未标 `[Table]` 的实体在被当实体用时抛 `NotSupportedException`；带 `[Table]` 却不满足生成条件（没有无参构造器、属性是 `init`-only 或没有公共 get、泛型、静态类等）的实体由诊断 `QuickSql003`（Error）在编译期拒绝。无参构造器与非公共 setter（protected / internal / protected internal / private 等）已支持：非 public 构造器够不着的由生成代码发 `[UnsafeAccessor]`（同程序集的 internal / protected internal 直接 `new`），非泛型声明类型上的非公共 setter 由生成代码发 `[UnsafeAccessor]`（零反射），声明在泛型基类上的非公共 setter（如 `Entity<TKey>.Id { get; protected set; }`）走 `GeneratedSetterAccess` 的缓存表达式委托（JIT 编译为委托，Native AOT 下解释执行）。进程级 `GeneratedEntityRegistry` 由各产出程序集的模块初始化器自登记，默认入口不必手递 lookup；**有基类实体已支持**。
- 编译期诊断：`QuickSql001` 同层元数据互斥；`QuickSql002` 索引引用了未映射属性；`QuickSql004` 导航外键指向未映射属性；`QuickSql005` ClickHouse 跳过索引声明不完整；`QuickSql006` 映射实体不能是抽象类；`QuickSql007` 默认值不是常量字面量档；`QuickSql003` 见上一条（Error）。`QuickSql008` 是唯一一颗 **Warning**：派生类继承了带 `[Table]` 的基类而自己没有——它不触发生成器，运行期第一次解析就被注册表拒，所以在这里点名；确定那颗派生不是实体就 `#pragma warning disable QuickSql008`。
- 生成器可选构建属性 `QuickSqlXmlDocComments=true`：把 `/// <summary>` 变成列/表备注。

## 7. 契约读取：不用连库就能看映射结果

```csharp
var contract = orm.Schemas.Contract<Order>();

Console.WriteLine($"{contract.Table.Schema}.{contract.Table.Name}");
foreach (var c in contract.Columns)
    Console.WriteLine($"{c.MemberName} → {c.ColumnName} {c.ClrType.Name} len={c.MaxChars} null={c.IsNullable} id={c.IsIdentity} :: {c.Origin.Note}");
Console.WriteLine(contract.PrimaryKey.Length);
// 关系：contract.Relationships / contract.Collections / contract.Indexes
```

`ColumnContract` 上可读：`MemberName`、`ColumnName`、`ClrType`、`IsNullable`、`IsPrimary`、`IsIdentity`、`MaxChars`/`MaxBytes`、`Precision`、`Scale`、`IsConcurrencyToken`、`AppSetsValue`、`StoreTypeName`、`Comment`、`Origin` 等。`IEntitySchemaRegistry` 另有 `Schema<T>()`、`Validator<T>()`、`Contract(Type)`、`RegisteredTypes`。校验只有 `ValidationMode { Off, ContractOnly }` 两档可用（默认 `ContractOnly`）；`DataAnnotations` / `Custom` 两档没有实现，开到它们会抛 `NotSupportedException`。

---

[← 上一篇：01 安装与连接](01-installation-and-connection.md) · [下一篇：03 插入数据 →](03-insert.md)
