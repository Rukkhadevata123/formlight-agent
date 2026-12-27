using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Formlight.Agent.Core;
using Formlight.Agent.Tools;
using Formlight.Execution;
using Formlight.Execution.Patching;
using Formlight.Execution.Processes;
using ReadResult = Formlight.Execution.ReadResult;
using ModelContextProtocol.Protocol;

namespace Formlight.Agent.MiniMcp;

internal static class MiniMcpResults
{
    private static readonly JsonSerializerOptions Payload = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter<PatchCommitState>(allowIntegerValues: false) }
    };

    internal static WorkspaceResult<T> Decode<T>(CallToolResult reply, WorkspaceBinding target, bool? dryRun,
        string? expectedPath = null) where T : class
    {
        if (reply.IsError == true)
        {
            var meta = reply.Meta;
            var reason = meta?["minimcp/outcome"]?.GetValue<string>();
            var cleanup = meta?["minimcp/cleanup"]?.GetValue<string>();
            var id = meta?["minimcp/callId"]?.GetValue<Guid>();
            var message = reply.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text;
            if (!Enum.TryParse<CallOutcome>(reason, out var failed) || failed.ToString() != reason
                || !Enum.IsDefined(failed) || failed is CallOutcome.Completed or CallOutcome.TimedOut)
            {
                throw new InvalidDataException("Missing or unexpected MiniMcp failure outcome.");
            }
            var receipt = meta?["minimcp/patch"]?.Deserialize<PatchReceipt>(Payload);
            return receipt is not null && (dryRun != false || receipt.RunId == Guid.Empty || receipt.ChangeId == Guid.Empty)
                ? throw new InvalidDataException("Unexpected patch receipt.")
                : WorkspaceResult<T>.FromExecution(id, failed, cleanup, null,
                    message ?? "MiniMcp rejected the operation.", receipt);
        }

        var output = MiniMcpClient.Output(reply);
        MiniMcpClient.VerifyTarget(output, target);
        var callId = output.GetProperty("callId").GetGuid();
        var outcome = output.GetProperty("outcome").GetString();
        var process = output.GetProperty("cleanup").GetString();
        if (typeof(T) == typeof(ImageReadResult))
        {
            var image = DecodeImage(reply, output.GetProperty("data"), outcome, process, callId, expectedPath);
            return WorkspaceResult<T>.FromExecution(callId, CallOutcome.Completed, process, (T)(object)image, null);
        }

        var data = output.GetProperty("data").Deserialize<T>(Payload);
        var valid = data switch
        {
            ReadResult => process == "NotStarted" && outcome == "Completed",
            FileMatches files => process == "NotStarted" && outcome == "Completed" && files.Skipped >= 0
                && files.Paths.Length <= 200 && files.Paths.All(WorkspaceText.ValidSourcePath),
            TextMatches hits => process == "NotStarted" && outcome == "Completed" && hits.Skipped >= 0
                && hits.Matches.Length <= 200 && hits.Matches.All(hit => hit is { StartLine: > 0 }
                    && hit.Line >= hit.StartLine && WorkspaceText.ValidSourcePath(hit.Path)),
            SkillIndex index => process == "NotStarted" && outcome == "Completed"
                && index.Invalid >= 0 && index.Invalid <= SkillDirectory.MaxSkills - index.Skills.Length
                && (!index.TooMany || index.Skills.Length == 0)
                && index.Skills.All(s => s is { Description.Length: > 0 and <= SkillDirectory.MaxDescriptionChars }
                    && SkillDirectory.ValidName(s.Name))
                && index.Skills.DistinctBy(s => s.Name).Count() == index.Skills.Length,
            SkillFile document => process == "NotStarted" && outcome == "Completed"
                && Encoding.UTF8.GetByteCount(document.Content) <= SkillDirectory.MaxDocumentBytes
                && !document.Content.Contains('\0'),
            BashResult { TimedOut: true, ExitCode: null } => process == "Complete" && outcome == "TimedOut",
            BashResult { TimedOut: false, ExitCode: not null } => process == "Complete" && outcome == "Completed",
            PatchApplyResult patch => process == "NotStarted" && outcome == "Completed"
                && patch.DryRun == dryRun && !patch.Changes.IsDefaultOrEmpty
                && (patch.DryRun ? patch.Commit is null : patch.Commit is { State: "Committed" } commit
                    && commit.RunId != Guid.Empty && commit.ChangeId != Guid.Empty),
            _ => false
        };
        if (!valid || callId == Guid.Empty)
            throw new InvalidDataException("Inconsistent MiniMcp result.");
        var confirmed = outcome == "Completed" ? CallOutcome.Completed : CallOutcome.TimedOut;
        return WorkspaceResult<T>.FromExecution(callId, confirmed, process, data, null);
    }

    private static ImageReadResult DecodeImage(CallToolResult reply, JsonElement data, string? outcome, string? process,
        Guid callId, string? expectedPath)
    {
        if (callId == Guid.Empty || outcome != "Completed" || process != "NotStarted")
            throw new InvalidDataException("Inconsistent MiniMcp image result.");

        var metadata = data.Deserialize<ImageMetadata>(Payload)
            ?? throw new InvalidDataException("Missing MiniMcp image metadata.");
        if (!WorkspaceText.ValidSourcePath(metadata.Path))
            throw new InvalidDataException("Invalid MiniMcp image path.");
        if (expectedPath is not null && !string.Equals(metadata.Path, NormalizeRelativePath(expectedPath), StringComparison.Ordinal))
            throw new InvalidDataException("MiniMcp image path does not match the requested path.");

        var blocks = reply.Content.OfType<ImageContentBlock>().ToArray();
        if (blocks.Length != 1)
            throw new InvalidDataException("Expected exactly one MCP image content block.");

        var block = blocks[0];
        var maxBase64Bytes = (ImageFile.MaxBytes + 2) / 3 * 4;
        if (block.Data.Length == 0 || block.Data.Length > maxBase64Bytes)
            throw new InvalidDataException("MiniMcp image payload exceeds allowed size.");

        ImageReadResult parsed;
        try
        {
            parsed = ImageFile.Parse(metadata.Path, block.DecodedData);
        }
        catch (WorkspaceException error)
        {
            throw new InvalidDataException(error.Message, error);
        }

        return block.MimeType == parsed.MediaType && parsed.Metadata == metadata
            ? parsed
            : throw new InvalidDataException("MiniMcp image metadata does not match the decoded image bytes.");
    }

    private static string NormalizeRelativePath(string path)
    {
        var root = OperatingSystem.IsWindows() ? @"C:\workspace" : "/workspace";
        return Path.GetRelativePath(root, Path.GetFullPath(path, root)).Replace(Path.DirectorySeparatorChar, '/');
    }
}
