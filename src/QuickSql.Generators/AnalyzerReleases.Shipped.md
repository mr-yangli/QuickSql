## Release 10.0.0

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
QuickSql001 | QuickSql.Metadata | Error | 同一层元数据来源互斥，对应运行期的 MetadataConflictException（§10.2）
QuickSql002 | QuickSql.Metadata | Error | 索引引用了未映射的属性，对应 EntityContractFactory.MapToColumns 的同一句失败
QuickSql003 | QuickSql.Metadata | Info | 该实体不走源生成，运行期退回反射解析（§12.7 A）；11.0.0 起 QuickSqlAotStrict=true 时同一颗 ID 升 Warning。反射兜底移除后改为 Error，见 Unshipped 的 Changed Rules
QuickSql004 | QuickSql.Metadata | Error | [ForeignKey] 指向了未映射的属性，对应 EntityContractFactory 收尾时的那句启动期失败
QuickSql005 | QuickSql.Metadata | Error | 跳过索引声明不完整（缺表达式或成员不在列清单），话术与 EntityContractFactory.MapSkipIndexes 逐字相同
