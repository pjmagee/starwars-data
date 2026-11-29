using System.Text;

namespace StarWarsData.Services.AI.Guardrails;

/// <summary>
/// Incremental filter over the assistant text of ONE model iteration (ADR-014). Feed it
/// text deltas with <see cref="Push"/>; it returns the part that is safe to show now and
/// holds back only the span it cannot judge yet:
/// <list type="bullet">
///   <item>the start of something that may turn into leaked protocol syntax
///         (<see cref="ProtocolLeakDetector"/>) — once confirmed, that text and everything
///         after it in this iteration is dropped and <see cref="LeakDetected"/> is set;</item>
///   <item>a markdown link in progress (<c>[text](url)</c>) — once complete it is kept,
///         reduced to its text, or repointed, per <see cref="LinkVerifier"/>.</item>
/// </list>
/// Because nothing unverified is ever returned from <see cref="Push"/>, the caller can
/// forward the output straight to an AG-UI text stream — there is no "unsend".
/// <see cref="Flush"/> ends the iteration and releases whatever is still held.
/// The same class scrubs a complete string: <see cref="Scrub"/>.
/// </summary>
public sealed class AssistantTextGuard(ProtocolLeakDetector? leaks, LinkVerifier? links)
{
    /// <summary>A "[" that has not closed into a link within this many characters is not a link.</summary>
    const int MaxLinkText = 300;

    const int MaxLinkTarget = 600;

    readonly StringBuilder _pending = new();
    bool _atLineStart = true;
    char _lastReleased; // last character handed to the caller ('\0' before any)

    /// <summary>Protocol text was found; the remainder of this iteration's text was dropped.</summary>
    public bool LeakDetected { get; private set; }

    /// <summary>Marker family of the leak (<c>tool_json</c>, <c>tool_syntax</c>, <c>special_token</c>).</summary>
    public string? LeakKind { get; private set; }

    /// <summary>Links changed so far: (reason, original target, link text).</summary>
    public List<(string Reason, string Url, string Text)> LinkChanges { get; } = [];

    /// <summary>Adds a text delta and returns the text that can be shown now (possibly empty).</summary>
    public string Push(string? delta)
    {
        if (LeakDetected || string.IsNullOrEmpty(delta))
            return "";
        _pending.Append(delta);
        return Drain(final: false);
    }

    /// <summary>Ends the iteration: returns everything still held (after the final verdicts).</summary>
    public string Flush() => LeakDetected ? "" : Drain(final: true);

    /// <summary>Scrubs a complete string in one go.</summary>
    public static string Scrub(string text, ProtocolLeakDetector? leaks, LinkVerifier? links, out AssistantTextGuard guard)
    {
        guard = new AssistantTextGuard(leaks, links);
        return guard.Push(text) + guard.Flush();
    }

    string Drain(bool final)
    {
        var text = _pending.ToString();
        var output = new StringBuilder(text.Length);
        var releaseFrom = 0; // start of the text not yet copied to output
        var i = 0;

        while (i < text.Length)
        {
            var c = text[i];

            if (leaks is not null)
            {
                var probe = leaks.Probe(text, i, atLineStart: c == '{' && IsLineStart(text, i), final, _lastReleased);
                if (probe == LeakProbe.Leak)
                {
                    output.Append(text, releaseFrom, i - releaseFrom);
                    TrimDanglingJsonOpener(output);
                    LeakDetected = true;
                    LeakKind = leaks.LastKind;
                    _pending.Clear();
                    return Release(output);
                }
                if (probe == LeakProbe.NeedMore)
                    return Hold(text, output, releaseFrom, i);
            }

            if (links is not null)
            {
                // "![alt](url)": keep the "!" with the link so a stripped image leaves only its alt text.
                if (c == '!' && i + 1 == text.Length && !final)
                    return Hold(text, output, releaseFrom, i);

                if (c == '[')
                {
                    var parsed = TryParseLink(text, i, final, out var end, out var linkText, out var url);
                    if (parsed == ParseResult.NeedMore)
                        return Hold(text, output, releaseFrom, i > releaseFrom && text[i - 1] == '!' ? i - 1 : i);
                    if (parsed == ParseResult.Link)
                    {
                        var verdict = links.Verify(linkText, url);
                        if (verdict.Action != LinkAction.Keep)
                        {
                            var isImage = i > releaseFrom && text[i - 1] == '!';
                            output.Append(text, releaseFrom, (isImage ? i - 1 : i) - releaseFrom);
                            if (verdict.Action == LinkAction.Rewrite && verdict.Url is { } newUrl)
                                output.Append(isImage ? "![" : "[").Append(linkText).Append("](").Append(newUrl).Append(')');
                            else
                                output.Append(linkText);
                            LinkChanges.Add((verdict.Reason ?? "stripped", url, linkText));
                            releaseFrom = end;
                        }
                        i = end;
                        continue;
                    }
                }
            }

            i++;
        }

        output.Append(text, releaseFrom, text.Length - releaseFrom);
        _pending.Clear();
        return Release(output);
    }

    /// <summary>Releases everything before <paramref name="holdFrom"/> and keeps the rest for the next delta.</summary>
    string Hold(string text, StringBuilder output, int releaseFrom, int holdFrom)
    {
        output.Append(text, releaseFrom, holdFrom - releaseFrom);
        _pending.Clear();
        _pending.Append(text, holdFrom, text.Length - holdFrom);
        return Release(output);
    }

    string Release(StringBuilder output)
    {
        var released = output.ToString();
        if (released.Length > 0)
            _lastReleased = released[^1];
        // Track whether the NEXT character starts a line (only blanks since the last newline).
        for (var i = released.Length - 1; i >= 0; i--)
        {
            var c = released[i];
            if (c == '\n')
            {
                _atLineStart = true;
                break;
            }
            if (c is not (' ' or '\t' or '\r'))
            {
                _atLineStart = false;
                break;
            }
        }
        return released;
    }

    bool IsLineStart(string text, int index)
    {
        for (var i = index - 1; i >= 0; i--)
        {
            var c = text[i];
            if (c == '\n')
                return true;
            if (c is not (' ' or '\t' or '\r'))
                return false;
        }
        return _atLineStart;
    }

    /// <summary>"Sure. {" + leaked <c>"tool_uses":…</c> — drop the orphaned brace (and a ```json fence) left in this chunk.</summary>
    static void TrimDanglingJsonOpener(StringBuilder output)
    {
        var end = output.Length;
        while (end > 0 && char.IsWhiteSpace(output[end - 1]))
            end--;
        if (end > 0 && output[end - 1] == '{')
        {
            end--;
            while (end > 0 && char.IsWhiteSpace(output[end - 1]))
                end--;
        }
        foreach (var fence in (string[])["```json", "```"])
        {
            if (end >= fence.Length && output.ToString(end - fence.Length, fence.Length) == fence)
            {
                end -= fence.Length;
                break;
            }
        }
        output.Length = end;
    }

    enum ParseResult
    {
        NotALink,
        NeedMore,
        Link,
    }

    /// <summary>Parses <c>[text](target)</c> starting at the "[" at <paramref name="start"/>.</summary>
    static ParseResult TryParseLink(string text, int start, bool final, out int end, out string linkText, out string url)
    {
        end = start;
        linkText = url = "";
        var incomplete = final ? ParseResult.NotALink : ParseResult.NeedMore;

        var depth = 0;
        var close = -1;
        for (var j = start; j < text.Length; j++)
        {
            if (j - start > MaxLinkText)
                return ParseResult.NotALink;
            var c = text[j];
            if (c == '\\')
            {
                j++;
                continue;
            }
            if (c == '\n' && j + 1 < text.Length && text[j + 1] == '\n')
                return ParseResult.NotALink; // paragraph break — the "[" was not a link
            if (c == '[')
                depth++;
            else if (c == ']' && --depth == 0)
            {
                close = j;
                break;
            }
        }
        if (close < 0)
            return incomplete;
        if (close + 1 >= text.Length)
            return incomplete;
        if (text[close + 1] != '(')
            return ParseResult.NotALink;

        var parens = 0;
        var targetEnd = -1;
        for (var k = close + 1; k < text.Length; k++)
        {
            if (k - close > MaxLinkTarget)
                return ParseResult.NotALink;
            var c = text[k];
            if (c == '\\')
            {
                k++;
                continue;
            }
            if (c == '\n')
                return ParseResult.NotALink;
            if (c == '(')
                parens++;
            else if (c == ')' && --parens == 0)
            {
                targetEnd = k;
                break;
            }
        }
        if (targetEnd < 0)
            return incomplete;

        linkText = text[(start + 1)..close];
        url = ExtractUrl(text[(close + 2)..targetEnd]);
        end = targetEnd + 1;
        return ParseResult.Link;
    }

    /// <summary>The destination of a link target: strips <c>&lt;…&gt;</c> and an optional <c>"title"</c>.</summary>
    static string ExtractUrl(string target)
    {
        var t = target.Trim();
        if (t.StartsWith('<'))
        {
            var gt = t.IndexOf('>');
            return gt > 0 ? t[1..gt] : t[1..];
        }
        var space = t.IndexOfAny([' ', '\t']);
        return space < 0 ? t : t[..space];
    }
}
