using System.Text;

namespace Jietu.Tests;

/// <summary>
/// 读写层的硬规则断言（对应落地清单第 6 节）：
/// ① 编码往返：UTF-8 / UTF-8+BOM / GB18030 三种文件，读出来是什么、写回去还得是什么；
/// ② 空白内容一律拒写，且原文件一个字节都不许动；
/// ③ 原子写：旧内容留成 .bak，崩溃残留的 .tmp 不能影响读写；
/// ④ 失败要分类（不存在 / 只读 / 路径非法），而不是统一"出错了"；
/// ⑤ 草稿：存得下、读得回、保存成功后自动清掉。
///
/// 全部用真实临时文件跑，不做 mock——这一层的价值就在"真的能把字节写对"。
/// </summary>
public sealed class MarkdownFileStoreTests : IDisposable
{
    static MarkdownFileStoreTests()
    {
        // GB18030 走代码页，必须先注册提供程序（.NET 10 共享框架自带该程序集，无需额外包）。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private readonly string _root;
    private readonly string _draftRoot;
    private readonly string _backupRoot;

    public MarkdownFileStoreTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "SnapFlowMdTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _draftRoot = Path.Combine(_root, "drafts");
        _backupRoot = Path.Combine(_root, "backups");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // 临时目录清不掉不影响断言结果。
        }
    }

    private string PathFor(string name = "note.md") => Path.Combine(_root, name);

    // ── 编码 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Utf8_RoundTripsWithoutBom()
    {
        var path = PathFor();
        var text = "# 标题\n\n正文 `code` 与 **加粗**";

        var write = await MarkdownFileStore.WriteAsync(path, text, MarkdownEncoding.Utf8, _draftRoot, _backupRoot);
        Assert.True(write.Ok, write.Message);

        var read = MarkdownFileStore.Read(path);
        Assert.True(read.Ok, read.Message);
        Assert.Equal(MarkdownEncoding.Utf8, read.Encoding);
        Assert.Equal(text, read.Text);
        Assert.False(read.TooLarge);

        var bytes = await File.ReadAllBytesAsync(path);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "UTF-8 无 BOM 文件不该被加上 BOM");
    }

    [Fact]
    public async Task Utf8Bom_IsPreservedOnWrite()
    {
        var path = PathFor();
        var payload = Encoding.UTF8.GetBytes("第一行\n第二行");
        var withBom = new byte[payload.Length + 3];
        withBom[0] = 0xEF;
        withBom[1] = 0xBB;
        withBom[2] = 0xBF;
        payload.CopyTo(withBom, 3);
        await File.WriteAllBytesAsync(path, withBom);

        var read = MarkdownFileStore.Read(path);
        Assert.True(read.Ok, read.Message);
        Assert.Equal(MarkdownEncoding.Utf8Bom, read.Encoding);
        Assert.Equal("第一行\n第二行", read.Text);

        var write = await MarkdownFileStore.WriteAsync(path, read.Text + "\n第三行", read.Encoding, _draftRoot, _backupRoot);
        Assert.True(write.Ok, write.Message);

        var after = await File.ReadAllBytesAsync(path);
        Assert.True(after[0] == 0xEF && after[1] == 0xBB && after[2] == 0xBF, "写回必须保留原文件的 BOM");
        Assert.Equal("第一行\n第二行\n第三行", Encoding.UTF8.GetString(after, 3, after.Length - 3));
    }

    [Fact]
    public async Task Gb18030_IsDetectedAndWrittenBackInSameEncoding()
    {
        var gb = Encoding.GetEncoding(54936);
        var path = PathFor("gbk.md");
        var original = "这是 GBK 编码的中文文档，含标点：，。！";
        await File.WriteAllBytesAsync(path, gb.GetBytes(original));

        var read = MarkdownFileStore.Read(path);
        Assert.True(read.Ok, read.Message);
        Assert.Equal(MarkdownEncoding.Gb18030, read.Encoding);
        Assert.Equal(original, read.Text);

        var updated = original + " 补充一句。";
        var write = await MarkdownFileStore.WriteAsync(path, updated, read.Encoding, _draftRoot, _backupRoot);
        Assert.True(write.Ok, write.Message);

        var raw = await File.ReadAllBytesAsync(path);
        Assert.Equal(updated, gb.GetString(raw));

        // 关键断言：写回后仍然不是合法 UTF-8 —— 一旦变成 UTF-8，说明原编码被偷偷改掉了。
        Assert.Throws<DecoderFallbackException>(() => new UTF8Encoding(false, true).GetString(raw));
    }

    // ── 完整性 ────────────────────────────────────────────────────────────

    [Fact]
    public async Task BlankContent_IsRejectedAndFileUntouched()
    {
        var path = PathFor();
        Assert.True((await MarkdownFileStore.WriteAsync(path, "原始内容", MarkdownEncoding.Utf8, _draftRoot, _backupRoot)).Ok);

        var blank = await MarkdownFileStore.WriteAsync(path, "   \r\n\t  \uFEFF ", MarkdownEncoding.Utf8, _draftRoot, _backupRoot);
        Assert.Equal(MarkdownFileError.Empty, blank.Error);
        Assert.False(blank.Ok);
        Assert.Contains("空的", blank.Message);

        Assert.Equal("原始内容", await File.ReadAllTextAsync(path, Encoding.UTF8));
        Assert.False(File.Exists(path + ".snapflow.tmp"), "拒写时不该留下临时文件");
    }

    [Fact]
    public async Task BlankContent_OnNewFile_DoesNotCreateFile()
    {
        var path = PathFor("new.md");
        var result = await MarkdownFileStore.WriteAsync(path, "\n\n   ", MarkdownEncoding.Utf8, _draftRoot, _backupRoot);

        Assert.Equal(MarkdownFileError.Empty, result.Error);
        Assert.False(File.Exists(path), "空白内容连空文件都不该创建");
    }

    [Fact]
    public async Task SecondWrite_KeepsPreviousContentAsBackup()
    {
        var path = PathFor();
        var backup = MarkdownFileStore.BackupPathFor(path, _backupRoot);

        Assert.True((await MarkdownFileStore.WriteAsync(path, "第一版", MarkdownEncoding.Utf8, _draftRoot, _backupRoot)).Ok);
        Assert.False(File.Exists(backup), "首次写入没有旧内容，不该产生备份");

        Assert.True((await MarkdownFileStore.WriteAsync(path, "第二版", MarkdownEncoding.Utf8, _draftRoot, _backupRoot)).Ok);

        Assert.True(File.Exists(backup), "第二次写入必须留下上一版");
        Assert.Equal("第一版", await File.ReadAllTextAsync(backup, Encoding.UTF8));
        Assert.Equal("第二版", await File.ReadAllTextAsync(path, Encoding.UTF8));
        Assert.False(File.Exists(path + ".snapflow.tmp"), "成功写入后不该留下临时文件");
    }

    [Fact]
    public async Task Backup_DoesNotLandNextToTheNote()
    {
        // 备份必须离开用户的笔记目录：留在旁边会被同步盘同步、被清理工具删掉，也让文件夹越来越乱。
        var path = PathFor();
        await MarkdownFileStore.WriteAsync(path, "第一版", MarkdownEncoding.Utf8, _draftRoot, _backupRoot);
        await MarkdownFileStore.WriteAsync(path, "第二版", MarkdownEncoding.Utf8, _draftRoot, _backupRoot);

        Assert.False(File.Exists(path + ".bak"), "备份不该落在笔记旁边");
        Assert.Empty(Directory.GetFiles(_root, "*.bak", SearchOption.TopDirectoryOnly));
        Assert.Single(Directory.GetFiles(_backupRoot, "*.bak"));
    }

    [Fact]
    public async Task ReadAsync_ReturnsSameResultAsSyncRead()
    {
        var path = PathFor();
        await MarkdownFileStore.WriteAsync(path, "# 异步读\n\n正文", MarkdownEncoding.Utf8, _draftRoot, _backupRoot);

        var async = await MarkdownFileStore.ReadAsync(path);
        var sync = MarkdownFileStore.Read(path);

        Assert.True(async.Ok, async.Message);
        Assert.Equal(sync.Text, async.Text);
        Assert.Equal(sync.Encoding, async.Encoding);
        Assert.Equal(sync.Lines, async.Lines);
    }

    [Fact]
    public async Task StaleTempFile_DoesNotBreakReadOrWrite()
    {
        var path = PathFor();
        await File.WriteAllTextAsync(path, "正常内容", Encoding.UTF8);
        await File.WriteAllTextAsync(path + ".snapflow.tmp", "上次崩溃留下的半截内容", Encoding.UTF8);

        var read = MarkdownFileStore.Read(path);
        Assert.True(read.Ok, read.Message);
        Assert.Equal("正常内容", read.Text);

        var write = await MarkdownFileStore.WriteAsync(path, "新内容", MarkdownEncoding.Utf8, _draftRoot, _backupRoot);
        Assert.True(write.Ok, write.Message);
        Assert.Equal("新内容", await File.ReadAllTextAsync(path, Encoding.UTF8));
        Assert.False(File.Exists(path + ".snapflow.tmp"));
    }

    // ── 阈值与计数 ────────────────────────────────────────────────────────

    [Fact]
    public async Task OversizedDocument_IsFlaggedButStillReadable()
    {
        var path = PathFor("big.md");
        var text = new string('a', (int)MarkdownFileStore.PreviewThresholdBytes + 1);

        var write = await MarkdownFileStore.WriteAsync(path, text, MarkdownEncoding.Utf8, _draftRoot, _backupRoot);
        Assert.True(write.Ok, write.Message);

        var read = MarkdownFileStore.Read(path);
        Assert.True(read.Ok, read.Message);
        Assert.True(read.TooLarge, "超过 2 MB 必须被标记为只读预览");
        Assert.Equal(text, read.Text);
        Assert.Contains("预览", read.Message);
    }

    [Fact]
    public async Task LineCount_HandlesLfAndCrlf()
    {
        var path = PathFor();
        await MarkdownFileStore.WriteAsync(path, "a\r\nb\nc", MarkdownEncoding.Utf8, _draftRoot, _backupRoot);

        var read = MarkdownFileStore.Read(path);
        Assert.Equal(3, read.Lines);
    }

    // ── 失败分类 ──────────────────────────────────────────────────────────

    [Fact]
    public void MissingFile_IsNotFound()
    {
        var read = MarkdownFileStore.Read(PathFor("missing.md"));

        Assert.Equal(MarkdownFileError.NotFound, read.Error);
        Assert.False(read.Ok);
        Assert.Contains("不存在", read.Message);
    }

    [Fact]
    public void Directory_IsRejectedAsFilePath()
    {
        var read = MarkdownFileStore.Read(_root);
        Assert.Equal(MarkdownFileError.InvalidPath, read.Error);
    }

    [Fact]
    public async Task IllegalFileName_IsRejected()
    {
        var path = Path.Combine(_root, "bad|name.md");
        var write = await MarkdownFileStore.WriteAsync(path, "内容", MarkdownEncoding.Utf8, _draftRoot, _backupRoot);

        Assert.Equal(MarkdownFileError.InvalidPath, write.Error);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task ReadOnlyFile_IsReportedAsReadOnly()
    {
        var path = PathFor();
        Assert.True((await MarkdownFileStore.WriteAsync(path, "内容", MarkdownEncoding.Utf8, _draftRoot, _backupRoot)).Ok);

        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            var result = await MarkdownFileStore.WriteAsync(path, "新内容", MarkdownEncoding.Utf8, _draftRoot, _backupRoot);

            Assert.Equal(MarkdownFileError.ReadOnly, result.Error);
            Assert.Contains("只读", result.Message);
            Assert.Equal("内容", await File.ReadAllTextAsync(path, Encoding.UTF8));
            Assert.False(File.Exists(path + ".snapflow.tmp"), "只读被拒时不该留下临时文件");
        }
        finally
        {
            // 恢复属性，否则 Dispose 删不掉目录。
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    // ── 草稿 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Draft_RecoveredThenClearedAfterSuccessfulSave()
    {
        var path = PathFor();
        Assert.True((await MarkdownFileStore.WriteAsync(path, "已保存的版本", MarkdownEncoding.Utf8, _draftRoot, _backupRoot)).Ok);

        await MarkdownFileStore.SaveDraftAsync(path, "未保存的编辑", MarkdownEncoding.Utf8, _draftRoot);

        var draft = MarkdownFileStore.TryRecoverDraft(path, _draftRoot);
        Assert.NotNull(draft);
        Assert.Equal("未保存的编辑", draft!.Text);
        Assert.Equal(path, draft.Path);

        var save = await MarkdownFileStore.WriteAsync(path, "未保存的编辑", MarkdownEncoding.Utf8, _draftRoot, _backupRoot);
        Assert.True(save.Ok, save.Message);

        Assert.Null(MarkdownFileStore.TryRecoverDraft(path, _draftRoot));
        Assert.Equal("未保存的编辑", await File.ReadAllTextAsync(path, Encoding.UTF8));
    }

    [Fact]
    public async Task EnumerateDrafts_FindsSavedDraft()
    {
        var path = PathFor();
        await MarkdownFileStore.SaveDraftAsync(path, "草稿内容", MarkdownEncoding.Utf8, _draftRoot);

        var list = MarkdownFileStore.EnumerateDrafts(_draftRoot);

        Assert.Single(list);
        Assert.Equal(path, list[0].Path);
        Assert.Equal("草稿内容", list[0].Text);
    }

    [Fact]
    public async Task BlankDraft_ClearsPreviousDraft()
    {
        var path = PathFor();
        await MarkdownFileStore.SaveDraftAsync(path, "有效草稿", MarkdownEncoding.Utf8, _draftRoot);
        Assert.NotNull(MarkdownFileStore.TryRecoverDraft(path, _draftRoot));

        // 用户把内容全删了：继续留旧草稿会造成"恢复出已删除的内容"。
        await MarkdownFileStore.SaveDraftAsync(path, "   ", MarkdownEncoding.Utf8, _draftRoot);

        Assert.Null(MarkdownFileStore.TryRecoverDraft(path, _draftRoot));
    }

    [Fact]
    public async Task PruneDrafts_KeepsFreshAndRemovesStale()
    {
        var fresh = PathFor("fresh.md");
        var stale = PathFor("stale.md");
        await MarkdownFileStore.SaveDraftAsync(fresh, "新的草稿", MarkdownEncoding.Utf8, _draftRoot);
        await MarkdownFileStore.SaveDraftAsync(stale, "很老的草稿", MarkdownEncoding.Utf8, _draftRoot);

        // 把老草稿的元数据时间改成 40 天前（等价于"上次崩溃留下的"）。
        // 元数据里的路径是 JSON 转义过的，按字段比对而不是按字符串包含来找。
        var staleMeta = Directory.GetFiles(_draftRoot, "*.json")
            .Single(f =>
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(f));
                return doc.RootElement.TryGetProperty("Path", out var p)
                       && string.Equals(p.GetString(), stale, StringComparison.OrdinalIgnoreCase);
            });
        var meta = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(staleMeta))!;
        meta["SavedUtc"] = DateTimeOffset.UtcNow.AddDays(-40).ToString("O");
        File.WriteAllText(staleMeta, System.Text.Json.JsonSerializer.Serialize(meta));

        var removed = MarkdownFileStore.PruneDrafts(TimeSpan.FromDays(30), _draftRoot);

        Assert.Equal(1, removed);
        Assert.NotNull(MarkdownFileStore.TryRecoverDraft(fresh, _draftRoot));
        Assert.Null(MarkdownFileStore.TryRecoverDraft(stale, _draftRoot));
    }

    [Fact]
    public void PruneDrafts_RemovesOrphanBodyWithoutMetadata()
    {
        // 写草稿是"先正文后元数据"：中途被杀掉会留下只有 .md 的孤儿，它永远等不到元数据。
        Directory.CreateDirectory(_draftRoot);
        var orphan = Path.Combine(_draftRoot, "deadbeefdeadbeef.md");
        File.WriteAllText(orphan, "半截草稿");

        MarkdownFileStore.PruneDrafts(TimeSpan.FromDays(30), _draftRoot);

        Assert.False(File.Exists(orphan));
    }

    [Fact]
    public void PruneDrafts_OnMissingFolder_IsNoOp()
    {
        Assert.Equal(0, MarkdownFileStore.PruneDrafts(TimeSpan.FromDays(30), Path.Combine(_root, "不存在的目录")));
    }

    [Fact]
    public void SavePastedImage_WritesUnderImgFolderAndReturnsRelativeLink()
    {
        var bytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4 };
        var rel = MarkdownFileStore.SavePastedImage(_root, "shot.JPG", bytes);

        Assert.NotNull(rel);
        Assert.StartsWith("img/img-", rel);
        Assert.EndsWith(".jpg", rel);
        var full = Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(full));
        Assert.Equal(bytes, File.ReadAllBytes(full));
    }

    [Fact]
    public void SavePastedImage_FallsBackToPngForUnknownExtension()
    {
        var rel = MarkdownFileStore.SavePastedImage(_root, "clipboard.exe", [1, 2, 3]);

        Assert.NotNull(rel);
        Assert.EndsWith(".png", rel);
    }

    [Fact]
    public void MigrateDraftImages_MovesReferencedImagesIntoTargetDocFolder()
    {
        var rel = MarkdownFileStore.SavePastedImage(_draftRoot, "clip.png", [10, 20, 30])!;
        var fileName = Path.GetFileName(rel);
        var targetDocDir = Path.Combine(_root, "notes");
        Directory.CreateDirectory(targetDocDir);

        var moved = MarkdownFileStore.MigrateDraftImages(_draftRoot, targetDocDir, $"示例\n![]({rel})\n");

        Assert.Equal(1, moved);
        Assert.False(File.Exists(Path.Combine(_draftRoot, "img", fileName)));
        Assert.True(File.Exists(Path.Combine(targetDocDir, "img", fileName)));
    }
}
