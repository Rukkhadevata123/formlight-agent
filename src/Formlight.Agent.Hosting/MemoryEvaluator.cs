using System.Collections.Immutable;
using System.Security.Cryptography;
using Formlight.Agent.Core;
using Formlight.Execution;

namespace Formlight.Agent.Hosting;

/// <summary>Verify workspace facts against the current Git ref and linked file contents without mutating disk.</summary>
public static class MemoryEvaluator
{
    private const long MaxHashBytes = 1024 * 1024;

    /// <summary>Capture SHA-256 content hashes for valid workspace-relative paths on a local checkout.</summary>
    public static async Task<ImmutableArray<MemoryFileStamp>> CaptureStampsAsync(
        ProjectWorkspace? workspace, IEnumerable<string>? paths, CancellationToken token)
    {
        var normalized = ConversationStore.NormalizeMemoryPaths(paths);
        if (workspace is null || normalized.IsEmpty)
            return [];

        workspace.VerifyIdentity();
        var builder = ImmutableArray.CreateBuilder<MemoryFileStamp>();
        foreach (var path in normalized)
        {
            var (status, hash) = await HashFileAsync(workspace, path, token);
            if (status == FileState.Hashed && hash is not null)
                builder.Add(new(path, hash));
        }
        workspace.VerifyIdentity();
        return builder.ToImmutable();
    }

    /// <summary>Evaluate whether a saved memory is still current or requires re-verification.</summary>
    public static async Task<MemoryAssessment> EvaluateAsync(
        SavedMemory memory, WorkspaceBinding target, ProjectWorkspace? workspace, CancellationToken token)
    {
        if (memory.Kind == MemoryKind.Preference)
            return new(memory, MemoryValidity.Current);

        var reasons = new List<string>();
        if (memory.Branch is not null && !string.Equals(memory.Branch, target.Branch, StringComparison.Ordinal))
            reasons.Add($"分支已从 {memory.Branch} 变为 {target.Branch ?? "分离提交"}");

        if (!memory.FileStamps.IsEmpty)
        {
            if (workspace is null)
            {
                reasons.Add("远程工作区无法直接核对文件摘要");
            }
            else
            {
                foreach (var stamp in memory.FileStamps)
                {
                    var (state, hash) = await HashFileAsync(workspace, stamp.Path, token);
                    if (state == FileState.Missing)
                        reasons.Add($"关联文件已移除：{stamp.Path}");
                    else if (state == FileState.Unreadable)
                        reasons.Add($"无法核对关联文件：{stamp.Path}");
                    else if (!string.Equals(hash, stamp.Hash, StringComparison.OrdinalIgnoreCase))
                        reasons.Add($"关联文件已变更：{stamp.Path}");
                }
            }
        }
        else
        {
            if (memory.Commit is not null && target.Commit is not null &&
                !string.Equals(memory.Commit, target.Commit, StringComparison.Ordinal))
            {
                reasons.Add($"提交已从 {ShortCommit(memory.Commit)} 变为 {ShortCommit(target.Commit)}");
            }
            if (workspace is not null)
            {
                foreach (var path in memory.Paths)
                {
                    var (state, _) = await HashFileAsync(workspace, path, token);
                    if (state == FileState.Missing)
                        reasons.Add($"关联文件已移除：{path}");
                }
            }
        }

        return reasons.Count == 0
            ? new(memory, MemoryValidity.Current)
            : new(memory, MemoryValidity.NeedsReverification, string.Join("；", reasons));
    }

    /// <summary>Evaluate a batch of saved memories against the active workspace state.</summary>
    public static async Task<ImmutableArray<MemoryAssessment>> EvaluateAllAsync(
        IEnumerable<SavedMemory> memories, WorkspaceBinding target, ProjectWorkspace? workspace, CancellationToken token)
    {
        var list = ImmutableArray.CreateBuilder<MemoryAssessment>();
        foreach (var memory in memories)
            list.Add(await EvaluateAsync(memory, target, workspace, token));
        return list.ToImmutable();
    }

    private enum FileState { Hashed, Missing, Unreadable }

    private static async Task<(FileState State, string? Hash)> HashFileAsync(
        ProjectWorkspace workspace, string relativePath, CancellationToken token)
    {
        if (!ConversationStore.IsValidMemoryPath(relativePath) || IsProtectedExtension(relativePath))
            return (FileState.Unreadable, null);

        try
        {
            workspace.VerifyIdentity();
            var full = Path.GetFullPath(relativePath, workspace.Root);
            ProjectWorkspace.ValidateRootPath(full);
            if (!ProjectWorkspace.ContainsPath(workspace.Root, full) || Directory.Exists(full))
                return (FileState.Unreadable, null);
            await using var stream = ReadOnlyFile.OpenRead(full);
            if (stream.Length > MaxHashBytes)
                return (FileState.Unreadable, null);
            var digest = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
            workspace.VerifyIdentity();
            return (FileState.Hashed, digest);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return (FileState.Missing, null);
        }
        catch (Exception error) when (error is WorkspaceException or InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (FileState.Unreadable, null);
        }
    }

    private static bool IsProtectedExtension(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() is ".pfx" or ".p12" or ".key" or ".pem";
    }

    private static string ShortCommit(string commit)
    {
        return commit.Length <= 8 ? commit : commit[..8];
    }
}
