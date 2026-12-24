using System.Buffers.Binary;
using System.Collections.Immutable;
using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;

namespace Formlight.Agent.Hosting;

/// <summary>One explicitly attached image. Neither the original file path nor its name goes to the model.</summary>
public sealed class PngInput
{
    /// <summary>Bound each stream before allocating its buffer.</summary>
    public const int MaxBytes = 4 * 1024 * 1024;
    private readonly byte[] _bytes;
    private readonly int _width, _height;

    /// <summary>Validate the PNG envelope without decompressing user content in the host.</summary>
    public PngInput(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaxBytes)
            throw new InvalidDataException("单张图片不能超过 4 MiB。");
        if (bytes.Length < 57 || bytes[0] != 0x89 || !bytes[1..].StartsWith("PNG\r\n\x1a\n\0\0\0\rIHDR"u8) ||
            !bytes[^8..].StartsWith("IEND"u8))
        {
            throw new InvalidDataException("图片格式无效，请选择有效的 PNG。");
        }
        _width = BinaryPrimitives.ReadInt32BigEndian(bytes[16..]);
        _height = BinaryPrimitives.ReadInt32BigEndian(bytes[20..]);
        if (_width is < 1 or > 4096 || _height is < 1 or > 4096 || _width * _height > 12_000_000)
            throw new InvalidDataException("单边最长 4096 像素，图片最多 1200 万像素。");
        _bytes = bytes.ToArray();
    }

    /// <summary>Safe to display and save in diagnostics.</summary>
    public string Description => $"{_width} × {_height} · {(_bytes.Length + 1023) / 1024:N0} KiB";

    internal TurnAttachment.Image ForRequest(int number)
    {
        // A local allowance per 32px tile plus the envelope. Providers report actual usage independently.
        var estimate = 128 + 2 * ((_width + 31) / 32) * ((_height + 31) / 32);
        return new($"图片 {number} · {Description}", _bytes, estimate);
    }
}

/// <summary>One submitted draft. No automatic attachment for path-like text in ordinary prompts.</summary>
public sealed record TurnInputs
{
    /// <summary>Maximum independent search and fetch requests combined per turn.</summary>
    public const int WebLimit = 6;

    /// <summary>Explicit one-turn authorization for public lookup using this DeepSeek profile.</summary>
    public string? WebProvider { get; init; }

    /// <summary>Explicit target paths for directory-scoped instructions.</summary>
    public ImmutableArray<string> RulePaths { get; init; } = [];

    /// <summary>Manually requested skill names, resolved against the turn index.</summary>
    public ImmutableArray<string> Skills { get; init; } = [];

    /// <summary>Explicit local Git comparison, scoped to this submission.</summary>
    public ReviewTarget? Review { get; init; }

    /// <summary>Maximum selections per question.</summary>
    public const int FileLimit = 6;
    /// <summary>Maximum images per question.</summary>
    public const int ImageLimit = 3;
    /// <summary>User-reviewed selections with stale-content checks.</summary>
    public ImmutableArray<SourceSelection> Files { get; init; } = [];
    /// <summary>Explicit non-interactive CLI selections resolved once at admission.</summary>
    public ImmutableArray<SourceReference> References { get; init; } = [];
    /// <summary>Explicit cross-conversation excerpts, rechecked before submitting.</summary>
    public ImmutableArray<ConversationQuote> Quotes { get; init; } = [];
    /// <summary>In-memory images in their supplied order.</summary>
    public ImmutableArray<PngInput> Images { get; init; } = [];

    // Check read toggle, scope, enabled state, staleness, relevance and budget in order.
    // Keep whole notes so a small window always has room for the actual question.
    internal static async Task<ImmutableArray<TurnAttachment.Memory>> RecallAsync(ConversationStore store, TurnRequest request,
        IWorkspaceSession session, HarnessPolicy policy, OutputRedactor redact, CancellationToken token)
    {
        if (!policy.UseMemories || ContextCheckpoint.Focus(request.Prompt) is not null)
            return [];

        var saved = store.Memories(request.ConversationId, session.Target, enabledOnly: true);
        if (saved.Length == 0)
            return [];

        var assessments = await MemoryEvaluator.EvaluateAllAsync(saved, session.Target, session.LocalWorkspace, token);
        var referencedPaths = ImmutableArray.CreateBuilder<string>();
        if (request.Inputs is { } inputs)
        {
            foreach (var file in inputs.Files)
                referencedPaths.Add(file.Preview.Location.Path);
            foreach (var reference in inputs.References)
                referencedPaths.Add(reference.Path);
        }
        var ranked = MemorySelection.Rank(assessments, new(request.Prompt, referencedPaths.ToImmutable(), request.ConversationId));
        var notes = ImmutableArray.CreateBuilder<TurnAttachment.Memory>();
        var remaining = Math.Min(1024, request.Provider.MaxInputTokens / 8);
        foreach (var item in ranked)
        {
            var memory = item.Assessment.Memory;
            var text = redact.Text(memory.Text);
            var staleReason = item.Assessment.StaleReason is { } reason ? redact.Text(reason) : null;
            var overhead = item.Assessment.IsStale ? 64 : 40;
            var cost = InputTokenEstimate.CountText(text, remaining, token) + overhead;
            if (cost > remaining)
                continue;
            var label = item.Assessment.IsStale ? $"{memory.Label} · 需复核（{staleReason}）" : memory.Label;
            notes.Add(new(label, text, memory.Source, item.Assessment.IsStale, staleReason));
            remaining -= cost;
            if (notes.Count == 8)
                break;
        }
        return notes.ToImmutable();
    }

    internal async Task<ImmutableArray<TurnAttachment>> ResolveAsync(ConversationStore store, TurnRequest request, IWorkspaceSession session,
        OutputRedactor redact, CancellationToken token)
    {
        if (Files.IsEmpty && References.IsEmpty && Images.IsEmpty && Quotes.IsEmpty)
            return [];
        if (request.FromQueue || ContextCheckpoint.Focus(request.Prompt) is not null)
            throw new InvalidDataException("请在普通消息中发送附件。");
        if (Files.Length + References.Length > FileLimit || Images.Length > ImageLimit)
            throw new InvalidDataException($"每轮最多引用 {FileLimit} 段文件和 {ImageLimit} 张图片。");
        if (Quotes.Length > 3)
            throw new InvalidDataException("每轮最多引用 3 段对话。");
        if (!Images.IsEmpty && !request.Provider.Capabilities.AcceptsImages)
            throw new InvalidDataException("模型未声明图片输入，请切换模型或在模型设置中确认输入类型。");
        var items = ImmutableArray.CreateBuilder<TurnAttachment>();
        foreach (var quote in Quotes)
        {
            store.VerifyQuote(quote, request.ConversationId);
            items.Add(new TurnAttachment.Quote(quote.Label, redact.Text(quote.Text)));
        }
        foreach (var file in Files)
            items.Add(await file.ResolveAsync(session, redact, token));
        foreach (var reference in References)
        {
            var selection = (await reference.ReadAsync(session, token)).Select();
            items.Add(new TurnAttachment.Source(redact.Text(selection.Label), redact.Text(selection.Preview.Text)));
        }
        foreach (var (i, image) in Images.Index())
            items.Add(image.ForRequest(i + 1));
        return items.ToImmutable();
    }
}
