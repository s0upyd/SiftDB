namespace SiftDB.Engine;

/// <summary>
/// Paste a list as SQL (design section 14, F11). The UI has already pasted the text as it was; it asks whether that text
/// is a list worth offering in other forms, and replaces it only if the user picks one. No answer means no offer.
/// </summary>
public sealed partial class EngineHost
{
    private void PasteList(int id, int connectionId, string text, int start, int end)
    {
        if (!_connections.TryGetValue(connectionId, out var state)) { Error(id, "Unknown connection"); return; }
        var offer = ListPaste.Offer(text, start, end, state.Provider, state.Schema, CurrentSettings.Format);
        Event(new { type = "pasteList", replyTo = id, offer });
    }
}
