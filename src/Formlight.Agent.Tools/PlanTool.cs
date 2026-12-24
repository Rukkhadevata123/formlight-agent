using System.Collections.Immutable;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Formlight.Agent.Core;

namespace Formlight.Agent.Tools;

/// <summary>Updates task state only, never workspace files or verification evidence.</summary>
public sealed class PlanTool(ConversationTurn turn, Func<string, string> redact) : IAgentTool
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };
    private sealed record Input(string Goal, string Acceptance, ImmutableArray<PlanStep> Steps);

    /// <inheritdoc/>
    public ToolDefinition Definition { get; } = new("update_plan",
        "Publish the complete checklist with stable IDs. In editing, change only status and notes. Completion is model-reported, not verification.",
        JsonDocument.Parse("""
        {"type":"object","required":["goal","acceptance","steps"],"additionalProperties":false,"properties":{
          "goal":{"type":"string"},"acceptance":{"type":"string"},
          "steps":{"type":"array","items":{"type":"object","required":["id","description","status"],"additionalProperties":false,
          "properties":{"id":{"type":"string"},"description":{"type":"string"},"status":{"type":"string","enum":["Pending","InProgress","Completed","Blocked"]},"note":{"type":["string","null"]}}}}}}
        """).RootElement.Clone());

    /// <inheritdoc/>
    public ToolOperation Prepare(ToolContext context, JsonElement arguments)
    {
        var input = arguments.Deserialize<Input>(Json) ?? throw new JsonException("Missing plan.");
        try { TaskPlan.Validate(input.Goal, input.Acceptance, input.Steps); }
        catch (InvalidDataException error) { throw new ToolArgumentException("steps", error.Message); }
        if (input.Steps.Any(s => redact(s.Id) != s.Id))
            throw new ToolArgumentException("steps", "Step identifiers must not contain credentials.");
        var goal = redact(input.Goal);
        var acceptance = redact(input.Acceptance);
        var steps = input.Steps.Select(s => s with
        {
            Description = redact(s.Description),
            Note = s.Note is null ? null : redact(s.Note)
        }).ToImmutableArray();
        return (_, token) =>
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var plan = turn.UpdatePlan(context.TurnId, goal, acceptance, steps);
                return Task.FromResult(new ToolResult(ToolStatus.Completed, JsonSerializer.Serialize(new
                {
                    callId = Guid.NewGuid(),
                    outcome = "Completed",
                    cleanup = "Complete",
                    data = new
                    {
                        plan.Version,
                        plan.Goal,
                        plan.Acceptance,
                        plan.Steps,
                        plan.Status,
                        plan.RemainingRequests
                    }
                }, Json))
                {
                    Observation = new ToolObservation.Plan(plan.Version)
                });
            }
            catch (InvalidDataException error)
            {
                return Task.FromResult(new ToolResult(ToolStatus.Failed, error.Message));
            }
        };
    }
}
