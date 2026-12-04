namespace Jietu;

internal sealed class ExtractTextCaptureHandler : ICaptureActionHandler
{
    public int Priority => 10;

    public bool CanHandle(PostCaptureContext context) => context.Shot.ExtractText;

    public async Task ExecuteAsync(PostCaptureContext context)
    {
        var text = await OcrCaptureHelper.TryReadTextAsync(context, "正在识别", "没有识别到文字，已按图片复制");
        if (text == null || !OcrCaptureHelper.TrySaveAndCopyText(context, text, "写入剪贴板失败"))
        {
            return;
        }

        var pasted = await OcrCaptureHelper.TryPasteWithDelayAsync(context);
        context.Toast.Show(pasted ? "已粘贴文字" : "已复制文字，可直接粘贴");
    }
}
