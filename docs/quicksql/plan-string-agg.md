# 字符串聚合翻译槽计划（多行 name 拼一串）

状态：**待审**。裁决点见 §7。实现待批准后按 §1–§5 落地。

## 0. 背景与调查出处

用例：查询多行的 name 列、服务端一句 SQL 拼成一个字符串（跨行聚合）。行内 `string.Join`（一行多列拼接）不支持也不补——C# 重载收 params 数组/IEnumerable，数组实参引用列时自身无映射，到不了模板那步（ExpressionTranslator.cs:607 的可读拒）。本槽是**聚合**，挂现有聚合三路的顶层那一路。

调查两路（2026-11-18）：

- **活库探针** `obj/stringagg/`（scratch，不入仓）：六台凭据靶 + DuckDB 内嵌。读数 `obj/logs/stringagg-probe-1.log`、recon 跑（SqlServer 版本/兼容级、虚谷 LISTAGG 五连）、`obj/logs/stringagg-probe-duckdb.log`。四问：基础拼串跳 NULL / 分隔符绑定参数 / 空集 / 特殊分隔符 `x'y` 往返。
- **14 家厂商官方文档台账**（后台调查，URL 附 §3 逐家）：函数形/NULL/溢出/版本/分隔符参数化五点，未证实处标「文档未载」。

## 1. CLR 挂载与翻译路（v1 仅顶层出口）

- 公开出口镜像 `SumAsync` 链（IQuery.cs:370、QuickSqlQuery.cs:290/298、QueryEngine.cs:1797）：
  `string? StringJoin(Expression<Func<T, string>> selector, string separator)` + `Task<string?> StringJoinAsync(selector, separator, ct)`。**返回 string?**：空集→NULL 是主流语义（§2）。
- `AggregateKind` 增 `StringJoin`（QueryModel.cs:116）；`AggregateProjection`（QueryModel.cs:111）尾加可选 `string? Separator = null`（位置参数可选，既有构造点源兼容）。
- `QueryCompiler.Aggregate`（QueryCompiler.cs:272）StringJoin 分支：键 `QuickFn.StringJoin/2`，实参 `[selector 列, 分隔符 ParameterValue]`；行号守卫照旧（WindowGuard.RejectRowNumber）。
- `QuickFn` 增 `StringJoin = "agg.stringJoin"`。模板按元数 2 登记，分隔符渲染为绑定参数（§2）。
- **不动**分组链 `g.Sum` 路、子查询聚合路、行内 Join（P1，§6）。纯新增符号，门禁既有路径零扰动，重跑确认。

## 2. 语义契约（v1）

- **NULL 值跳过**：活库四家（PG/MySQL/SQLite/虚谷）Q1 全合（a,NULL,b → "a,b"）；文档主流同。
- **空集→NULL**：四家 Q3 全合；DuckDB/ClickHouse/金仓 MySQL 形官方明示。API 故为 string?。
- **分隔符走绑定参数**：四家 Q2/Q4 全合——含 MySQL `SEPARATOR @sep`、虚谷 `:sep`、特殊分隔符 `x'y` 往返（参数化安全，不内联）。14 家文档均「未明示」，按 PG 系惯例登记绑定形，现场若拒是驱动响错（loud），不静默。
- **序**：语法允许聚合内排序的家，模板默认 `ORDER BY 值自身`（确定序，跨家可断言）；LISTAGG 系排序是**语法必填**（Oracle/Gbase8s 必填，虚谷/达梦带序实测）。SQLite/ClickHouse/TDengine 不支持聚合内排序→**序不定**，逐家记档，集成断言这几家无序比。显式 orderBy 是 P1。
- **长度上限不护不改变量**：MySQL 系 `group_concat_max_len` 实测 1024 静默截断、Oracle 4000/32767 报 ORA-01489、达梦 32767 报错（LISTAGG2 回 CLOB 不接线）、Gbase8s 32765 报错——逐家记档（§3），溢出交驱动原错。不改会话变量、不静默截断保护。
- DISTINCT 不接（P1）。

## 3. 逐家裁决台账（19 叶）

| 叶 | 模板（{0}=值列 {1}=分隔符参数） | 证据级 | 关键坑 |
|---|---|---|---|
| SqlServer | `STRING_AGG({0}, {1}) WITHIN GROUP (ORDER BY {0})` | 文档+版本实测 | **要 2017+；授权实例 2016 SP2（13.0.5108.50、兼容级 130）引擎没有**→裁决 A |
| Sqlite | `GROUP_CONCAT({0}, {1})` | 活库全合 | 序不定 |
| MySql | `GROUP_CONCAT({0} ORDER BY {0} SEPARATOR {1})` | 活库全合 | max_len=1024 静默截断 |
| TiDb | 同 MySql | 文档同形·未实测 | max_len；非窗口 |
| OceanBase | 同 MySql（MySQL 模） | 文档·实例今日 unreachable | 11-09 曾活绿，容器不稳；Oracle 模 LISTAGG 多颗须同序（本仓按 MySQL 模，双模缺口记档同既有） |
| PostgreSql | `STRING_AGG({0}, {1} ORDER BY {0})` | 活库全合 | — |
| Kingbase | 同 PG | 文档 V8+ string_agg·未实测 | 三兼容模式分岔，本仓 PG 模假设同既有 |
| Highgo | 同 PG | 厂商示例·细节未载 | 弱证据记档 |
| GaussDb | 同 PG | 官方文档·未实测 | **listagg 分隔符须常量→选 string_agg 避坑** |
| OpenGauss | 同 PG | 官方文档·未实测 | 同 GaussDb |
| Gbase8c | 同 PG | 手册转载·未实测 | 同 openGauss |
| DuckDb | 同 PG | 官方文档·未实测 | 别名 group_concat/listagg；空组→NULL 明示；本机驱动 native duckdb.dll 0x8007007E 未解析（同 BuiltinDrivers 台账） |
| Oracle | `LISTAGG({0}, {1}) WITHIN GROUP (ORDER BY {0})` | 官方文档 11gR2+·未实测 | 4000/32767 字节默认 ORA-01489；12.2+ ON OVERFLOW 不接 |
| Dameng | 同 Oracle | 官方手册·未实测 | 32767 报错；LISTAGG2(CLOB) 不接线 |
| ShenTong | 同 Oracle | **无公开文档=未知**→裁决 C | 继承血统假设，现场拒则 loud |
| Xugu | `LISTAGG({0}, {1}) WITHIN GROUP (ORDER BY {0})` | 活库 5/5 稳 | 参数/字面分隔符皆合；WM_CONCAT 也在（逗号固定）不接线 |
| Gbase8s | `LISTAGG({0}, {1}) WITHIN GROUP (ORDER BY {0})` | 厂商社区文档·未实测 | WITHIN GROUP 必填；32765 溢出报错 |
| ClickHouse | `groupConcat({0}, {1})` | 官方文档 ≥24.8·未实测 | 无聚合内排序→序不定 |
| TDengine | `GROUP_CONCAT({0}, {1})` | 官方文档 ≥3.3.8.0·未实测 | **末参分隔符形**（官方示例多表达式+末参分隔符，单表达式两参为推定）；旧版驱动拒 loud |

文档出处（ condense ）：Oracle 19c SQLRF LISTAGG；达梦 eco.dameng.com 数据查询语句手册；金仓 docs.kingbase.com.cn V9 两模式聚集函数页；GaussDB support.huaweicloud.com 开发指南 03_0399；openGauss 5.0 聚集函数；Gbase8c V3.0.0 手册转载；Gbase8s gbase.cn 社区 4760；DuckDB 2.0 aggregates；ClickHouse groupConcat 参考页；TDengine docs.taosdata.com 内置函数；TiDB docs.pingcap.com 聚合页；OceanBase 官方兼容模式说明。申通：多轮检索无官方/权威镜像，五点全未载。

## 4. 测试计划

- **离线册** `StringJoinAggTests`（新增）：19 叶黄金 SQL 钉（模板文本、分隔符参数位、ORDER BY 有无逐家）；门禁重跑零漂移。
- **集成册** `StringJoinPathTests`（新增）：五族 harness × 四问（基础/跳 NULL/空集/特殊分隔符）。SqlServer fixture 读 `SERVERPROPERTY('ProductVersion')`，<14 **显式 skip**（skip 理由写明 2016 引擎无 STRING_AGG，不伪装绿）；虚谷文本断言大小写不敏感（既有 quirk）；SQLite/无序家无序比。
- OceanBase harness 在、实例今日连不上→本轮不跑，记档。
- 纯新增不追 A/B 红证；跨家对拍钉照 §13 纪律补「未登记拒」形状若后续有家拒。

## 5. 册子与台账

06-query.md §6 出口表 + 覆盖矩阵字符串聚合行；设计册聚合段追加；notes.md 逐家语义台账（实测/文档/未实测三级，含序与长度坑）；CHANGELOG 11.0.0 新增条。

## 6. P1 延期

分组链 `g.StringJoin`、子查询 `.StringJoin`、显式 orderBy/DISTINCT、行内 string.Join、SqlServer 2016 FOR XML PATH 替译（XML 转义语义分岔大，不做）、TDengine/ClickHouse 旧版兼容。

## 7. 裁决点（审计划时定）

- **A. SqlServer**：登记 2017+ 模板 + 2016 实例显式 skip（**推荐**，消费方 2017+ 可用、活库册不伪装绿）vs 整家拒（2016 现场连模板都没有）。
- **B. 序默认**：语法允许的家按值排序（**推荐**，确定序可跨家断言）vs 全不定（模板更简但断言全无序）。
- **C. 申通**：未知继承 Oracle 血统假设（**推荐**，与该家其它函数同口径，现场拒 loud）vs 单独拒登记。