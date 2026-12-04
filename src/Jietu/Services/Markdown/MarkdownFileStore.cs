using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jietu;

/// <summary>读盘时识别出的原始编码。写回必须沿用它——把 GBK 老文档改写成 UTF-8，
/// 会让用户在其他编辑器里看到"文件被改坏了"。</summary>
internal enum MarkdownEncoding
{
    Utf8,
    Utf8Bom,
    Gb18030,

    /// <summary>两条解码路径都失败：内容按宽松 UTF-8 读出，文字可能有替换符，保存前需用户确认。</summary>
    Unknown,
}

/// <summary>文件读写的失败分类。分开列而不是统一一句"读写失败"，是为了让窗口给得出下一步动作
/// （另存为 / 重试 / 关闭占用程序），而不是只有一句道歉。</summary>
internal enum MarkdownFileError
{
    None,
    Empty,
    NotFound,
    AccessDenied,
    ReadOnly,
    Occupied,
    DiskFull,
    InvalidPath,
    TooLarge,
    Unsupported,
    Unknown,
}

internal sealed class MarkdownReadResult
{
    public MarkdownFileError Error { get; init; }
    public string Text { get; init; } = string.Empty;
    public MarkdownEncoding Encoding { get; init; } = MarkdownEncoding.Utf8;
    public long Bytes { get; init; }
    public int Lines { get; init; }
    public DateTimeOffset? LastWriteUtc { get; init; }

    /// <summary>超过预览阈值：内容已完整读回，但窗口应切只读预览，别硬塞给 WebView2。</summary>
    public bool TooLarge { get; init; }

    /// <summary>面向用户的说明，窗口可直接显示，不用自己再翻译一遍错误码。</summary>
    public string Message { get; init; } = string.Empty;

    public bool Ok => Error == MarkdownFileError.None;
}

internal sealed class MarkdownWriteResult
{
    public MarkdownFileError Error { get; init; }
    public string Message { get; init; } = string.Empty;
    public long Bytes { get; init; }

    /// <summary>写入后的文件指纹，供后续"外部是否改过"的冲突检测使用。</summary>
    public MarkdownFileStamp? Stamp { get; init; }

    public bool Ok => Error == MarkdownFileError.None;
}

/// <summary>崩溃草稿：会话层每几秒存一份，下次打开同一个文件时询问是否恢复。</summary>
internal sealed class MarkdownDraft
{
    public string Path { get; init; } = string.Empty;
    public string Text { get; init; } = string.Empty;
    public MarkdownEncoding Encoding { get; init; } = MarkdownEncoding.Utf8;
    public DateTimeOffset SavedUtc { get; init; }
}

internal readonly record struct MarkdownFileStamp(long Length, DateTime LastWriteUtc);

/// <summary>
/// Markdown 文档的读写层：编码识别、原子写、草稿。
///
/// 约定（这三条是"改页面不会搞坏核心"的前提）：
/// ① 不认识任何 UI 控件，也不弹对话框——所有失败都通过返回值报告，由窗口决定怎么展示；
/// ② 不写日志到调用方，只在明确异常时记 Log，便于事后定位；
/// ③ 编码判断、空白拒绝、原子写这些规则都在这里，窗口不需要也不允许再实现一遍。
/// </summary>
internal static partial class MarkdownFileStore
{
    /// <summary>超过这个字节数就切只读预览（几 MB 文本塞进 WebView2 会明显卡）。</summary>
    public const long PreviewThresholdBytes = 2L * 1024 * 1024;

    /// <summary>超过这个行数同样降级为预览。</summary>
    public const int PreviewThresholdLines = 50_000;

    /// <summary>硬上限：再大就不读，直接拒绝——避免有人误开 100 MB 的日志文件把内存顶爆。</summary>
    private const long MaxReadBytes = 32L * 1024 * 1024;

    /// <summary>粘贴/拖入单张图片的大小上限。</summary>
    public const int MaxPastedImageBytes = 20 * 1024 * 1024;

    /// <summary>Windows 传统路径上限（不含 \\?\ 前缀）。超了给明确提示，不静默失败。</summary>
    private const int MaxPathLength = 259;

    private const string TempSuffix = ".snapflow.tmp";
    private const string BackupSuffix = ".bak";
    private const string DraftFolderName = "markdown-draft";
    private const string BackupFolderName = "markdown-backup";

    // 严格 UTF-8：遇到非法字节立即抛，用来判断"这到底是不是 UTF-8"。
    // 宽松 UTF-8 只做最后的兜底，保证任何字节流都能读出字符串而不是崩掉。
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UTF8Encoding LooseUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    // GB18030（代码页 54936）：中文用户手里的 .md 有大量是老编辑器存的 GBK。
    // .NET 10 共享框架自带 System.Text.Encoding.CodePages，不需要额外 NuGet 包；
    // 万一某台机器上取不到，返回 null，上层退化为"只按 UTF-8 处理"，不会崩。
    private static readonly Lazy<Encoding?> GbLazy = new(() =>
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(54936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }
        catch
        {
            return null;
        }
    });

    // ── 读 ────────────────────────────────────────────────────────────────

    /// <summary>读文件：识别编码、统计行数、判断是否超预览阈值。同步实现，调用方请走 <see cref="ReadAsync"/>。</summary>
    public static MarkdownReadResult Read(string? path)
    {
        var check = CheckPath(path);
        if (check.Error != MarkdownFileError.None)
        {
            return Fail(check.Error, path);
        }

        var full = check.Path!;
        try
        {
            var info = new FileInfo(full);
            if (!info.Exists)
            {
                return Fail(MarkdownFileError.NotFound, full);
            }

            var length = info.Length;

            // 超大文件不读内容：读进来也只会拖死界面，不如明确告诉用户"太大，先别开"。
            // 这里用 Error=TooLarge 而不是 Error=None：Ok 必须为 false，调用方才会停下，
            // 而不是拿一个空文本继续往下走（那会把空内容当成"文件是空的"）。
            if (length > MaxReadBytes)
            {
                return new MarkdownReadResult
                {
                    Error = MarkdownFileError.TooLarge,
                    Text = string.Empty,
                    Bytes = length,
                    TooLarge = true,
                    Message = $"文档有 {FormatSize(length)}，超过 {FormatSize(MaxReadBytes)} 的打开上限。建议用其他工具处理，或先拆分。",
                };
            }

            var bytes = File.ReadAllBytes(full);
            var (encoding, text) = Decode(bytes);
            var lines = CountLines(text);

            var tooLarge = length > PreviewThresholdBytes || lines > PreviewThresholdLines;
            var message = string.Empty;
            if (tooLarge)
            {
                message = lines > PreviewThresholdLines
                    ? $"文档有 {lines:N0} 行，已切换为只读预览（避免实时渲染卡顿）。"
                    : $"文档有 {FormatSize(length)}，已切换为只读预览（避免实时渲染卡顿）。";
            }
            else if (encoding == MarkdownEncoding.Unknown)
            {
                message = Describe(MarkdownFileError.Unsupported, full);
            }

            return new MarkdownReadResult
            {
                Text = text,
                Encoding = encoding,
                Bytes = length,
                Lines = lines,
                TooLarge = tooLarge,
                Message = message,
                LastWriteUtc = info.LastWriteTimeUtc,
            };
        }
        catch (Exception ex)
        {
            Log.Error("读取 Markdown 失败：" + full + " → " + ex.Message);
            return Fail(MapException(ex, full), full);
        }
    }

    // ── 写 ────────────────────────────────────────────────────────────────

    /// <summary>
    /// 读盘放到后台线程：解码 32 MB 上限的文件（读字节 + 严格 UTF-8 试探 + GB18030 回退 + 逐字符数行）
    /// 远不止"几十毫秒"，放在 UI 线程上会让窗口像卡死一样。
    /// </summary>
    public static Task<MarkdownReadResult> ReadAsync(string? path, CancellationToken ct = default)
        => Task.Run(() => Read(path), ct);

    /// <summary>
    /// 原子写：先写同目录的 .snapflow.tmp，再 File.Replace 换上去，旧内容留成备份。
    /// 中途断电最多丢最后一次修改，绝不会留下半份文件。
    /// </summary>
    /// <remarks>写盘本身不可中断：放进后台线程执行，但调用方取消只代表"结果不要了"。</remarks>
    public static Task<MarkdownWriteResult> WriteAsync(
        string? path,
        string text,
        MarkdownEncoding encoding,
        string? draftRoot = null,
        string? backupRoot = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.Run(() => WriteCore(path, text, encoding, draftRoot, backupRoot), ct);
    }

    private static MarkdownWriteResult WriteCore(
        string? path,
        string text,
        MarkdownEncoding encoding,
        string? draftRoot,
        string? backupRoot)
    {
        // 空白内容一律拒写：这是"用户误清空 + 自动保存"毁掉原文件最常见的一条路径。
        if (IsBlank(text))
        {
            return new MarkdownWriteResult
            {
                Error = MarkdownFileError.Empty,
                Message = Describe(MarkdownFileError.Empty, path),
            };
        }

        var check = CheckPath(path);
        if (check.Error != MarkdownFileError.None)
        {
            return new MarkdownWriteResult
            {
                Error = check.Error,
                Message = Describe(check.Error, path),
            };
        }

        var full = check.Path!;
        var directory = Path.GetDirectoryName(full);
        if (directory is null || !Directory.Exists(directory))
        {
            return new MarkdownWriteResult
            {
                Error = MarkdownFileError.InvalidPath,
                Message = Describe(MarkdownFileError.InvalidPath, full),
            };
        }

        if (File.Exists(full) && IsReadOnly(full))
        {
            return new MarkdownWriteResult
            {
                Error = MarkdownFileError.ReadOnly,
                Message = Describe(MarkdownFileError.ReadOnly, full),
            };
        }

        byte[] bytes;
        var encodeError = TryEncode(text, encoding, out bytes);
        if (encodeError is not null)
        {
            return new MarkdownWriteResult
            {
                Error = MarkdownFileError.Unsupported,
                Message = encodeError,
            };
        }

        var temp = full + TempSuffix;
        var backup = BackupPathFor(full, backupRoot);
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                // Flush(true)：把内核缓冲也刷到盘面，断电时才不会只剩一个空文件。
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(full))
            {
                // 第三个参数是旧内容的副本位置：用户误存之后仍能找回上一版。
                File.Replace(temp, full, backup, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temp, full);
            }

            // 落盘成功，草稿使命结束；这里必须删，否则下次打开会误报"有未保存内容"。
            ClearDraft(full, draftRoot);

            var stamp = TryStamp(full);
            return new MarkdownWriteResult
            {
                Bytes = bytes.Length,
                Stamp = stamp,
            };
        }
        catch (Exception ex)
        {
            TryDelete(temp);
            Log.Error("写入 Markdown 失败：" + full + " → " + ex.Message);
            return new MarkdownWriteResult
            {
                Error = MapException(ex, full),
                Message = Describe(MapException(ex, full), full),
            };
        }
    }

    // ── 编码 ──────────────────────────────────────────────────────────────

    private static (MarkdownEncoding Encoding, string Text) Decode(byte[] bytes)
    {
        var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        var payload = hasBom ? bytes.AsSpan(3) : bytes.AsSpan();

        try
        {
            return (hasBom ? MarkdownEncoding.Utf8Bom : MarkdownEncoding.Utf8, StrictUtf8.GetString(payload));
        }
        catch (DecoderFallbackException)
        {
            // 不是合法 UTF-8，继续往下试 GB18030。
        }

        var gb = GbLazy.Value;
        if (gb is not null)
        {
            try
            {
                return (MarkdownEncoding.Gb18030, gb.GetString(payload));
            }
            catch (DecoderFallbackException)
            {
                // GB18030 也解不了：落最后兜底。
            }
        }

        // 兜底不抛异常：一定能读出字符串，但标 Unknown 让窗口提示"编码可能不对"。
        return (MarkdownEncoding.Unknown, LooseUtf8.GetString(payload));
    }

    private static string? TryEncode(string text, MarkdownEncoding encoding, out byte[] bytes)
    {
        bytes = [];
        try
        {
            switch (encoding)
            {
                case MarkdownEncoding.Utf8Bom:
                {
                    var body = Encoding.UTF8.GetBytes(text);
                    var buffer = new byte[body.Length + 3];
                    buffer[0] = 0xEF;
                    buffer[1] = 0xBB;
                    buffer[2] = 0xBF;
                    body.CopyTo(buffer, 3);
                    bytes = buffer;
                    return null;
                }

                case MarkdownEncoding.Gb18030:
                {
                    var gb = GbLazy.Value;
                    if (gb is null)
                    {
                        // 系统没有代码页支持：退回 UTF-8 保住内容，编码变了但文字不丢。
                        bytes = LooseUtf8.GetBytes(text);
                        return null;
                    }

                    bytes = gb.GetBytes(text);
                    return null;
                }

                default:
                    bytes = LooseUtf8.GetBytes(text);
                    return null;
            }
        }
        catch (EncoderFallbackException)
        {
            return "内容里有 GB18030 无法编码的字符（例如部分 Emoji / 特殊符号），请改用「另存为 UTF-8」。";
        }
    }

    // ── 草稿 ──────────────────────────────────────────────────────────────

    /// <summary>存一份崩溃草稿。空白内容不存（没意义），会顺手清掉旧草稿。</summary>
    public static async Task SaveDraftAsync(
        string path,
        string text,
        MarkdownEncoding encoding,
        string? draftRoot = null,
        CancellationToken ct = default)
    {
        if (IsBlank(text))
        {
            ClearDraft(path, draftRoot);
            return;
        }

        var root = ResolveDraftRoot(draftRoot);
        var full = Path.GetFullPath(path);
        var key = DraftKey(full);
        try
        {
            Directory.CreateDirectory(root);
            var body = Path.Combine(root, key + ".md");
            var meta = Path.Combine(root, key + ".json");

            // 先写正文再写元数据：元数据存在 = 这份草稿完整可用。
            await File.WriteAllTextAsync(body, text, LooseUtf8, ct).ConfigureAwait(false);
            var payload = JsonSerializer.Serialize(new DraftMeta(full, DateTimeOffset.UtcNow.ToString("O"), encoding.ToString()));
            await File.WriteAllTextAsync(meta, payload, LooseUtf8, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 草稿是尽力而为：存不下也不能打断用户的编辑。
            Log.Info("保存 Markdown 草稿失败：" + full + " → " + ex.Message);
        }
    }

    public static MarkdownDraft? TryRecoverDraft(string path, string? draftRoot = null)
    {
        try
        {
            var root = ResolveDraftRoot(draftRoot);
            var full = Path.GetFullPath(path);
            var key = DraftKey(full);
            var body = Path.Combine(root, key + ".md");
            var meta = Path.Combine(root, key + ".json");
            return TryReadDraftFromFiles(meta, body, full);
        }
        catch (Exception ex)
        {
            Log.Info("读取 Markdown 草稿失败：" + path + " → " + ex.Message);
            return null;
        }
    }

    private static MarkdownDraft? TryReadDraftFromFiles(string metaPath, string bodyPath, string? expectedFullPath)
    {
        if (!File.Exists(bodyPath) || !File.Exists(metaPath))
        {
            return null;
        }

        var metaText = File.ReadAllText(metaPath, LooseUtf8);
        var parsed = JsonSerializer.Deserialize<DraftMeta>(metaText);
        if (parsed is null || string.IsNullOrWhiteSpace(parsed.Path))
        {
            return null;
        }

        if (expectedFullPath is not null && !string.Equals(parsed.Path, expectedFullPath, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var encoding = Enum.TryParse<MarkdownEncoding>(parsed.Encoding, out var value)
            ? value
            : MarkdownEncoding.Utf8;
        var savedUtc = DateTimeOffset.TryParse(parsed.SavedUtc, out var time) ? time : DateTimeOffset.MinValue;

        return new MarkdownDraft
        {
            Path = expectedFullPath ?? parsed.Path,
            Text = File.ReadAllText(bodyPath, LooseUtf8),
            Encoding = encoding,
            SavedUtc = savedUtc,
        };
    }

    public static void ClearDraft(string path, string? draftRoot = null)
    {
        try
        {
            var root = ResolveDraftRoot(draftRoot);
            var key = DraftKey(Path.GetFullPath(path));
            TryDelete(Path.Combine(root, key + ".md"));
            TryDelete(Path.Combine(root, key + ".json"));
        }
        catch
        {
            // 清理失败不影响主流程，下次保存会覆盖。
        }
    }

    /// <summary>
    /// 清理过期残稿与孤儿正文，返回删掉的份数。启动时调用一次：
    /// 草稿只在"写盘失败"和"定时草稿"里产生，长期不清理会在数据目录里越堆越多，
    /// 而过期的草稿再弹"要不要恢复"只会误导用户（内容早就被后续保存覆盖了）。
    /// </summary>
    /// <param name="maxAge">超过这个时长的草稿视为过期。</param>
    public static int PruneDrafts(TimeSpan maxAge, string? draftRoot = null)
    {
        var removed = 0;
        try
        {
            var root = ResolveDraftRoot(draftRoot);
            if (!Directory.Exists(root))
            {
                return 0;
            }

            var now = DateTimeOffset.UtcNow;
            var alive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var meta in Directory.EnumerateFiles(root, "*.json"))
            {
                var key = Path.GetFileNameWithoutExtension(meta);
                try
                {
                    var parsed = JsonSerializer.Deserialize<DraftMeta>(File.ReadAllText(meta, LooseUtf8));
                    var saved = parsed is not null && DateTimeOffset.TryParse(parsed.SavedUtc, out var time)
                        ? time
                        : DateTimeOffset.MinValue;

                    if (now - saved <= maxAge)
                    {
                        alive.Add(key);
                        continue;
                    }
                }
                catch
                {
                    // 元数据读不懂：按过期处理，否则这份垃圾永远清不掉。
                }

                TryDelete(meta);
                TryDelete(Path.Combine(root, key + ".md"));
                removed++;
            }

            // 只写了正文没来得及写元数据的孤儿（写草稿中途被杀掉）：元数据不存在即视为不完整。
            foreach (var body in Directory.EnumerateFiles(root, "*.md"))
            {
                var key = Path.GetFileNameWithoutExtension(body);
                if (!alive.Contains(key))
                {
                    TryDelete(body);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Info("清理 Markdown 草稿失败：" + ex.Message);
        }

        return removed;
    }

    /// <summary>扫描所有残稿（供"有哪些没保存的笔记"这类列举使用；没有界面也能安全调用）。</summary>
    public static IReadOnlyList<MarkdownDraft> EnumerateDrafts(string? draftRoot = null)
    {
        var list = new List<MarkdownDraft>();
        try
        {
            var root = ResolveDraftRoot(draftRoot);
            if (!Directory.Exists(root))
            {
                return list;
            }

            foreach (var meta in Directory.EnumerateFiles(root, "*.json"))
            {
                try
                {
                    var key = Path.GetFileNameWithoutExtension(meta);
                    var body = Path.Combine(root, key + ".md");
                    var draft = TryReadDraftFromFiles(meta, body, expectedFullPath: null);
                    if (draft is not null)
                    {
                        list.Add(draft);
                    }
                }
                catch
                {
                    // 单份草稿损坏：跳过它，不要因此让整个扫描失败。
                }
            }
        }
        catch (Exception ex)
        {
            Log.Info("扫描 Markdown 草稿失败：" + ex.Message);
        }

        return list;
    }

    // ── 图片落盘与草稿迁移 ────────────────────────────────────────────────

    private static readonly HashSet<string> AllowedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp",
    };

    /// <summary>
    /// 把粘贴/拖入的图片写入目标文件夹下的 <c>img/</c> 子目录，返回相对路径（<c>img/xxx.png</c>）。
    /// </summary>
    public static string? SavePastedImage(string targetFolder, string? originalName, byte[] bytes)
    {
        if (string.IsNullOrWhiteSpace(targetFolder) || bytes.Length == 0 || bytes.Length > MaxPastedImageBytes)
        {
            return null;
        }

        var ext = Path.GetExtension(originalName ?? string.Empty);
        if (string.IsNullOrEmpty(ext) || !AllowedImageExtensions.Contains(ext))
        {
            ext = ".png";
        }
        else
        {
            ext = ext.ToLowerInvariant();
        }

        var imgDir = Path.Combine(targetFolder, "img");
        Directory.CreateDirectory(imgDir);

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string fileName;
        string fullPath;
        for (var attempt = 0; ; attempt++)
        {
            var suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(2)).ToLowerInvariant();
            fileName = attempt == 0 ? $"img-{stamp}-{suffix}{ext}" : $"img-{stamp}-{suffix}-{attempt}{ext}";
            fullPath = Path.Combine(imgDir, fileName);
            if (!File.Exists(fullPath))
            {
                break;
            }
        }

        File.WriteAllBytes(fullPath, bytes);
        return "img/" + fileName;
    }

    /// <summary>
    /// 未命名笔记另存到真实目录后，把正文里引用的草稿图片（<c>img/xxx</c>）搬到目标文档同级的 <c>img/</c>。
    /// </summary>
    public static int MigrateDraftImages(string draftFolder, string targetDocFolder, string markdownText)
    {
        if (string.IsNullOrWhiteSpace(draftFolder) || string.IsNullOrWhiteSpace(targetDocFolder) || string.IsNullOrEmpty(markdownText))
        {
            return 0;
        }

        var sourceDir = Path.Combine(draftFolder, "img");
        if (!Directory.Exists(sourceDir))
        {
            return 0;
        }

        var moved = 0;
        var matches = DraftImageRefRegex().Matches(markdownText);
        if (matches.Count == 0)
        {
            return 0;
        }

        var targetDir = Path.Combine(targetDocFolder, "img");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Text.RegularExpressions.Match m in matches)
        {
            var name = m.Groups[1].Value;
            if (string.IsNullOrEmpty(name) || name.Contains("..", StringComparison.Ordinal) || !seen.Add(name))
            {
                continue;
            }

            var src = Path.Combine(sourceDir, name);
            if (!File.Exists(src))
            {
                continue;
            }

            Directory.CreateDirectory(targetDir);
            var dst = Path.Combine(targetDir, name);
            if (!File.Exists(dst))
            {
                File.Move(src, dst);
                moved++;
            }
        }

        return moved;
    }

    // ── 文件指纹（外部修改冲突检测）────────────────────────────────────────
    public static MarkdownFileStamp? TryStamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new MarkdownFileStamp(info.Length, info.LastWriteTimeUtc) : null;
        }
        catch
        {
            return null;
        }
    }

    // ── 校验与错误文案 ────────────────────────────────────────────────────

    private static PathCheck CheckPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new PathCheck(null, MarkdownFileError.InvalidPath);
        }

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch
        {
            return new PathCheck(null, MarkdownFileError.InvalidPath);
        }

        if (full.Length > MaxPathLength)
        {
            return new PathCheck(null, MarkdownFileError.InvalidPath);
        }

        // 指向目录：打开/保存都必须落到具体文件，否则后续全是歧义。
        if (Directory.Exists(full))
        {
            return new PathCheck(null, MarkdownFileError.InvalidPath);
        }

        var name = Path.GetFileName(full);
        if (name.Length == 0)
        {
            return new PathCheck(null, MarkdownFileError.InvalidPath);
        }

        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            if (name.IndexOf(invalid) >= 0)
            {
                return new PathCheck(null, MarkdownFileError.InvalidPath);
            }
        }

        return new PathCheck(full, MarkdownFileError.None);
    }

    private static bool IsBlank(string text)
    {
        foreach (var ch in text)
        {
            // 单独的 BOM 不算内容。
            if (ch == '\uFEFF')
            {
                continue;
            }

            if (!char.IsWhiteSpace(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static int CountLines(string text)
    {
        if (text.Length == 0)
        {
            return 1;
        }

        var lines = 1;
        foreach (var ch in text)
        {
            if (ch == '\n')
            {
                lines++;
            }
        }

        return lines;
    }

    private static bool IsReadOnly(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0;
        }
        catch
        {
            // 读不到属性时交给后续异常去分类，别在这里假装是只读。
            return false;
        }
    }

    /// <summary>把异常翻成动作明确的分类。Win32 错误码走 HResult，避免只按异常类型粗分。</summary>
    private static MarkdownFileError MapException(Exception exception, string? path)
    {
        if (exception is UnauthorizedAccessException)
        {
            return path is not null && File.Exists(path) && IsReadOnly(path)
                ? MarkdownFileError.ReadOnly
                : MarkdownFileError.AccessDenied;
        }

        if (exception is PathTooLongException or ArgumentException or NotSupportedException or DirectoryNotFoundException)
        {
            return MarkdownFileError.InvalidPath;
        }

        if (exception is FileNotFoundException)
        {
            return MarkdownFileError.NotFound;
        }

        if (exception is IOException)
        {
            return exception.HResult switch
            {
                unchecked((int)0x80070020) => MarkdownFileError.Occupied, // ERROR_SHARING_VIOLATION
                unchecked((int)0x80070021) => MarkdownFileError.Occupied, // ERROR_LOCK_VIOLATION
                unchecked((int)0x80070027) => MarkdownFileError.DiskFull, // ERROR_HANDLE_DISK_FULL
                unchecked((int)0x80070070) => MarkdownFileError.DiskFull, // ERROR_DISK_FULL
                unchecked((int)0x8007007B) => MarkdownFileError.InvalidPath, // ERROR_INVALID_NAME
                unchecked((int)0x80070003) => MarkdownFileError.NotFound, // ERROR_PATH_NOT_FOUND
                _ => MarkdownFileError.Unknown,
            };
        }

        return MarkdownFileError.Unknown;
    }

    private static MarkdownReadResult Fail(MarkdownFileError error, string? path)
        => new()
        {
            Error = error,
            Message = Describe(error, path),
        };

    internal static string Describe(MarkdownFileError error, string? path)
    {
        return error switch
        {
            MarkdownFileError.Empty => "内容是空的（或只有空格），为避免清空原文件，本次没有保存。",
            MarkdownFileError.NotFound => "文件不存在或已被移动，请确认路径后重试。",
            MarkdownFileError.AccessDenied => "没有权限访问这个文件（可能是系统目录，或被安全软件拦截）。",
            MarkdownFileError.ReadOnly => "文件是只读的，改不动。可以「另存为」到别的位置再保存。",
            MarkdownFileError.Occupied => "文件正被其他程序占用（编辑器、WPS、OneDrive 同步等）。关掉它再试，你的内容还在编辑器里。",
            MarkdownFileError.DiskFull => "磁盘空间不足，写入中途停下了。清理空间后重试，你的内容还在编辑器里。",
            MarkdownFileError.InvalidPath => "路径不合法：可能包含非法字符、长度超过 259 个字符，或指向的是文件夹。",
            MarkdownFileError.TooLarge => "文档太大，已切换为只读预览。",
            MarkdownFileError.Unsupported => "无法识别文件编码，已按 UTF-8 打开。保存前请确认内容显示是否正常。",
            _ => "读写失败，原因未知。详细信息已写入日志（log.txt）。",
        };
    }

    private static string FormatSize(long bytes)
        => bytes >= 1024 * 1024
            ? $"{bytes / (1024.0 * 1024.0):0.#} MB"
            : $"{bytes / 1024.0:0.#} KB";

    // ── 草稿路径 ──────────────────────────────────────────────────────────

    private static string ResolveDraftRoot(string? draftRoot)
        => draftRoot ?? Path.Combine(AppPaths.Root, DraftFolderName);

    /// <summary>
    /// 上一版内容（File.Replace 的 backup）放在哪。
    ///
    /// 优先放进数据目录：备份留在用户笔记旁边会被同步盘同步、被"按扩展名清理"的工具删掉，
    /// 也会让笔记文件夹越来越乱。但 File.Replace 要求备份与目标在同一卷，
    /// 跨卷（笔记在 D:、数据目录在 C:）时只能退回同目录的 .bak。
    /// </summary>
    internal static string BackupPathFor(string fullPath, string? backupRoot = null)
    {
        try
        {
            var root = backupRoot ?? Path.Combine(AppPaths.Root, BackupFolderName);
            var targetVolume = Path.GetPathRoot(fullPath);
            var backupVolume = Path.GetPathRoot(Path.GetFullPath(root));
            if (!string.IsNullOrEmpty(targetVolume)
                && string.Equals(targetVolume, backupVolume, StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(root);
                return Path.Combine(root, DraftKey(fullPath) + BackupSuffix);
            }
        }
        catch (Exception ex)
        {
            Log.Info("准备 Markdown 备份目录失败，改用同目录 .bak：" + ex.Message);
        }

        return fullPath + BackupSuffix;
    }

    /// <summary>用完整路径的哈希做草稿文件名：路径本身含分隔符，不能直接当文件名；
    /// 大小写归一化是因为 Windows 上 A.md 与 a.md 是同一个文件。</summary>
    private static string DraftKey(string fullPath)
    {
        var normalized = fullPath.ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 删不掉（被占用）就留着，下次覆盖。
        }
    }

    private readonly record struct PathCheck(string? Path, MarkdownFileError Error);

    private sealed record DraftMeta(string Path, string SavedUtc, string Encoding);

    [GeneratedRegex(@"img/([A-Za-z0-9._-]+)")]
    private static partial Regex DraftImageRefRegex();
}
