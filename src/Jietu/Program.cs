using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Jietu;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Contains("--self-test"))
        {
            AttachParentConsole();
            Environment.Exit(SelfTest.Run());
        }

        // 浏览器原生消息宿主：无 UI、无托盘、不占单实例互斥体（浏览器可能同时拉起多个）。
        if (args.Contains("--native-messaging"))
        {
            Environment.Exit(NativeMessagingHost.Run());
        }

        if (args.Contains("--capture-test"))
        {
            AttachParentConsole();
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Environment.Exit(CaptureService.CheckPrimary());
        }

        var previewIndex = Array.IndexOf(args, "--ui-preview");
        if (previewIndex >= 0)
        {
            AttachParentConsole();
            var directory = previewIndex + 1 < args.Length ? args[previewIndex + 1] : Path.GetTempPath();
            Environment.Exit(OverlayPreview.Run(directory));
        }

#if DEBUG
        // 开发热重载（scripts/dev.ps1）：--dev 走独立单实例通道，并让本进程接受
        // “优雅退出”请求，这样监视脚本可以在不手动关闭程序的前提下替换二进制。
        DevBridge.Enabled = args.Contains("--dev");
        SingleInstance.ChannelSuffix = DevBridge.Enabled ? ".dev" : "";
#endif

        var startupFile = ExtractStartupFile(args);
        if (!SingleInstance.Acquire())
        {
            SingleInstance.SignalExisting(startupFile);
            return;
        }

        App.StartupFile = startupFile;
        WinRT.ComWrappersSupport.InitializeComWrappers();
        NativeMethods.EnableDarkModeSupport();
        Application.Start(_ =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });

        // 兜底强退：Application.Start 返回说明 UI 已退出，但个别组件若遗留前台线程
        // （硬件监控采样 / ETW 会话等），进程不会自然结束，会变成「无托盘、无热键、
        // 却占着 exe 与 history.db」的僵尸，还会导致卸载时文件被锁删不干净。
        Environment.Exit(0);
    }

    private static string? ExtractStartupFile(string[] args)
    {
        foreach (var arg in args)
        {
            if (string.IsNullOrWhiteSpace(arg) || arg.StartsWith('-'))
            {
                continue;
            }

            try
            {
                var full = Path.GetFullPath(arg);
                var ext = Path.GetExtension(full);
                if ((string.Equals(ext, ".md", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ext, ".markdown", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ext, ".txt", StringComparison.OrdinalIgnoreCase))
                    && File.Exists(full))
                {
                    return full;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint processId);

    private static void AttachParentConsole()
    {
        try
        {
            AttachConsole(0xFFFFFFFF);
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
            Console.SetError(new StreamWriter(Console.OpenStandardError()) { AutoFlush = true });
        }
        catch
        {
            // 没有父控制台时，自测仍把结果写到临时文件。
        }
    }
}
