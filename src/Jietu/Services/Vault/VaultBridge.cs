using System.Buffers;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Dispatching;

namespace Jietu;

/// <summary>返回给扩展的登录条目：含密码（填充需要）与可选动态验证码，仅限已解锁 + 已关联令牌。</summary>
public sealed record VaultBridgeLogin(
    string Title,
    string Username,
    string Password,
    string Url,
    string? TotpCode = null,
    int? TotpRemainingSeconds = null);

/// <summary>
/// 本机命名管道桥：浏览器扩展的原生消息宿主进程经此管道与主程序通信。
/// 管道 ACL 只允许当前用户；协议层的准入靠「关联令牌」——扩展首次连接时
/// 出示随机令牌，桌面端弹窗确认后只保存其 SHA-256，此后每条请求比对哈希。
/// </summary>
public static class VaultBridgeProtocol
{
    /// <summary>单次返回条目上限（每条都含明文密码，返回越少泄漏面越小）。</summary>
    public const int MaxReturnedLogins = 5;

    /// <summary>取 host 供审计记录用：不记录完整 URL，避免把路径里的敏感信息带进审计。</summary>
    public static string HostOfUrl(string url) => HostOf(url);

    /// <summary>
    /// URL 匹配：host 精确（含子域后缀匹配），忽略协议/端口/路径。纯函数可单测。
    ///
    /// 后缀匹配只对"机构主域"开放：单标签 host（`com`）与多级公共后缀（`github.io`）
    /// 一律降级为精确相等，否则 `evil.github.io` 会命中 `github.io` 条目并自动填充密码。
    /// </summary>
    public static bool UrlMatches(string entryUrl, string requestUrl)
    {
        if (string.IsNullOrWhiteSpace(entryUrl) || string.IsNullOrWhiteSpace(requestUrl))
        {
            return false;
        }

        var entryHost = HostOf(entryUrl);
        var requestHost = HostOf(requestUrl);
        if (entryHost.Length == 0 || requestHost.Length == 0)
        {
            return false;
        }

        if (requestHost.Equals(entryHost, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!VaultSuffixPolicy.AllowsSuffixMatch(entryHost))
        {
            return false;
        }

        // 带前导点比较：`notgithub.com` 不会命中 `github.com`。
        return requestHost.EndsWith("." + entryHost, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>同站点精确 host 匹配（含 www. 等价，不含子域后缀），用于 SaveLoginAsync 更新定位，防止子域覆盖主域凭据。</summary>
    public static bool ExactHostMatches(string entryUrl, string requestUrl)
    {
        if (string.IsNullOrWhiteSpace(entryUrl) || string.IsNullOrWhiteSpace(requestUrl))
        {
            return false;
        }

        var entryHost = HostOf(entryUrl);
        var requestHost = HostOf(requestUrl);
        return entryHost.Length > 0
            && requestHost.Length > 0
            && requestHost.Equals(entryHost, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>取 URL 的 host；没有 scheme 的裸域名（如 "example.com" 或 "example.com:8080/login"）同样解析出纯 host；www. 前缀视作等价。</summary>
    private static string HostOf(string url)
    {
        var trimmed = url.Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        string text;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "ftp")
        {
            text = uri.Host;
        }
        else if (!trimmed.Contains("://", StringComparison.Ordinal)
                 && Uri.TryCreate("https://" + trimmed, UriKind.Absolute, out var schemeless))
        {
            text = schemeless.Host;
        }
        else
        {
            text = trimmed.TrimEnd('/');
            var slash = text.IndexOf('/');
            text = slash > 0 ? text[..slash] : text;
        }

        return text.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? text[4..] : text;
    }
}

internal sealed class VaultBridge : IDisposable
{
    public const string PipeName = "SnapFlowVault";

    private readonly DispatcherQueue _queue;
    private readonly VaultSession _vault;
    private readonly Func<AppSettings> _settings;
    private readonly CancellationTokenSource _cts = new();
    private Task? _acceptLoop;

    /// <summary>配对槽位（原子占用，防并发连接同时"抢到"）。</summary>
    private readonly VaultPairingGate _pairing = new();

    /// <summary>请求限流：60 次/分钟，超限暂停 60 秒。</summary>
    private readonly VaultRateLimiter _limiter = new();

    /// <summary>内存审计（200 条，不落盘、不含用户名与口令）。</summary>
    private readonly VaultAuditLog _audit = new();

    /// <summary>UI 订阅：弹出关联确认（displayName 供用户核对），CompletePair 给出结果。</summary>
    public event Action<string, string>? PairRequested;

    public VaultBridge(DispatcherQueue queue, VaultSession vault, Func<AppSettings> settings)
    {
        _queue = queue;
        _vault = vault;
        _settings = settings;
    }

    /// <summary>供设置页展示"最近的取用记录"。</summary>
    public IReadOnlyList<VaultAuditRecord> RecentAudit => _audit.Snapshot();

    public void Start()
    {
        _acceptLoop ??= Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    /// <summary>UI 线程调用：处理关联确认结果。</summary>
    public void CompletePair(string pairId, bool accept)
    {
        var pending = _pairing.Current;
        if (pending?.PairId != pairId)
        {
            return;
        }

        if (accept)
        {
            var data = _vault.Data;
            if (data == null)
            {
                // 等待用户确认期间库已锁定：绝不能回传 paired=true。
                _pairing.Complete(pairId, false);
                return;
            }

            data.TrustedBrowsers.RemoveAll(b => b.TokenHash == pending.TokenHash);
            data.TrustedBrowsers.Add(new VaultTrustedBrowser
            {
                Id = Guid.NewGuid().ToString("N"),
                DisplayName = pending.DisplayName,
                TokenHash = pending.TokenHash,
            });

            // 走异步保存管线：配对是低频操作，但没必要为它开一条同步写盘路径。
            _vault.RequestSave();
        }

        _pairing.Complete(pairId, accept);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreatePipe();
                await pipe.WaitForConnectionAsync(ct);
                var clientPipe = pipe;
                pipe = null;
                _ = Task.Run(() => HandleClientAsync(clientPipe, ct), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                Log.Info("VaultBridge 管道接受失败：" + ex.Message);
                pipe?.Dispose();
                try
                {
                    await Task.Delay(2000, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private static readonly Lazy<PipeSecurity> CurrentUserPipeSecurity = new(() =>
    {
        var security = new PipeSecurity();
        using var identity = WindowsIdentity.GetCurrent();
        security.AddAccessRule(new PipeAccessRule(
            identity.User!,
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        return security;
    });

    /// <summary>管道 ACL：只允许当前用户完全控制（自定义 SD 取代默认 DACL，其余账户无任何权限）。</summary>
    private static NamedPipeServerStream CreatePipe()
    {
        // 注意：CurrentUserOnly 与自定义 PipeSecurity 互斥（运行时校验拒绝）；
        // 同用户限制由显式 DACL 承担。
        return NamedPipeServerStreamAcl.Create(
            PipeName,
            PipeDirection.InOut,
            4,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            0,
            0,
            CurrentUserPipeSecurity.Value);
    }

    private const int MaxPipeLineBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions CamelJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        try
        {
            await using var writer = new StreamWriter(pipe, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };
            var reader = new PipeLineReader(pipe, MaxPipeLineBytes);
            while (!ct.IsCancellationRequested && pipe.IsConnected)
            {
                var (line, tooLarge) = await reader.ReadLineAsync(ct);
                if (tooLarge)
                {
                    await writer.WriteLineAsync(Error("message-too-large"));
                    return;
                }

                if (line == null)
                {
                    return;
                }

                if (line.Length == 0)
                {
                    continue;
                }

                var response = await HandleMessageAsync(line, ct);
                await writer.WriteLineAsync(response);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
            // 客户端断开是常态，不是错误。
        }
        catch (Exception ex)
        {
            Log.Info("VaultBridge 客户端处理失败：" + ex.Message);
        }
        finally
        {
            try { pipe.Dispose(); } catch { }
        }
    }

    /// <summary>按 4KB 块缓冲读取以 \n 结尾的请求行，跨消息保留余下字节且强制限长。</summary>
    private sealed class PipeLineReader(Stream stream, int maxBytes)
    {
        private readonly byte[] _chunk = new byte[4096];
        private int _pos;
        private int _len;

        public async Task<(string? Line, bool TooLarge)> ReadLineAsync(CancellationToken ct)
        {
            using var ms = new MemoryStream();
            while (true)
            {
                if (_pos >= _len)
                {
                    _pos = 0;
                    _len = await stream.ReadAsync(_chunk.AsMemory(0, _chunk.Length), ct);
                    if (_len == 0)
                    {
                        return (ms.Length == 0 ? null : Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length), false);
                    }
                }

                while (_pos < _len)
                {
                    var b = _chunk[_pos++];
                    if (b == '\n')
                    {
                        return (Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length), false);
                    }

                    if (b == '\r')
                    {
                        continue;
                    }

                    if (ms.Length >= maxBytes)
                    {
                        return (null, true);
                    }

                    ms.WriteByte(b);
                }
            }
        }
    }

    internal async Task<string> HandleMessageAsync(string line, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var type = doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
            return type switch
            {
                "hello" => await HandleHelloAsync(doc.RootElement, ct),
                "status" => await StatusAsync(),
                "get-logins" => await GetLoginsAsync(doc.RootElement),
                "save-login" => await SaveLoginAsync(doc.RootElement),
                "generate" => Generate(doc.RootElement),
                _ => Error("unknown-type"),
            };
        }
        catch (JsonException)
        {
            return Error("bad-json");
        }
    }

    /// <summary>
    /// 把对会话状态的读取编组到 UI 线程执行：VaultData 只允许 UI 线程读写
    /// （见 VaultModels 的线程纪律），桥线程池直接遍历 Entries/TrustedBrowsers
    /// 会与编辑器并发写撕裂。lambda 必须只返回 string / 值类型 / 不可变快照，
    /// 不得把活对象带出 UI 线程。
    /// </summary>
    private async Task<T> ReadVaultAsync<T>(Func<VaultSession, T> read)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.TryEnqueue(() =>
            {
                try
                {
                    tcs.TrySetResult(read(_vault));
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }))
        {
            throw new InvalidOperationException("UI 线程不可用，无法读取密码库状态。");
        }

        return await tcs.Task.ConfigureAwait(false);
    }

    private async Task<string> HandleHelloAsync(JsonElement root, CancellationToken ct)
    {
        if (!_limiter.TryAcquire(out var retryAfter))
        {
            _audit.Record("pair", VaultAuditResult.RateLimited);
            return Json(new { type = "error", reason = "rate-limited", retryAfterSeconds = retryAfter });
        }

        if (!_settings().VaultBrowserIntegration)
        {
            return Error("integration-disabled");
        }

        var token = GetString(root, "token");
        if (token is not { Length: >= 32 })
        {
            return Error("bad-token");
        }

        var tokenHash = Hashing.OfText(token);
        var displayName = SanitizeDisplayName(GetString(root, "name"));
        var (trusted, unlocked) = await ReadVaultAsync(v => (
            v.Data?.TrustedBrowsers.Any(b => b.TokenHash == tokenHash) == true,
            v.IsUnlocked));

        if (trusted)
        {
            return Json(new { type = "hello-result", ok = true, paired = true, locked = !unlocked });
        }

        if (!unlocked)
        {
            return Json(new { type = "hello-result", ok = false, paired = false, locked = true, reason = "vault-locked" });
        }

        // 未关联：弹桌面确认。同一时刻只允许一个待确认请求，其余直接拒绝。
        // TryBegin 把"判断是否已有等待"和"占位"放进同一个临界区：
        // 原来的先判 null 再赋值在并发连接下会让两个请求都认为自己抢到了。
        var pairId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pairing.TryBegin(new VaultPairingGate.PendingPair(pairId, displayName, tokenHash, tcs)))
        {
            return Error("pair-busy");
        }

        _queue.TryEnqueue(() => PairRequested?.Invoke(pairId, displayName));

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var timeout = Task.Delay(60_000, timeoutCts.Token);
        bool accepted;
        try
        {
            var finished = await Task.WhenAny(tcs.Task, timeout).WaitAsync(ct).ConfigureAwait(false);
            accepted = finished == tcs.Task && tcs.Task.Result;
        }
        catch (OperationCanceledException)
        {
            accepted = false;
        }
        finally
        {
            timeoutCts.Cancel();
        }

        // 只清掉自己那一个槽位：若已超时并被新请求占用，不能把新请求一起清掉。
        _pairing.Abandon(pairId);

        return accepted
            ? Json(new { type = "hello-result", ok = true, paired = true, locked = false })
            : Error("pair-rejected");
    }

    private async Task<string> StatusAsync()
    {
        if (!_limiter.TryAcquire(out var retryAfter))
        {
            return Json(new { type = "error", reason = "rate-limited", retryAfterSeconds = retryAfter });
        }

        if (!_settings().VaultBrowserIntegration)
        {
            return Json(new
            {
                type = "status",
                exists = false,
                locked = true,
                blocked = (string?)null,
                formatVersion = 0,
                integration = false,
            });
        }

        var (exists, locked, blockKind, blockReason) = await ReadVaultAsync(v => (
            v.Exists,
            !v.IsUnlocked,
            v.Block.Kind,
            v.Block.Reason));
        // blocked 为 null 表示"库可用/未创建"；有值时是 newer-version / integrity / unknown-file。
        // formatVersion 只用于让扩展区分"正常库"与"损坏"，不做任何解密推测。
        var formatVersion = blockKind switch
        {
            VaultBlockKind.None => exists ? 2 : 0,
            _ => 0,
        };
        return Json(new
        {
            type = "status",
            exists,
            locked,
            blocked = blockKind == VaultBlockKind.None ? null : blockReason,
            formatVersion,
            integration = _settings().VaultBrowserIntegration,
        });
    }

    /// <summary>get-logins 的判定结果：错误 reason / 锁定 / 已过滤的条目快照三选一（Result 对应审计分类）。</summary>
    private sealed record LoginsOutcome(VaultAuditResult? Result, string? Error, string? Detail, bool Locked, VaultBridgeLogin[] Entries);

    private async Task<string> GetLoginsAsync(JsonElement root)
    {
        var url = GetString(root, "url") ?? "";
        var host = VaultBridgeProtocol.HostOfUrl(url);

        // 限流放在最前：异常程序连"探测开关状态"都不该有免费额度。
        if (!_limiter.TryAcquire(out var retryAfter))
        {
            _audit.Record(host, VaultAuditResult.RateLimited);
            return Json(new { type = "error", reason = "rate-limited", retryAfterSeconds = retryAfter });
        }

        // 集成开关必须在每条取凭据的请求上生效：只在配对时检查的话，
        // 用户关闭集成后已配对的扩展仍能继续读密码。
        if (!_settings().VaultBrowserIntegration)
        {
            _audit.Record(host, VaultAuditResult.IntegrationDisabled);
            return Error("integration-disabled");
        }

        var token = GetString(root, "token");
        var outcome = await ReadVaultAsync(v =>
        {
            // 阻断态必须显式告诉扩展，否则扩展会把"读不到"当成"没有这个站点的密码"。
            if (v.IsBlocked)
            {
                return new LoginsOutcome(VaultAuditResult.Blocked, "vault-blocked", v.Block.Reason, false, []);
            }

            if (!v.IsUnlocked)
            {
                return new LoginsOutcome(null, null, null, true, []);
            }

            var tokenHash = token is { Length: >= 32 } ? Hashing.OfText(token) : null;
            if (tokenHash == null
                || v.Data?.TrustedBrowsers.Any(b => b.TokenHash == tokenHash) != true)
            {
                return new LoginsOutcome(VaultAuditResult.NotPaired, "not-paired", null, false, []);
            }

            // 只返回该域名的前 5 条：填充菜单放不下更多，而返回越少，单次请求的泄漏面越小
            // （每一条都含明文密码）。回收站条目不在 Entries 里，天然被排除。
            var entries = v.Data!.Entries
                .Where(e => e.Kind == "login" && VaultBridgeProtocol.UrlMatches(e.Url, url))
                .OrderByDescending(e => e.UpdatedUtc)
                .Take(VaultBridgeProtocol.MaxReturnedLogins)
                .Select(e => ToBridgeLogin(e))
                .ToArray();
            return new LoginsOutcome(null, null, null, false, entries);
        });

        if (outcome.Result is { } denied)
        {
            _audit.Record(host, denied);
            return outcome.Detail is { } detail
                ? Json(new { type = "error", reason = outcome.Error, detail })
                : Error(outcome.Error!);
        }

        if (outcome.Locked)
        {
            _audit.Record(host, VaultAuditResult.VaultLocked);
            return Json(new { type = "logins", locked = true, entries = Array.Empty<VaultBridgeLogin>() });
        }

        _audit.Record(host, VaultAuditResult.Ok, outcome.Entries.Length);
        return Json(new { type = "logins", locked = false, entries = outcome.Entries });
    }

    internal static VaultBridgeLogin ToBridgeLogin(VaultEntry entry, DateTimeOffset? at = null)
    {
        string? code = null;
        int? remaining = null;
        if (!string.IsNullOrWhiteSpace(entry.TotpSecret) && Totp.DecodeBase32(entry.TotpSecret).Length > 0)
        {
            try
            {
                var now = at ?? DateTimeOffset.UtcNow;
                code = Totp.Compute(entry.TotpSecret, now);
                remaining = Totp.RemainingSeconds(now);
            }
            catch (Exception ex)
            {
                Log.Info("VaultBridge 计算 TOTP 失败：" + ex.Message);
            }
        }

        return new VaultBridgeLogin(entry.Title, entry.Username, entry.Password, entry.Url, code, remaining);
    }

    private sealed record SaveLoginOutcome(VaultAuditResult? Result, string? Error, string? Detail, bool Locked, bool Created);

    private async Task<string> SaveLoginAsync(JsonElement root)
    {
        var url = (GetString(root, "url") ?? "").Trim();
        var host = VaultBridgeProtocol.HostOfUrl(url);

        if (!_limiter.TryAcquire(out var retryAfter))
        {
            _audit.Record(host, VaultAuditResult.RateLimited);
            return Json(new { type = "error", reason = "rate-limited", retryAfterSeconds = retryAfter });
        }

        if (!_settings().VaultBrowserIntegration)
        {
            _audit.Record(host, VaultAuditResult.IntegrationDisabled);
            return Error("integration-disabled");
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrEmpty(host))
        {
            return Error("bad-url");
        }

        var username = (GetString(root, "username") ?? "").Trim();
        var password = GetString(root, "password") ?? "";
        var rawTitle = (GetString(root, "title") ?? "").Trim();
        var title = rawTitle.Length > 0 ? rawTitle : host;

        if (password.Length == 0
            || password.Length > VaultLimits.MaxFieldChars
            || username.Length > VaultLimits.MaxFieldChars
            || title.Length > VaultLimits.MaxFieldChars
            || url.Length > VaultLimits.MaxFieldChars)
        {
            return Error("bad-fields");
        }

        var token = GetString(root, "token");
        var outcome = await ReadVaultAsync(v =>
        {
            if (v.IsBlocked)
            {
                return new SaveLoginOutcome(VaultAuditResult.Blocked, "vault-blocked", v.Block.Reason, false, false);
            }

            if (!v.IsUnlocked)
            {
                return new SaveLoginOutcome(null, null, null, true, false);
            }

            if (v.IsBusyChangingPassword)
            {
                return new SaveLoginOutcome(VaultAuditResult.Blocked, "vault-busy", "正在修改主密码，请稍后再保存。", false, false);
            }

            var tokenHash = token is { Length: >= 32 } ? Hashing.OfText(token) : null;
            if (tokenHash == null
                || v.Data?.TrustedBrowsers.Any(b => b.TokenHash == tokenHash) != true)
            {
                return new SaveLoginOutcome(VaultAuditResult.NotPaired, "not-paired", null, false, false);
            }

            var data = v.Data!;
            var now = DateTimeOffset.UtcNow;
            var existing = data.Entries.FirstOrDefault(e =>
                e.Kind == "login"
                && VaultBridgeProtocol.ExactHostMatches(e.Url, url)
                && string.Equals(e.Username, username, StringComparison.OrdinalIgnoreCase));

            if (existing != null)
            {
                var passwordChanged = !string.Equals(existing.Password, password, StringComparison.Ordinal);
                var titleChanged = rawTitle.Length > 0 && !string.Equals(existing.Title, rawTitle, StringComparison.Ordinal);
                if (passwordChanged || titleChanged)
                {
                    existing.History ??= [];
                    VaultHistoryService.Record(existing, existing.UpdatedUtc);
                    existing.Password = password;
                    if (titleChanged)
                    {
                        existing.Title = rawTitle;
                    }

                    existing.UpdatedUtc = now;
                    v.RequestSave();
                }

                return new SaveLoginOutcome(null, null, null, false, false);
            }

            data.Entries.Add(new VaultEntry
            {
                Id = Guid.NewGuid().ToString("N"),
                Kind = "login",
                Title = title,
                Username = username,
                Password = password,
                Url = url,
                CreatedUtc = now,
                UpdatedUtc = now,
            });
            v.RequestSave();
            return new SaveLoginOutcome(null, null, null, false, true);
        });

        if (outcome.Result is { } denied)
        {
            _audit.Record(host, denied);
            return outcome.Detail is { } detail
                ? Json(new { type = "error", reason = outcome.Error, detail })
                : Error(outcome.Error!);
        }

        if (outcome.Locked)
        {
            _audit.Record(host, VaultAuditResult.VaultLocked);
            return Json(new { type = "save-result", ok = false, locked = true });
        }

        _audit.Record(host, VaultAuditResult.Ok, 1);
        return Json(new { type = "save-result", ok = true, created = outcome.Created });
    }

    private string Generate(JsonElement root)
    {
        if (!_limiter.TryAcquire(out var retryAfter))
        {
            return Json(new { type = "error", reason = "rate-limited", retryAfterSeconds = retryAfter });
        }

        if (!_settings().VaultBrowserIntegration)
        {
            return Error("integration-disabled");
        }

        try
        {
            var password = GetInt(root, "words") is > 0 and var words
                ? PasswordGenerator.GeneratePassphrase(Math.Clamp(words, PasswordGenerator.MinWords, PasswordGenerator.MaxWords))
                : PasswordGenerator.Generate(
                    Math.Clamp(GetInt(root, "length") ?? 16, PasswordGenerator.MinLength, PasswordGenerator.MaxLength));
            return Json(new { type = "generated", password });
        }
        catch (Exception ex)
        {
            // reason 是协议码不是文案：中文异常文本不进协议，只进日志。
            Log.Info("VaultBridge 生成密码失败：" + ex.Message);
            return Error("generate-failed");
        }
    }

    private static string SanitizeDisplayName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "未知浏览器";
        }

        var sb = new System.Text.StringBuilder(Math.Min(raw.Length, 64));
        foreach (var ch in raw.Trim())
        {
            if (char.IsControl(ch))
            {
                continue;
            }

            sb.Append(ch);
            if (sb.Length >= 64)
            {
                break;
            }
        }

        return sb.Length > 0 ? sb.ToString() : "未知浏览器";
    }

    private static string? GetString(JsonElement root, string name)
        => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? GetInt(JsonElement root, string name)
        => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    private static string Error(string reason) => Json(new { type = "error", reason });

    private static string Json(object payload)
        => JsonSerializer.Serialize(payload, CamelJsonOptions);

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _acceptLoop?.Wait(1500);
        }
        catch
        {
            // 关闭时不等待卡死的连接。
        }

        _cts.Dispose();
    }
}
