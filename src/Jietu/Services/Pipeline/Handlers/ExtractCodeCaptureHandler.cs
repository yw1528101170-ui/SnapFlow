namespace Jietu;

internal sealed class ExtractCodeCaptureHandler : ICaptureActionHandler
{
    public int Priority => 12;

    public bool CanHandle(PostCaptureContext context) => context.Shot.ExtractCode;

    public async Task ExecuteAsync(PostCaptureContext context)
    {
        var text = await OcrCaptureHelper.TryReadTextAsync(context, "正在智能识别代码", "未识别到文本，已按图片复制");
        if (text == null)
        {
            return;
        }

        var result = CodeExtractService.Process(text);
        if (!OcrCaptureHelper.TrySaveAndCopyText(context, result.Markdown, "写入剪贴板失败"))
        {
            return;
        }

        var pasted = await OcrCaptureHelper.TryPasteWithDelayAsync(context);
        context.Toast.Show(pasted
            ? $"已提取代码并粘贴 ({result.Language})"
            : $"已提取代码并复制为 Markdown ({result.Language})");
    }
}
