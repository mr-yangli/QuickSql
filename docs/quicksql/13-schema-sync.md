# 13 · 结构同步（CodeFirst）

> 本篇解决：把实体同步成表结构的三档策略、已有表逐列比形状、哪些动作永远不做、返回报告怎么读、分表建片与多集群。

## 1. 三档策略

```csharp
public enum SchemaSyncPolicy { Disabled, Execute, Script }
```

| 档 | 行为 | 连库 | 用在 |
| --- | --- | --- | --- |
| `Disabled`（默认） | 不同步；手动 `orm.SyncStructureAsync()` 时交回空结果 | — | DDL 由 DBA 管 |
| `Execute` | 缺表建表；已有表逐列比形状发补差 DDL | ✔ | **开发环境**自动建表 |
| `Script` | 只生成 DDL 脚本，不执行 | ✘ | **生产环境**：脚本交 DBA 审批后手动执行 |

**环境闸门**：`Execute` 档只在 Development 环境（`DOTNET_ENVIRONMENT`/`ASPNETCORE_ENVIRONMENT`）有效；非 Development 要求 `ForceSchemaSync = true`，否则启动期抛 `InvalidOperationException`（消息建议走 Script 档）。分表建片入口（`CreateSplitTables*`）过同一道闸。

```csharp
// 开发环境
services.AddQuickSqlOrm(DbKind.Sqlite, cs, b => b.SchemaSync = SchemaSyncPolicy.Execute);

// 生产环境出脚本
var orm = new QuickSqlOrm(new QuickSqlOrmOptions
{
    Provider = new SqlServerProvider(SqlClientFactory.Instance),
    ConnectionString = cs,
    SchemaSync = SchemaSyncPolicy.Script,
});
var result = orm.SyncStructure();
File.WriteAllText($"schema_{DateTime.Now:yyyyMMddHHmmss}.sql", result.Ddl);
```

## 2. 一张已有的表会改什么

`SchemaSyncColumns = true`（默认）时逐列比对契约与库里的现形状，**只发"没有的那一半"**：

| 会发 | 说明 |
| --- | --- |
| `ADD COLUMN` 补列 | 缺的列补上 |
| `ALTER COLUMN` 改列 | 长度、标度、可空性对不上的改回来 |
| 重发列/表备注 | 新增/被改/备注变了的列（`ALTER` 会抹掉备注，必须重发） |
| `CREATE INDEX` | 契约有、库里没有的索引（判据是列的序列，不是名字） |
| `DROP INDEX` | 库里多出的索引——**只在 `SchemaSyncDropIndexes = true` 才发**（删索引有拖慢查询风险，单独显式开） |

**收紧 `NOT NULL` 之前先问库一句**：把可空列收紧成 `NOT NULL` 的 `ALTER`，发之前逐列探"存量里有没有空值"——有空值整句不发（进 `SkippedNullabilityTightening` 并给出路：回填后下一趟自动收紧）；探针答不出照发并在 `NotJudged` 记一行。

**计划层就拒的（永远不做，进 `Refused`）**：

- 删列（删列带走数据）；
- 主键任何不一致（改主键要连外键索引重建，未建模）;
- 自增/值归库给的列缺在库里或形状不符；
- NOT NULL 新列而库里已有行没值可填（先按可空建、回填、再收紧）;
- 索引撞名、库里有契约外的唯一约束（`DROP INDEX` 删不动约束）。

**这一家读不回来的（进 `NotJudged`）**：列形状判不了的档、备注/主键/索引清单读不回等——逐档点名，**不冒充"判过了"**。没有改列能力位的家（今天只有 SQLite 有 `ALTER COLUMN`）改列整格不出、点名"要人工"。

**幂等**：判据是归一后的结构事实，不是类型文本逐字符比。同一趟连跑两次，第二次一个字节都不发——`result.IsEmpty == true` 是判据写对的唯一裁判。

## 3. 返回报告 `SchemaSyncResult`

```csharp
var result = await orm.SyncStructureAsync();

result.CreatedTables;                   // 建出来的表
result.Executed;                        // 真发出去过至少一句（连了库但没发= false）
result.IsEmpty;                         // 六份动作清单全空（判不了/要人工两份话单不算）
result.AddedColumns;                    // 表.列
result.AlteredColumns;                  // 表.列
result.AppliedComments;                 // 发过备注的列（表自身只写表名）
result.CreatedIndexes; / .DroppedIndexes;
result.DdlStatements;                   // 逐句 DDL 原文（Execute 档也看得到——DDL 不走 Aop 日志钩子）
result.Ddl;                             // Script 档的完整脚本；Execute 档为空串
result.NotJudged;                       // 这一家读不出所以判不了的档
result.Refused;                         // 读得出而故意不发的格（给出路）
result.SkippedSplitTemplates;           // 跳过的分表模板
result.SkippedNullabilityTightening;    // 被存量空值挡住的收紧 ALTER
```

同步失败抛 `SchemaSyncFailedException`：消息带失败那句、改的是哪格、**失败前已生效的句子清单**（DDL 不回滚，MySQL 一族本来也回滚不了 DDL）；驱动原话在 `InnerException`。

## 4. 类型注册

同步的是注册表里**在册**的实体类型。两档注册表进册的方式不同：

**G2（反射）注册表是惰性的**——第一次被 `Select`/`Set`/`Contract` 触及才进册，反射看不见没被碰过的类型，所以同步前要把全部实体触一遍：

```csharp
_ = orm.Schemas.Contract(typeof(Customer));
_ = orm.Schemas.Contract(typeof(Order));
_ = orm.Schemas.Contract(typeof(OrderItem));
await orm.SyncStructureAsync();
```

**G1（源生成器）那一档不必**：生成器在编译期就知道本程序集里全部走 G1 的实体，把这份清单一起交给注册表，同步就覆盖每一张生成表——新增实体不用回来改这一段：

```csharp
var schemas = new GeneratedEntitySchemaRegistry(provider,
    QuickSql.Generated.QuickSqlGeneratedMetadata.TryGet,
    generatedTypes: QuickSql.Generated.QuickSqlGeneratedMetadata.AllTypes);

// DI 的 AOT-safe 口同一格：
services.AddQuickSqlOrmAotSafe(DbKind.Sqlite, cs, SqliteFactory.Instance,
    QuickSqlGeneratedMetadata.TryGet, generatedTypes: QuickSqlGeneratedMetadata.AllTypes);
```

清单是**全量**的：给了它，同步就按本程序集里所有生成实体建表，包括你从没打算在这一座库上同步的那些（写了配置里没有的 `[DataSource]` 集群名的实体会让同步在开始时抛——这一格不是推演：把样例的注册口换成 `GeneratedEntityCatalog.Shared` 后，现场第一条就是 `集群 report 不在册（在册的是 main）`，因为那座库里有个实体住 report 集群）。要只同步一部分，就别给清单（退回惰性账），或者递自己筛过的一份 `IReadOnlyList<Type>`。多库各一座模块的宿主，正解是**每座库各建一颗 `GeneratedEntityCatalog`、只把属于它的模块登记进去**（见下面多程序集那一段），而不是把 `Shared` 交给每一座。G1-only 注册表会自动剔掉被 Fluent 配置过的实体——那一档没有兜底，它们解析时会当场抛。

**多程序集宿主（模块库各自带实体）**：不必逐座传 `TryGet` + `AllTypes`。生成器在每份产出里带一次自登记——`[ModuleInitializer]` 里一行静态调用，把本汇编的 `Facts` 落进进程级 `GeneratedEntityCatalog.Shared`，零反射、与 provider 侧那一行注册同一手法。注册口改吃这颗目录：

```csharp
var schemas = new GeneratedEntitySchemaRegistry(provider, GeneratedEntityCatalog.Shared);

// DI 的 AOT-safe 口同一格：
services.AddQuickSqlOrmAotSafe(DbKind.Sqlite, cs, SqliteFactory.Instance, GeneratedEntityCatalog.Shared);
```

"全量"的范围从本程序集变成**已登记的每一座程序集**，而注册表活读目录：晚于注册表登场的模块库，下一次同步照样看得见它的表（见证：`G1OnlyRegistryTests.The_g1_only_registry_reads_the_catalog_live_so_a_late_module_still_lands`、`SchemaSyncTests.Script_sync_through_a_catalog_covers_both_assemblies_in_one_order`）。一座库只想收编其中几座模块，就另 `new GeneratedEntityCatalog()` 一颗、把要的那几座登记进去，再把它交给注册口。清单的次序仍按类型全名，所以跨程序集合起来的建表脚本与程序集装载次序无关、逐字可复现（单座程序集时它与上面那份 `AllTypes` 逐字同序，见 `GeneratedEntityCatalogTests.A_single_source_merged_list_equals_the_emitted_all_types_list_verbatim`）。

四格边界要说清：

- **没登过场的程序集不在册上**。模块初始化由"首次触碰那座程序集的任一类型"触发，所以一座谁都没碰过的模块库不会自己报到。补法是模块的组装根调一次 `QuickSqlGeneratedMetadata.Register()`（幂等：同一来源重登记是替换，跑两次不撞），而不是扫程序集——一扫就把 G1 的静态保证丢了。
- **同一颗 CLR 类型被两座程序集分别报出，登记当场抛**，不"按序取胜"：两份事实的表名与列清单可以不同，而取胜次序取决于程序集名的字典序——建出来的表会跟着改名重构一起变，症状推迟到第一次写入。同一来源重登记相反，是幂等替换。
- **表名相同而类型不同不在这条判据里**（两座模块各有一张 `Order` 是这类）：目录只管类型，实测它把两句列清单互不相容的 `CREATE TABLE` 原样交给脚本（`SchemaSyncTests.The_catalog_does_not_arbitrate_two_types_on_one_table_name`），活库上第二句撞在"对象已存在"。这一格仍由命名规范守，目录不替你裁。
- **同一座模块程序集被装进两个 `AssemblyLoadContext` 时，后登的那一座会替换前一座**——生成物的来源键是程序集名，而两次装载报的是不同的 `Type` 颗。实测读数：两次装载后目录里仍只有一个来源，链只对后一座答得出（机制由 `GeneratedEntityCatalogTests.Re_registering_a_source_with_a_disjoint_batch_evicts_the_first_one` 钉住）。插件热装载或多副本宿主要让每座装载报自己的来源名（`catalog.Register($"{程序集}#{装载标记}", 事实)`）或各建一颗目录；旧副本已卸载之后的重登记则正是替换这一格的用途。

## 5. 多集群

- 实体用 `[DataSource("report")]` 点名住哪座库，同步**按集群分组**：一次调用 = 每座在册集群各一趟，每张表落它自己声明的那座。
- provider 声明 `CanCreateDatabase` 时每座先各自确认库存在（SQLite 开连接即建文件）。
- 实体写了配置里没有的集群名：**同步开始时就抛**（带表名与在册清单），不等到连库。
- Script 档多集群时每段加段头 `-- 集群 report：下面这几句要落在这座集群的主库上`（给 DBA 的正是"这段贴到哪座库"）。
- 没有列级 diff（不连库没读数），`NotJudged` 里写明——要列级脚本，给一个只读连接走 Execute。

## 6. 与 DDL 相关的边界

- 没有迁移层：没有 migrate diff/script 命令、没有 CLI、没有版本表；`CodeFirst` 是"对齐现库"而不是"版本化迁移"。
- 反向工程只有 SPI 形状（`ISchemaReader`），读不回主键/注释/自增标记——别指望 CodeFirst + SchemaReader 做双向。
- DDL 全家（建表、结构同步、建片）**不走 `Aop.Executing` 日志钩子**（连的是自己的连接）；要在外部看见发了什么，读 `result.DdlStatements`。

## 7. 列默认值

```csharp
[DefaultValue(7)]
public int Reserved { get; set; }                  // DataAnnotations：System.ComponentModel 的 [DefaultValue]

fluent.Entity<Order>()
      .Property(o => o.Level).HasDefaultValue(3);  // Fluent 同一格、座次更高（与备注那条链同把尺）
```

- **值域只收常量字面量档**：string ∶ bool ∶ 整型 ∶ 浮点 ∶ decimal。DateTime 会把"首次建表那一刻"冻进 DDL、byte[] 没有字面量形、枚举的字面量形各家不同——声明期（`EntityContractFactory` 收尾，G1 ∶ G2 两侧共用）当场拒。
- **类型要精确同型**（可空列剥掉 `Nullable` 比对）：宽窄转换不经这一格，`[DefaultValue(0.5)]` 落在 decimal 列上会红——`decimal` 本来也不是合法的特性实参，它只能走 Fluent。
- **自增/主键列不收**：库给值的列配默认是自相矛盾的配置。
- **出现在哪**：建表（`CREATE TABLE … DEFAULT …`）与补列两句。**不参与形状补差比对**（库里读不回默认值），"改默认值"这一趟不发任何语句——要换默认值请手工 `ALTER`。
- **它救回的那一格**：NOT NULL 新列此前"存量行没有值可填"永远拒；带默认值就发 `ADD COLUMN … DEFAULT … NOT NULL`，库自己把存量行填上（SQLite 的 313 ∶ 2811 旧门禁同笔翻案）。可空列 + DEFAULT 的存量回填各家口径不同（SQL Server 不回填），别拿它当回填工具。
- 布尔默认按各家的存储形落字：BIT/TINYINT/INTEGER 家落 `1/0`，原生 BOOLEAN 家落 `TRUE/FALSE`，ClickHouse 落 `true/false`。

---

[← 上一篇：12 分表分库与读写分离](12-split-tables-and-sharding.md) · [下一篇：14 原生 SQL →](14-raw-sql.md)
