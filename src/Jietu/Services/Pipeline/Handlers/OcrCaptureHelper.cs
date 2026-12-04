namespace Jietu;

/// <summary>
/// 截图后文本管线（提取文字 / 提取代码 / 翻译）的共享步骤：
/// 编码 OCR、空结果时退回图片复制、文本入库写剪贴板、延时粘贴。
/// </summary>
internal static class OcrCaptureHelper
{
    public static async Task<string?> TryReadTextAsync(PostCaptureContext context, string busyMessage, string emptyToast)
    {
        var shot = context.Shot;
        context.Toast.ShowSticky(busyMessage);
        string? text = null;
        try
        {
            var png = await ImageBytes.ToPngAsync(shot.Pixels, shot.Width, shot.Height);
            text = await OcrService.ReadAsync(png);
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            var fallback = await BitmapCaptureHandler.ExecuteBitmapAsync(context);
            if (fallback.ClipboardOk)
            {
                context.Toast.Show(emptyToast);
            }
            return null;
        }

        return text;
    }

    public static bool TrySaveAndCopyText(PostCaptureContext context, string text, string failToast)
    {
        try
        {
            context.Clipboard.SetText(text);
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            if (!string.IsNullOrEmpty(failToast))
            {
                context.Toast.Show(failToast);
            }

            return false;
        }

        try
        {
            var added = context.Store.TryAdd(ClipKind.Text, text, null, Hashing.OfText(text), ClipSource.Clipboard);
            if (added != null)
            {
                context.NotifyHistoryInserted(added);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex);
        }

        return true;
    }

    public static async Task<bool> TryPasteWithDelayAsync(PostCaptureContext context)
    {
        try
        {
            await Task.Delay(60);
            return await PasteService.TryPasteAsync(context.PasteBack);
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            return false;
        }
    }
}
