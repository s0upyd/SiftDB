using SiftDB.Engine;

namespace SiftDB.Providers.Postgres.Tests;

/// <summary>"Run again with only the columns that have values": the statement it writes, and when it declines.</summary>
public class ColumnNarrowerTests
{
    private static readonly PostgresProvider Pg = new();

    private static ColumnNarrower.Result Narrow(string sql, string[] all, string[] keep, bool derivedTables = true) =>
        ColumnNarrower.Narrow(StatementSplitter.For(Pg.Parser), Pg.Identifiers, sql, all, keep, derivedTables);

    [Theory]
    [InlineData("select * from customer where id = 1", "select id, \"Name\" from customer where id = 1")]
    [InlineData("SELECT * FROM customer;", "SELECT id, \"Name\" FROM customer")]
    [InlineData("-- the one\nselect * from customer", "select id, \"Name\" from customer")]
    [InlineData("select /* all */ * from customer c join orders o on o.cid = c.id", "select /* all */ id, \"Name\" from customer c join orders o on o.cid = c.id")]
    public void A_plain_star_is_replaced(string sql, string expected)
    {
        var r = Narrow(sql, ["id", "Name", "email"], ["id", "Name"]);
        Assert.Null(r.Error);
        Assert.Equal(expected, r.Sql);
    }

    [Theory]
    [InlineData("select id, name, email from customer order by id")]
    [InlineData("select distinct * from customer")]                                // fewer columns would mean fewer rows
    [InlineData("select * from a union all select * from b")]
    [InlineData("with c as (select * from customer) select * from c")]
    [InlineData("select id, name, email -- every one\nfrom customer")]             // a comment inside stays on its line
    public void Anything_else_is_wrapped(string sql)
    {
        var r = Narrow(sql, ["id", "name", "email"], ["id", "email"]);
        Assert.Null(r.Error);
        Assert.Equal($"select id, email from (\n{sql}\n) as t", r.Sql);
    }

    [Fact]
    public void A_star_over_columns_with_the_same_name_is_wrapped() =>
        Assert.StartsWith("select x, id from (", Narrow("select * from a join b on b.id = a.id", ["id", "x", "id"], ["x", "id"]).Sql);

    [Theory]
    [InlineData("select 1; select 2", "single statement")]
    [InlineData("update t set a = 1 returning *", "Only a query")]
    public void Declines(string sql, string reason) =>
        Assert.Contains(reason, Narrow(sql, ["a"], ["a"]).Error);

    [Fact]
    public void Declines_a_name_kept_twice() =>
        Assert.Contains("Two columns are called id", Narrow("select a.id, b.id from a, b", ["id", "id"], ["id", "id"]).Error);

    [Fact]
    public void Without_derived_tables_only_a_plain_star_works()
    {
        Assert.Equal("select a from t", Narrow("select * from t", ["a", "b"], ["a"], derivedTables: false).Sql);
        Assert.NotNull(Narrow("select a, b from t", ["a", "b"], ["a"], derivedTables: false).Error);
    }
}
