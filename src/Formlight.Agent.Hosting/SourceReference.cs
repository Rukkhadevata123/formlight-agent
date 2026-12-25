using System.Globalization;
using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;
using Formlight.Execution;

namespace Formlight.Agent.Hosting;

/// <summary>Workspace-relative location shared by citations, the composer and CLI.</summary>
public sealed record SourceReference(string Path, int Start = 1, int? End = null)
{
    /// <summary>Parse a bare path, path:12-15 or path#L12-L15. A single line is an exact selection.</summary>
    public static SourceReference Parse(string value)
    {
        var separator = value.LastIndexOf(':');
        if (separator < 0)
            separator = value.LastIndexOf("#L", StringComparison.Ordinal);
        if (separator < 0)
            return new(CheckedPath(value));

        var bounds = value[(separator + 1)..].Split('-', 2);
        var start = Line(bounds[0]);
        var end = bounds.Length == 1 ? start : Line(bounds[1]);
        return WorkspaceText.ValidLines(start, end) ? new(CheckedPath(value[..separator]), start, end)
            : throw new InvalidDataException("行号从 1 开始，结束行应大于或等于起始行。");

        static int Line(string text)
        {
            var digits = text.StartsWith('L') ? text.AsSpan(1) : text.AsSpan();
            return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var line) ? line : 0;
        }
    }

    private static string CheckedPath(string path)
    {
        return WorkspaceText.ValidSourcePath(path)
            ? path : throw new InvalidDataException("请使用工作区内的相对路径，目录之间用 / 分隔。");
    }

    /// <summary>Execution checks private paths, regular files, links, UTF-8 and workspace identity.</summary>
    public async Task<SourcePreview> ReadAsync(IWorkspaceSession session, CancellationToken token, bool showContext = false)
    {
        CheckedPath(Path);
        if (!WorkspaceText.ValidLines(Start, End))
            throw new InvalidDataException("行号范围无效。");
        var padding = showContext && End.HasValue ? 4 : 0;
        var first = Math.Max(1, Start - padding);
        var through = End is { } end ? (int?)Math.Min(int.MaxValue, (long)end + padding) : null;
        var response = await session.ReadFileAsync(Path, first, through, token);
        token.ThrowIfCancellationRequested();
        if (response is not { Status: ToolStatus.Completed, Data: { } file })
            throw new InvalidDataException("无法读取引用。请检查路径、行号和文件权限，仅支持 256 KiB 以内的 UTF-8 文本。");
        if (file.TotalLines == 0 || End > file.TotalLines || file.StartLine != first)
            throw new InvalidDataException($"没有可用的行范围，文件共 {file.TotalLines} 行。");
        // A very long neighboring line must not push the cited lines outside the read limit.
        if (padding > 0 && file.Truncated)
            return await ReadAsync(session, token);
        var stamp = session.LocalWorkspace is { } local
            ? File.GetLastWriteTimeUtc(System.IO.Path.Combine(local.Root, Path)) : (DateTime?)null;
        return new(session.Target, this, file, stamp);
    }
}

/// <summary>The exact region shown to the user. Compare again when admitting the turn.</summary>
public sealed record SourcePreview(WorkspaceBinding Target, SourceReference Location, ReadResult File, DateTime? LastWrite)
{
    /// <summary>Use the same line endings and UTF-16 offsets as the browser text area.</summary>
    public string Text { get; } = File.Content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    /// <summary>Select the full referenced file or line range, excluding any surrounding preview context.</summary>
    public SourceSelection Select()
    {
        var target = HasContextPadding ? NarrowToLocation() : this;
        return target.File.Truncated
            ? throw new InvalidDataException("预览未显示全文，请缩小行范围或选择一段文字。")
            : target.CreateSelection(0, target.Text.Length);
    }

    /// <summary>Select a half-open UTF-16 character interval within this preview.</summary>
    public SourceSelection Select(int start, int end)
    {
        return CreateSelection(start, end);
    }

    private SourceSelection CreateSelection(int start, int end)
    {
        if (start < 0 || end <= start || end > Text.Length || !Utf16Text.IsBoundary(Text, start) ||
            !Utf16Text.IsBoundary(Text, end))
        {
            throw new InvalidDataException("请选择一段完整文字。");
        }
        var first = File.StartLine + Text.AsSpan(0, start).Count('\n');
        var last = first + Text.AsSpan(start, end - start - 1).Count('\n');
        var range = first == last ? $"{first}" : $"{first}-{last}";
        var part = start != 0 || end != Text.Length || File.Truncated ? $" · 片段 {end - start} 字符" : "";
        return new(this, start, end, $"{File.Path}:{range}{part}");
    }

    private bool HasContextPadding =>
        Location.End is { } targetEnd && (File.StartLine < Location.Start || File.EndLine > targetEnd);

    private SourcePreview NarrowToLocation()
    {
        if (Location.End is not { } targetEnd || !HasContextPadding)
            return this;
        var raw = File.Content;
        var line = File.StartLine;
        var sliceStart = -1;
        var sliceEnd = raw.Length;
        for (var offset = 0; offset < raw.Length;)
        {
            var newline = raw.IndexOf('\n', offset);
            var next = newline < 0 ? raw.Length : newline + 1;
            if (line == Location.Start)
                sliceStart = offset;
            if (line == targetEnd)
            {
                sliceEnd = next;
                break;
            }
            line++;
            offset = next;
        }
        if (sliceStart < 0)
            throw new InvalidDataException("行号范围无效。");
        var exact = File with { StartLine = Location.Start, EndLine = targetEnd, Content = raw[sliceStart..sliceEnd] };
        return new(Target, Location, exact, LastWrite);
    }
}

/// <summary>Offsets are bound to the original preview. A changed file must be selected again.</summary>
public sealed record SourceSelection(SourcePreview Preview, int Start, int End, string Label)
{
    /// <summary>Verify both the workspace and content, then extract only the selected range.</summary>
    public async Task<TurnAttachment.Source> ResolveAsync(IWorkspaceSession session, OutputRedactor redact, CancellationToken token)
    {
        return Preview.Target == session.Target && await Preview.Location.ReadAsync(session, token) == Preview &&
            Preview.Select(Start, End) == this
            ? new(redact.Text(Label), redact.Text(Preview.Text[Start..End]))
            : throw new InvalidDataException("工作区或文件已变更，请移除这条引用并重新选择。");
    }
}
