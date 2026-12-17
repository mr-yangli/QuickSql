using System.ComponentModel.DataAnnotations.Schema;

namespace QuickSql.Tests.TouchFixture;

[Table("QuickSqlTouchOnly")]
public sealed class TouchOnlyEntity
{
    public int Id { get; set; }
}
