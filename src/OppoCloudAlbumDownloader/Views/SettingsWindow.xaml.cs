using System.Windows;
using OppoCloudAlbumDownloader.Core.Services;

namespace OppoCloudAlbumDownloader.Views;

public partial class SettingsWindow : Window
{
    private readonly SettingsService _service;

    public SettingsWindow(SettingsService service)
    {
        InitializeComponent();
        _service = service;
        DirBox.Text = service.Settings.DownloadRoot ?? "";
        SkipCheck.IsChecked = service.Settings.SkipStartupDirectoryPrompt;
        RememberCheck.IsChecked = service.Settings.RememberLoadedContent;
        ConcurrentBox.Text = service.Settings.MaxConcurrentDownloads.ToString();
        ConnectionsBox.Text = "1";
        RetriesBox.Text = service.Settings.MaxRetries.ToString();
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "选择下载目录" };
        if (dlg.ShowDialog(this) == true) DirBox.Text = dlg.FolderName;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        int.TryParse(ConcurrentBox.Text.Trim(), out var c);
        if (c == 0) c = 3;
        int.TryParse(RetriesBox.Text.Trim(), out var r);
        _service.Settings.DownloadRoot = DirBox.Text.Trim();
        _service.Settings.SkipStartupDirectoryPrompt = SkipCheck.IsChecked == true;
        _service.Settings.RememberLoadedContent = RememberCheck.IsChecked != false;
        _service.Settings.MaxConcurrentDownloads = Math.Clamp(c, 1, 8);
        _service.Settings.ConnectionsPerFile = 1;
        _service.Settings.MaxRetries = Math.Clamp(r, 0, 10);
        _service.Save();
        DialogResult = true;
        Close();
    }

    private void ReenablePrompt_Click(object sender, RoutedEventArgs e)
    {
        _service.Settings.SkipStartupDirectoryPrompt = false;
        SkipCheck.IsChecked = false;
        _service.Save();
        MessageBox.Show(this, "已重新开启启动询问，下次启动时会弹出下载目录确认窗口。", "设置", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
