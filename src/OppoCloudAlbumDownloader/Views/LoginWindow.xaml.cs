using System.IO;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using OppoCloudAlbumDownloader.Core.Services;

namespace OppoCloudAlbumDownloader.Views;

/// <summary>
/// 官方登录窗口：自动加载 OPPO 登录页，但登录完成由用户手动点击按钮确认；
/// 确认时读取本窗口的 Cookie 快照，并用一次只读接口校验相册会话是否可用。
/// </summary>
public partial class LoginWindow : Window
{
    public OppoSession? Session { get; private set; }
    private bool _busy;

    public LoginWindow()
    {
        InitializeComponent();
        Loaded += LoginWindow_Loaded;
    }

    private async void LoginWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.WebView2Dir);
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: AppPaths.WebView2Dir);
            await WebView.EnsureCoreWebView2Async(env);
            WebView.CoreWebView2.Settings.AreDevToolsEnabled = false;
            WebView.CoreWebView2.Settings.IsStatusBarEnabled = false;
            WebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
            WebView.CoreWebView2.NewWindowRequested += (s, args) =>
            {
                args.Handled = true;
                WebView.CoreWebView2.Navigate(args.Uri);
            };
            WebView.CoreWebView2.Navigate("https://cloud.oppo.com/module.html#/photo");
        }
        catch (Exception ex)
        {
            StatusText.Text = "无法启动登录窗口：" + ex.Message + "（请确认已安装 Microsoft WebView2 Runtime）";
        }
    }

    private async void ConfirmButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || WebView.CoreWebView2 == null) return;
        _busy = true;
        ConfirmButton.IsEnabled = false;
        try
        {
            StatusText.Text = "正在检测登录状态…";
            var cookies = await WebView.CoreWebView2.CookieManager.GetCookiesAsync("https://cloud.oppo.com/");
            var session = new OppoSession();
            session.ReplaceAll(cookies
                .Where(c => !string.IsNullOrEmpty(c.Domain) && c.Domain.EndsWith("oppo.com", StringComparison.OrdinalIgnoreCase))
                .Select(c => new SessionCookie
                {
                    Name = c.Name,
                    Value = c.Value,
                    Domain = c.Domain,
                    Path = c.Path,
                    HttpOnly = c.IsHttpOnly,
                    Secure = c.IsSecure,
                    Session = c.IsSession,
                }));

            if (!session.HasValidLogin)
            {
                StatusText.Text = "尚未检测到登录完成：请先在页面中完成登录（含可能出现的身份验证），再点击本按钮。";
                return;
            }

            try
            {
                using var api = new OppoApiClient(session);
                await api.GetDeviceViewAsync();
            }
            catch (ApiException ex) when (ex.Code is 401 or 403)
            {
                StatusText.Text = "已检测到登录，但相册接口尚未授权。若页面提示“验证身份”或功能被锁定，请先在页面内完成验证，然后再次点击本按钮。";
                return;
            }
            catch (Exception)
            {
                StatusText.Text = "已检测到登录，但暂时无法通过相册接口校验，请稍候重试。";
                return;
            }

            Session = session;
            Logger.Info("登录会话校验成功");
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            StatusText.Text = "检测登录状态失败：" + ex.Message;
        }
        finally
        {
            _busy = false;
            ConfirmButton.IsEnabled = true;
        }
    }
}
