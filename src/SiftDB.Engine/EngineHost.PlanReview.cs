using System.Text.Json;
using SiftDB.Abstractions;

namespace SiftDB.Engine;

/// <summary>
/// "Copy for AI" on a plan tab (design section 14, F21). The UI sends back what its plan tab holds (the statement as it
/// ran, the plan's text, whether it was analysed, and the tables it names); the engine formats the statement, describes
/// the tables on a connection of their own (the session is never touched), hides values if asked, and answers with the
/// text for the clipboard.
/// </summary>
public sealed partial class EngineHost
{
    private async Task PlanReviewAsync(int id, int connectionId, JsonElement root)
    {
        if (!_connections.TryGetValue(connectionId, out var state)) { Error(id, "Unknown connection"); return; }
        var provider = state.Provider;
        var sql = root.GetProperty("sql").GetString()!.Trim().TrimEnd(';').TrimEnd();
        var planText = root.GetProperty("text").GetString()!;
        var analyzed = root.TryGetProperty("analyzed", out var a) && a.ValueKind == JsonValueKind.True;
        var hide = !root.TryGetProperty("hideValues", out var h) || h.ValueKind != JsonValueKind.False;

        var tables = new List<PlanReviewTable>();
        if (root.TryGetProperty("tables", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var t in list.EnumerateArray())
            {
                var name = t.GetProperty("name").GetString()!;
                var schema = OptionalString(t, "schema") ?? SchemaOf(state.Schema, name);
                if (schema is null) continue;
                tables.Add(await DescribeForReviewAsync(state, schema, name));
            }

        var text = PlanReview.Build(provider.DisplayName, FormatForReview(provider, sql), planText, analyzed, tables, provider.Parser, hide);
        Event(new { type = "planReview", replyTo = id, text });
    }

    /// <summary>The schema holding a table the plan named without one: the first in the schema cache.</summary>
    private static string? SchemaOf(DatabaseSchema? schema, string name) =>
        schema?.Schemas.FirstOrDefault(s => s.Relations.Any(r => r.Name == name))?.Name;

    /// <summary>A table's CREATE script and size. Whatever the provider can't give is left out, never an error.</summary>
    private static async Task<PlanReviewTable> DescribeForReviewAsync(ConnectionState state, string schema, string name)
    {
        var policy = state.Provider.Identifiers;
        var label = (state.Provider.WritesSchemaNames ? policy.Quote(schema) + "." : "") + policy.Quote(name);
        string? script = null;
        RelationDetail? detail = null;
        try { script = await state.Connection.ScriptAsync(new ObjectRef(ObjectKind.Relation, schema, name), create: true, CancellationToken.None); }
        catch (Exception) { /* no script: the plan alone still helps */ }
        try { detail = await state.Connection.DescribeRelationAsync(schema, name, CancellationToken.None); }
        catch (Exception) { /* no size */ }
        return new PlanReviewTable(label, script, detail?.EstimatedRows, detail?.TotalBytes);
    }

    /// <summary>Format SQL's layout (F7) when the provider can check it keeps the meaning; otherwise the statement as it ran.</summary>
    private string FormatForReview(IDatabaseProvider provider, string sql)
    {
        if (provider.SameMeaning(sql, sql) is not true || provider.Parser.Validate(sql) is not null) return sql;
        var tokens = provider.Parser.Tokenize(sql);
        var result = SqlFormatter.Format(sql, tokens, CurrentSettings.Format);
        return SqlFormatter.SameTokens(sql, tokens, result, provider.Parser.Tokenize(result)) && provider.SameMeaning(sql, result) == true
            ? result : sql;
    }
}
