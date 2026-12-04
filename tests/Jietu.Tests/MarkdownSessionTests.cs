namespace Jietu.Tests;

/// <summary>
/// 保存会话的行为约定。这几个用例看着琐碎，但它们正好对应用户最容易踩的三种情况：
/// 连点两次保存、保存时还在打字、保存失败后以为已经存上了。
/// </summary>
public sealed class MarkdownSessionTests
{
    private static MarkdownWriteResult Ok(string text)
        => new() { Stamp = new MarkdownFileStamp(text.Length, DateTime.UtcNow) };

    [Fact]
    public void Open_StartsClean()
    {
        var session = new MarkdownSession((_, text, _) => Task.FromResult(Ok(text)));

        session.Open(@"C:\notes\a.md", "# 标题", MarkdownEncoding.Utf8Bom);

        Assert.False(session.IsDirty);
        Assert.Equal("# 标题", session.Text);
        Assert.Equal(@"C:\notes\a.md", session.Path);
        Assert.Equal(MarkdownEncoding.Utf8Bom, session.Encoding);
        Assert.False(session.IsSaving);
    }

    [Fact]
    public async Task SaveAsync_WritesAndClearsDirty()
    {
        var written = new List<string>();
        var session = new MarkdownSession((_, text, _) =>
        {
            written.Add(text);
            return Task.FromResult(Ok(text));
        });

        session.Open(@"C:\notes\a.md", "旧内容", MarkdownEncoding.Utf8);
        session.MarkEdited("新内容");

        Assert.True(session.IsDirty);

        var result = await session.SaveAsync();

        Assert.True(result.Ok);
        Assert.False(session.IsDirty);
        Assert.Equal(["新内容"], written);
        Assert.NotNull(session.Stamp);
    }

    [Fact]
    public async Task SaveAsync_IsSingleFlight()
    {
        var calls = 0;
        var gate = new TaskCompletionSource<MarkdownWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new MarkdownSession((_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return gate.Task;
        });

        session.Open(@"C:\notes\a.md", "v1", MarkdownEncoding.Utf8);

        // 连点五次保存：只能有一次真正写盘，五个调用拿到同一个 Task。
        var tasks = Enumerable.Range(0, 5).Select(_ => session.SaveAsync()).ToArray();

        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.All(tasks, task => Assert.Same(tasks[0], task));
        Assert.True(session.IsSaving);

        gate.SetResult(Ok("v1"));
        var result = await tasks[0];

        Assert.True(result.Ok);
        Assert.False(session.IsDirty);
        Assert.False(session.IsSaving);
    }

    [Fact]
    public async Task SaveAsync_StaysDirtyWhenEditedDuringSave()
    {
        var gate = new TaskCompletionSource<MarkdownWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new MarkdownSession((_, _, _) => gate.Task);

        session.Open(@"C:\notes\a.md", "v1", MarkdownEncoding.Utf8);
        var save = session.SaveAsync();

        // 写盘还没回来，用户又敲了一段。
        session.MarkEdited("v2");

        gate.SetResult(Ok("v1"));
        await save;

        // 只把"写进去的那份快照"记为基线，所以仍然是脏的——否则这几行改动就静默丢了。
        Assert.True(session.IsDirty);
        Assert.Equal("v2", session.Text);
    }

    [Fact]
    public async Task SaveAsync_KeepsDirtyWhenWriteFails()
    {
        var session = new MarkdownSession((_, _, _) => Task.FromResult(new MarkdownWriteResult
        {
            Error = MarkdownFileError.AccessDenied,
            Message = "文件被占用或没有写入权限。",
        }));

        session.Open(@"C:\notes\a.md", "v1", MarkdownEncoding.Utf8);
        session.MarkEdited("v2");

        var result = await session.SaveAsync();

        Assert.False(result.Ok);
        Assert.Equal(MarkdownFileError.AccessDenied, result.Error);
        Assert.True(session.IsDirty);
        Assert.Equal("v2", session.Text);
    }

    [Fact]
    public async Task SaveAsync_WithoutPath_ReturnsFailureInsteadOfThrowing()
    {
        var session = new MarkdownSession();

        var result = await session.SaveAsync();

        Assert.False(result.Ok);
        Assert.Equal(MarkdownFileError.InvalidPath, result.Error);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
    }

    [Fact]
    public async Task SaveAsync_CanSaveAgainAfterInstantCompletion()
    {
        // 本地小文件常常一次就写完（任务当场完成）。如果单飞标记这时没被清掉，
        // 第二次编辑后的保存会拿到那个已完成的旧结果，内容就再也写不进磁盘。
        var calls = 0;
        var session = new MarkdownSession((_, text, _) =>
        {
            calls++;
            return Task.FromResult(Ok(text));
        });

        session.Open(@"C:\notes\a.md", "v1", MarkdownEncoding.Utf8);
        await session.SaveAsync();

        session.MarkEdited("v2");
        var second = await session.SaveAsync();

        Assert.True(second.Ok);
        Assert.Equal(2, calls);
        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task SaveAsync_ResultFromPreviousDocumentIsIgnored()
    {
        var gate = new TaskCompletionSource<MarkdownWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new MarkdownSession((_, _, _) => gate.Task);

        session.Open(@"C:\notes\a.md", "v1", MarkdownEncoding.Utf8);
        var save = session.SaveAsync();

        // 旧文件的写盘还没回来，用户已经 Reset 并开始写新内容。
        session.Reset();
        session.MarkEdited("新的内容");

        gate.SetResult(Ok("v1"));
        await save;

        // 上一份结果不许把新会话标记成"已保存"。
        Assert.True(session.IsDirty);
        Assert.Equal("新的内容", session.Text);
        Assert.Null(session.Path);
    }

    [Fact]
    public void Rebind_SwitchesTargetAndResetsBaseline()
    {
        var session = new MarkdownSession((_, text, _) => Task.FromResult(Ok(text)));
        session.Open(@"C:\notes\a.md", "甲", MarkdownEncoding.Utf8);

        session.Rebind(@"C:\notes\b.md", "乙", MarkdownEncoding.Gb18030);

        Assert.Equal(@"C:\notes\b.md", session.Path);
        Assert.Equal("乙", session.Text);
        Assert.False(session.IsDirty);
        Assert.Equal(MarkdownEncoding.Gb18030, session.Encoding);
    }
}

/// <summary>
/// 线格式。重点守两件事：键名必须是页面认识的小写，脏数据不许把宿主带崩。
/// </summary>
public sealed class EditorWireTests
{
    [Fact]
    public void Serialize_UsesLowercaseKeys()
    {
        var json = EditorWire.Serialize("setMarkdown", "# 你好");

        // 页面里读的是 msg.type / msg.payload；键名一旦变成 Type，C# 发什么都收不到。
        Assert.Contains("\"type\":", json, StringComparison.Ordinal);
        Assert.Contains("\"payload\":", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"Type\":", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_AcceptsPageFormat()
    {
        var message = EditorWire.Parse("{\"type\":\"change\",\"payload\":\"正文\"}");

        Assert.NotNull(message);
        Assert.Equal("change", message!.Type);
        Assert.Equal("正文", message.Payload);
    }

    [Fact]
    public void Parse_RoundTripsSerializedMessage()
    {
        var message = EditorWire.Parse(EditorWire.Serialize("openLink", "https://example.com"));

        Assert.NotNull(message);
        Assert.Equal("openLink", message!.Type);
        Assert.Equal("https://example.com", message.Payload);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("不是 JSON")]
    [InlineData("{bad json")]
    [InlineData("{}")]
    [InlineData("{\"payload\":\"没有类型\"}")]
    [InlineData("[1,2,3]")]
    public void Parse_ReturnsNullOnGarbage(string? json)
    {
        Assert.Null(EditorWire.Parse(json));
    }
}
