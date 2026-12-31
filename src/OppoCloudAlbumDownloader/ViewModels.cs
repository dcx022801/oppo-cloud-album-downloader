using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using OppoCloudAlbumDownloader.Core.Models;
using OppoCloudAlbumDownloader.Core.Services;

namespace OppoCloudAlbumDownloader.ViewModels;

public enum DownloadState
{
    NotDownloaded,
    Queued,
    Downloading,
    Paused,
    Completed,
    Failed,
}

/// <summary>下载任务面板的四类标签。未完成 = 所有尚未完成的任务（包含下载中与失败）。</summary>
public enum TaskFilter
{
    Completed,
    Unfinished,
    Downloading,
    Failed,
}

public sealed class AlbumItemViewModel : INotifyPropertyChanged
{
    public AlbumItem Model { get; }
    public AlbumItemViewModel(AlbumItem model) { Model = model; }

    public string GlobalId => Model.GlobalUniqId;
    public string FileName => string.IsNullOrWhiteSpace(Model.FileName)
        ? $"IMG{PathService.PickTimestamp(Model)}{(Model.IsVideo ? ".mp4" : ".jpg")}"
        : Model.FileName;
    public long Size => Model.FileSize;
    public DateTimeOffset LocalTime => PathService.TimestampToLocal(PathService.PickTimestamp(Model));

    public string DetailText
    {
        get
        {
            var dims = Model.Width > 0 && Model.Height > 0 ? $"{Model.Width} × {Model.Height}" : "—";
            var type = Model.IsVideo ? "视频" : Model.IsOlive ? "实况照片" : "照片";
            return $"文件名：{FileName}\n拍摄时间：{PathService.FormatTime(PathService.PickTimestamp(Model))}\n大小：{PathService.FormatSize(Model.FileSize)}\n尺寸：{dims}\n类型：{type}";
        }
    }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected != value) { _isSelected = value; OnPropertyChanged(); } }
    }

    private DownloadState _state;
    public DownloadState State
    {
        get => _state;
        set { if (_state != value) { _state = value; OnPropertyChanged(); OnPropertyChanged(nameof(StatusText)); } }
    }

    private double _progress;
    public double Progress
    {
        get => _progress;
        set { if (Math.Abs(_progress - value) > 0.0001) { _progress = value; OnPropertyChanged(); OnPropertyChanged(nameof(StatusText)); } }
    }

    private string? _errorMessage;
    public string? ErrorMessage
    {
        get => _errorMessage;
        set { _errorMessage = value; OnPropertyChanged(); OnPropertyChanged(nameof(StatusText)); }
    }

    public string StatusText => State switch
    {
        DownloadState.NotDownloaded => "未下载",
        DownloadState.Queued => "排队中",
        DownloadState.Downloading => $"下载中 {Progress * 100:0}%",
        DownloadState.Paused => $"已暂停 {Progress * 100:0}%",
        DownloadState.Completed => "已完成",
        DownloadState.Failed => string.IsNullOrEmpty(ErrorMessage) ? "失败" : "失败（悬停查看原因）",
        _ => "",
    };

    private object? _thumbnail;
    public object? Thumbnail
    {
        get => _thumbnail;
        set { _thumbnail = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
}

public sealed class DayRowViewModel
{
    public string DateKey { get; set; } = "";
    public string DateLabel { get; set; } = "";
    public List<AlbumItemViewModel> Items { get; set; } = new();
    public bool ThumbnailsStarted { get; set; }
    public bool ShowHeader => true;
}

public sealed class DownloadTaskViewModel : INotifyPropertyChanged
{
    public AlbumItemViewModel Item { get; }
    public DownloadTaskViewModel(AlbumItemViewModel item) { Item = item; }

    public string Gid { get; set; } = "";
    public string Dir { get; set; } = "";
    public string OutFileName { get; set; } = "";
    public string FinalPath { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public string ModeType { get; set; } = "sync";
    public bool CancelRequested { get; set; }
    public int Attempt { get; set; }

    private DownloadState _state = DownloadState.Queued;
    public DownloadState State
    {
        get => _state;
        set { if (_state == value) return; _state = value; NotifyAll(); }
    }

    private double _progress;
    public double Progress
    {
        get => _progress;
        set { if (Math.Abs(_progress - value) <= 0.0001) return; _progress = value; NotifyAll(); }
    }

    private long _speed;
    public long Speed
    {
        get => _speed;
        set { if (_speed == value) return; _speed = value; NotifyAll(); }
    }

    private string? _errorMessage;
    public string? ErrorMessage
    {
        get => _errorMessage;
        set { _errorMessage = value; NotifyAll(); }
    }

    public double ProgressPercent => Math.Clamp(Progress * 100.0, 0, 100);

    public string StatusText => State switch
    {
        DownloadState.Queued => "排队中",
        DownloadState.Downloading => $"下载中 {ProgressPercent:0}%",
        DownloadState.Paused => $"已暂停 {ProgressPercent:0}%",
        DownloadState.Completed => "已完成",
        DownloadState.Failed => "失败",
        _ => State.ToString(),
    };

    public string SpeedText => State == DownloadState.Downloading && Speed > 0
        ? PathService.FormatSize(Speed) + "/s"
        : State == DownloadState.Downloading ? "连接中…" : "";

    public string FileNameText => Item.FileName;

    public event PropertyChangedEventHandler? PropertyChanged;
    public void NotifyAll() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
}

/// <summary>主界面业务逻辑：来源/分页/筛选/选择/下载队列/aria2 控制。</summary>
public sealed class MainViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly SettingsService _settings;
    private readonly OppoApiClient _api;
    private readonly IndexStore _index = new();
    private readonly Aria2Client _aria2 = new();
    private readonly SemaphoreSlim _aria2StartGate = new(1, 1);
    private readonly Dictionary<string, AlbumItemViewModel> _itemsById = new(StringComparer.Ordinal);
    private readonly List<AlbumItemViewModel> _currentSourceItems = new();
    private readonly List<AlbumItemViewModel> _displayOrder = new();
    private readonly Dictionary<string, byte[]> _thumbCache = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _thumbGate = new(4, 4);
    private readonly Queue<DownloadTaskViewModel> _queue = new();
    private readonly HashSet<DownloadTaskViewModel> _running = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private CancellationTokenSource? _loadAllCts;
    private readonly List<DeviceOption> _devices = new();
    private readonly object _pathGate = new();
    private readonly Dictionary<string, DownloadTaskViewModel> _pathOwners = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _rateGate = new();
    private DateTime _nextStartUtc = DateTime.MinValue;
    private DateTime _cooldownUntilUtc = DateTime.MinValue;
    private int _throttleStrikes;
    private static readonly TimeSpan DownloadStartInterval = TimeSpan.FromMilliseconds(350);
    private bool _doubleEncodeFileName;
    private int _consecutiveSafeName403;
    private readonly SemaphoreSlim _cacheSaveGate = new(1, 1);
    private string _accountCacheKey = "";
    private int _sourceGeneration;

    private SourceOption? _currentSource;
    private AlbumItemViewModel? _anchor;
    private bool _firstTimelinePage = true;
    private string _timelineCursor = "";
    private bool _timelineFinal = true;
    private string _albumCursor = "";
    private bool _albumHasMore;
    private DateTime? _startDate;
    private DateTime? _endDate;
    private int _mediaFilter;
    private string _busyText = "";
    private string _statusMessage = "就绪";
    private int _loginRefreshStarted;
    private bool _downloadsPaused;

    public string DownloadRoot { get; }
    public ObservableCollection<SourceOption> Sources { get; } = new();

    /// <summary>重新登录后替换内存中的会话 Cookie 并清空缓存签名。</summary>
    public void ReplaceSession(OppoSession session)
    {
        var oldKey = _accountCacheKey;
        _api.Session.ReplaceAll(session.Cookies);
        _api.ClearAuth();
        _accountCacheKey = AccountLoadCache.GetAccountKey(session);
        _downloadsPaused = false;
        Interlocked.Exchange(ref _loginPromptPosted, 0);
        StatusMessage = "已重新登录，继续下载。";
        NotifyStateChanged();
        Pump();
        if (!string.IsNullOrEmpty(_accountCacheKey) && !string.Equals(oldKey, _accountCacheKey, StringComparison.Ordinal) && _currentSource != null)
            _ = SwitchSourceAsync(_currentSource);
    }

    public event Action? LoginExpired;
    private int _loginPromptPosted;
    private readonly SynchronizationContext? _uiContext = SynchronizationContext.Current;

    /// <summary>登录失效时暂停队列，只通知界面一次。不把后续文件记为失败。</summary>
    public void PauseForExpiredLogin()
    {
        _downloadsPaused = true;
        StatusMessage = "登录状态已失效，请重新登录。下载已暂停，登录后会自动继续。";
        NotifyStateChanged();
        if (Interlocked.Exchange(ref _loginPromptPosted, 1) != 0) return;
        if (_uiContext == null) LoginExpired?.Invoke();
        else _uiContext.Post(_ => LoginExpired?.Invoke(), null);
    }
    public ObservableCollection<DayRowViewModel> Rows { get; } = new();
    public ObservableCollection<DownloadTaskViewModel> Tasks { get; } = new();
    /// <summary>下载任务面板当前标签下可见的任务（保持 Tasks 的顺序：已完成自动排在最后）。</summary>
    public ObservableCollection<DownloadTaskViewModel> VisibleTasks { get; } = new();
    private TaskFilter _taskFilter = TaskFilter.Unfinished;
    public TaskFilter CurrentTaskFilter => _taskFilter;
    public IReadOnlyList<AlbumItemViewModel> DisplayOrder => _displayOrder;
    public SourceOption? CurrentSource => _currentSource;
    public int CurrentSourceCount => _currentSourceItems.Count;
    public bool HasActiveWork => _running.Count > 0 || _queue.Count > 0;

    public string BusyText
    {
        get => _busyText;
        private set { _busyText = value; OnPropertyChanged(); }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set { _statusMessage = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? SelectionChanged;
    public event Action? StateChanged;
    public event Action<string?>? ProgressChanged;

    public MainViewModel(SettingsService settings, OppoSession session, string downloadRoot)
    {
        _settings = settings;
        DownloadRoot = downloadRoot;
        _api = new OppoApiClient(session);
        _accountCacheKey = AccountLoadCache.GetAccountKey(session);
        Logger.Info(string.IsNullOrEmpty(_accountCacheKey) ? "账户加载缓存：尚未识别账户" : "账户加载缓存：已识别账户");
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public string SelectionSummary
    {
        get
        {
            var selected = _displayOrder.Where(i => i.IsSelected).ToList();
            return $"已选 {selected.Count} 项 · 预计 {PathService.FormatSize(selected.Sum(i => i.Size))}";
        }
    }

    public bool HasMore => _currentSource != null &&
        (_currentSource.IsTimeline ? !_timelineFinal && _timelineCursor.Length > 0 : _albumHasMore && _albumCursor.Length > 0);

    // ---------------- 初始化与来源 ----------------

    public async Task InitializeAsync(bool keepIncompleteFiles = false)
    {
        // 索引与设备/登录请求并行；索引先只清理未完成记录，Completed 的磁盘复核推迟到条目真正加载时。
        StatusMessage = "正在加载下载索引…";
        var indexTask = Task.Run(() =>
        {
            _index.Load();
            // 接管正在下载的进程时，未完成文件正由 aria2 写入，不能按“上次会话残留”删除。
            if (!keepIncompleteFiles) IndexMaintenance.CleanupIncomplete(_index, verifyCompleted: false);
        }, _lifetimeCts.Token);
        List<DeviceOption> devices;
        try
        {
            devices = await _api.GetDevicesAsync(_lifetimeCts.Token);
            // 登录态自动续期：进入主界面后先刷新一次，之后每 3 分钟调用 /ucweb/token/v1/refresh；
            // 各接口遇到 401/403 时也会在 OppoApiClient 内部再刷新并重试一次。
            await _api.RefreshLoginAsync(_lifetimeCts.Token, force: true);
            if (Interlocked.Exchange(ref _loginRefreshStarted, 1) == 0) _ = LoginRefreshLoopAsync();
        }
        finally
        {
            await indexTask;
        }
        _devices.Clear();
        _devices.AddRange(devices);
        Sources.Clear();
        foreach (var device in devices)
            Sources.Add(new SourceOption { Device = device, Album = null, Display = $"{device.DisplayName} · 时间线" });
    }

    /// <summary>时间线内容先加载；相册目录随后并行获取并追加到来源列表。</summary>
    public async Task LoadAlbumSourcesAsync()
    {
        var ct = _lifetimeCts.Token;
        try
        {
            var tasks = _devices.Select(async device =>
            {
                try { return (Device: device, Albums: await LoadAllAlbumsAsync(device, ct)); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    Logger.Info("加载相册目录失败：" + ex.GetType().Name);
                    return (Device: device, Albums: new List<AlbumDirItem>());
                }
            }).ToList();
            while (tasks.Count > 0)
            {
                var finished = await Task.WhenAny(tasks);
                tasks.Remove(finished);
                var result = await finished;
                foreach (var album in result.Albums)
                {
                    if (string.IsNullOrEmpty(album.AlbumId)) continue;
                    Sources.Add(new SourceOption
                    {
                        Device = result.Device,
                        Album = album,
                        Display = $"{result.Device.DisplayName} · 相册：{album.AlbumName ?? "未命名"}（{album.AlbumCount}）",
                    });
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Logger.Info("加载相册来源失败：" + ex.GetType().Name); }
    }

    private async Task LoginRefreshLoopAsync()
    {
        var ct = _lifetimeCts.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var ok = await _api.RefreshLoginAsync(ct, force: true).ConfigureAwait(false);
                await Task.Delay(ok ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Logger.Info("登录态自动刷新循环异常：" + ex.GetType().Name);
                try { await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task<List<AlbumDirItem>> LoadAllAlbumsAsync(DeviceOption device, CancellationToken ct)
    {
        var result = new List<AlbumDirItem>();
        var last = "0";
        for (int page = 0; page < 100; page++)
        {
            var data = await _api.GetAlbumDirListAsync(last, 1, device.ModeType, device.DeviceId, ct);
            foreach (var a in data.AlbumContents)
                if (a.AlbumType == 1 && !string.IsNullOrEmpty(a.AlbumId)) result.Add(a);
            if (!data.HasMore || string.IsNullOrEmpty(data.Last) || data.Last == last) break;
            last = data.Last!;
        }
        return result;
    }

    public async Task SwitchSourceAsync(SourceOption source, bool forceFresh = false)
    {
        CancelLoadAll();
        var generation = Interlocked.Increment(ref _sourceGeneration);
        _currentSource = source;
        _currentSourceItems.Clear();
        _displayOrder.Clear();
        _anchor = null;
        _firstTimelinePage = true;
        _timelineCursor = "";
        _timelineFinal = true;
        _albumCursor = "";
        _albumHasMore = false;
        Rows.Clear();
        var ct = _lifetimeCts.Token;
        ProgressChanged?.Invoke("正在加载…");
        bool restored = false;
        try
        {
            var accountKey = EnsureAccountCacheKey();
            if (!forceFresh && _settings.Settings.RememberLoadedContent && !string.IsNullOrEmpty(accountKey))
            {
                ProgressChanged?.Invoke("正在恢复上次加载位置…");
                var sourceKey = AccountLoadCache.GetSourceKey(source);
                var restoredData = await Task.Run<(SourceCacheSnapshot Snapshot, List<AlbumItemViewModel> Items)?>(() =>
                {
                    var snap = AccountLoadCache.Load(accountKey, sourceKey);
                    if (snap == null || snap.Items.Count == 0) return null;
                    var vms = new List<AlbumItemViewModel>(snap.Items.Count);
                    foreach (var item in snap.Items)
                    {
                        if (string.IsNullOrEmpty(item.GlobalUniqId)) continue;
                        var vm = new AlbumItemViewModel(item);
                        // 缓存恢复先信任索引状态，磁盘复核放到后台，避免启动时逐条等待网络盘。
                        ApplyIndexState(vm, verifyDisk: false);
                        vms.Add(vm);
                    }
                    return (Snapshot: snap, Items: vms);
                }, ct);
                if (restoredData != null && generation == _sourceGeneration && ReferenceEquals(_currentSource, source))
                {
                    var snap = restoredData.Value.Snapshot;
                    _firstTimelinePage = snap.FirstTimelinePage;
                    _timelineCursor = snap.TimelineCursor ?? "";
                    _timelineFinal = snap.TimelineFinal;
                    _albumCursor = snap.AlbumCursor ?? "";
                    _albumHasMore = snap.AlbumHasMore;
                    foreach (var vm in restoredData.Value.Items)
                    {
                        if (_itemsById.TryGetValue(vm.GlobalId, out var existing))
                        {
                            if (!_currentSourceItems.Contains(existing)) _currentSourceItems.Add(existing);
                        }
                        else
                        {
                            _itemsById[vm.GlobalId] = vm;
                            _currentSourceItems.Add(vm);
                        }
                    }
                    ApplyFilters();
                    OnPropertyChanged(nameof(HasMore));
                    StatusMessage = $"已从本机缓存恢复 {_currentSourceItems.Count} 项，正在获取最新内容…";
                    restored = true;
                    _ = VerifyRestoredStatesAsync(source, generation, restoredData.Value.Items.ToList(), ct);
                    try
                    {
                        await RefreshNewestPageAsync(source, generation, ct);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        Logger.Info("获取最新内容失败：" + ex.GetType().Name);
                        StatusMessage = $"已从本机缓存恢复 {_currentSourceItems.Count} 项；获取最新内容失败，可稍后点刷新。";
                    }
                    await SaveSourceCacheAsync(generation, CancellationToken.None);
                }
            }
            if (!restored)
            {
                await LoadPageAsync(ct);
                ApplyFilters();
                StatusMessage = $"已加载 {_currentSourceItems.Count} 项";
                await SaveSourceCacheAsync(generation, CancellationToken.None);
            }
        }
        finally
        {
            ProgressChanged?.Invoke(null);
        }
        OnPropertyChanged(nameof(CurrentSource));
        OnPropertyChanged(nameof(CurrentSourceCount));
    }

    private string EnsureAccountCacheKey()
    {
        if (string.IsNullOrEmpty(_accountCacheKey))
        {
            _accountCacheKey = AccountLoadCache.GetAccountKey(_api.Session, _api.AccountUserId);
            if (!string.IsNullOrEmpty(_accountCacheKey)) Logger.Info("账户加载缓存：已识别账户");
        }
        return _accountCacheKey;
    }

    /// <summary>缓存恢复后从顶部取最新一页并合并新条目；保留快照中指向更早内容的分页游标。</summary>
    private async Task RefreshNewestPageAsync(SourceOption source, int generation, CancellationToken ct)
    {
        var device = source.Device;
        var before = _currentSourceItems.Count;
        if (source.IsTimeline)
        {
            var data = await _api.GetDayViewAsync("", true, device.ModeType, device.DeviceId, ct);
            if (generation != _sourceGeneration || !ReferenceEquals(_currentSource, source)) return;
            foreach (var group in data.Items)
                foreach (var item in group.CloudAlbumItemList)
                    AddSourceItem(item);
        }
        else
        {
            var data = await _api.GetAlbumDirDetailAsync(source.Album!.AlbumId ?? "", "", device.ModeType, device.DeviceId, ct);
            if (generation != _sourceGeneration || !ReferenceEquals(_currentSource, source)) return;
            foreach (var group in data.Items)
                foreach (var item in group.AlbumH5ItemList)
                    AddSourceItem(item);
        }
        ApplyFilters();
        StatusMessage = before == _currentSourceItems.Count
            ? $"已恢复 {before} 项（最新内容无变化）"
            : $"已恢复并更新：现共 {_currentSourceItems.Count} 项";
        OnPropertyChanged(nameof(HasMore));
    }

    /// <summary>缓存先显示，再在后台复核已完成记录的文件；缺失或损坏的改回未下载。</summary>
    private async Task VerifyRestoredStatesAsync(SourceOption source, int generation, List<AlbumItemViewModel> items, CancellationToken ct)
    {
        try
        {
            var completed = items.Where(i => i.State == DownloadState.Completed).ToList();
            if (completed.Count == 0) return;
            var missing = await Task.Run(() => completed.Where(v =>
            {
                var rec = _index.Get(v.GlobalId);
                return rec == null || !PathService.IsCompleteOnDisk(rec.FinalPath, v.Model.FileSize);
            }).ToList(), ct);
            if (missing.Count == 0 || generation != _sourceGeneration || !ReferenceEquals(_currentSource, source) || ct.IsCancellationRequested) return;
            foreach (var vm in missing)
            {
                vm.State = DownloadState.NotDownloaded;
                vm.Progress = 0;
                vm.ErrorMessage = null;
                vm.Notify();
            }
            ApplyFilters();
            StatusMessage = $"本机缓存有 {missing.Count} 项文件已缺失，已标为未下载。";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Logger.Info("复核缓存文件失败：" + ex.GetType().Name); }
    }

    private async Task SaveSourceCacheAsync(int generation, CancellationToken ct)
    {
        if (!_settings.Settings.RememberLoadedContent) return;
        var accountKey = EnsureAccountCacheKey();
        var src = _currentSource;
        if (string.IsNullOrEmpty(accountKey) || src == null || generation != _sourceGeneration) return;
        var sourceKey = AccountLoadCache.GetSourceKey(src);
        var snapshot = new SourceCacheSnapshot
        {
            Items = _currentSourceItems.Select(i => i.Model).ToList(),
            TimelineCursor = _timelineCursor,
            FirstTimelinePage = _firstTimelinePage,
            TimelineFinal = _timelineFinal,
            AlbumCursor = _albumCursor,
            AlbumHasMore = _albumHasMore,
        };
        try
        {
            await _cacheSaveGate.WaitAsync(ct);
            try
            {
                if (generation != _sourceGeneration) return;
                await Task.Run(() => AccountLoadCache.Save(accountKey, sourceKey, snapshot), ct);
            }
            finally { _cacheSaveGate.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Logger.Info("保存来源缓存失败：" + ex.GetType().Name); }
    }

    private async Task LoadPageAsync(CancellationToken ct)
    {
        var src = _currentSource ?? throw new InvalidOperationException("尚未选择来源。");
        var device = src.Device;
        if (src.IsTimeline)
        {
            var data = await _api.GetDayViewAsync(_timelineCursor, _firstTimelinePage, device.ModeType, device.DeviceId, ct);
            _firstTimelinePage = false;
            foreach (var group in data.Items)
                foreach (var item in group.CloudAlbumItemList)
                    AddSourceItem(item);
            _timelineCursor = data.Transparent ?? "";
            _timelineFinal = data.Final || _timelineCursor.Length == 0;
        }
        else
        {
            var data = await _api.GetAlbumDirDetailAsync(src.Album!.AlbumId ?? "", _albumCursor, device.ModeType, device.DeviceId, ct);
            foreach (var group in data.Items)
                foreach (var item in group.AlbumH5ItemList)
                    AddSourceItem(item);
            _albumCursor = data.Transparent ?? "";
            _albumHasMore = data.HasMore && _albumCursor.Length > 0;
        }
        OnPropertyChanged(nameof(HasMore));
    }

    private void AddSourceItem(AlbumItem item)
    {
        if (string.IsNullOrEmpty(item.GlobalUniqId)) return;
        if (_itemsById.TryGetValue(item.GlobalUniqId, out var existing))
        {
            if (!_currentSourceItems.Contains(existing)) _currentSourceItems.Add(existing);
            return;
        }
        var vm = new AlbumItemViewModel(item);
        ApplyIndexState(vm);
        _itemsById[item.GlobalUniqId] = vm;
        _currentSourceItems.Add(vm);
    }

    private void ApplyIndexState(AlbumItemViewModel vm, bool verifyDisk = true)
    {
        var model = vm.Model;
        var rec = _index.Get(model.GlobalUniqId);
        if (rec != null)
        {
            if (rec.Status == "Completed")
            {
                if (!verifyDisk)
                {
                    vm.State = DownloadState.Completed;
                    vm.Progress = 1;
                    return;
                }
                if (PathService.IsCompleteOnDisk(rec.FinalPath, model.FileSize))
                {
                    vm.State = DownloadState.Completed;
                    vm.Progress = 1;
                    return;
                }
            }
            else if (rec.Status is "Failed" or "Interrupted")
            {
                vm.State = DownloadState.Failed;
                vm.ErrorMessage = rec.Status == "Interrupted" ? "上次会话未完成，请重试" : (rec.Error ?? "下载失败");
            }
        }
        if (!verifyDisk) return;
        try
        {
            var pick = PathService.ChooseTargetPath(DownloadRoot, model);
            if (pick.AlreadyComplete)
            {
                vm.State = DownloadState.Completed;
                vm.Progress = 1;
            }
        }
        catch { }
    }

    public async Task LoadMoreAsync()
    {
        if (!HasMore) return;
        var generation = _sourceGeneration;
        await LoadPageAsync(_lifetimeCts.Token);
        ApplyFilters();
        StatusMessage = $"已加载 {_currentSourceItems.Count} 项";
        await SaveSourceCacheAsync(generation, CancellationToken.None);
    }

    // ---------------- 筛选与选择 ----------------

    public void SetFilters(DateTime? start, DateTime? end, int mediaFilter)
    {
        _startDate = start?.Date;
        _endDate = end?.Date;
        _mediaFilter = mediaFilter;
        ApplyFilters();
    }

    private void ApplyFilters()
    {
        IEnumerable<AlbumItemViewModel> q = _currentSourceItems;
        if (_startDate != null) q = q.Where(i => i.LocalTime.Date >= _startDate.Value);
        if (_endDate != null) q = q.Where(i => i.LocalTime.Date <= _endDate.Value);
        if (_mediaFilter == 1) q = q.Where(i => i.Model.FileMediaType == 1);
        else if (_mediaFilter == 2) q = q.Where(i => i.Model.FileMediaType == 3);
        var list = q.OrderByDescending(i => i.LocalTime).ThenBy(i => i.FileName, StringComparer.OrdinalIgnoreCase).ToList();

        _displayOrder.Clear();
        _displayOrder.AddRange(list);
        Rows.Clear();
        foreach (var g in list.GroupBy(i => i.LocalTime.ToString("yyyy-MM-dd")))
        {
            var first = g.First();
            Rows.Add(new DayRowViewModel
            {
                DateKey = g.Key,
                DateLabel = $"{first.LocalTime:yyyy年M月d日}",
                Items = g.ToList(),
            });
        }
        OnPropertyChanged(nameof(SelectionSummary));
        SelectionChanged?.Invoke();
    }

    public void HandleCardClick(AlbumItemViewModel item, bool shift)
    {
        if (shift && _anchor != null)
        {
            int a = _displayOrder.IndexOf(_anchor);
            int b = _displayOrder.IndexOf(item);
            if (a >= 0 && b >= 0)
            {
                if (a > b) (a, b) = (b, a);
                for (int i = a; i <= b; i++) _displayOrder[i].IsSelected = true;
            }
        }
        else
        {
            item.IsSelected = !item.IsSelected;
            _anchor = item;
        }
        OnPropertyChanged(nameof(SelectionSummary));
        SelectionChanged?.Invoke();
    }

    public void ClearSelection()
    {
        foreach (var i in _displayOrder) i.IsSelected = false;
        OnPropertyChanged(nameof(SelectionSummary));
        SelectionChanged?.Invoke();
    }

    private bool IsDownloadedOnDisk(AlbumItemViewModel item)
    {
        if (item.State == DownloadState.Completed) return true;
        var rec = _index.Get(item.GlobalId);
        if (rec != null && rec.Status == "Completed" && PathService.IsCompleteOnDisk(rec.FinalPath, item.Model.FileSize)) return true;
        try { return PathService.ChooseTargetPath(DownloadRoot, item.Model).AlreadyComplete; }
        catch { return false; }
    }

    public void SelectUndownloaded()
    {
        foreach (var i in _displayOrder) i.IsSelected = !IsDownloadedOnDisk(i);
        OnPropertyChanged(nameof(SelectionSummary));
        SelectionChanged?.Invoke();
    }

    /// <summary>全选当前筛选结果：先把当前来源所有分页加载完，再按筛选结果选中。</summary>
    public async Task SelectAllFilteredAsync(bool onlyUndownloaded)
    {
        _loadAllCts = new CancellationTokenSource();
        var ct = _loadAllCts.Token;
        try
        {
            int guard = 0;
            while (HasMore && guard++ < 500)
            {
                ct.ThrowIfCancellationRequested();
                BusyText = $"正在加载全部筛选结果…（已加载 {_currentSourceItems.Count} 项）";
                ProgressChanged?.Invoke(BusyText);
                await LoadPageAsync(ct);
            }
            ApplyFilters();
            foreach (var i in _displayOrder)
            {
                if (onlyUndownloaded && IsDownloadedOnDisk(i)) { i.IsSelected = false; continue; }
                i.IsSelected = true;
            }
            await SaveSourceCacheAsync(_sourceGeneration, CancellationToken.None);
            OnPropertyChanged(nameof(SelectionSummary));
            SelectionChanged?.Invoke();
        }
        finally
        {
            BusyText = "";
            ProgressChanged?.Invoke(null);
            _loadAllCts?.Dispose();
            _loadAllCts = null;
        }
    }

    public void CancelLoadAll()
    {
        try { _loadAllCts?.Cancel(); } catch { }
    }

    // ---------------- 缩略图 ----------------

    public async Task<byte[]?> GetThumbnailBytesAsync(AlbumItemViewModel item)
    {
        if (_thumbCache.TryGetValue(item.GlobalId, out var cached)) return cached;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(item.GlobalId))).ToLowerInvariant();
        var cachePath = Path.Combine(AppPaths.ThumbnailCacheDir, key + ".img");
        try
        {
            if (File.Exists(cachePath))
            {
                var bytes = await File.ReadAllBytesAsync(cachePath);
                if (bytes.Length > 100)
                {
                    _thumbCache[item.GlobalId] = bytes;
                    return bytes;
                }
            }
        }
        catch { }

        await _thumbGate.WaitAsync(_lifetimeCts.Token);
        try
        {
            if (_thumbCache.TryGetValue(item.GlobalId, out cached)) return cached;
            var data = await _api.GetThumbnailAsync(item.Model, _lifetimeCts.Token);
            if (data.Length == 0) return null;
            _thumbCache[item.GlobalId] = data;
            try
            {
                Directory.CreateDirectory(AppPaths.ThumbnailCacheDir);
                await File.WriteAllBytesAsync(cachePath, data, _lifetimeCts.Token);
            }
            catch { }
            return data;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            Logger.Info("缩略图加载失败：" + ex.GetType().Name);
            return null;
        }
        finally
        {
            _thumbGate.Release();
        }
    }

    // ---------------- 下载队列与 aria2 ----------------

    public async Task StartAria2Async()
    {
        await _aria2StartGate.WaitAsync();
        try
        {
            if (_aria2.IsRunning) return;
            var exe = Aria2Client.FindExecutable();
            if (exe == null) throw new ApiException("未找到内置 aria2c.exe，请重新解压完整的发行包。");
            await _aria2.StartAsync(exe, DownloadRoot, _settings.Settings.MaxConcurrentDownloads, _lifetimeCts.Token);
        }
        finally { _aria2StartGate.Release(); }
    }

    /// <summary>接管旧进程留下的 aria2 和下载队列。已有 gid 的任务继续轮询，不重新添加。</summary>
    public async Task AdoptAndRestoreAsync(RuntimeHandoff handoff)
    {
        if (handoff.Aria2Port > 0 && !string.IsNullOrEmpty(handoff.Aria2Secret))
            _aria2.Adopt(handoff.Aria2Port, handoff.Aria2Secret, handoff.Aria2Pid);
        var alive = _aria2.IsRunning && await _aria2.ProbeAsync(_lifetimeCts.Token);
        if (!alive) _aria2.ReleaseAdopted();
        var resume = new List<DownloadTaskViewModel>();
        foreach (var snap in handoff.Tasks.Where(t => !string.Equals(t.State, nameof(DownloadState.Completed), StringComparison.Ordinal))
                     .Concat(handoff.Tasks.Where(t => string.Equals(t.State, nameof(DownloadState.Completed), StringComparison.Ordinal))))
        {
            if (!Enum.TryParse<DownloadState>(snap.State, out var state)) state = DownloadState.Queued;
            var item = new AlbumItemViewModel(snap.Item ?? new AlbumItem())
            {
                State = state == DownloadState.Downloading && string.IsNullOrEmpty(snap.Gid) ? DownloadState.Queued : state,
                Progress = snap.Progress,
            };
            var task = new DownloadTaskViewModel(item)
            {
                Gid = alive ? snap.Gid : "",
                Dir = snap.Dir,
                OutFileName = snap.OutFileName,
                FinalPath = snap.FinalPath,
                DeviceId = snap.DeviceId,
                ModeType = string.IsNullOrEmpty(snap.ModeType) ? "sync" : snap.ModeType,
                Attempt = snap.Attempt,
                State = item.State,
                Progress = snap.Progress,
            };
            Tasks.Add(task);
            if (task.State == DownloadState.Completed) continue;
            if (task.State == DownloadState.Failed) continue;
            if (!string.IsNullOrEmpty(task.Gid))
            {
                _running.Add(task);
                resume.Add(task);
            }
            else _queue.Enqueue(task);
        }
        RefreshVisibleTasks();
        StateChanged?.Invoke();
        foreach (var task in resume) _ = RunTaskAsync(task);
        if (!alive) await StartAria2Async();
        Pump();
        StatusMessage = $"已接管下载队列：{Tasks.Count} 项";
        Logger.Info("已接管现有下载队列，项数 " + Tasks.Count);
    }

    // ---------------- 任务面板标签与自动排序 ----------------

    public void SetTaskFilter(TaskFilter filter)
    {
        _taskFilter = filter;
        RefreshVisibleTasks();
        OnPropertyChanged(nameof(CurrentTaskFilter));
    }

    private bool MatchesTaskFilter(DownloadTaskViewModel task)
    {
        return _taskFilter switch
        {
            TaskFilter.Completed => task.State == DownloadState.Completed,
            TaskFilter.Unfinished => task.State != DownloadState.Completed,
            TaskFilter.Downloading => task.State is DownloadState.Downloading or DownloadState.Paused,
            TaskFilter.Failed => task.State == DownloadState.Failed,
            _ => true,
        };
    }

    /// <summary>增量同步可见任务。顺序没变时只比较引用，避免对上万条任务做整表查找。</summary>
    private void RefreshVisibleTasks()
    {
        var desired = new List<DownloadTaskViewModel>();
        foreach (var task in Tasks)
            if (MatchesTaskFilter(task)) desired.Add(task);

        if (desired.Count == VisibleTasks.Count)
        {
            var same = true;
            for (int i = 0; i < desired.Count; i++)
            {
                if (!ReferenceEquals(desired[i], VisibleTasks[i])) { same = false; break; }
            }
            if (same) return;
        }

        var keep = new HashSet<DownloadTaskViewModel>(desired);
        int removeCount = 0;
        for (int i = 0; i < VisibleTasks.Count; i++)
            if (!keep.Contains(VisibleTasks[i])) removeCount++;
        // 一次取消上万条时，逐条删除会把界面再次卡死。变化大就整表替换一次。
        if (removeCount > 32 || desired.Count > VisibleTasks.Count + 32)
        {
            VisibleTasks.Clear();
            foreach (var task in desired) VisibleTasks.Add(task);
            return;
        }
        for (int i = VisibleTasks.Count - 1; i >= 0; i--)
            if (!keep.Contains(VisibleTasks[i])) VisibleTasks.RemoveAt(i);

        for (int i = 0; i < desired.Count; i++)
        {
            var task = desired[i];
            if (i < VisibleTasks.Count && ReferenceEquals(VisibleTasks[i], task)) continue;
            int old = -1;
            for (int j = 0; j < VisibleTasks.Count; j++)
            {
                if (ReferenceEquals(VisibleTasks[j], task)) { old = j; break; }
            }
            if (old >= 0) VisibleTasks.Move(old, i);
            else VisibleTasks.Insert(i, task);
        }
    }

    /// <summary>只更新这一条任务的进度和速度，不重建可见列表，也不刷新标签计数。</summary>
    public void NoteTaskProgress(DownloadTaskViewModel task, double progress, long speed)
    {
        task.Progress = progress;
        task.Speed = speed;
        task.Item.Progress = progress;
    }

    /// <summary>已完成任务自动移到任务列表最后。</summary>
    private void MoveTaskToEnd(DownloadTaskViewModel task)
    {
        int idx = Tasks.IndexOf(task);
        if (idx >= 0 && idx != Tasks.Count - 1) Tasks.Move(idx, Tasks.Count - 1);
    }

    private void NotifyStateChanged()
    {
        RefreshVisibleTasks();
        StateChanged?.Invoke();
    }

    public async Task ApplySettingsAsync()
    {
        try { if (_aria2.IsRunning) await _aria2.ChangeMaxConcurrentAsync(_settings.Settings.MaxConcurrentDownloads); }
        catch (Exception ex) { Logger.Info("更新 aria2 并发设置失败：" + ex.GetType().Name); }
    }

    public async Task EnqueueSelectedAsync()
    {
        var another = _running.Select(t => t.Item).Concat(_queue.Select(t => t.Item)).ToHashSet();
        var selected = _displayOrder.Where(i => i.IsSelected && i.State != DownloadState.Completed && !another.Contains(i)).ToList();
        if (selected.Count == 0) return;
        if (!_aria2.IsRunning) await StartAria2Async();
        var device = _currentSource?.Device ?? new DeviceOption();
        foreach (var item in selected)
        {
            item.State = DownloadState.Queued;
            item.Progress = 0;
            item.ErrorMessage = null;
            item.Notify();
            var task = new DownloadTaskViewModel(item)
            {
                ModeType = device.ModeType,
                DeviceId = device.DeviceId,
            };
            Tasks.Add(task);
            _queue.Enqueue(task);
        }
        StatusMessage = _downloadsPaused
            ? $"已加入下载队列：{selected.Count} 项（下载已暂停，不会立即开始）"
            : $"已加入下载队列：{selected.Count} 项";
        NotifyStateChanged();
        Pump();
    }

    private void Pump()
    {
        if (_downloadsPaused) return;
        while (_queue.Count > 0 && _running.Count < Math.Clamp(_settings.Settings.MaxConcurrentDownloads, 1, 8))
        {
            var task = _queue.Dequeue();
            if (task.CancelRequested)
            {
                Tasks.Remove(task);
                task.Item.State = DownloadState.NotDownloaded;
                task.Item.Notify();
                continue;
            }
            if (task.State != DownloadState.Queued) continue;
            if (_running.Contains(task)) continue;
            _running.Add(task);
            _ = RunTaskAsync(task);
        }
        NotifyStateChanged();
    }

    private async Task RunTaskAsync(DownloadTaskViewModel task)
    {
        var item = task.Item;
        var model = item.Model;
        var ct = _lifetimeCts.Token;
        int maxAttempts = 1 + Math.Max(0, _settings.Settings.MaxRetries);
        bool done = false;
        bool useDoubleEncode = _doubleEncodeFileName;
        int encodingAttempts = 0;
        int authRefreshAttempts = 0;
        string? reservedPath = null;
        try
        {
            // 接管正在运行的任务时必须沿用它的路径；其余任务（含失败后重试）重新预留唯一路径。
            if (!string.IsNullOrEmpty(task.Gid) && !string.IsNullOrEmpty(task.FinalPath))
            {
                if (!TryReserveExistingPath(task, task.FinalPath))
                    throw new InvalidOperationException("目标路径已被其他任务占用");
                reservedPath = task.FinalPath;
            }
            else
            {
                task.Gid = "";
                task.FinalPath = "";
                task.Dir = "";
                task.OutFileName = "";
                var pick = await Task.Run(() => ReserveTargetPath(task), ct);
                reservedPath = pick.AlreadyComplete ? null : pick.Path;
                task.FinalPath = pick.Path;
                task.Dir = Path.GetDirectoryName(pick.Path) ?? DownloadRoot;
                task.OutFileName = Path.GetFileName(pick.Path);
                if (pick.AlreadyComplete)
                {
                    MarkCompleted(task, pick.Path);
                    return;
                }
                await Task.Run(() => Directory.CreateDirectory(task.Dir), ct);
            }
            for (int attempt = 0; attempt < maxAttempts && !done; attempt++)
            {
                task.Attempt = attempt + 1;
                try
                {
                    if (string.IsNullOrEmpty(task.Gid))
                    {
                        item.State = DownloadState.Downloading;
                        item.Progress = 0;
                        item.ErrorMessage = null;
                        task.State = DownloadState.Downloading;
                        task.Progress = 0;
                        task.Speed = 0;
                        task.ErrorMessage = null;
                        task.NotifyAll();
                        item.Notify();
                        NotifyStateChanged();
                        await WaitIfPausedAsync(ct);
                        await WaitForStartSlotAsync(ct);
                        var url = await _api.ResolveDownloadUrlAsync(model, task.ModeType, task.DeviceId, ct, useDoubleEncode);
                        if (!_aria2.IsRunning) await StartAria2Async();
                        task.Gid = await _aria2.AddUriAsync(url, task.OutFileName, task.Dir, ct);
                    }
                    while (true)
                    {
                        await Task.Delay(450, ct);
                        if (task.CancelRequested) throw new OperationCanceledException();
                        Aria2Status st;
                        try { st = await _aria2.TellStatusAsync(task.Gid, ct); }
                        catch (ApiException)
                        {
                            if (!_aria2.IsRunning) throw new IOException("aria2 已退出");
                            continue;
                        }
                        var progress = st.TotalLength > 0
                            ? Math.Clamp((double)st.CompletedLength / st.TotalLength, 0, 1)
                            : task.Progress;
                        NoteTaskProgress(task, progress, st.DownloadSpeed);
                        var before = task.State;
                        if (st.Status == "paused")
                        {
                            task.State = DownloadState.Paused;
                            item.State = DownloadState.Paused;
                        }
                        else if (st.Status is "active" or "waiting")
                        {
                            if (_downloadsPaused)
                            {
                                task.State = DownloadState.Paused;
                                item.State = DownloadState.Paused;
                            }
                            else
                            {
                                task.State = DownloadState.Downloading;
                                item.State = DownloadState.Downloading;
                            }
                        }
                        else if (st.Status == "complete")
                        {
                            var finalPath = task.FinalPath;
                            var expectedSize = model.FileSize;
                            long actualSize = -1;
                            // SMB 元数据可能比 aria2 完成通知晚一点刷新，短暂重查避免误判并误删。
                            for (int check = 0; check < 4; check++)
                            {
                                actualSize = await Task.Run(() =>
                                {
                                    try
                                    {
                                        var fi = new FileInfo(finalPath);
                                        return fi.Exists ? fi.Length : -1;
                                    }
                                    catch { return -1; }
                                }, ct);
                                if (actualSize == expectedSize) break;
                                await Task.Delay(300, ct);
                            }
                            if (actualSize == expectedSize)
                            {
                                _doubleEncodeFileName = useDoubleEncode;
                                MarkCompleted(task, finalPath);
                                done = true;
                                break;
                            }
                            throw new DownloadAttemptException(
                                $"下载完成但本地文件大小与云端不一致（云端 {expectedSize} 字节，本地 {(actualSize < 0 ? "文件不存在" : actualSize + " 字节")}）",
                                $"大小校验失败：云端={expectedSize} 本地={actualSize}",
                                0, 0);
                        }
                        else if (st.Status is "error" or "removed")
                        {
                            var httpStatus = ExtractHttpStatus(st.ErrorMessage);
                            var cause = st.ErrorCode switch
                            {
                                2 => "连接超时",
                                6 => "网络连接失败",
                                9 => "磁盘空间不足",
                                13 => "目标文件已存在",
                                22 when httpStatus == 403 => "HTTP 403，下载地址被拒绝",
                                22 => "HTTP 响应错误",
                                24 => "HTTP 认证失败",
                                _ => "下载中断",
                            };
                            throw new DownloadAttemptException(
                                $"aria2 下载中断（错误码 {st.ErrorCode}：{cause}）",
                                $"aria2 错误：code={st.ErrorCode} http={httpStatus} completed={st.CompletedLength} total={st.TotalLength}",
                                st.ErrorCode, httpStatus);
                        }
                        // 进度变化不重建 1 万多条可见列表；只有状态变了才刷新标签。
                        if (task.State != before) NotifyStateChanged();
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (IsLoginExpired(ex))
                {
                    Logger.Info("下载因登录失效暂停，不计入失败次数");
                    task.ErrorMessage = "登录状态已失效，等待重新登录";
                    task.State = DownloadState.Paused;
                    item.State = DownloadState.Paused;
                    PauseForExpiredLogin();
                    await WaitIfPausedAsync(ct);
                    attempt--;
                }
                catch (Exception ex)
                {
                    var detail = ex is DownloadAttemptException de ? de.LogDetail : ex.GetType().Name;
                    Logger.Info("下载尝试失败（第 " + (attempt + 1) + " 次）：" + detail);
                    if (ex is DownloadAttemptException dx && dx.HttpStatus == 403)
                    {
                        // 单次编码被拒时自动回退到双重编码；两种都失败说明是该文件本身被拒，跳过它继续队列。
                        if (encodingAttempts == 0)
                        {
                            encodingAttempts++;
                            useDoubleEncode = !useDoubleEncode;
                            Logger.Info("下载地址返回 HTTP 403，切换文件名编码重试");
                            await StopAndCleanupAsync(task);
                            attempt--;
                            continue;
                        }
                        await StopAndCleanupAsync(task);
                        var safeName = string.Equals(Uri.EscapeDataString(model.FileName), model.FileName, StringComparison.Ordinal);
                        if (safeName && Interlocked.Increment(ref _consecutiveSafeName403) >= 3)
                        {
                            Interlocked.Exchange(ref _consecutiveSafeName403, 0);
                            Logger.Info("连续多个普通文件名返回 HTTP 403，按服务端限流处理");
                            attempt--;
                            await HandleRateLimitAsync(ct);
                            continue;
                        }
                        Logger.Info("两种文件名编码均返回 HTTP 403，跳过该文件");
                        Fail(task, "HTTP 403：下载地址被拒绝（已尝试两种文件名编码）");
                        done = true;
                        break;
                    }
                    if (ex is DownloadAttemptException dx401 && dx401.HttpStatus == 401 && authRefreshAttempts == 0)
                    {
                        authRefreshAttempts++;
                        Logger.Info("下载地址返回 HTTP 401，刷新下载签名后重试");
                        await StopAndCleanupAsync(task);
                        try
                        {
                            await _api.RefreshDownloadAuthAsync(ct);
                            Logger.Info("下载签名已刷新");
                        }
                        catch (Exception rex) when (rex is not OperationCanceledException)
                        {
                            Logger.Info("刷新下载签名失败：" + rex.GetType().Name);
                        }
                        attempt--;
                        continue;
                    }
                    task.ErrorMessage = DescribeError(ex);
                    await StopAndCleanupAsync(task);
                    if (attempt < maxAttempts - 1)
                        await Task.Delay(TimeSpan.FromSeconds(Math.Min(20, 2 + attempt * 2)), ct);
                }
            }
            if (!done) Fail(task, task.ErrorMessage ?? "下载失败");
        }
        catch (OperationCanceledException)
        {
            await StopAndCleanupAsync(task);
            Tasks.Remove(task);
            item.State = DownloadState.NotDownloaded;
            item.Progress = 0;
            item.ErrorMessage = null;
            item.Notify();
            NotifyStateChanged();
        }
        catch (Exception ex)
        {
            await StopAndCleanupAsync(task);
            Fail(task, DescribeError(ex));
        }
        finally
        {
            ReleasePath(task, reservedPath);
            _running.Remove(task);
            Pump();
        }
    }

    private TargetPathResult ReserveTargetPath(DownloadTaskViewModel task)
    {
        lock (_pathGate)
        {
            var reserved = new HashSet<string>(_pathOwners.Keys, StringComparer.OrdinalIgnoreCase);
            var pick = PathService.ChooseTargetPath(DownloadRoot, task.Item.Model, reserved);
            if (!pick.AlreadyComplete) _pathOwners[pick.Path] = task;
            return pick;
        }
    }

    private bool TryReserveExistingPath(DownloadTaskViewModel task, string path)
    {
        lock (_pathGate)
        {
            if (_pathOwners.TryGetValue(path, out var owner)) return ReferenceEquals(owner, task);
            _pathOwners[path] = task;
            return true;
        }
    }

    private bool OwnsPath(DownloadTaskViewModel task, string path)
    {
        lock (_pathGate)
            return _pathOwners.TryGetValue(path, out var owner) && ReferenceEquals(owner, task);
    }

    private void ReleasePath(DownloadTaskViewModel task, string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        lock (_pathGate)
        {
            if (_pathOwners.TryGetValue(path, out var owner) && ReferenceEquals(owner, task))
                _pathOwners.Remove(path);
        }
    }

    private static int ExtractHttpStatus(string? message)
    {
        if (string.IsNullOrEmpty(message)) return 0;
        const string key = "status=";
        var pos = message.LastIndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (pos < 0) return 0;
        pos += key.Length;
        var start = pos;
        while (pos < message.Length && char.IsDigit(message[pos])) pos++;
        return int.TryParse(message.AsSpan(start, pos - start), out var code) ? code : 0;
    }

    private static string DescribeError(Exception ex) => ex switch
    {
        ApiException ae => ae.Message,
        DownloadAttemptException dx => dx.Message,
        OperationCanceledException => "已取消",
        _ => "下载失败（" + ex.GetType().Name + "）",
    };

    /// <summary>下载失败原因；日志只记录错误码与长度，不记录 URL、Cookie 或文件名。</summary>
    private sealed class DownloadAttemptException : Exception
    {
        public string LogDetail { get; }
        public int HttpStatus { get; }

        public DownloadAttemptException(string message, string logDetail, int ariaCode, int httpStatus) : base(message)
        {
            LogDetail = logDetail;
            HttpStatus = httpStatus;
        }
    }

    /// <summary>服务端媒体接口开始批量返回 403 时，整个队列进入冷却；冷却时间逐次加倍，成功后复位。</summary>
    private async Task HandleRateLimitAsync(CancellationToken ct)
    {
        int cooldownSeconds;
        bool refreshAuth = false;
        lock (_rateGate)
        {
            var now = DateTime.UtcNow;
            if (_cooldownUntilUtc <= now)
            {
                _throttleStrikes = Math.Min(_throttleStrikes + 1, 5);
                cooldownSeconds = _throttleStrikes switch { 1 => 60, 2 => 120, 3 => 240, 4 => 480, _ => 600 };
                _cooldownUntilUtc = now.AddSeconds(cooldownSeconds);
                refreshAuth = true;
            }
            else
            {
                cooldownSeconds = Math.Max(1, (int)Math.Ceiling((_cooldownUntilUtc - now).TotalSeconds));
            }
        }
        if (refreshAuth)
        {
            StatusMessage = $"服务端下载限流（HTTP 403），已暂停队列 {cooldownSeconds} 秒，之后自动继续…";
            Logger.Info($"服务端下载限流：暂停队列 {cooldownSeconds} 秒");
            try
            {
                await _api.RefreshDownloadAuthAsync(ct);
                Logger.Info("限流冷却前已刷新下载签名");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Info("刷新下载签名失败：" + ex.GetType().Name);
            }
        }
        await WaitForCooldownAsync(ct);
    }

    private async Task WaitForCooldownAsync(CancellationToken ct)
    {
        while (true)
        {
            TimeSpan remaining;
            lock (_rateGate) remaining = _cooldownUntilUtc - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) return;
            if (remaining > TimeSpan.FromSeconds(1)) remaining = TimeSpan.FromSeconds(1);
            await Task.Delay(remaining, ct);
        }
    }

    /// <summary>限制新下载的启动速率，避免短时间大量请求触发媒体服务器的批量 403。</summary>
    private async Task WaitForStartSlotAsync(CancellationToken ct)
    {
        while (true)
        {
            await WaitForCooldownAsync(ct);
            TimeSpan wait;
            lock (_rateGate)
            {
                var now = DateTime.UtcNow;
                if (_cooldownUntilUtc > now) continue;
                var slot = _nextStartUtc > now ? _nextStartUtc : now;
                _nextStartUtc = slot + DownloadStartInterval;
                wait = slot - now;
            }
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
            lock (_rateGate)
            {
                if (_cooldownUntilUtc > DateTime.UtcNow) continue;
            }
            return;
        }
    }

    private void NoteDownloadSuccess()
    {
        Interlocked.Exchange(ref _consecutiveSafeName403, 0);
        bool cleared;
        lock (_rateGate)
        {
            cleared = _throttleStrikes > 0 || _cooldownUntilUtc != DateTime.MinValue;
            _throttleStrikes = 0;
            _cooldownUntilUtc = DateTime.MinValue;
        }
        if (cleared) StatusMessage = "服务端限流已解除，继续下载。";
    }

    private async Task StopAndCleanupAsync(DownloadTaskViewModel task)
    {
        try
        {
            if (!string.IsNullOrEmpty(task.Gid))
                await _aria2.ForceRemoveAsync(task.Gid, CancellationToken.None);
            task.Gid = "";
        }
        catch { }
        await Task.Delay(150);
        var path = task.FinalPath;
        if (string.IsNullOrEmpty(path)) return;
        if (!OwnsPath(task, path))
        {
            Logger.Info("跳过清理：目标路径不属于当前任务");
            return;
        }
        for (int attempt = 0; attempt < 6; attempt++)
        {
            var result = await Task.Run(() =>
            {
                try
                {
                    if (File.Exists(path)) File.Delete(path);
                    if (File.Exists(path + ".aria2")) File.Delete(path + ".aria2");
                    return (Done: true, Retry: false, Error: (Exception?)null);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return (Done: false, Retry: true, Error: ex);
                }
                catch (Exception ex)
                {
                    return (Done: false, Retry: false, Error: ex);
                }
            });
            if (result.Done) return;
            if (!result.Retry || attempt == 5)
            {
                Logger.Info("清理未完成文件失败：" + result.Error?.GetType().Name);
                return;
            }
            await Task.Delay(250 * (attempt + 1));
        }
    }

    private void MarkCompleted(DownloadTaskViewModel task, string path)
    {
        NoteDownloadSuccess();
        task.Progress = 1;
        task.State = DownloadState.Completed;
        task.Speed = 0;
        task.ErrorMessage = null;
        task.FinalPath = path;
        MoveTaskToEnd(task);
        task.NotifyAll();
        var item = task.Item;
        item.State = DownloadState.Completed;
        item.Progress = 1;
        item.ErrorMessage = null;
        item.Notify();
        var model = item.Model;
        _index.Set(new DownloadRecord
        {
            GlobalUniqId = model.GlobalUniqId,
            FileName = model.FileName,
            FileSize = model.FileSize,
            FinalPath = path,
            Status = "Completed",
            Error = null,
        });
        NotifyStateChanged();
    }

    private void Fail(DownloadTaskViewModel task, string message)
    {
        task.State = DownloadState.Failed;
        task.Speed = 0;
        task.ErrorMessage = message;
        task.NotifyAll();
        var item = task.Item;
        item.State = DownloadState.Failed;
        item.ErrorMessage = message;
        item.Notify();
        var model = item.Model;
        if (!string.IsNullOrEmpty(task.FinalPath))
        {
            _index.Set(new DownloadRecord
            {
                GlobalUniqId = model.GlobalUniqId,
                FileName = model.FileName,
                FileSize = model.FileSize,
                FinalPath = task.FinalPath,
                Status = "Failed",
                Error = message,
            });
        }
        NotifyStateChanged();
    }

    public bool DownloadsPaused => _downloadsPaused;

    /// <summary>暂停或继续全部下载。暂停后不再开始排队任务，已在下载的交给 aria2 暂停。</summary>
    public async Task SetDownloadsPausedAsync(bool paused)
    {
        _downloadsPaused = paused;
        if (_aria2.IsRunning)
        {
            foreach (var task in _running.ToList())
            {
                if (!string.IsNullOrEmpty(task.Gid))
                {
                    try
                    {
                        if (paused) await _aria2.PauseAsync(task.Gid);
                        else await _aria2.UnpauseAsync(task.Gid);
                    }
                    catch (ApiException) { }
                }
                if (paused)
                {
                    if (task.State is DownloadState.Downloading or DownloadState.Queued)
                    {
                        task.State = DownloadState.Paused;
                        task.Item.State = DownloadState.Paused;
                    }
                }
                else if (task.State == DownloadState.Paused)
                {
                    task.State = DownloadState.Downloading;
                    task.Item.State = DownloadState.Downloading;
                }
            }
        }
        StatusMessage = paused ? "已暂停下载。排队任务不会开始。" : "已继续下载。";
        NotifyStateChanged();
        if (!paused) Pump();
    }

    private async Task WaitIfPausedAsync(CancellationToken ct)
    {
        while (_downloadsPaused)
            await Task.Delay(300, ct);
    }

    private static bool IsLoginExpired(Exception ex) =>
        ex is ApiException ae && (ae.Code is 401 or 403 || (ae.Message?.Contains("重新登录") ?? false));

    /// <summary>暂停全部：停掉正在下载的，排队的不再开始。</summary>
    public Task PauseAllAsync() => SetDownloadsPausedAsync(true);

    /// <summary>继续全部：恢复已暂停的，并开始排队任务。</summary>
    public Task ResumeAllAsync() => SetDownloadsPausedAsync(false);

    /// <summary>重试全部失败任务。只刷新一次列表。</summary>
    public int RetryAllFailed()
    {
        var failed = new List<DownloadTaskViewModel>();
        foreach (var task in Tasks)
        {
            if (task.State != DownloadState.Failed) continue;
            if (_running.Contains(task) || _queue.Contains(task)) continue;
            failed.Add(task);
        }
        if (failed.Count == 0)
        {
            StatusMessage = "没有可重试的失败任务。";
            return 0;
        }
        foreach (var task in failed)
        {
            task.CancelRequested = false;
            task.Attempt = 0;
            task.Speed = 0;
            task.ErrorMessage = null;
            task.Progress = 0;
            task.State = DownloadState.Queued;
            task.Item.ErrorMessage = null;
            task.Item.Progress = 0;
            task.Item.State = DownloadState.Queued;
            _queue.Enqueue(task);
        }
        StatusMessage = _downloadsPaused
            ? $"已将 {failed.Count} 项失败任务重新排队（下载已暂停，不会立即开始）。"
            : $"已将 {failed.Count} 项失败任务重新排队。";
        NotifyStateChanged();
        Pump();
        return failed.Count;
    }

    /// <summary>取消全部未完成任务。已完成的保留。上万条时只重建一次列表。</summary>
    public int CancelAll()
    {
        var running = _running.ToList();
        foreach (var task in running) task.CancelRequested = true;
        _queue.Clear();

        var drop = new HashSet<DownloadTaskViewModel>();
        foreach (var task in Tasks)
        {
            if (task.State == DownloadState.Completed) continue;
            if (_running.Contains(task)) continue;
            drop.Add(task);
        }
        if (drop.Count == 0 && running.Count == 0)
        {
            StatusMessage = "没有可取消的任务。";
            return 0;
        }
        foreach (var task in drop)
        {
            task.CancelRequested = true;
            task.Item.Progress = 0;
            task.Item.ErrorMessage = null;
            task.Item.State = DownloadState.NotDownloaded;
        }
        if (drop.Count > 0)
        {
            var keep = new List<DownloadTaskViewModel>();
            foreach (var task in Tasks)
                if (!drop.Contains(task)) keep.Add(task);
            Tasks.Clear();
            foreach (var task in keep) Tasks.Add(task);
        }
        StatusMessage = running.Count == 0
            ? $"已取消 {drop.Count} 项。"
            : $"已取消 {drop.Count} 项。还有 {running.Count} 项正在停止。";
        NotifyStateChanged();
        return drop.Count + running.Count;
    }

    public async Task PauseTaskAsync(DownloadTaskViewModel task)
    {
        if (string.IsNullOrEmpty(task.Gid) || !_aria2.IsRunning) return;
        try { await _aria2.PauseAsync(task.Gid); }
        catch (ApiException ex) { task.ErrorMessage = ex.Message; task.NotifyAll(); }
    }

    public async Task ResumeTaskAsync(DownloadTaskViewModel task)
    {
        if (_downloadsPaused)
        {
            StatusMessage = "下载已全部暂停。请先点「全部继续」。";
            return;
        }
        if (string.IsNullOrEmpty(task.Gid) || !_aria2.IsRunning) return;
        try { await _aria2.UnpauseAsync(task.Gid); }
        catch (ApiException ex) { task.ErrorMessage = ex.Message; task.NotifyAll(); }
    }

    public void CancelTask(DownloadTaskViewModel task)
    {
        task.CancelRequested = true;
        if (!_running.Contains(task))
        {
            Tasks.Remove(task);
            task.Item.State = DownloadState.NotDownloaded;
            task.Item.Progress = 0;
            task.Item.ErrorMessage = null;
            task.Item.Notify();
            NotifyStateChanged();
        }
    }

    public async Task RetryTaskAsync(DownloadTaskViewModel task)
    {
        if (_running.Contains(task) || _queue.Contains(task)) return;
        if (task.State != DownloadState.Failed) return;
        task.State = DownloadState.Queued;
        task.ErrorMessage = null;
        task.Progress = 0;
        task.Attempt = 0;
        task.Speed = 0;
        task.CancelRequested = false;
        task.Item.State = DownloadState.Queued;
        task.Item.Progress = 0;
        task.Item.ErrorMessage = null;
        task.Item.Notify();
        task.NotifyAll();
        _queue.Enqueue(task);
        NotifyStateChanged();
        Pump();
        await Task.CompletedTask;
    }

    public async Task ShutdownAsync()
    {
        try { await SaveSourceCacheAsync(_sourceGeneration, CancellationToken.None); } catch { }
        try { _loadAllCts?.Cancel(); } catch { }
        try { _lifetimeCts.Cancel(); } catch { }
        await _aria2.ShutdownAsync();
        try { _api.Dispose(); } catch { }
        NotifyStateChanged();
    }

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync();
        _lifetimeCts.Dispose();
        _thumbGate.Dispose();
        _cacheSaveGate.Dispose();
    }
}
