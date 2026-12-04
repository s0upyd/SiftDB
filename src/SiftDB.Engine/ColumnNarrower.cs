using SiftDB.Abstractions;

namespace SiftDB.Engine;

/// <summary>
/// "Only the columns with values" (the result grid's menu): the statement a result came from, rewritten to return only
/// some of its columns, by name. The UI picks them (those not NULL in the rows chosen); this writes the SQL.
///
/// A plain <c>select * from …</c> has its <c>*</c> replaced by the names, so the statement reads as if typed. Anything
/// else is wrapped, <c>select a, b from (…) as t</c>, which returns exactly what it did, minus the other columns. A
/// dialect without derived tables (DynamoDB's PartiQL: <see cref="DialectRules.KnownColumnsOnly"/> false) gets only the
/// first way.
/// </summary>
public static class ColumnNarrower
{
    public sealed record Result(string? Sql, string? Error);

    /// <param name="all">Every column of the result, in order: the names <c>*</c> stood for.</param>
    /// <param name="keep">The columns to keep, in result order.</param>
    public static Result Narrow(ISqlParser parser, IIdentifierPolicy policy, string sql, IReadOnlyList<string> all,
        IReadOnlyList<string> keep, bool derivedTables)
    {
        if (keep.Count == 0) return new(null, "There are no columns to keep.");
        var ranges = parser.Split(sql);
        if (ranges.Count != 1) return new(null, "This works on a single statement.");
        var range = ranges[0];
        var statement = sql.Substring(range.Start, range.Length);
        var names = string.Join(", ", keep.Select(policy.Quote));

        // Duplicate names (a join's two "id" columns) cannot be told apart by name, in either form.
        var twice = keep.GroupBy(k => k, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1)?.Key;
        if (twice is not null) return new(null, $"Two columns are called {twice}, so they cannot be picked out by name.");

        var tokens = parser.Tokenize(statement).Where(t => t.Kind != SqlTokenKind.Comment).ToList();
        string Word(int i) => i < tokens.Count && tokens[i].Kind == SqlTokenKind.Keyword
            ? statement.Substring(tokens[i].Start, tokens[i].Length).ToLowerInvariant() : "";

        // select * from …, with no set operation (a UNION's other half has a * of its own) and no name in the result twice
        // (each would then be ambiguous).
        var plainStar = tokens.Count >= 3 && Word(0) == "select"
            && tokens[1].Kind == SqlTokenKind.Operator && tokens[1].Length == 1 && statement[tokens[1].Start] == '*'
            && Word(2) == "from"
            && !tokens.Select((_, i) => Word(i)).Any(w => w is "union" or "intersect" or "except")
            && all.Distinct(StringComparer.Ordinal).Count() == all.Count;
        if (plainStar)
            return new(statement.Remove(tokens[1].Start, 1).Insert(tokens[1].Start, names), null);

        if (!derivedTables) return new(null, "Only a select * statement can be narrowed in this database.");
        if (Word(0) is not ("select" or "with" or "values" or "table")
            && !(tokens.Count > 0 && tokens[0].Kind == SqlTokenKind.Punctuation && statement[tokens[0].Start] == '('))
            return new(null, "Only a query can be narrowed.");
        // On lines of their own, so a -- comment at the end of the statement cannot swallow the closing parenthesis.
        return new($"select {names} from (\n{statement}\n) as t", null);
    }
}
