namespace Jietu;

internal sealed class TranslateCaptureHandler : ICaptureActionHandler
{
    public int Priority => 5;

    public bool CanHandle(PostCaptureContext context) => context.Shot.Translate;

    public async Task ExecuteAsync(PostCaptureContext context)
    {
        // 明确告知文字的去向：截图 OCR 结果会发送到 Google 翻译服务。
        var text = await OcrCaptureHelper.TryReadTextAsync(
            context,
            "正在识别并翻译（文字将发送到 Google 翻译）...",
            "未识别到文字，已按图片复制");
        if (text == null)
        {
            return;
        }

        var translated = await TranslateService.TranslateAsync(text);
        if (!string.IsNullOrEmpty(translated))
        {
            if (OcrCaptureHelper.TrySaveAndCopyText(context, translated, "翻译成功但写入剪贴板失败"))
            {
                var preview = translated.Length > 20 ? string.Concat(translated.AsSpan(0, 20), "...") : translated;
                context.Toast.Show($"已翻译并复制：{preview}");
            }
        }
        else
        {
            // 翻译失败：不再把原文拼进浏览器 URL 打开网页版——OCR 出的内容（可能含密码/
            // 内网信息）会因此进入浏览器历史与网络请求日志。改为复制原文交给用户自行处理。
            if (OcrCaptureHelper.TrySaveAndCopyText(context, text, string.Empty))
            {
                context.Toast.Show("翻译服务不可用，已复制识别出的原文");
            }
            else
            {
                await BitmapCaptureHandler.ExecuteBitmapAsync(context);
            }
        }
    }
}
