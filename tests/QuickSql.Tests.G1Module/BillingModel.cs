using System.ComponentModel.DataAnnotations.Schema;
using QuickSql.Metadata;

namespace QuickSql.TestModules.Billing;

/// <summary>账单模块的实体：跨程序集 G1 那一格里"另一座程序集的生成物"。形状刻意保守——
/// 公共类、无基类、公共无参构造、属性全可写，为的是它一定走 G1（QuickSql003 不该在这几颗上说话），
/// 于是测试红的只可能是聚合本身，而不是这座模块压根没被生成。</summary>
[Table("QuickSqlBillingInvoice")]
[Index(nameof(CreatedAt))]
public class InvoiceRow
{
    public int Id { get; set; }

    [QuickColumn(Length = 64)]
    public string? Counterparty { get; set; }

    public decimal Total { get; set; }

    public DateTime CreatedAt { get; set; }
}

/// <summary>明细行：与 <see cref="InvoiceRow"/> 同表族不同表，量的是"一座模块的多张表都进得了合并清单"。</summary>
[Table("QuickSqlBillingLine")]
public class InvoiceLineRow
{
    public int Id { get; set; }

    public int InvoiceId { get; set; }

    [QuickColumn(Length = 128)]
    public string? Label { get; set; }

    public decimal Amount { get; set; }
}
