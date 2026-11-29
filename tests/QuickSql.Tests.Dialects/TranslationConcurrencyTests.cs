using System.Text.RegularExpressions;
using QuickSql.Providers;
using QuickSql.TestInfra;
using Xunit;

namespace QuickSql.Tests.Dialects;

public sealed partial class TranslationConcurrencyTests
{
    [Fact]
    public void Concurrent_nested_subquery_translation_never_reuses_an_alias_in_an_inner_scope()
    {
        var orm = new QuickSqlOrm(new QuickSqlOrmOptions
        {
            Provider = SqlServer.Provider(SqlServer.NoDriverFactory.Instance),
            ConnectionString = SqlServer.OfflineConnectionString,
        });
        var children = orm.Select<OrderItem>().Where(i => i.Quantity > 1).Select(i => i.Id);

        Parallel.For(0, 4000, _ =>
        {
            var sql = orm.Select<Order>()
                .Where(o => o.Items!.Any(i => children.Contains(i.Id)))
                .ToSql();
            var aliases = FromAliasRegex().Matches(sql)
                .Select(match => match.Groups[1].Value)
                .ToArray();

            Assert.Equal(3, aliases.Length);
            Assert.Equal(3, aliases.Distinct(StringComparer.Ordinal).Count());
        });
    }

    [GeneratedRegex(@"(?:FROM|JOIN) [^\r\n]+? AS \[(t\d+)\]", RegexOptions.CultureInvariant)]
    private static partial Regex FromAliasRegex();
}
