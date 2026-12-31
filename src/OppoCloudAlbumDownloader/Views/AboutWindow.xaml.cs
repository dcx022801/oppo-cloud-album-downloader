using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Navigation;

namespace OppoCloudAlbumDownloader.Views;

/// <summary>开源声明 / 关于窗口：明确声明本软件开源仓库、许可证以及使用 aria2 与 WebView2。</summary>
public partial class AboutWindow : Window
{
    public const string RepoUrl = "https://github.com/dcx022801/oppo-cloud-album-downloader";
    public const string Aria2SourceUrl = "https://github.com/aria2/aria2";

    public AboutWindow()
    {
        InitializeComponent();
        var v = typeof(AboutWindow).Assembly.GetName().Version;
        if (v != null) VersionText.Text = "OPPO 云相册下载器 " + v.ToString(3);
    }

    private void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        OpenUrl(e.Uri.AbsoluteUri);
        e.Handled = true;
    }

    private void OpenRepo_Click(object sender, RoutedEventArgs e) => OpenUrl(RepoUrl);

    private void OpenAria2_Click(object sender, RoutedEventArgs e) => OpenUrl(Aria2SourceUrl);

    private void OpenLicense_Click(object sender, RoutedEventArgs e)
    {
        var license = Path.Combine(AppContext.BaseDirectory, "LICENSE");
        if (!File.Exists(license)) license = Path.Combine(AppContext.BaseDirectory, "aria2", "COPYING");
        try { Process.Start(new ProcessStartInfo(license) { UseShellExecute = true }); }
        catch { }
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
