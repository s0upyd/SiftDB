using System.Text;
using System.Text.RegularExpressions;
using SiftDB.Abstractions;

namespace SiftDB.Engine;

/// <summary>One way to write a pasted list: what replaces the pasted text.</summary>
/// <param name="Id">in, array, values or rows.</param>
/// <param name="WithDuplicates">The same with the duplicates kept, when there were any; else null.</param>
public sealed record PasteChoice(string Id, string Label, string Text, string? WithDuplicates);

/// <param name="Count">Values (one column) or rows (several), duplicates removed.</param>
/// <param name="Notes">Things worth saying: a NULL kept as text, a list long enough to slow planning.</param>
public sealed record PasteOffer(int Count, int Columns, int Duplicates, IReadOnlyList<PasteChoice> Choices, IReadOnlyList<string> Notes);

/// <summary>
/// Paste a list as SQL (design section 14, F11). Text pasted into a sheet that holds two or more values (one per line,
/// tab-separated cells copied from a spreadsheet, or one line separated by commas) and doesn't look like SQL is offered
/// as an IN list, an ARRAY, VALUES rows or, for several columns, a row IN. Quoting follows the column the list goes
/// next to when the SQL before the cursor names one (<c>where id in (</c>, <c>= any(</c>), else the values themselves.
/// Provider-neutral: the dialect's tokens, schema and <see cref="DialectRules"/> decide.
/// </summary>
public static class ListPaste
{
    /// <summary>Above this many values an IN list slows planning: VALUES rows are offered first.</summary>
    public const int LongList = 1000;

    /// <summary>Pastes larger than this are left alone.</summary>
    public const int MaxLength = 5_000_000;

    private static readonly Regex Numeric = new(@"^[+-]?(\d+(\.\d*)?|\.\d+)([eE][+-]?\d+)?$", RegexOptions.CultureInvariant);
    private static readonly Regex LeadingZero = new(@"^[+-]?0\d", RegexOptions.CultureInvariant);
    private static readonly Regex NameLike = new(@"^[A-Za-z_""][\w$.""]*$", RegexOptions.CultureInvariant);

    /// <summary>A number SQL can take unquoted. A leading zero (a zip code, an account number) is text: quoting keeps it.</summary>
    public static bool IsNumber(string v) => Numeric.IsMatch(v) && !LeadingZero.IsMatch(v);

    private enum Where { None, AfterIn, InsideIn, InsideAny }

    /// <summary>What the SQL just before the cursor says about the list: where it goes, and the columns it goes next to.</summary>
    private sealed record Context(Where Where, List<(string? Qualifier, Ident Name)> Columns);

    /// <param name="sheet">The sheet's text, the paste included; <paramref name="start"/>..<paramref name="end"/> is what was pasted.</param>
    public static PasteOffer? Offer(string sheet, int start, int end, IDatabaseProvider provider, DatabaseSchema? schema, FormatOptions format)
    {
        if (start < 0 || end > sheet.Length || end - start < 3 || end - start > MaxLength) return null;
        var pasted = sheet[start..end];
        var parser = provider.Parser;
        var rows = Parse(pasted, out var weak, out var quotedInSource);
        if (rows is null || rows.Count < 2 && rows.FirstOrDefault()?.Count is not > 1) return null;
        if (LooksLikeSql(pasted, rows, parser)) return null;

        var ctx = ContextBefore(sheet, start, parser);
        if (rows.Count == 1) rows = rows[0].Select(v => new List<string> { v }).ToList(); // one row across: a list of values
        // One line split at commas is a weak sign: "id, name" is more likely a select list than values.
        if (weak && ctx.Where == Where.None && !quotedInSource && rows.All(r => NameLike.IsMatch(r[0]) && !IsNumber(r[0]))) return null;
        if (weak && rows.Any(r => r[0].Contains('(') || r[0].Contains(')'))) return null;
        var columns = rows.Max(r => r.Count);
        foreach (var r in rows) while (r.Count < columns) r.Add("");

        var dialect = provider.Dialect;
        if (columns > 1 && !dialect.ArraysAndValueRows) return null;

        var types = ColumnTypes(sheet, start, ctx, columns, provider, schema);
        var literalRows = rows.Select(r => r.Select((v, c) => Literal(v, c, rows, types)).ToList()).ToList();

        var unique = new List<List<string>>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in literalRows) if (seen.Add(string.Join('\u0001', r))) unique.Add(r);
        var duplicates = literalRows.Count - unique.Count;

        var (firstColumn, indent) = Layout(sheet, start, format);
        string Build(Func<List<List<string>>, string> make) => make(unique);
        string? BuildAll(Func<List<List<string>>, string> make) => duplicates > 0 ? make(literalRows) : null;
        PasteChoice Choice(string id, string label, Func<List<List<string>>, string> make) => new(id, label, Build(make), BuildAll(make));

        List<string> names = columns == 1
            ? [ctx.Columns.Count == 1 ? ctx.Columns[0].Name.Raw : "value"]
            : Enumerable.Range(0, columns).Select(c => ctx.Columns.Count == columns ? ctx.Columns[c].Name.Raw : $"col{c + 1}").ToList();
        var inside = ctx.Where == Where.InsideIn;
        string Wrap(List<string> items, int prefix) => Join(items, firstColumn + prefix, indent, format.LineWidth);

        var choices = new List<PasteChoice>();
        if (columns == 1)
        {
            var (open, close) = dialect.InListInBrackets ? ("[", "]") : ("(", ")");
            var inList = Choice("in", $"IN list ({Count(unique.Count)} values)",
                u => inside ? Wrap(u.Select(r => r[0]).ToList(), 0) : open + Wrap(u.Select(r => r[0]).ToList(), 1) + close);
            choices.Add(inList);
            if (dialect.ArraysAndValueRows)
            {
                if (!inside)
                {
                    var array = Choice("array", "ARRAY", u => "ARRAY[" + Wrap(u.Select(r => r[0]).ToList(), 6) + "]");
                    choices.Insert(ctx.Where == Where.InsideAny ? 0 : 1, array);
                }
                if (ctx.Where != Where.InsideAny) choices.Add(ValuesChoice(inside, names, Wrap));
            }
        }
        else
        {
            choices.Add(Choice("rows", $"Row IN ({Count(unique.Count)} rows of {columns})",
                u => inside ? Wrap(Tuples(u), 0) : "(" + Wrap(Tuples(u), 1) + ")"));
            choices.Add(ValuesChoice(inside, names, Wrap));
        }

        var notes = new List<string>();
        if (unique.Count > LongList && dialect.ArraysAndValueRows && choices.FirstOrDefault(c => c.Id == "values") is { } v)
        {
            choices.Remove(v);
            choices.Insert(0, v);
            notes.Add($"{Count(unique.Count)} values: a long IN list slows planning. VALUES rows, joined or after IN, are usually faster.");
        }
        if (rows.Any(r => r.Any(x => x.Equals("null", StringComparison.OrdinalIgnoreCase))))
            notes.Add("NULL is kept as the text 'NULL'. If you meant NULL: IN never matches NULL, use IS NULL.");
        return new PasteOffer(unique.Count, columns, duplicates, choices, notes);

        PasteChoice ValuesChoice(bool insideIn, List<string> cols, Func<List<string>, int, string> wrap)
        {
            const string head = "(VALUES ";
            return Choice("values", "VALUES rows", u => insideIn
                ? "VALUES " + wrap(Tuples(u), 7)
                : head + wrap(Tuples(u), head.Length) + $") AS v({string.Join(", ", cols)})");
        }
    }

    private static List<string> Tuples(List<List<string>> rows) => rows.Select(r => "(" + string.Join(", ", r) + ")").ToList();

    private static string Count(int n) => n.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

    // ---- reading the paste ------------------------------------------------------------------------------------------

    /// <summary>
    /// The values, as rows of cells: several lines (cells split at tabs when there are any), or one line split at tabs or
    /// else commas (<paramref name="weak"/>). Values are trimmed and lose quotes they already had; empty lines are dropped.
    /// </summary>
    internal static List<List<string>>? Parse(string pasted, out bool weak, out bool quotedInSource)
    {
        weak = false;
        quotedInSource = false;
        var text = pasted.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = text.Split('\n').Select(l => l.Trim(' ')).Where(l => l.Trim().Length > 0).ToList();
        if (lines.Count == 0) return null;

        var quoted = false;
        string Clean(string s)
        {
            s = s.Trim();
            if (s.Length >= 2 && s[0] == '\'' && s[^1] == '\'') { quoted = true; return s[1..^1].Replace("''", "'"); }
            if (s.Length >= 2 && s[0] == '"' && s[^1] == '"') { quoted = true; return s[1..^1].Replace("\"\"", "\""); }
            return s;
        }

        List<List<string>> rows;
        if (lines.Count >= 2)
        {
            rows = lines.Any(l => l.Contains('\t'))
                ? lines.Select(l => l.Split('\t').Select(Clean).ToList()).Where(r => r.Any(c => c.Length > 0)).ToList()
                : lines.Select(l => new List<string> { Clean(l.Trim().TrimEnd(',').TrimEnd()) }).Where(r => r[0].Length > 0).ToList();
        }
        else
        {
            var line = lines[0].Trim();
            weak = !line.Contains('\t');
            var cells = weak ? SplitCommas(line) : line.Split('\t').ToList();
            rows = [cells.Select(Clean).Where(c => c.Length > 0).ToList()];
            if (rows[0].Count < 2) return null;
        }
        quotedInSource = quoted;
        return rows.Count == 0 ? null : rows;
    }

    /// <summary>Splits at commas outside single or double quotes, so <c>'a, b', 'c'</c> is two values.</summary>
    private static List<string> SplitCommas(string line)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        char? quote = null;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (quote is { } q)
            {
                sb.Append(ch);
                if (ch == q) { if (i + 1 < line.Length && line[i + 1] == q) sb.Append(line[++i]); else quote = null; }
            }
            else if (ch is '\'' or '"') { quote = ch; sb.Append(ch); }
            else if (ch == ',') { parts.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(ch);
        }
        parts.Add(sb.ToString());
        return parts;
    }

    /// <summary>A semicolon, or a value that reads as SQL (two or more tokens with a reserved word: "select a", "x from t").</summary>
    private static bool LooksLikeSql(string pasted, List<List<string>> rows, ISqlParser parser)
    {
        if (pasted.Contains(';')) return true;
        foreach (var v in rows.SelectMany(r => r).Take(200))
        {
            if (v.Length > 500) return true;
            var tokens = parser.Tokenize(v);
            if (tokens.Count >= 2 && tokens.Any(t => t.Kind == SqlTokenKind.Keyword && t.Keyword == KeywordClass.Reserved)) return true;
        }
        return false;
    }

    // ---- the SQL around it ------------------------------------------------------------------------------------------

    /// <summary>Reads backwards from the paste: <c>in (</c>, <c>in [</c>, <c>= any(</c>, <c>in</c>, and the column(s) before.</summary>
    private static Context ContextBefore(string sheet, int start, ISqlParser parser)
    {
        var before = sheet[..start];
        var st = parser.Tokenize(before).Where(t => t.Kind != SqlTokenKind.Comment).ToList();
        string T(int i) => i >= 0 && i < st.Count ? before.Substring(st[i].Start, st[i].Length) : "";
        bool Word(int i, string w) => i >= 0 && T(i).Equals(w, StringComparison.OrdinalIgnoreCase);

        var n = st.Count - 1;
        Where where;
        int columnEnd;
        if ((T(n) == "(" || T(n) == "[") && Word(n - 1, "in")) { where = Where.InsideIn; columnEnd = n - 2; }
        else if (T(n) == "(" && (Word(n - 1, "any") || Word(n - 1, "some")) && n >= 2 && st[n - 2].Kind == SqlTokenKind.Operator)
        { where = Where.InsideAny; columnEnd = n - 3; }
        else if (Word(n, "in")) { where = Where.AfterIn; columnEnd = n - 1; }
        else return new Context(Where.None, []);

        if (Word(columnEnd, "not")) columnEnd--;
        var cols = new List<(string?, Ident)>();
        if (T(columnEnd) == ")")
        {
            // A row IN: (a, b.c) in (
            var i = columnEnd - 1;
            var names = new List<(string?, Ident)>();
            while (i >= 0)
            {
                var (col, next) = ColumnBack(st, before, i);
                if (col is null) return new Context(where, []);
                names.Insert(0, col.Value);
                if (T(next) == ",") { i = next - 1; continue; }
                if (T(next) == "(") break;
                return new Context(where, []);
            }
            cols = names;
        }
        else if (ColumnBack(st, before, columnEnd).Column is { } one) cols.Add(one);
        return new Context(where, cols);
    }

    /// <summary>A column written as <c>name</c> or <c>qualifier.name</c> ending at token <paramref name="i"/>; returns the token before it.</summary>
    private static ((string?, Ident)? Column, int Next) ColumnBack(List<SqlToken> st, string text, int i)
    {
        if (i < 0 || !ScopeAnalyzer.IsName(st[i])) return (null, i);
        var name = Ident.From(st[i], text);
        if (i >= 2 && ScopeAnalyzer.IsPunct(st[i - 1], text, '.') && ScopeAnalyzer.IsName(st[i - 2]))
            return ((Ident.From(st[i - 2], text).Name, name), i - 3);
        return ((null, name), i - 1);
    }

    /// <summary>Each column's generic type, when the statement's tables (from the schema cache) say; else null.</summary>
    private static GenericType?[] ColumnTypes(string sheet, int start, Context ctx, int columns, IDatabaseProvider provider, DatabaseSchema? schema)
    {
        var types = new GenericType?[columns];
        if (schema is null || ctx.Columns.Count != columns) return types;
        var ranges = StatementSplitter.For(provider.Parser).Split(sheet);
        if (!ranges.Any(r => r.Start <= start)) return types;
        var range = ranges.Last(r => r.Start <= start);
        var statement = sheet.Substring(range.Start, Math.Max(range.Length, Math.Min(sheet.Length, start) - range.Start));
        var tokens = provider.Parser.Tokenize(statement).Where(t => t.Kind != SqlTokenKind.Comment).ToList();
        var scope = ScopeAnalyzer.Analyze(schema, provider.Identifiers, tokens, statement).Entries;
        for (var c = 0; c < columns; c++)
        {
            var (qualifier, name) = ctx.Columns[c];
            var meaning = name.Meaning(provider.Identifiers);
            foreach (var e in scope.Where(e => e.Rel is not null))
            {
                if (qualifier is not null && !string.Equals(qualifier, (e.AliasId ?? e.NameId).Name, StringComparison.OrdinalIgnoreCase)) continue;
                var col = e.Rel!.Columns.FirstOrDefault(x => x.Name == meaning)
                          ?? e.Rel.Columns.FirstOrDefault(x => string.Equals(x.Name, name.Name, StringComparison.OrdinalIgnoreCase));
                if (col is null) continue;
                types[c] = provider.GenericTypeOf(col.DataType);
                break;
            }
        }
        return types;
    }

    // ---- writing it -------------------------------------------------------------------------------------------------

    /// <summary>
    /// A value as SQL. Next to a numeric column, numbers stay bare; next to any other known column, everything is quoted;
    /// with no column, bare only if every value in that column is a number. An empty cell is NULL.
    /// </summary>
    private static string Literal(string v, int column, List<List<string>> rows, GenericType?[] types)
    {
        if (v.Length == 0) return "NULL";
        var bare = types[column] switch
        {
            GenericType.Integer or GenericType.Decimal => Numeric.IsMatch(v), // next to a number column, 007 means 7
            null => rows.All(r => r[column].Length == 0 || IsNumber(r[column])),
            _ => false,
        };
        return bare ? v : "'" + v.Replace("'", "''") + "'";
    }

    /// <summary>Where the paste starts on its line, and the indent for lines after the first (the line's own, one step in).</summary>
    private static (int Column, string Indent) Layout(string sheet, int start, FormatOptions format)
    {
        var lineStart = sheet.LastIndexOf('\n', Math.Max(0, start - 1)) + 1;
        if (start == 0) lineStart = 0;
        var lead = 0;
        while (lineStart + lead < start && sheet[lineStart + lead] is ' ' or '\t') lead++;
        return (start - lineStart, sheet.Substring(lineStart, lead) + new string(' ', format.Indent));
    }

    /// <summary>Items joined with ", ", starting on a new line (at <paramref name="indent"/>) when the next, with the comma or
    /// bracket after it, would pass the width.</summary>
    internal static string Join(IReadOnlyList<string> items, int column, string indent, int width)
    {
        var sb = new StringBuilder();
        var col = column;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (i > 0)
            {
                sb.Append(',');
                col++;
                if (col + 1 + item.Length + 1 > width) { sb.Append('\n').Append(indent); col = indent.Length; }
                else { sb.Append(' '); col++; }
            }
            sb.Append(item);
            col += item.Length;
        }
        return sb.ToString();
    }
}
