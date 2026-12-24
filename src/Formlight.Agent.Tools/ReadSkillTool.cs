using System.Text.Json;
using Formlight.Agent.Core;

namespace Formlight.Agent.Tools;

/// <summary>Read a document from the host's turn-scoped skill index.</summary>
public delegate Task<SkillDocument?> SkillReader(string name, string file, CancellationToken token);

/// <summary>Only a scope-relative label is shared with the model.</summary>
public sealed record SkillDocument(string Source, string Content);

public static partial class WorkspaceTools
{
    private sealed record SkillQuery(string Name, string File = "SKILL.md");

    private sealed class ReadSkillTool(SkillReader read, IReadOnlySet<string>? opened) : IAgentTool
    {
        public ToolDefinition Definition { get; } = new("read_skill",
            """
            Copy the bare name from the skill index. For build (project), use {"name":"build"}.
            Read SKILL.md first (default). In a later batch, set file to a referenced .md or .txt
            relative to that skill, e.g. references/build.md. No scripts are run.
            """, Schema<SkillQuery>(), ParallelReadOnly: true);

        public ToolOperation Prepare(ToolContext context, JsonElement arguments)
        {
            var query = arguments.Deserialize<SkillQuery>(Arguments)!;
            return async (_, token) =>
            {
                if (query.File != "SKILL.md" && opened?.Contains(query.Name) != true && !Opened(context, query.Name))
                    return new(ToolStatus.Failed, "Read the indexed SKILL.md first.");
                var doc = await read(query.Name, query.File, token);
                if (doc is null)
                    return new(ToolStatus.Failed, "Unknown skill or unavailable document. Use the current index.");
                var id = Guid.NewGuid();
                return new(ToolStatus.Completed, JsonSerializer.Serialize(new
                {
                    callId = id,
                    outcome = "Completed",
                    cleanup = "Complete",
                    data = new { doc.Source, doc.Content }
                }, ToolJson))
                {
                    OutputId = id,
                    SkillSource = doc.Source,
                    Observation = new ToolObservation.Read(doc.Source, 1, null, doc.Content.GetHashCode(StringComparison.Ordinal))
                };
            };
        }

        private static bool Opened(ToolContext context, string name)
        {
            // A referenced file may itself be named SKILL.md. Check the original, validated selection.
            return context.History.SelectMany(s => s.Exchanges).Any(e =>
                e.Call.Name == "read_skill" && e.Result.Status == ToolStatus.Completed &&
                JsonSerializer.Deserialize<SkillQuery>(e.Call.Arguments, Arguments) == new SkillQuery(name));
        }
    }
}
