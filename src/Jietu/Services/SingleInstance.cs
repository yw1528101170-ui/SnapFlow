using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Jietu;

internal static class SingleInstance
{
    private const string BaseMutexName = @"Local\SnapFlow.SingleInstance";
    private const string BaseEventName = @"Local\SnapFlow.Activate";
    private const string BasePipeName = "SnapFlow.ActivatePipe";

    // 开发热重载（--dev）走独立通道：否则开发实例会被已安装版本拦在门外，
    // 反过来调 Restart 时也会把用户真正在用的那份窗口顶掉。
    private static string MutexName => BaseMutexName + ChannelSuffix;
    private static string EventName => BaseEventName + ChannelSuffix;
    private static string PipeName => BasePipeName + ChannelSuffix;

    private static Mutex? _mutex;
    private static EventWaitHandle? _event;
    private static Thread? _thread;
    private static CancellationTokenSource? _pipeCts;
    private static Task? _pipeTask;
    private static volatile bool _stop;

    /// <summary>单实例通道后缀（空 = 正式通道，".dev" = 开发热重载通道）。启动前设置一次。</summary>
    internal static string ChannelSuffix { get; set; } = "";

    public static bool Acquire()
    {
        _stop = false;
        _mutex = new Mutex(false, MutexName);
        try
        {
            if (!_mutex.WaitOne(0))
            {
                _mutex.Dispose();
                _mutex = null;
                return false;
            }
        }
        catch (AbandonedMutexException)
        {
            // 上次进程异常退出，这次接管。
        }

        _event = new EventWaitHandle(false, EventResetMode.AutoReset, EventName);
        return true;
    }

    public static void SignalExisting(string? fileArgument = null)
    {
        if (!string.IsNullOrWhiteSpace(fileArgument))
        {
            try
            {
                using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
                client.Connect(800);
                using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
                writer.WriteLine(fileArgument);
                return;
            }
            catch (Exception ex)
            {
                Log.Info("转发命令行参数到已运行实例失败，回退为普通唤醒：" + ex.Message);
            }
        }

        try
        {
            using var handle = EventWaitHandle.OpenExisting(EventName);
            handle.Set();
        }
        catch (Exception ex)
        {
            Log.Info("通知已运行的实例失败：" + ex.Message);
        }
    }

    public static void Listen(Action callback) => Listen(_ => callback());

    public static void Listen(Action<string?> callback)
    {
        _thread = new Thread(() =>
        {
            while (!_stop)
            {
                // 先把句柄取到本地：Stop 会把字段置 null，避免“判空后字段被清空”的空引用竞态。
                var handle = _event;
                if (handle == null)
                {
                    break;
                }

                try
                {
                    if (handle.WaitOne(500) && !_stop)
                    {
                        callback(null);
                    }
                }
                catch (ObjectDisposedException)
                {
                    // Stop 已经释放事件句柄，监听线程安静退出，不能再往上抛。
                    break;
                }
                catch (Exception ex)
                {
                    // 回调异常不能带走监听线程（否则进程直接退出）。
                    Log.Error(ex);
                }
            }
        })
        {
            IsBackground = true,
            Name = "SnapFlow.SingleInstance",
        };
        _thread.Start();

        _pipeCts = new CancellationTokenSource();
        var token = _pipeCts.Token;
        _pipeTask = Task.Run(() => PipeAcceptLoopAsync(callback, token), token);
    }

    private static async Task PipeAcceptLoopAsync(Action<string?> callback, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_stop)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreatePipe();
                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                var arg = await ReadBoundedLineAsync(pipe, 8192, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(arg) && !_stop)
                {
                    callback(arg.Trim());
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Info("单实例参数管道异常：" + ex.Message);
                try { await Task.Delay(500, ct).ConfigureAwait(false); } catch { break; }
            }
            finally
            {
                pipe?.Dispose();
            }
        }
    }

    private static async Task<string?> ReadBoundedLineAsync(Stream stream, int maxChars, CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
        var buffer = new char[maxChars + 1];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
            var newline = Array.IndexOf(buffer, '\n', 0, total);
            if (newline >= 0)
            {
                total = newline;
                break;
            }
        }

        if (total > maxChars)
        {
            return null;
        }

        return new string(buffer, 0, total).TrimEnd('\r');
    }

    private static NamedPipeServerStream CreatePipe()
    {
        var security = new PipeSecurity();
        using var identity = WindowsIdentity.GetCurrent();
        security.AddAccessRule(new PipeAccessRule(
            identity.User!,
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(
            PipeName,
            PipeDirection.In,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            0,
            0,
            security);
    }

    /// <summary>停止单实例监听并释放句柄；可重复调用，重复调用只做空操作。</summary>
    public static void Stop()
    {
        _stop = true;

        var thread = _thread;
        var handle = _event;
        var mutex = _mutex;
        var pipeCts = _pipeCts;
        var pipeTask = _pipeTask;
        _thread = null;
        _event = null;
        _mutex = null;
        _pipeCts = null;
        _pipeTask = null;

        try
        {
            pipeCts?.Cancel();
        }
        catch
        {
        }

        try
        {
            handle?.Set();
        }
        catch (Exception ex)
        {
            Log.Info("通知单实例监听线程退出失败：" + ex.Message);
        }

        try
        {
            if (thread != null && thread != Thread.CurrentThread && !thread.Join(1000))
            {
                Log.Info("单实例监听线程未在 1s 内退出，继续关闭互斥体");
            }
        }
        catch (Exception ex)
        {
            Log.Info("等待单实例线程退出失败：" + ex.Message);
        }

        try
        {
            pipeTask?.Wait(500);
        }
        catch
        {
        }

        try { pipeCts?.Dispose(); } catch { }
        try { handle?.Dispose(); } catch { }
        try { mutex?.ReleaseMutex(); } catch { }
        try { mutex?.Dispose(); } catch { }
    }
}
