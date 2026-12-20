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

`SchemaSyncColumns = true`（默认）时逐列比对契约与库里的现形状，按计划补缺、改差、补索引：

| 会发 | 说明 |
| --- | --- |
| `ADD COLUMN` 补列 | 缺的列补上 |
| `ALTER COLUMN` 改列 | 长度、标度、可空性对不上的改回来 |
| 重发列/表备注 | 新增/被改/备注变了的列（`ALTER` 会抹掉备注，必须重发） |
| `CREATE INDEX` | 契约有、库里没有的索引（判据是列的序列，不是名字） |
| `DROP INDEX` | 库里多出的索引——一般**只在 `SchemaSyncDropIndexes = true` 才发**（删索引有拖慢查询风险，单独显式开）；例外：覆盖被删列的普通索引是删列的依赖物，开 `SchemaSyncDropColumns` 时会自动先进 `DropIndexes` 先删 |
| `DROP COLUMN` | 库里多出的列——**只在 `SchemaSyncDropColumns = true` 才发**（删列会带走那一列的数据，单独显式开）；覆盖该列的普通索引会先进 `DropIndexes` 先删，**即使 `SchemaSyncDropIndexes` 没开**——顺序固定为 `DROP INDEX` → `DROP COLUMN`；被唯一约束或主键引用的列、被库里其他依赖对象引用（外键/检查与默认约束/计算列与生成列/表达式或部分索引/架构绑定视图函数/统计信息/分区键与继承列/行级安全策略/按列触发器/发布依赖/非行存索引（列存、XML、空间、全文）/时态表系统生成列等）的列、以及读不回索引清单的家（`SchemaTable.Indexes` 为 `null`）不删列 |

**删列与依赖索引的顺序**：「有索引先删索引，再删列」。开了 `SchemaSyncDropColumns` 之后，被额外列覆盖的普通索引是删列的依赖物：计划层把它排进 `DropIndexes`（即使 `SchemaSyncDropIndexes = false`），执行层先发 `DROP INDEX` 再发 `ALTER TABLE … DROP COLUMN`，并在 `DroppedIndexes` / `DroppedColumns` 各记一笔。唯一约束引用的列仍进 `Refused`（`DROP INDEX` 删不动约束）；读不回索引清单的家也不删列。外键、检查/默认约束、计算/生成列、表达式/部分索引、架构绑定视图、分区键等挡 `DROP COLUMN` 的依赖对象由读侧（`SchemaTable.ColumnDropBlockers`）指名到列，计划层据此拒删并点名到具体对象（要人工先拆）。

**删列依赖按家读目录**（`SchemaTable.ColumnDropBlockers`；没读这一格的家返回 `null`，形状与空清单相同，不冒充"查过了"）：

- **SQL Server**：默认/检查约束、外键（出向与入向）、计算列、架构绑定视图/函数、用户统计信息、非行存索引（列存、XML、空间；`sys.indexes.type` 不是 1/2）、全文索引、分区列，以及 2016+ 的时态表周期列与账本系统生成列（按 `ServerVersion` 大版本 ≥ 13 时另查 `generated_always_type`）。
- **PostgreSQL 血统**：外键/CHECK 约束、表达式与部分索引、视图/物化视图/规则、生成列（`pg_attrdef`）、`UPDATE OF 列` 与 `WHEN` 子句引用的按列触发器、继承列（分区叶表的列也走这一支）；按 `ServerVersion` 追加：9.5+ 行级安全策略，10+ 分区键（`pg_partitioned_table`），15+ 发布列清单与行过滤（`pg_publication_rel`）。版本号解析不出时先全量试一次，撞上缺目录的旧内核再退回基本支。
- **MySQL 血统（MySQL／TiDB／OceanBase 共用）**：外键（双向）与分区键；8.0.13+ 函数索引，8.0.16+ CHECK 约束，5.7+ 生成列（按版本号门控）。MySQL 8.4.8 有 live 读数；OceanBase 实例未能连上，读侧与 MySQL 共用同一批目录查询，尚未实测。
- **DuckDB**：不读 `ColumnDropBlockers`（固定返回 `null`，避免拿未验证的 PG 目录查询撞死整趟同步），删列前只自动处理普通索引依赖；库里的约束/视图等依赖不经过这一格，对 DuckDB 开 `SchemaSyncDropColumns` 前请自行确认（或保持默认关）。

**收紧 `NOT NULL` 之前先问库一句**：把可空列收紧成 `NOT NULL` 的 `ALTER`，发之前逐列探"存量里有没有空值"——有空值整句不发（进 `SkippedNullabilityTightening` 并给出路：回填后下一趟自动收紧）；探针答不出照发并在 `NotJudged` 记一行。

**计划层就拒的（永远不做，进 `Refused`）**：

- 删列（默认不删；`SchemaSyncDropColumns = true` 才删，删列带走数据；被唯一约束/主键引用的列、被外键/检查与默认约束/计算与生成列/表达式或部分索引/架构绑定视图函数/统计信息/分区键与继承列/行级安全策略/按列触发器/发布依赖/非行存索引/时态表系统生成列等依赖对象引用的列，以及读不回索引清单的家仍拒）；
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
result.IsEmpty;                         // 七份动作清单全空（判不了/要人工两份话单不算）
result.AddedColumns;                    // 表.列
result.AlteredColumns;                  // 表.列
result.AppliedComments;                 // 发过备注的列（表自身只写表名）
result.CreatedIndexes; / .DroppedIndexes;
result.DroppedColumns;                  // 删掉的列，表.列（SchemaSyncDropColumns = true 才可能非空）
result.DdlStatements;                   // 逐句 DDL 原文（Execute 档也看得到——DDL 不走 Aop 日志钩子）
result.Ddl;                             // Script 档的完整脚本；Execute 档为空串
result.NotJudged;                       // 这一家读不出所以判不了的档
result.Refused;                         // 读得出而故意不发的格（给出路）
result.SkippedSplitTemplates;           // 跳过的分表模板
result.SkippedNullabilityTightening;    // 被存量空值挡住的收紧 ALTER
```

同步失败抛 `SchemaSyncFailedException`：消息带失败那句、改的是哪格、**失败前已生效的句子清单**（DDL 不回滚，MySQL 一族本来也回滚不了 DDL）；驱动原话在 `InnerException`。

## 4. 类型注册

同步的是注册表里**已进册**的实体类型；注册表是惰性的（第一次被 `Select`/`Set`/`Contract` 触及才进册）。同步前把全部实体触一遍：

```csharp
_ = orm.Schemas.Contract(typeof(Customer));
_ = orm.Schemas.Contract(typeof(Order));
_ = orm.Schemas.Contract(typeof(OrderItem));
await orm.SyncStructureAsync();
```

## 5. 多集群

- 实体用 `[DataSource("report")]` 点名住哪座库，同步**按集群分组**：一次调用 = 每座在册集群各一趟，每张表落它自己声明的那座。
- provider 声明 `CanCreateDatabase` 时每座先各自确认库存在（SQLite 开连接即建文件）。
- 实体写了配置里没有的集群名：**同步开始时就抛**（带表名与在册清单），不等到连库。**这一格撞过，不是推演**：启动同步直接吃进程级清单之后，现场第一条就是 `集群 report 不在册（在册的是 main）`——那份清单是**全量**的（按程序集到齐，不按库分），里面躺着一颗 `[DataSource("report")]` 的实体，而这座库只配了 `main`。
- 一座库只要自己那几张表：走 `orm.SyncStructure(scope)` / `SyncStructureAsync(scope, ct)`，递一份筛过的 `IReadOnlyList<Type>`，进程级清单一步都不问；另一条老路是先各碰一次契约，靠"摸过即赢"把范围收缩成摸过的那几张。**多库同进程的宿主应当各自筛**——登记表是进程级的，它不认识"这座库own哪些实体"。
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
                                                   // 这是今天唯一的一档：Fluent 那条来路（fluent.Entity<Order>()
                                                   // .Property(...).HasDefaultValue(3)）已随反射兜底一起移除。
```

- **值域只收常量字面量档**：string ∶ bool ∶ 整型 ∶ 浮点 ∶ decimal。DateTime 会把"首次建表那一刻"冻进 DDL、byte[] 没有字面量形、枚举的字面量形各家不同——声明期（`EntityContractFactory` 收尾，与生成器读注解那一格同一处判据）当场拒。
- **类型要精确同型**（可空列剥掉 `Nullable` 比对）：宽窄转换不经这一格，`[DefaultValue(0.5)]` 落在 decimal 列上会红。**要说白的一句**：`decimal` 本来就不是合法的 attribute 实参，从前它靠 Fluent 那一档写进去，而 Fluent 已随反射侧移除——所以"给 decimal 列声明 DDL 默认值"这一格今天**没有出路**（要它请把列改成整型/浮点，或者在库里手工建 DEFAULT 并把这一列从结构同步的比对里剔掉）。
- **自增/主键列不收**：库给值的列配默认是自相矛盾的配置。
- **出现在哪**：建表（`CREATE TABLE … DEFAULT …`）与补列两句。**不参与形状补差比对**（库里读不回默认值），"改默认值"这一趟不发任何语句——要换默认值请手工 `ALTER`。
- **它救回的那一格**：NOT NULL 新列此前"存量行没有值可填"永远拒；带默认值就发 `ADD COLUMN … DEFAULT … NOT NULL`，库自己把存量行填上（SQLite 的 313 ∶ 2811 旧门禁同笔翻案）。可空列 + DEFAULT 的存量回填各家口径不同（SQL Server 不回填），别拿它当回填工具。
- 布尔默认按各家的存储形落字：BIT/TINYINT/INTEGER 家落 `1/0`，原生 BOOLEAN 家落 `TRUE/FALSE`，ClickHouse 落 `true/false`。

---

[← 上一篇：12 分表分库与读写分离](12-split-tables-and-sharding.md) · [下一篇：14 原生 SQL →](14-raw-sql.md)
