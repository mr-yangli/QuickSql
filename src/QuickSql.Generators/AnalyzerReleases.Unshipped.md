### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
QuickSql006 | QuickSql.Metadata | Error | 映射实体不能是抽象类，避免产出无法编译的 `new T()`（2026-11-30 新增，11.0.0 之后，未发布）
QuickSql007 | QuickSql.Metadata | Error | 默认值不是常量字面量档，值域与 EntityContractFactory 收尾同一张表（2026-11-30 拆号，未发布）
QuickSql008 | QuickSql.Metadata | Warning | 派生类继承了带 [Table] 的基类而自己没有 [Table]：它不触发生成器，也不属于 QuickSql003 管的形状，要到运行期第一次解析才被注册表拒绝。走 Warning 而非 Error——继承实体而根本不入库的领域子类是合法写法，Error 没有消音的余地（2026-12-16 新增，未发布）

### Changed Rules

Rule ID | New Category | New Severity | Old Category | Old Severity | Notes
--------|--------------|--------------|--------------|--------------|-------
QuickSql003 | QuickSql.Metadata | Error | QuickSql.Metadata | Info | 反射兜底（G2）移除：带 [Table] 却不满足生成条件的实体在运行期必然被拒绝，所以从提示改为编译期错误，话术里带原因与出路。同时撤掉 QuickSqlAotStrict 开关与它那一档 Warning（NotGeneratedStrict）——没有兜底之后不再需要"严格档"这个概念
