using System.Text.RegularExpressions;

namespace StarWarsData.Frontend.Services;

/// <summary>
/// Pure helpers for the bracketed metadata envelope the chat surfaces (/ask and the
/// SP-4 copilot sidebar) prepend to the outgoing user message:
/// <c>[CONTINUITY: …] [PREFER: …] [PAGE: …][SUBJECT: …][FACETS: …] [SELECTION: "…"] [EFFORT: high]</c>.
/// <para>
/// The envelope is wire-only: both components render and persist the raw prompt
/// (<c>_conversation</c> / <c>ChatSessionMessage.Content</c>) and only the M.E.AI
/// <c>_chatMessages</c> list carries the enveloped text. <see cref="Strip"/> is the
/// defensive inverse for any path that might receive enveloped text back
/// (e.g. replaying a saved session).
/// </para>
/// <para>
/// The <c>[EFFORT:]</c> tag is a <em>request</em>, never an entitlement — the server parses,
/// allow-lists and clamps it (issue #42 §3). Omitting the tag means "server default".
/// </para>
/// </summary>
public static partial class ChatEnvelope
{
    /// <summary>The only effort tag the UI ever sends ("Think harder" on).</summary>
    public const string EffortHighTag = "[EFFORT: high]";

    /// <summary>
    /// Joins an already-built envelope prefix, the optional effort tag and the user's
    /// prompt into the wire message. When <paramref name="thinkHarder"/> is false no
    /// effort tag is emitted, so the server applies its default effort.
    /// </summary>
    public static string Compose(string envelopePrefix, string userPrompt, bool thinkHarder)
    {
        var prefix = envelopePrefix.TrimEnd();
        if (thinkHarder)
            prefix = prefix.Length == 0 ? EffortHighTag : $"{prefix} {EffortHighTag}";
        return prefix.Length == 0 ? userPrompt : $"{prefix} {userPrompt}";
    }

    /// <summary>
    /// Removes any leading envelope tags (CONTINUITY, PREFER, PAGE, SUBJECT, FACETS,
    /// SELECTION, EFFORT) so the text can be shown to the user or used as a session
    /// title. Tags appearing after the prompt starts are left untouched.
    /// </summary>
    public static string Strip(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return text ?? "";
        return LeadingEnvelopeRegex().Replace(text, "");
    }

    // One or more leading [KEY: value] tags, tolerating the escaped `\]` / `\"` the
    // sidebar writes inside [SELECTION: "…"], plus the whitespace that separates them.
    [GeneratedRegex(@"^\s*(?:\[(?:CONTINUITY|PREFER|PAGE|SUBJECT|FACETS|SELECTION|EFFORT):(?:\\.|[^\]\\])*\]\s*)+", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingEnvelopeRegex();
}

/// <summary>
/// Availability rule for the "Think harder" control on /ask and the SP-4 sidebar.
/// <para>
/// Single switch point: today availability is derived client-side from auth state
/// (BYOK keys can only be stored by signed-in users, so "signed in" covers
/// "signed in or BYOK"). When the server exposes <c>thinkHarderAvailable</c>, pass it as
/// <paramref name="serverAvailable"/> and it takes precedence. The UI is never the
/// enforcement point — the server clamps effort for anonymous requests regardless.
/// </para>
/// </summary>
public static class ThinkHarder
{
    public const string Label = "Think harder";
    public const string OnTooltip = "Think harder is on — slower, more thorough answers. Click to turn off.";
    public const string OffTooltip = "Think harder — slower, more thorough answers";
    public const string UnavailableTooltip = "Sign in (or add your own OpenAI key) to use Think harder";

    public static bool IsAvailable(bool isAuthenticated, bool? serverAvailable = null) => serverAvailable ?? isAuthenticated;

    public static string Tooltip(bool available, bool enabled) =>
        !available ? UnavailableTooltip
        : enabled ? OnTooltip
        : OffTooltip;
}
