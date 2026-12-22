using System.Text.Json;
using Formlight.Agent.Core;
using ModelContextProtocol.Protocol;

namespace Formlight.Agent.Tools;

internal static class MiniMcpResults
{
    private static readonly JsonSerializerOptions Payload = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false
    };

    internal static WorkspaceResult<T> Decode<T>(CallToolResult reply, WorkspaceTarget target) where T : class
    {
        if (reply.IsError == true)
        {
            var meta = reply.Meta;
            var reason = meta?["minimcp/outcome"]?.GetValue<string>();
            var cleanup = meta?["minimcp/cleanup"]?.GetValue<string>();
            var id = meta?["minimcp/callId"]?.GetValue<Guid>();
            var message = reply.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text;
            var status = reason switch
            {
                "Cancelled" => ToolStatus.Cancelled,
                "Rejected" or "Failed" or "Conflict" or "StartFailed" => ToolStatus.Failed,
                "Uncertain" or "PartialFailure" => ToolStatus.Uncertain,
                _ => throw new InvalidDataException("Missing or unexpected MiniMcp failure outcome.")
            };
            return new(status, id, reason, cleanup, null, message ?? "MiniMcp rejected the operation.");
        }

        var output = MiniMcpClient.Output(reply);
        MiniMcpClient.VerifyTarget(output, target);
        var callId = output.GetProperty("callId").GetGuid();
        var outcome = output.GetProperty("outcome").GetString();
        var process = output.GetProperty("cleanup").GetString();
        var data = output.GetProperty("data").Deserialize<T>(Payload);
        var valid = data switch
        {
            FileRead => process == "NotStarted" && outcome == "Completed",
            BashOutput { TimedOut: true, ExitCode: null } => process == "Complete" && outcome == "TimedOut",
            BashOutput { TimedOut: false, ExitCode: not null } => process == "Complete" && outcome == "Completed",
            _ => false
        };
        if (!valid || callId == Guid.Empty)
            throw new InvalidDataException("Inconsistent MiniMcp result.");
        var toolStatus = outcome == "Completed" ? ToolStatus.Completed : ToolStatus.Failed;
        return new(toolStatus, callId, outcome, process, data, null);
    }
}
