using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jietu;

/// <summary>
/// 一次编辑会话的状态机：当前文本、脏标记、保存单飞、写入快照。
///
/// 三条规则是这个类存在的理由（也是"连点两次保存"和"旧内容覆盖新内容"的根治办法）：
/// ① 单飞：同一时刻只允许一个写盘任务，重复点击返回同一个 Task，按钮据此禁用；
/// ② 快照：写盘用的是"发起那一刻"的文本；写入期间用户继续编辑，写完仍然是脏的；
/// ③ 失败不回滚：保存失败时脏标记保留，内容留在内存里，绝不假装已保存。
///
/// persist 可注入：单元测试用它替换真实写盘，才能数清"到底写了几次"。
/// 生产代码不传，默认走 MarkdownFileStore。
/// </summary>
internal sealed class MarkdownSession
{
    private readonly object _gate = new();
    private readonly Func<string, string, MarkdownEncoding, Task<MarkdownWriteResult>> _persist;

    private string _text = string.Empty;
    private string _lastSavedText = string.Empty;
    private string? _path;
    private MarkdownEncoding _encoding = MarkdownEncoding.Utf8;
    private MarkdownFileStamp? _stamp;
    private Task<MarkdownWriteResult>? _inFlight;

    /// <summary>代际号。每次 Open/Reset 自增：在途写盘完成时要靠它判断"这份结果还属于当前文档吗"，
    /// 否则打开新文件后，上一个文件的保存结果会把新会话标记成"已保存"。</summary>
    private int _generation;

    public MarkdownSession(Func<string, string, MarkdownEncoding, Task<MarkdownWriteResult>>? persist = null)
    {
        _persist = persist ?? ((path, text, encoding) => MarkdownFileStore.WriteAsync(path, text, encoding));
    }

    public string? Path
    {
        get { lock (_gate) { return _path; } }
    }

    public string Text
    {
        get { lock (_gate) { return _text; } }
    }

    public MarkdownEncoding Encoding
    {
        get { lock (_gate) { return _encoding; } }
    }

    /// <summary>最后一次成功写盘后记下的文件指纹，供"外部是否改过"的冲突检测。</summary>
    public MarkdownFileStamp? Stamp
    {
        get { lock (_gate) { return _stamp; } }
    }

    public bool IsDirty
    {
        get { lock (_gate) { return !string.Equals(_text, _lastSavedText, StringComparison.Ordinal); } }
    }

    /// <summary>是否有写盘任务在途。窗口用它控制保存按钮的可用状态。</summary>
    public bool IsSaving
    {
        get { lock (_gate) { return _inFlight is not null; } }
    }

    /// <summary>
    /// 当前代际号。跨 await 的调用方拿它判断"回来时还是同一个文档吗"——
    /// 例如保存前向页面要全文，等回应期间用户可能已经打开了另一个文件。
    /// </summary>
    public int Generation
    {
        get { lock (_gate) { return _generation; } }
    }

    /// <summary>打开（或另存为后重新绑定）一个文件：文本成为新的"已保存基线"，脏标记清零。</summary>
    public void Open(string path, string text, MarkdownEncoding encoding, MarkdownFileStamp? stamp = null)
    {
        lock (_gate)
        {
            _path = path;
            _text = text;
            _lastSavedText = text;
            _encoding = encoding;
            _stamp = stamp;
            _generation++;
            _inFlight = null;
        }
    }

    /// <summary>回到"没有文件"的空白状态（关闭窗口时用，避免下次唤出还留着上一个文档）。</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _path = null;
            _text = string.Empty;
            _lastSavedText = string.Empty;
            _encoding = MarkdownEncoding.Utf8;
            _stamp = null;
            _generation++;
            _inFlight = null;
        }
    }

    /// <summary>用户改了内容。只更新状态，不触发写盘——自动保存的计时在窗口层（UI 计时器更省线程）。</summary>
    public void MarkEdited(string text)
    {
        lock (_gate)
        {
            _text = text;
        }
    }

    /// <summary>
    /// 保存。重复调用返回同一个 Task（单飞）；写盘内容取发起时的快照。
    /// 没有绑定文件时返回失败结果而不是抛异常——调用方不该为了"没路径"写 try/catch。
    /// </summary>
    public Task<MarkdownWriteResult> SaveAsync()
    {
        lock (_gate)
        {
            if (_inFlight is not null)
            {
                return _inFlight;
            }

            var path = _path;
            if (string.IsNullOrWhiteSpace(path))
            {
                return Task.FromResult<MarkdownWriteResult>(new MarkdownWriteResult
                {
                    Error = MarkdownFileError.InvalidPath,
                    Message = "还没有绑定文件，请先「另存为」。",
                });
            }

            var snapshot = _text;
            var encoding = _encoding;
            var generation = _generation;

            // 单飞：交给调用方的是 completion，而"清掉单飞标记"发生在 completion 完成之前。
            // 这样 await SaveAsync() 返回时 IsSaving 一定是 false——不会出现
            // "任务其实早就写完、标记还挂着"的窗口期（那样保存按钮会一直灰着）。
            // 锁内创建是为了让"检查 _inFlight → 启动任务 → 回填"三步原子：
            // 两次并发调用不可能各写一遍。
            var completion = new TaskCompletionSource<MarkdownWriteResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _inFlight = completion.Task;

            _ = RunAsync(path, snapshot, encoding, generation).ContinueWith(
                completed =>
                {
                    lock (_gate)
                    {
                        if (_inFlight == completion.Task)
                        {
                            _inFlight = null;
                        }
                    }

                    if (completed.IsCanceled)
                    {
                        completion.TrySetCanceled();
                    }
                    else if (completed.IsFaulted)
                    {
                        completion.TrySetException(completed.Exception!);
                    }
                    else
                    {
                        completion.TrySetResult(completed.Result);
                    }
                },
                TaskScheduler.Default);

            return completion.Task;
        }
    }

    /// <summary>另存为之后把会话改绑到新文件（内容与基线同步，避免立刻又显示为脏）。</summary>
    public void Rebind(string path, string text, MarkdownEncoding encoding, MarkdownFileStamp? stamp = null)
    {
        Open(path, text, encoding, stamp);
    }

    private async Task<MarkdownWriteResult> RunAsync(string path, string snapshot, MarkdownEncoding encoding, int generation)
    {
        try
        {
            var result = await _persist(path, snapshot, encoding).ConfigureAwait(false);
            if (result.Ok)
            {
                lock (_gate)
                {
                    // 关键：基线只认"写进去的那份快照"，并且只在本代内生效。
                    // 写入期间用户又改了内容时，当前文本 ≠ 基线，IsDirty 自然是 true，
                    // 不会被误判成"已保存"；期间换了文档则整条结果都不该碰新会话。
                    if (generation == _generation)
                    {
                        _lastSavedText = snapshot;
                        _encoding = encoding;
                        if (result.Stamp is not null)
                        {
                            _stamp = result.Stamp;
                        }
                    }
                }
            }

            return result;
        }
        catch (Exception ex)
        {
            // 写盘层已经把可预期的失败都分类了，走到这里说明是意料之外的异常。
            // 绝不往上抛：一个保存失败不该把窗口带崩，内容还在内存里。
            return new MarkdownWriteResult
            {
                Error = MarkdownFileError.Unknown,
                Message = "保存失败：" + ex.Message,
            };
        }
    }
}

/// <summary>宿主页与 C# 之间的消息线格式。字段保持短，便于在日志里 grep。</summary>
/// <remarks>
/// 键名必须锁成小写：页面里读的是 <c>msg.type</c> / <c>msg.payload</c>，
/// 而 System.Text.Json 默认按属性名原样输出（Type/Payload），页面会拿到 undefined，
/// 表现为"编辑器永远收不到内容"——这类错查起来非常费时间，所以在这里钉死。
/// </remarks>
internal sealed record EditorWireMessage(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("payload")] string Payload);

internal static class EditorWire
{
    private static readonly JsonSerializerOptions Options = new()
    {
        // 反序列化时容忍大小写差异：页面万一改了键名大小写，不至于整条消息丢掉。
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>
    /// 解析宿主页上报的消息。任何非法输入都返回 null，不抛异常——
    /// 网页端出一次笔误不该让整个窗口崩掉。
    /// </summary>
    public static EditorWireMessage? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            var message = JsonSerializer.Deserialize<EditorWireMessage>(json, Options);
            if (message is null || string.IsNullOrWhiteSpace(message.Type))
            {
                return null;
            }

            return new EditorWireMessage(message.Type, message.Payload ?? string.Empty);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string Serialize(string type, string payload = "")
        => JsonSerializer.Serialize(new EditorWireMessage(type, payload ?? string.Empty), Options);
}
