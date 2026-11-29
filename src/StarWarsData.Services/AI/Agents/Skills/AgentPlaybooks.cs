using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace StarWarsData.Services.AI.Agents;

/// <summary>How an agent receives its playbooks (<c>Settings.AskPlaybookMode</c> / <c>CopilotPlaybookMode</c>).</summary>
public enum AgentPlaybookMode
{
    /// <summary>No playbooks: the core prompt and the tool descriptions only.</summary>
    Off,

    /// <summary>Every playbook is appended to the system prompt (no extra tool, no extra model call, more tokens per call).</summary>
    Inline,

    /// <summary>
    /// Agent Skills (<see cref="AgentSkillsProvider"/>): only each playbook's name and description
    /// are in the prompt; the model fetches the one it needs with <c>load_skill</c>.
    /// </summary>
    Skills,
}

/// <summary>One per-intent playbook: the steps for a kind of request (charts, family trees, page control …).</summary>
/// <param name="Agent"><see cref="AgentPlaybooks.Ask"/> or <see cref="AgentPlaybooks.Copilot"/> — the folder the file lives in.</param>
/// <param name="Name">Skill name: lower-case letters, digits and hyphens.</param>
/// <param name="Description">When to use it. This is all the model sees until it loads the playbook.</param>
/// <param name="Instructions">The playbook body (markdown).</param>
public sealed record AgentPlaybook(string Agent, string Name, string Description, string Instructions);

/// <summary>
/// The agents' per-intent playbooks (spec 046 FR-6). Each playbook is one markdown file under
/// <c>AI/Agents/Skills/&lt;agent&gt;/</c> with <c>name</c> / <c>description</c> frontmatter, embedded
/// in this assembly — adding a playbook is adding a file (see <c>eng/docs/agent-prompts-and-playbooks.md</c>).
///
/// <para>
/// The core prompts (<see cref="AgentPrompts"/>) hold what applies to every turn. A playbook
/// holds the steps for ONE kind of request, so it only costs tokens — or, as a skill, one
/// <c>load_skill</c> round trip — when that kind of request arrives.
/// </para>
/// </summary>
public static class AgentPlaybooks
{
    public const string Ask = "ask";
    public const string Copilot = "copilot";

    /// <summary>Logical-name prefix of the embedded playbook files (see the Services project file).</summary>
    internal const string ResourcePrefix = "AgentSkills/";

    /// <summary>
    /// Replaces the framework's default skills prompt, which also explains <c>read_skill_resource</c>
    /// and <c>run_skill_script</c> — tools our playbooks never need (they carry no resources or scripts).
    /// </summary>
    internal const string SkillsPromptTemplate = """

        PLAYBOOKS
        These kinds of request have a playbook with the exact steps. When the request is one of
        them, call load_skill with its name before anything else, once, then follow it. A playbook
        loaded earlier in this conversation still applies — do not load it again.
        <playbooks>
        {skills}
        </playbooks>
        """;

    static readonly ConcurrentDictionary<string, IReadOnlyList<AgentPlaybook>> s_byAgent = new(StringComparer.Ordinal);

    /// <summary>The playbooks of one agent, ordered by name.</summary>
    public static IReadOnlyList<AgentPlaybook> For(string agent) => s_byAgent.GetOrAdd(agent, static a => Load(typeof(AgentPlaybooks).Assembly, a));

    /// <summary>Parses a settings value; anything unrecognised (or empty) is <paramref name="fallback"/>.</summary>
    public static AgentPlaybookMode ParseMode(string? value, AgentPlaybookMode fallback) => Enum.TryParse<AgentPlaybookMode>(value?.Trim(), ignoreCase: true, out var mode) ? mode : fallback;

    /// <summary>
    /// The Agent Skills provider for one agent, or null when it has no playbooks. Approval is
    /// disabled on all three skill tools: AG-UI hosting would surface an approval request to a
    /// browser that cannot answer it (spec 046 research, Part 2).
    /// </summary>
    public static AgentSkillsProvider? CreateSkillsProvider(string agent, ILoggerFactory? loggerFactory = null)
    {
        var playbooks = For(agent);
        if (playbooks.Count == 0)
            return null;

        var skills = playbooks.Select(p => (AgentSkill)new AgentInlineSkill(p.Name, p.Description, p.Instructions)).ToList();
        var options = new AgentSkillsProviderOptions
        {
            SkillsInstructionPrompt = SkillsPromptTemplate,
            DisableLoadSkillApproval = true,
            DisableReadSkillResourceApproval = true,
            DisableRunSkillScriptApproval = true,
        };
        return new AgentSkillsProvider(skills, options, loggerFactory);
    }

    /// <summary>All of an agent's playbooks as one prompt section (<see cref="AgentPlaybookMode.Inline"/>); empty when it has none.</summary>
    public static string InlineSection(string agent)
    {
        var playbooks = For(agent);
        if (playbooks.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine("PLAYBOOKS");
        sb.AppendLine("Step-by-step guidance for particular kinds of request. Follow the one that matches; ignore the rest.");
        foreach (var playbook in playbooks)
        {
            sb.AppendLine();
            sb.Append("## ").Append(playbook.Name).Append(" — ").AppendLine(playbook.Description);
            sb.AppendLine(playbook.Instructions);
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Drops <c>read_skill_resource</c> and <c>run_skill_script</c> from a tool list. The skills
    /// provider always adds them, but no playbook has a resource or a script, so they would only
    /// cost schema tokens and invite pointless calls. Remove this filter when a playbook gains one.
    /// </summary>
    public static IList<AITool>? WithoutUnusedSkillTools(IList<AITool>? tools) => tools is null || !tools.Any(IsUnusedSkillTool) ? tools : [.. tools.Where(t => !IsUnusedSkillTool(t))];

    static bool IsUnusedSkillTool(AITool tool) => tool.Name is AgentSkillsProvider.ReadSkillResourceToolName or AgentSkillsProvider.RunSkillScriptToolName;

    // ── Loading ──────────────────────────────────────────────────────────

    internal static IReadOnlyList<AgentPlaybook> Load(Assembly assembly, string agent)
    {
        var prefix = ResourcePrefix + agent + "/";
        var playbooks = new List<AgentPlaybook>();
        foreach (var resource in assembly.GetManifestResourceNames())
        {
            var logical = resource.Replace('\\', '/');
            if (!logical.StartsWith(prefix, StringComparison.Ordinal) || !logical.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                continue;
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            playbooks.Add(Parse(agent, logical[prefix.Length..^3], reader.ReadToEnd()));
        }
        return [.. playbooks.OrderBy(p => p.Name, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Parses one playbook file: a <c>---</c> fenced frontmatter block with <c>name:</c> and
    /// <c>description:</c> (one line each), then the markdown body. The name must equal the file
    /// name so a playbook can be found from its skill name.
    /// </summary>
    internal static AgentPlaybook Parse(string agent, string fileName, string content)
    {
        var text = content.Replace("\r\n", "\n").TrimStart('﻿', '\n', ' ');
        if (!text.StartsWith("---\n", StringComparison.Ordinal))
            throw new FormatException($"Playbook '{agent}/{fileName}.md' must start with a '---' frontmatter block.");
        var end = text.IndexOf("\n---\n", 3, StringComparison.Ordinal);
        if (end < 0)
            throw new FormatException($"Playbook '{agent}/{fileName}.md' has no closing '---' after its frontmatter.");

        string? name = null;
        string? description = null;
        foreach (var line in text[4..end].Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0)
                continue;
            var value = line[(colon + 1)..].Trim();
            switch (line[..colon].Trim())
            {
                case "name":
                    name = value;
                    break;
                case "description":
                    description = value;
                    break;
            }
        }

        var body = text[(end + 5)..].Trim();
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(description) || body.Length == 0)
            throw new FormatException($"Playbook '{agent}/{fileName}.md' needs a name, a description and a body.");
        if (!string.Equals(name, fileName, StringComparison.Ordinal))
            throw new FormatException($"Playbook '{agent}/{fileName}.md' declares name '{name}'; the name must match the file name.");
        return new AgentPlaybook(agent, name, description, body);
    }
}

public static class AgentPlaybookChatClientExtensions
{
    /// <summary>
    /// Hides the skill tools no playbook can use (<see cref="AgentPlaybooks.WithoutUnusedSkillTools"/>).
    /// Add it ABOVE <c>UseFunctionInvocation</c> so neither the tool loop nor the model sees them.
    /// A no-op when the agent has no skills provider.
    /// </summary>
    public static ChatClientBuilder UseAgentPlaybookTools(this ChatClientBuilder builder) => builder.ConfigureOptions(options => options.Tools = AgentPlaybooks.WithoutUnusedSkillTools(options.Tools));
}
