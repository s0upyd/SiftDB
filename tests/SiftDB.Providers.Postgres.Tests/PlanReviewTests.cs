using SiftDB.Engine;

namespace SiftDB.Providers.Postgres.Tests;

/// <summary>"Copy for AI" (design section 14, F21): hiding values with Postgres's own tokenizer, and the text it builds.</summary>
public class PlanReviewTests
{
    private static readonly PostgresProvider Pg = new();

    private static string Sql(string sql) => new ValueHider(Pg.Parser).HideSql(sql);

    [Theory]
    [InlineData("select * from t where email = 'x@y.com'", "select * from t where email = @v1 /* string */")]
    [InlineData("select * from t where id = 42 and amount > 10.5", "select * from t where id = @v1 /* integer */ and amount > @v2 /* number */")]
    [InlineData("select * from t where d > '2024-01-01'::date", "select * from t where d > @v1::date")]
    [InlineData("select * from t where d > date '2024-01-01'", "select * from t where d > date @v1")]
    [InlineData("select * from t where name like '%smith'", "select * from t where name like '%' || @v1 /* string */")]
    [InlineData("select * from t where name ilike 'smi%'", "select * from t where name ilike @v1 || '%' /* string */")]
    [InlineData("select * from t where name like '%'", "select * from t where name like '%'")]
    [InlineData("select * from t where flag = 1 or n = 0 limit 50 offset 100", "select * from t where flag = 1 or n = 0 limit 50 offset 100")]
    [InlineData("select * from t fetch first 5 rows only", "select * from t fetch first 5 rows only")]
    [InlineData("select * from t where a = 'x' or b = 'x'", "select * from t where a = @v1 /* string */ or b = @v1 /* string */")]
    [InlineData("select * from t where s = E'it\\'s' and u = $$dollar$$", "select * from t where s = @v1 /* string */ and u = @v2 /* string */")]
    [InlineData("select * from t where x = any('{1,2}'::int[])", "select * from t where x = any(@v1::int[])")]
    public void Hides_values_in_the_query(string sql, string expected) => Assert.Equal(expected, Sql(sql));

    [Fact]
    public void Comments_go_and_so_do_the_lines_they_leave_empty()
    {
        Assert.Equal("select a\nfrom t\nwhere b = @v1 /* integer */",
            Sql("-- ticket 1234 for Alice\nselect a /* secret */\nfrom t\n    -- why\nwhere b = 7 -- seven"));
    }

    [Fact]
    public void The_query_and_the_plan_share_placeholders_and_only_expression_lines_change()
    {
        var hider = new ValueHider(Pg.Parser);
        Assert.Equal("select * from t where email = @v1 /* string */ and n > @v2 /* integer */", hider.HideSql("select * from t where email = 'x@y.com' and n > 500"));
        var plan = """
            Seq Scan on public.t  (cost=0.00..35.50 rows=10 width=4) (actual time=0.010..0.020 rows=3 loops=1)
              Output: id, 'const'::text
              Filter: ((t.email = 'x@y.com'::text) AND (t.n > 500))
              Rows Removed by Filter: 1234
              Buffers: shared hit=7
            Planning Time: 0.100 ms
            """;
        var hidden = hider.HidePlan(plan);
        Assert.Equal("""
            Seq Scan on public.t  (cost=0.00..35.50 rows=10 width=4) (actual time=0.010..0.020 rows=3 loops=1)
              Output: id, @v3::text
              Filter: ((t.email = @v1::text) AND (t.n > @v2 /* integer */))
              Rows Removed by Filter: 1234
              Buffers: shared hit=7
            Planning Time: 0.100 ms
            """, hidden);
    }

    [Fact]
    public void A_like_pattern_in_the_plan_keeps_its_wildcards()
    {
        var hider = new ValueHider(Pg.Parser);
        Assert.Equal("  Filter: ((name)::text ~~ ('%' || @v1)::text)", hider.HidePlan("  Filter: ((name)::text ~~ '%smith'::text)"));
    }

    [Fact]
    public void The_text_has_the_instruction_query_plan_and_tables()
    {
        var text = PlanReview.Build("PostgreSQL", "select * from orders where id = 5", "Seq Scan on orders  (cost=0.00..1.00 rows=1 width=4)\n  Filter: (id = 5)",
            analyzed: false, [new PlanReviewTable("orders", "CREATE TABLE orders (\n    id integer\n);", 1_234_567, 50L * 1024 * 1024), new PlanReviewTable("gone", null, null, null)],
            Pg.Parser, hideValues: true);
        Assert.StartsWith("Review this PostgreSQL query and its execution plan.", text);
        Assert.Contains("replaced with @v1, @v2", text);
        Assert.Contains("estimates only", text);
        Assert.Contains("```sql\nselect * from orders where id = @v1 /* integer */\n```", text);
        Assert.Contains("## Plan (EXPLAIN)\n\n```\nSeq Scan on orders  (cost=0.00..1.00 rows=1 width=4)\n  Filter: (id = @v1 /* integer */)\n```", text);
        Assert.Contains("### orders (about 1,234,567 rows, 50 MB on disk)", text);
        Assert.Contains("CREATE TABLE orders", text);
        Assert.DoesNotContain("gone", text);
    }

    [Fact]
    public void With_values_shown_nothing_is_replaced_or_mentioned()
    {
        var text = PlanReview.Build("PostgreSQL", "select 'x' -- note", "Result  (cost=0.00..0.01 rows=1 width=32)", analyzed: true, [], Pg.Parser, hideValues: false);
        Assert.Contains("select 'x' -- note", text);
        Assert.DoesNotContain("@v1", text);
        Assert.DoesNotContain("estimates only", text);
        Assert.Contains("## Plan (EXPLAIN ANALYZE)", text);
        Assert.DoesNotContain("## Tables", text);
    }
}
