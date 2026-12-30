using System.Windows;
using OppoCloudAlbumDownloader.Core.Services;

namespace OppoCloudAlbumDownloader.Views;

public partial class StartupDirectoryDialog : Window
{
    private readonly SettingsService _settings;
    public string ResolvedPath { get; private set; } = "";

    public StartupDirectoryDialog(SettingsService settings)
    {
        InitializeComponent();
        _settings = settings;
        PathBox.Text = settings.Settings.DownloadRoot ?? "";
        DefaultHint.Text = "留空将使用：" + PathService.GetDefaultDownloadRoot();
        Loaded += (_, _) =>
        {
            PathBox.Focus();
            PathBox.SelectAll();
        };
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        var resolved = PathService.ResolveRoot(PathBox.Text);
        if (!PathService.TryPrepareDirectory(resolved, out var err))
        {
            MessageBox.Show(this, "无法使用该目录：\n" + err + "\n\n请检查路径或权限后重试。", "下载目录确认", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        ResolvedPath = resolved;
        _settings.Settings.DownloadRoot = resolved;
        _settings.Settings.SkipStartupDirectoryPrompt = SkipCheck.IsChecked == true;
        _settings.Save();
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
