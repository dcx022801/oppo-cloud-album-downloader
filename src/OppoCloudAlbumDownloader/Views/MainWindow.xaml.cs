using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using OppoCloudAlbumDownloader.Core.Models;
using OppoCloudAlbumDownloader.Core.Services;
using OppoCloudAlbumDownloader.ViewModels;

namespace OppoCloudAlbumDownloader.Views;

public partial class MainWindow : Window
{
    private readonly SettingsService _settings;
    private readonly MainViewModel _vm;
    private bool _suppressSource;
    private bool _suppressFilter;
    private bool _tasksVisible;
    private bool _shutdownStarted;
    private readonly RuntimeHandoff? _handoff;

    public MainWindow(SettingsService settings, OppoSession session, string root, RuntimeHandoff? handoff = null)
    {
        InitializeComponent();
        var v = typeof(MainWindow).Assembly.GetName().Version;
        if (v != null) Title = "OPPO 云相册下载器 " + v.ToString(3);
        _settings = settings;
        _handoff = handoff;
        _vm = new MainViewModel(settings, session, root);
        DataContext = _vm;
        RootPathText.Text = root;
        RootPathText.ToolTip = root;
        _vm.SelectionChanged += UpdateSelectionUi;
        _vm.StateChanged += UpdateTaskUi;
        _vm.ProgressChanged += OnProgressChanged;
        _vm.LoginExpired += OnLoginExpired;
        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (_handoff != null)
        {
            try
            {
                await _vm.AdoptAndRestoreAsync(_handoff);
                Directory.CreateDirectory(AppPaths.AppDataDir);
                File.WriteAllText(RuntimeHandoff.ReadyPath, "ok");
                try { if (File.Exists(RuntimeHandoff.DefaultPath)) File.Delete(RuntimeHandoff.DefaultPath); } catch { }
            }
            catch (Exception ex)
            {
                HandleError(ex);
            }
        }
        try
        {
            await _vm.InitializeAsync(_handoff != null);
        }
        catch (Exception ex)
        {
            HandleError(ex);
            UpdateTaskUi();
            return;
        }
        _suppressSource = true;
        SourceCombo.ItemsSource = _vm.Sources;
        if (_vm.Sources.Count > 0) SourceCombo.SelectedIndex = 0;
        _suppressSource = false;
        if (_vm.Sources.Count > 0)
        {
            // 相册目录在后台并行加载，不阻塞时间线内容先显示。
            _ = _vm.LoadAlbumSourcesAsync();
            try { await _vm.SwitchSourceAsync(_vm.Sources[0]); }
            catch (Exception ex) { HandleError(ex); }
        }
        else
        {
            _vm.StatusMessage = "未找到可用的相册来源。";
        }
        UpdateSelectionUi();
        UpdateTaskUi();
    }

    private void OnLoginExpired()
    {
        var r = MessageBox.Show(this, "登录状态已失效，下载已暂停。是否现在重新登录？登录成功后会自动继续。", "OPPO 云相册下载器", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r != MessageBoxResult.Yes)
        {
            _vm.StatusMessage = "登录未更新。下载保持暂停。";
            return;
        }
        var lw = new LoginWindow { Owner = this };
        if (lw.ShowDialog() == true && lw.Session != null)
            _vm.ReplaceSession(lw.Session);
        else
            _vm.StatusMessage = "登录未完成。下载保持暂停。";
    }

    private void HandleError(Exception ex)
    {
        if (ex is ApiException ae && (ae.Code == 401 || ae.Code == 403))
        {
            var r = MessageBox.Show(this, "登录状态已失效，是否重新登录？", "OPPO 云相册下载器", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r == MessageBoxResult.Yes)
            {
                var lw = new LoginWindow { Owner = this };
                if (lw.ShowDialog() == true && lw.Session != null)
                {
                    _vm.ReplaceSession(lw.Session);
                    _vm.StatusMessage = "已重新登录，请重新执行刚才的操作。";
                }
            }
        }
        else
        {
            MessageBox.Show(this, ex.Message, "操作失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        Logger.Info("界面操作异常：" + ex.GetType().Name);
    }

    private async void SourceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSource || SourceCombo.SelectedItem is not SourceOption opt) return;
        if (ReferenceEquals(opt, _vm.CurrentSource)) return;
        _vm.StatusMessage = "正在加载…";
        try { await _vm.SwitchSourceAsync(opt); }
        catch (Exception ex) { HandleError(ex); }
        UpdateSelectionUi();
        UpdateTaskUi();
    }

    private void Filter_Changed(object? sender, EventArgs e)
    {
        // XAML 初始化选中「全部」时会先于构造函数中的 _vm 赋值触发一次，必须忽略。
        if (_suppressFilter || _vm == null) return;
        int typeIndex = TypeCombo.SelectedIndex < 0 ? 0 : TypeCombo.SelectedIndex;
        _vm.SetFilters(StartDatePicker.SelectedDate, EndDatePicker.SelectedDate, typeIndex);
        UpdateSelectionUi();
    }

    private void ClearDates_Click(object sender, RoutedEventArgs e)
    {
        _suppressFilter = true;
        StartDatePicker.SelectedDate = null;
        EndDatePicker.SelectedDate = null;
        _suppressFilter = false;
        Filter_Changed(sender, e);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        var src = _vm.CurrentSource;
        if (src == null) return;
        try { await _vm.SwitchSourceAsync(src, forceFresh: true); }
        catch (Exception ex) { HandleError(ex); }
        UpdateSelectionUi();
        UpdateTaskUi();
    }

    private async void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        try { await _vm.SelectAllFilteredAsync(false); }
        catch (OperationCanceledException) { _vm.StatusMessage = "已取消加载。"; }
        catch (Exception ex) { HandleError(ex); }
        UpdateSelectionUi();
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        _vm.ClearSelection();
        UpdateSelectionUi();
    }

    private void SelectUndownloaded_Click(object sender, RoutedEventArgs e)
    {
        _vm.SelectUndownloaded();
        UpdateSelectionUi();
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        try { await _vm.EnqueueSelectedAsync(); }
        catch (Exception ex) { HandleError(ex); }
        if (!_tasksVisible && _vm.Tasks.Count > 0) SetTasksVisible(true);
        UpdateSelectionUi();
        UpdateTaskUi();
    }

    private async void PauseAll_Click(object sender, RoutedEventArgs e)
    {
        try { await _vm.PauseAllAsync(); }
        catch (Exception ex) { HandleError(ex); }
        UpdateTaskUi();
    }

    private async void ResumeAll_Click(object sender, RoutedEventArgs e)
    {
        try { await _vm.ResumeAllAsync(); }
        catch (Exception ex) { HandleError(ex); }
        UpdateTaskUi();
    }

    private void RetryAll_Click(object sender, RoutedEventArgs e)
    {
        _vm.RetryAllFailed();
        UpdateTaskUi();
    }

    private void CancelAll_Click(object sender, RoutedEventArgs e)
    {
        _vm.CancelAll();
        UpdateTaskUi();
    }

    private async void PauseDownloads_Click(object sender, RoutedEventArgs e)
    {
        try { await _vm.SetDownloadsPausedAsync(!_vm.DownloadsPaused); }
        catch (Exception ex) { HandleError(ex); }
        UpdateTaskUi();
    }

    private async void LoadMore_Click(object sender, RoutedEventArgs e)
    {
        try { await _vm.LoadMoreAsync(); }
        catch (Exception ex) { HandleError(ex); }
        UpdateSelectionUi();
        UpdateTaskUi();
    }

    private void CancelLoad_Click(object sender, RoutedEventArgs e) => _vm.CancelLoadAll();

    private void TasksButton_Click(object sender, RoutedEventArgs e) => SetTasksVisible(!_tasksVisible);

    private void SetTasksVisible(bool visible)
    {
        _tasksVisible = visible;
        TaskPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        TaskColumn.Width = new GridLength(visible ? 380 : 0);
        UpdateTaskUi();
    }

    private async void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SettingsWindow(_settings) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            await _vm.ApplySettingsAsync();
            _vm.StatusMessage = "设置已保存。下载目录的更改将在下次启动时生效。";
        }
        UpdateTaskUi();
    }

    private void OnProgressChanged(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            BusyText.Text = "";
            BusyText.Visibility = Visibility.Collapsed;
            CancelLoadButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            BusyText.Text = text;
            BusyText.Visibility = Visibility.Visible;
            CancelLoadButton.Visibility = Visibility.Visible;
        }
    }

    private void UpdateSelectionUi()
    {
        SelectionText.Text = _vm.SelectionSummary;
        DownloadButton.IsEnabled = _vm.DisplayOrder.Any(i => i.IsSelected && i.State != DownloadState.Completed);
        LoadMoreButton.Visibility = _vm.HasMore ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateTaskUi()
    {
        var total = _vm.Tasks.Count;
        var completed = _vm.Tasks.Count(t => t.State == DownloadState.Completed);
        var downloading = _vm.Tasks.Count(t => t.State is DownloadState.Downloading or DownloadState.Paused);
        var failed = _vm.Tasks.Count(t => t.State == DownloadState.Failed);
        var unfinished = total - completed;
        var queued = unfinished - downloading - failed;
        CompletedTab.Content = $"已完成 {completed}";
        UnfinishedTab.Content = $"未完成 {unfinished}";
        DownloadingTab.Content = $"下载中 {downloading}";
        FailedTab.Content = $"下载失败 {failed}";
        // 按钮数字必须和「未完成」相同。以前用活动数，少算了失败，所以对不上。
        TasksButton.Content = unfinished > 0 ? $"下载任务 ({unfinished})" : "下载任务";
        PauseDownloadsButton.Content = _vm.DownloadsPaused ? "继续下载" : "暂停下载";
        TaskSummaryText.Text = total == 0
            ? ""
            : $"未完成 {unfinished} = 排队 {queued} + 下载中 {downloading} + 失败 {failed} · 已完成 {completed}";
    }

    private void TaskTab_Checked(object sender, RoutedEventArgs e)
    {
        // XAML 初始化时「未完成」的 Checked 会先于 _vm 赋值触发，必须忽略。
        if (_vm == null) return;
        if (ReferenceEquals(sender, CompletedTab)) _vm.SetTaskFilter(TaskFilter.Completed);
        else if (ReferenceEquals(sender, DownloadingTab)) _vm.SetTaskFilter(TaskFilter.Downloading);
        else if (ReferenceEquals(sender, FailedTab)) _vm.SetTaskFilter(TaskFilter.Failed);
        else _vm.SetTaskFilter(TaskFilter.Unfinished);
        UpdateTaskUi();
    }

    private void AboutButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new AboutWindow { Owner = this };
        dlg.ShowDialog();
    }

    private async void DayRow_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not DayRowViewModel row || row.ThumbnailsStarted) return;
        row.ThumbnailsStarted = true;
        try { await Task.WhenAll(row.Items.Select(LoadThumbnailAsync)); }
        catch { }
    }

    private async Task LoadThumbnailAsync(AlbumItemViewModel item)
    {
        if (item.Thumbnail != null) return;
        var bytes = await _vm.GetThumbnailBytesAsync(item);
        if (bytes == null || bytes.Length == 0) return;
        try
        {
            var bmp = new BitmapImage();
            using (var ms = new MemoryStream(bytes))
            {
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 300;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
            }
            item.Thumbnail = bmp;
        }
        catch { }
    }

    private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is AlbumItemViewModel item)
        {
            _vm.HandleCardClick(item, (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift);
            UpdateSelectionUi();
            e.Handled = true;
        }
    }

    private static DownloadTaskViewModel? TaskOf(object sender) =>
        (sender as FrameworkElement)?.DataContext as DownloadTaskViewModel;

    private async void TaskPause_Click(object sender, RoutedEventArgs e)
    {
        if (TaskOf(sender) is { } t) await _vm.PauseTaskAsync(t);
    }

    private async void TaskResume_Click(object sender, RoutedEventArgs e)
    {
        if (TaskOf(sender) is { } t) await _vm.ResumeTaskAsync(t);
    }

    private async void TaskRetry_Click(object sender, RoutedEventArgs e)
    {
        if (TaskOf(sender) is { } t) await _vm.RetryTaskAsync(t);
        UpdateTaskUi();
    }

    private void TaskCancel_Click(object sender, RoutedEventArgs e)
    {
        if (TaskOf(sender) is { } t) _vm.CancelTask(t);
        UpdateTaskUi();
    }

    private void TaskOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (TaskOf(sender) is not { } t) return;
        try
        {
            if (!string.IsNullOrEmpty(t.FinalPath) && File.Exists(t.FinalPath))
                Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + t.FinalPath + "\"") { UseShellExecute = false });
            else if (!string.IsNullOrEmpty(t.Dir) && Directory.Exists(t.Dir))
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + t.Dir + "\"") { UseShellExecute = false });
        }
        catch { }
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_shutdownStarted) return;
        e.Cancel = true;
        _shutdownStarted = true;
        try { await _vm.ShutdownAsync(); }
        catch { }
        Application.Current.Shutdown();
    }
}
