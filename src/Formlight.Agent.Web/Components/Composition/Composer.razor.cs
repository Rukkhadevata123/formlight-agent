using Formlight.Agent.Core;
using Formlight.Agent.Hosting;
using Formlight.Agent.Web.Hosting;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.JSInterop;

namespace Formlight.Agent.Web.Components.Composition;

/// <summary>Prepares one conversation draft and its local, transient attachments.</summary>
public partial class Composer
{
    private bool _picking, _quoting, _uploading;
    private QuotePreset? _quotePreset;
    private string? _attachmentError;
    private bool Busy => _sending || _uploading;
    private ComposerDraft Current { get => Drafts[DraftKey]; set => Drafts[DraftKey] = value; }
    private DraftAttachments Attachments
    {
        get => Current.Attachments;
        set { Current = Current with { Attachments = value }; _attachmentError = null; }
    }

    private string ImageCapability => Choice?.Capabilities switch
    {
        { AcceptsImages: true } => "支持图片",
        null or { InputModalities: null } => "图片能力未知",
        _ => "不支持图片"
    };

    private DraftText Draft => Current.Message;
    private bool CanAttach => Active is null && !Draft.Compact && !Draft.Aside;

    private string? Blocked => Archived && Active is null
        ? "这段对话已归档，请先恢复后再发送。" : Active is not null && (Reviewing || Planning) && !Draft.Aside
        ? "此草稿用于审查，请等当前轮次结束后再发送。" : Attachments.IsEmpty ? null :
        !CanAttach ? "附件只能随普通消息发送。请等待本轮结束，或移除附件。" :
        Attachments.Quotes.Any(q => !Desk.CanQuote(q))
            ? "引用的原对话已删除或记录已变化，请移除失效引用后再发送。" :
        !Attachments.Images.IsEmpty && Choice?.Capabilities.AcceptsImages != true
            ? "请切换到支持图片的模型，或在模型设置中核对输入类型。" : null;

    private void AddSource(SourceSelection item)
    {
        _picking = false;
        var files = Attachments.Files;
        if (files.Length >= TurnInputs.FileLimit)
            _attachmentError = $"每轮最多引用 {TurnInputs.FileLimit} 段文件。";
        else if (!files.Contains(item))
            Attachments = Attachments with { Files = files.Add(item) };
    }

    private void AddQuote(ConversationQuote quote)
    {
        _quoting = false;
        _quotePreset = null;
        var quotes = Attachments.Quotes;
        if (quotes.Length >= 3)
            _attachmentError = "每轮最多引用 3 段对话。";
        else if (!quotes.Contains(quote))
            Attachments = Attachments with { Quotes = quotes.Add(quote) };
    }

    private void CloseQuote()
    {
        _quoting = false;
        _quotePreset = null;
    }

    private void Remove(SourceSelection file)
    {
        Attachments = Attachments with { Files = Attachments.Files.Remove(file) };
    }

    private void Remove(DraftImage image)
    {
        Attachments = Attachments with { Images = Attachments.Images.Remove(image) };
    }

    private async Task LoadImages(InputFileChangeEventArgs args)
    {
        if (Busy)
            return;
        _uploading = true;
        try
        {
            if (!CanAttach)
                throw new InvalidDataException("请在普通消息中添加图片。");
            var images = Attachments.Images;
            if (images.Length + args.FileCount > TurnInputs.ImageLimit)
                throw new InvalidDataException($"每轮最多添加 {TurnInputs.ImageLimit} 张图片。");
            foreach (var file in args.GetMultipleFiles(TurnInputs.ImageLimit))
            {
                if (file.Size > PngInput.MaxBytes || file.ContentType is not ("image/png" or "image/jpeg" or "image/webp"))
                    throw new InvalidDataException("请选择不超过 4 MiB 的 PNG、JPEG 或 WebP 图片。");
                // Re-encode locally, removing file metadata. Only a small thumbnail returns to the DOM.
                var png = await ConvertAsync(file, 4096);
                var thumbnail = await ConvertAsync(file, 96);
                images = images.Add(new(new PngInput(png), "data:image/png;base64," + Convert.ToBase64String(thumbnail)));
            }
            Attachments = Attachments with { Images = images };
        }
        catch (InvalidDataException e) { _attachmentError = e.Message; }
        catch (Exception e) when (e is IOException or JSException or OperationCanceledException or InvalidOperationException)
        {
            _attachmentError = "图片读取失败，请检查文件或缩小尺寸后重试。";
        }
        finally { _uploading = false; }
    }

    private static async Task<byte[]> ConvertAsync(IBrowserFile file, int size)
    {
        var png = await file.RequestImageFileAsync("image/png", size, size);
        if (png.Size is < 1 or > PngInput.MaxBytes)
            throw new InvalidDataException("转换后的 PNG 超过 4 MiB 或为空，请缩小图片。");
        await using var stream = png.OpenReadStream(PngInput.MaxBytes);
        var bytes = new byte[png.Size];
        await stream.ReadExactlyAsync(bytes);
        return bytes;
    }
}
