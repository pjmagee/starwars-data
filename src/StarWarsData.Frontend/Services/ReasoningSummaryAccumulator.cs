using Microsoft.Extensions.AI;

namespace StarWarsData.Frontend.Services;

/// <summary>
/// Collects the reasoning <b>summary</b> text of one assistant turn from the AGUI stream
/// (issue #42). The server asks OpenAI for <c>reasoning.summary</c> only on elevated
/// ("Think harder") requests, so the only <see cref="TextReasoningContent"/> with text that
/// reaches the Frontend is that summary — the raw chain of thought is never returned by the API.
/// <para>
/// Chunks of one summary part are concatenated. A new paragraph starts for a new reasoning item
/// (a different <see cref="ChatResponseUpdate.MessageId"/>, e.g. the next tool-loop iteration) or a
/// new summary part within one item (a chunk opening with a <c>**Title**</c> while no bold run is
/// open), so separate summaries don't run together. Encrypted / empty reasoning parts are ignored.
/// </para>
/// </summary>
public sealed class ReasoningSummaryAccumulator
{
    readonly System.Text.StringBuilder _text = new();
    string? _lastMessageId;

    /// <summary>The accumulated summary so far (empty when none arrived).</summary>
    public string Text => _text.ToString();

    /// <summary>True once any summary text has arrived this turn.</summary>
    public bool HasText => _text.Length > 0;

    /// <summary>Appends any reasoning summary text in <paramref name="update"/>. Returns true when the text changed.</summary>
    public bool Append(ChatResponseUpdate update)
    {
        var changed = false;
        foreach (var content in update.Contents)
        {
            if (content is not TextReasoningContent { Text.Length: > 0 } reasoning)
                continue;

            if (_text.Length > 0 && !EndsWithBlankLine() && (update.MessageId != _lastMessageId || StartsNewPart(reasoning.Text)))
                _text.Append("\n\n");
            _text.Append(reasoning.Text);
            _lastMessageId = update.MessageId;
            changed = true;
        }
        return changed;
    }

    /// <summary>Clears state for the next turn.</summary>
    public void Reset()
    {
        _text.Clear();
        _lastMessageId = null;
    }

    // OpenAI summary parts each open with a bold title ("**Planning**\n\nbody"), and the AGUI
    // stream carries several parts under one message id with no separator. Treat a "**" at the
    // start of a chunk as a new part only when no bold run is currently open (an even number of
    // "**" so far), so a chunk that merely closes "**Title" + "**" is not split.
    bool StartsNewPart(string chunk) => chunk.StartsWith("**", StringComparison.Ordinal) && CountBoldMarkers() % 2 == 0;

    int CountBoldMarkers()
    {
        var count = 0;
        for (var i = 0; i + 1 < _text.Length; i++)
        {
            if (_text[i] == '*' && _text[i + 1] == '*')
            {
                count++;
                i++;
            }
        }
        return count;
    }

    bool EndsWithBlankLine() => _text.Length >= 2 && _text[^1] == '\n' && _text[^2] == '\n';
}
