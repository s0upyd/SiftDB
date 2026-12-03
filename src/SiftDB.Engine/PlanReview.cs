using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SiftDB.Abstractions;

namespace SiftDB.Engine;

/// <summary>A table a plan reads, with what the review text says about it (design section 14, F21).</summary>
/// <param name="Script">The database's own CREATE statement (with indexes), or null when the provider can't script it.</param>
public sealed record PlanReviewTable(string Name, string? Script, long? EstimatedRows, long? TotalBytes);

/// <summary>
/// "Copy for AI" on a plan tab (design section 14, F21): the query, its plan and the tables it reads, as one block of text
/// to paste into an assistant, with literal values optionally replaced by placeholders. SiftDB itself sends nothing.
/// </summary>
public static class PlanReview
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <param name="databaseName">The provider's display name ("PostgreSQL").</param>
    /// <param name="sql">The statement, already formatted.</param>
    /// <param name="planText">The plan in the database's usual text form.</param>
    public static string Build(string databaseName, string sql, string planText, bool analyzed, IReadOnlyList<PlanReviewTable> tables,
        ISqlParser parser, bool hideValues)
    {
        if (hideValues)
        {
            var hider = new ValueHider(parser);
            sql = hider.HideSql(sql);
            planText = hider.HidePlan(planText);
        }

        var sb = new StringBuilder();
        sb.Append($"Review this {databaseName} query and its execution plan. Point out performance or correctness problems and suggest fixes, saying why each would help.\n");
        if (hideValues)
            sb.Append("Literal values have been replaced with @v1, @v2… to keep the data private (the same value has the same name in the query and the plan; a comment after a placeholder says what kind of value it was).\n");
        if (!analyzed)
            sb.Append("The plan holds the planner's estimates only (EXPLAIN without ANALYZE): nothing ran, so there are no actual row counts or timings.\n");

        sb.Append("\n## Query\n\n```sql\n").Append(sql.TrimEnd()).Append("\n```\n");
        sb.Append(analyzed ? "\n## Plan (EXPLAIN ANALYZE)\n\n```\n" : "\n## Plan (EXPLAIN)\n\n```\n").Append(planText.TrimEnd()).Append("\n```\n");

        var described = tables.Where(t => t.Script is not null || t.EstimatedRows is not null).ToList();
        if (described.Count > 0)
        {
            sb.Append("\n## Tables the plan reads\n");
            foreach (var t in described)
            {
                var facts = new List<string>();
                if (t.EstimatedRows is { } rows) facts.Add($"about {rows.ToString("N0", Inv)} rows");
                if (t.TotalBytes is { } bytes) facts.Add(Size(bytes));
                sb.Append("\n### ").Append(t.Name).Append(facts.Count > 0 ? $" ({string.Join(", ", facts)})" : "").Append('\n');
                if (t.Script is { } script) sb.Append("\n```sql\n").Append(script.TrimEnd()).Append("\n```\n");
            }
        }
        return sb.ToString();
    }

    private static string Size(long bytes)
    {
        string[] units = ["bytes", "kB", "MB", "GB", "TB"];
        double v = bytes;
        var u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return u == 0 ? $"{bytes} bytes" : $"{v.ToString(v < 10 ? "0.#" : "0", Inv)} {units[u]} on disk";
    }
}

/// <summary>
/// Replaces literal values with placeholders (<c>@v1</c>, <c>@v2</c>, …) using the provider's own tokenizer, so strings,
/// numbers and comments are found the way the editor finds them, not by pattern matching (design section 14, F21). One
/// instance is used for the query and its plan: a value gets the same placeholder in both. What affects the plan is
/// kept: the kind of value, a LIKE pattern's leading and trailing wildcards, LIMIT and OFFSET counts, and 0 and 1.
/// </summary>
public sealed class ValueHider(ISqlParser parser)
{
    private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);

    /// <summary>The plan-text lines whose value (after "Name: ") is an expression: Postgres's text form.</summary>
    private static readonly HashSet<string> ExpressionLines = new(StringComparer.Ordinal)
    {
        "Output", "Index Cond", "Recheck Cond", "Join Filter", "Hash Cond", "Merge Cond", "Filter", "One-Time Filter",
        "Sort Key", "Group Key", "Presorted Key", "Cache Key", "Order By", "TID Cond", "Run Condition",
    };

    private static readonly Regex DetailLine = new(@"^(\s*)([A-Z][A-Za-z -]*?): (.*)$", RegexOptions.CultureInvariant);

    /// <summary>Keywords after which a number is a row count, which shapes the plan and says nothing about the data.</summary>
    private static readonly HashSet<string> CountKeywords = new(StringComparer.OrdinalIgnoreCase) { "limit", "offset", "fetch", "first", "next" };

    private static readonly HashSet<string> LikeOperators = new(StringComparer.OrdinalIgnoreCase) { "like", "ilike", "~~", "~~*", "!~~", "!~~*" };

    /// <summary>Type names written before a string (<c>date '2024-01-01'</c>): the type is already there, no comment needed.</summary>
    private static readonly HashSet<string> TypePrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "date", "time", "timestamp", "timestamptz", "interval", "uuid", "json", "jsonb", "numeric", "decimal", "int", "integer",
        "bigint", "smallint", "real", "text", "varchar", "char", "boolean", "bool", "inet", "cidr", "bytea", "zone",
    };

    /// <summary>A comment was removed here; lines left holding nothing else are removed with it.</summary>
    private const char Removed = '\u0001';

    public string HideSql(string sql)
    {
        var hidden = Hide(sql);
        if (hidden.IndexOf(Removed) < 0) return hidden;
        var lines = hidden.Split('\n')
            .Where(l => !(l.Contains(Removed) && l.Replace(Removed.ToString(), "").Trim().Length == 0))
            .Select(l => l.Replace(Removed.ToString(), "").TrimEnd());
        return string.Join('\n', lines).Trim();
    }

    /// <summary>Hides values in the expression lines of a plan's text form, leaving costs, rows and times alone.</summary>
    public string HidePlan(string planText)
    {
        var lines = planText.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var m = DetailLine.Match(lines[i].TrimEnd('\r'));
            if (m.Success && ExpressionLines.Contains(m.Groups[2].Value))
                lines[i] = m.Groups[1].Value + m.Groups[2].Value + ": " + Hide(m.Groups[3].Value).Replace(Removed.ToString(), "");
        }
        return string.Join('\n', lines);
    }

    private string Hide(string text)
    {
        var tokens = parser.Tokenize(text);
        var sb = new StringBuilder();
        var at = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            sb.Append(text, at, t.Start - at);
            at = t.End;
            var raw = text.Substring(t.Start, t.Length);
            var prev = Significant(tokens, i, -1) is { } p ? text.Substring(p.Start, p.Length) : null;
            var next = Significant(tokens, i, +1) is { } n ? text.Substring(n.Start, n.Length) : null;
            var cast = next == "::";
            switch (t.Kind)
            {
                case SqlTokenKind.Comment:
                    sb.Append(Removed);
                    break;
                case SqlTokenKind.Number when raw is "0" or "1" || (prev is not null && CountKeywords.Contains(prev)):
                    sb.Append(raw);
                    break;
                case SqlTokenKind.Number:
                    sb.Append(Name(raw));
                    if (!cast) sb.Append(raw.All(char.IsAsciiDigit) ? " /* integer */" : " /* number */");
                    break;
                case SqlTokenKind.String:
                    sb.Append(HideString(raw, prev, cast));
                    break;
                default:
                    sb.Append(raw);
                    break;
            }
        }
        sb.Append(text, at, text.Length - at);
        return sb.ToString();
    }

    private string HideString(string raw, string? prev, bool cast)
    {
        var typed = cast || (prev is not null && TypePrefixes.Contains(prev));
        // A LIKE pattern keeps its leading and trailing wildcards: '%smith' can't use a plain index, 'smith%' can.
        if (prev is not null && LikeOperators.Contains(prev) && raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'')
        {
            var value = raw[1..^1];
            var lead = value.Length - value.TrimStart('%').Length;
            var core = value.Trim('%');
            if (core.Length == 0) return raw; // only wildcards: nothing to hide
            var trail = value.Length - value.TrimEnd('%').Length;
            if (lead > 0 || trail > 0)
            {
                var parts = new List<string>();
                if (lead > 0) parts.Add($"'{new string('%', lead)}'");
                parts.Add(Name(raw));
                if (trail > 0) parts.Add($"'{new string('%', trail)}'");
                // In parentheses when a cast follows, so it reads as applying to the whole pattern.
                var joined = string.Join(" || ", parts);
                return cast ? $"({joined})" : joined + " /* string */";
            }
        }
        return Name(raw) + (typed ? "" : " /* string */");
    }

    private string Name(string raw)
    {
        if (!_names.TryGetValue(raw, out var name)) _names[raw] = name = $"@v{_names.Count + 1}";
        return name;
    }

    private static SqlToken? Significant(IReadOnlyList<SqlToken> tokens, int i, int step)
    {
        for (var j = i + step; j >= 0 && j < tokens.Count; j += step)
            if (tokens[j].Kind != SqlTokenKind.Comment) return tokens[j];
        return null;
    }
}
