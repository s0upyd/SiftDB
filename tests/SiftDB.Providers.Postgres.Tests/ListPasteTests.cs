using SiftDB.Abstractions;
using SiftDB.Engine;

namespace SiftDB.Providers.Postgres.Tests;

/// <summary>Paste a list as SQL (design section 14, F11), with Postgres's tokenizer and a small schema.</summary>
public class ListPasteTests
{
    private static readonly PostgresProvider Pg = new();

    private static readonly DatabaseSchema Schema = new([
        new SchemaInfo("public", [
            new RelationInfo("orders", RelationKind.Table, [
                new ColumnInfo("id", "integer", false, null),
                new ColumnInfo("code", "text", false, null),
                new ColumnInfo("OrderRef", "character varying(20)", true, null),
            ], ["id"], [], []),
        ]),
    ]);

    /// <summary>Pastes <paramref name="pasted"/> where <c>|</c> is in <paramref name="sheet"/>.</summary>
    private static PasteOffer? Offer(string sheet, string pasted, IDatabaseProvider? provider = null, FormatOptions? format = null)
    {
        var at = sheet.IndexOf('|');
        var text = sheet[..at] + pasted + sheet[(at + 1)..];
        return ListPaste.Offer(text, at, at + pasted.Length, provider ?? Pg, Schema, format ?? FormatOptions.Default);
    }

    private static string Text(PasteOffer? o, string id) => Assert.Single(o!.Choices, c => c.Id == id).Text;

    [Fact]
    public void Lines_become_an_IN_list_an_ARRAY_and_VALUES_rows()
    {
        var o = Offer("select * from orders where code in |", "A12\nB7\nO'Brien\n");
        Assert.NotNull(o);
        Assert.Equal(["in", "array", "values"], o.Choices.Select(c => c.Id));
        Assert.Equal("IN list (3 values)", o.Choices[0].Label);
        Assert.Equal("('A12', 'B7', 'O''Brien')", Text(o, "in"));
        Assert.Equal("ARRAY['A12', 'B7', 'O''Brien']", Text(o, "array"));
        Assert.Equal("(VALUES ('A12'), ('B7'), ('O''Brien')) AS v(code)", Text(o, "values"));
    }

    [Fact]
    public void Inside_in_parentheses_only_the_values_go_in()
    {
        var o = Offer("select * from orders where id in (|)", "1\r\n2\r\n3");
        Assert.Equal("1, 2, 3", Text(o, "in"));
        Assert.Equal("VALUES (1), (2), (3)", Text(o, "values"));
        Assert.DoesNotContain(o!.Choices, c => c.Id == "array");
    }

    [Fact]
    public void After_any_the_ARRAY_comes_first()
    {
        var o = Offer("select * from orders o where o.id = any(|)", "1\n2");
        Assert.Equal("array", o!.Choices[0].Id);
        Assert.Equal("ARRAY[1, 2]", o.Choices[0].Text);
    }

    [Theory]
    [InlineData("select * from orders where id in (|)", "1, 2, 007")]            // an integer column: numbers stay bare
    [InlineData("select * from orders where code in (|)", "'1', '2', '007'")]     // a text column: all quoted
    [InlineData("select * from orders o where o.\"OrderRef\" not in (|)", "'1', '2', '007'")]
    [InlineData("select 1 where x in (|)", "'1', '2', '007'")]                    // no column known: 007 isn't a plain number
    public void Quoting_follows_the_column(string sheet, string expected) => Assert.Equal(expected, Text(Offer(sheet, "1\n2\n007"), "in"));

    [Fact]
    public void Numbers_alone_stay_bare_and_anything_else_is_quoted()
    {
        Assert.Equal("(1, 2.5, -3)", Text(Offer("|", "1\n2.5\n-3"), "in"));
        Assert.Equal("('1', 'x')", Text(Offer("|", "1\nx"), "in"));
    }

    [Fact]
    public void Duplicates_are_removed_and_can_be_kept()
    {
        var o = Offer("|", "a\nb\na\n\n  b  \nc");
        Assert.Equal(3, o!.Count);
        Assert.Equal(2, o.Duplicates);
        var inList = Assert.Single(o.Choices, c => c.Id == "in");
        Assert.Equal("('a', 'b', 'c')", inList.Text);
        Assert.Equal("('a', 'b', 'a', 'b', 'c')", inList.WithDuplicates);
    }

    [Fact]
    public void Quotes_already_there_are_not_doubled()
    {
        Assert.Equal("('a, b', 'it''s')", Text(Offer("select * from orders where code in |", "'a, b', 'it''s'"), "in"));
        Assert.Equal("('x', 'y')", Text(Offer("|", "\"x\",\n\"y\","), "in"));
    }

    [Theory]
    [InlineData("select a,\nb from t")]          // SQL over lines
    [InlineData("a;\nb")]                        // a semicolon
    [InlineData("just one value")]
    [InlineData("id, name")]                     // one line of names with no IN before it: a select list
    [InlineData("count(*), max(x)")]
    [InlineData("x")]
    public void Not_offered_for_SQL_or_a_single_value(string pasted) => Assert.Null(Offer("select |", pasted));

    [Fact]
    public void One_line_of_names_is_offered_after_IN()
    {
        Assert.Equal("'A12', 'B7'", Text(Offer("select * from orders where code in (|)", "A12, B7"), "in"));
    }

    [Fact]
    public void Spreadsheet_rows_become_a_row_IN_or_VALUES_rows()
    {
        var o = Offer("select * from orders where (id, code) in (|)", "1\tx\n2\ty\n3\t\n");
        Assert.Equal(["rows", "values"], o!.Choices.Select(c => c.Id));
        Assert.Equal("Row IN (3 rows of 2)", o.Choices[0].Label);
        Assert.Equal("(1, 'x'), (2, 'y'), (3, NULL)", Text(o, "rows"));
        Assert.Equal("VALUES (1, 'x'), (2, 'y'), (3, NULL)", Text(o, "values"));
        Assert.Equal("(VALUES (1, 'x'), (2, 'y')) AS v(col1, col2)", Text(Offer("|", "1\tx\n2\ty"), "values"));
    }

    [Fact]
    public void One_spreadsheet_row_across_is_a_list()
    {
        Assert.Equal("(10, 20, 30)", Text(Offer("|", "10\t20\t30"), "in"));
    }

    [Fact]
    public void Long_lists_wrap_at_the_line_width_and_offer_VALUES_first()
    {
        var o = Offer("    where id in |", string.Join('\n', Enumerable.Range(1, 1200)), format: FormatOptions.Default with { LineWidth = 40 });
        Assert.Equal("values", o!.Choices[0].Id);
        Assert.Contains(o.Notes, n => n.Contains("1,200 values"));
        var lines = Text(o, "in").Split('\n');
        Assert.StartsWith("(1, 2, 3", lines[0]);
        Assert.All(lines.Skip(1), l => Assert.StartsWith("        ", l));      // the line's indent, one step in
        Assert.All(lines.Take(lines.Length - 1), l => Assert.True(l.Length + (l == lines[0] ? 16 : 0) <= 40, l));
    }

    [Fact]
    public void NULL_is_kept_as_text_with_a_hint()
    {
        var o = Offer("select * from orders where code in (|)", "a\nNULL");
        Assert.Equal("'a', 'NULL'", Text(o, "in"));
        Assert.Contains(o!.Notes, n => n.Contains("IS NULL"));
    }

    private sealed class Dynamo(IDatabaseProvider inner) : IDatabaseProvider
    {
        public string Id => inner.Id;
        public string DisplayName => inner.DisplayName;
        public int ContractVersion => inner.ContractVersion;
        public ISqlParser Parser => inner.Parser;
        public IIdentifierPolicy Identifiers => inner.Identifiers;
        public DialectRules Dialect => DialectRules.Permissive with { InListInBrackets = true, ArraysAndValueRows = false };
        public GenericType GenericTypeOf(string dataTypeName) => inner.GenericTypeOf(dataTypeName);
        public IReadOnlyList<ConnectionField> ConnectionFields => inner.ConnectionFields;
        public string BuildConnectionString(IReadOnlyDictionary<string, string> fields, string? password) => inner.BuildConnectionString(fields, password);
        public ParsedConnection ParseConnectionString(string connectionString) => inner.ParseConnectionString(connectionString);
        public ReadOnlyEnforcement ReadOnlyEnforcement => inner.ReadOnlyEnforcement;
        public string? CheckReadOnly(string sql) => inner.CheckReadOnly(sql);
        public bool CannotRunInTransaction(string sql) => inner.CannotRunInTransaction(sql);
        public Task<IProviderConnection> OpenAsync(string connectionString, ConnectionOptions options, CancellationToken ct) => inner.OpenAsync(connectionString, options, ct);
    }

    [Fact]
    public void A_dialect_with_brackets_and_no_arrays_gets_only_the_IN_list()
    {
        var o = Offer("select * from orders where code in |", "a\nb", new Dynamo(Pg));
        Assert.Equal("['a', 'b']", Assert.Single(o!.Choices).Text);
        Assert.Equal("'a', 'b'", Assert.Single(Offer("select * from orders where code in [|]", "a\nb", new Dynamo(Pg))!.Choices).Text);
        Assert.Null(Offer("|", "1\tx\n2\ty", new Dynamo(Pg)));
    }
}
