using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using OppoCloudAlbumDownloader.Core.Services;
using OppoCloudAlbumDownloader.Views;

namespace OppoCloudAlbumDownloader;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += (s, e) =>
        {
            WriteCrash(e.Exception);
            MessageBox.Show("程序遇到未处理的错误（" + e.Exception.GetType().Name + "）。\n请重新启动程序；本次不显示也不记录具体错误内容。", "OPPO 云相册下载器", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (s, e) => WriteCrash(e.ExceptionObject as Exception);
    }

    private static void WriteCrash(Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogsDir);
            // 只记录异常类型；不写异常消息、堆栈、URL、Cookie、令牌或文件路径，避免敏感信息落入日志。
            File.AppendAllText(Path.Combine(AppPaths.LogsDir, "crash.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} 未处理异常：{ex?.GetType().FullName ?? "未知"}\n");
        }
        catch { }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // 1) 检查系统 WebView2 Runtime
        try
        {
            var ver = CoreWebView2Environment.GetAvailableBrowserVersionString();
            if (string.IsNullOrWhiteSpace(ver))
            {
                ShowWebViewMissing();
                return;
            }
        }
        catch
        {
            ShowWebViewMissing();
            return;
        }

        // 2) 读取设置
        var settingsService = new SettingsService();
        settingsService.Load();

        var handoffPath = HandoffArg(e.Args);
        if (handoffPath != null)
        {
            var handoff = RuntimeHandoff.Load(handoffPath);
            var handoffRoot = string.IsNullOrWhiteSpace(handoff.DownloadRoot)
                ? PathService.ResolveRoot(settingsService.Settings.DownloadRoot)
                : handoff.DownloadRoot;
            var session = new OppoSession();
            session.ReplaceAll(handoff.Cookies);
            var restored = new MainWindow(settingsService, session, handoffRoot, handoff);
            MainWindow = restored;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            restored.Show();
            return;
        }

        // 3) 启动下载目录确认（未启用“不再提示”时）
        string root;
        if (!settingsService.Settings.SkipStartupDirectoryPrompt)
        {
            var dlg = new StartupDirectoryDialog(settingsService);
            if (dlg.ShowDialog() != true)
            {
                Shutdown();
                return;
            }
            root = dlg.ResolvedPath;
        }
        else
        {
            root = PathService.ResolveRoot(settingsService.Settings.DownloadRoot);
            if (!PathService.TryPrepareDirectory(root, out var err))
            {
                MessageBox.Show("启动目录不可用：" + err + "\n\n请在设置中重新选择目录，或在启动确认窗中重新确认。", "OPPO 云相册下载器", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown();
                return;
            }
        }

        // 4) 登录（独立 WebView2 会话）
        var login = new LoginWindow();
        if (login.ShowDialog() != true || login.Session == null)
        {
            Shutdown();
            return;
        }

        // 5) 主窗口
        var main = new MainWindow(settingsService, login.Session, root);
        MainWindow = main;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        main.Show();
    }

    private static string? HandoffArg(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == "--handoff") return args[i + 1];
        return null;
    }

    private static void ShowWebViewMissing()
    {
        var r = MessageBox.Show(
            "未检测到 Microsoft WebView2 Runtime。\n\n点击“确定”打开微软官方安装页面，安装后重新启动本程序。",
            "OPPO 云相册下载器", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (r == MessageBoxResult.OK)
        {
            try
            {
                Process.Start(new ProcessStartInfo("https://developer.microsoft.com/microsoft-edge/webview2/") { UseShellExecute = true });
            }
            catch { }
        }
        Current.Shutdown();
    }
}
