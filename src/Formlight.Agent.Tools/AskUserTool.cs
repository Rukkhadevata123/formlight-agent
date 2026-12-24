using System.Collections.Immutable;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Formlight.Agent.Core;

namespace Formlight.Agent.Tools;

/// <summary>Register a question without holding a model stream open for input.</summary>
public sealed class AskUserTool(ConversationTurn turn, Func<string, string> redact) : IAgentTool
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false
    };
    private sealed record Input(string Question, ImmutableArray<string> Options, bool Blocking);

    /// <inheritdoc/>
    public ToolDefinition Definition { get; } = new("ask_user",
        "Register a question for the user. Use empty options for free text. Blocking questions end the turn at a safe boundary; otherwise continue only independent work. Registration is not an answer or permission.",
        JsonDocument.Parse("""
        {"type":"object","required":["question","options","blocking"],"additionalProperties":false,"properties":{"question":{"type":"string"},"options":{"type":"array","items":{"type":"string"}},"blocking":{"type":"boolean"}}}
        """).RootElement.Clone());

    /// <inheritdoc/>
    public ToolOperation Prepare(ToolContext context, JsonElement arguments)
    {
        var input = arguments.Deserialize<Input>(Json)!;
        try { HumanQuestion.Validate(input.Question, input.Options); }
        catch (InvalidDataException error) { throw new ToolArgumentException("question", error.Message); }
        return (call, token) =>
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var item = turn.AskUser(context.TurnId, call.Id, redact(input.Question), [.. input.Options.Select(redact)], input.Blocking);
                return Task.FromResult(new ToolResult(ToolStatus.Completed, JsonSerializer.Serialize(new
                {
                    callId = Guid.NewGuid(),
                    outcome = "Completed",
                    cleanup = "Complete",
                    data = item
                }, Json)));
            }
            catch (InvalidDataException error)
            {
                return Task.FromResult(new ToolResult(ToolStatus.Failed, error.Message));
            }
        };
    }
}
