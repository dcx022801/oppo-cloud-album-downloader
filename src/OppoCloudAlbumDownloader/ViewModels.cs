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
        set { _state = value; NotifyAll(); }
    }

    private double _progress;
    public double Progress
    {
        get => _progress;
        set { _progress = value; NotifyAll(); }
    }

    private long _speed;
    public long Speed
    {
        get => _speed;
        set { _speed = value; NotifyAll(); }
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
    private readonly Dictionary<string, AlbumItemViewModel> _itemsById = new(StringComparer.Ordinal);
    private readonly List<AlbumItemViewModel> _currentSourceItems = new();
    private readonly List<AlbumItemViewModel> _displayOrder = new();
    private readonly Dictionary<string, byte[]> _thumbCache = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _thumbGate = new(4, 4);
    private readonly Queue<DownloadTaskViewModel> _queue = new();
    private readonly HashSet<DownloadTaskViewModel> _running = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private CancellationTokenSource? _loadAllCts;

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

    public string DownloadRoot { get; }
    public ObservableCollection<SourceOption> Sources { get; } = new();

    /// <summary>重新登录后替换内存中的会话 Cookie 并清空缓存签名。</summary>
    public void ReplaceSession(OppoSession session)
    {
        _api.Session.ReplaceAll(session.Cookies);
        _api.ClearAuth();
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

    public async Task InitializeAsync()
    {
        _index.Load();
        CleanupIncompleteFromIndex();
        var devices = await _api.GetDevicesAsync(_lifetimeCts.Token);
        // 登录态自动续期：进入主界面后先刷新一次，之后每 3 分钟调用 /ucweb/token/v1/refresh；
        // 各接口遇到 401/403 时也会在 OppoApiClient 内部再刷新并重试一次。
        await _api.RefreshLoginAsync(_lifetimeCts.Token, force: true);
        if (Interlocked.Exchange(ref _loginRefreshStarted, 1) == 0) _ = LoginRefreshLoopAsync();
        Sources.Clear();
        foreach (var device in devices)
        {
            Sources.Add(new SourceOption { Device = device, Album = null, Display = $"{device.DisplayName} · 时间线" });
            try
            {
                foreach (var album in await LoadAllAlbumsAsync(device, _lifetimeCts.Token))
                {
                    if (string.IsNullOrEmpty(album.AlbumId)) continue;
                    Sources.Add(new SourceOption
                    {
                        Device = device,
                        Album = album,
                        Display = $"{device.DisplayName} · 相册：{album.AlbumName ?? "未命名"}（{album.AlbumCount}）",
                    });
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Logger.Info("加载相册目录失败：" + ex.GetType().Name);
            }
        }
    }

    private async Task LoginRefreshLoopAsync()
    {
        var ct = _lifetimeCts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMinutes(3), ct);
                await _api.RefreshLoginAsync(ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.Info("登录态自动刷新循环异常：" + ex.GetType().Name);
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

    public async Task SwitchSourceAsync(SourceOption source)
    {
        CancelLoadAll();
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
        ProgressChanged?.Invoke("正在加载…");
        try
        {
            await LoadPageAsync(_lifetimeCts.Token);
            ApplyFilters();
            StatusMessage = $"已加载 {_currentSourceItems.Count} 项";
        }
        finally
        {
            ProgressChanged?.Invoke(null);
        }
        OnPropertyChanged(nameof(CurrentSource));
        OnPropertyChanged(nameof(CurrentSourceCount));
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

    private void ApplyIndexState(AlbumItemViewModel vm)
    {
        var model = vm.Model;
        var rec = _index.Get(model.GlobalUniqId);
        if (rec != null)
        {
            if (rec.Status == "Completed")
            {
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

    private void CleanupIncompleteFromIndex()
    {
        foreach (var rec in _index.All.ToList())
        {
            try
            {
                if (rec.Status == "Completed")
                {
                    if (!PathService.IsCompleteOnDisk(rec.FinalPath, rec.FileSize))
                    {
                        rec.Status = "Interrupted";
                        rec.Error = "本地文件不完整，请重试";
                        _index.Set(rec);
                    }
                    continue;
                }
                if (!string.IsNullOrEmpty(rec.FinalPath))
                {
                    if (File.Exists(rec.FinalPath) && rec.FileSize > 0 && new FileInfo(rec.FinalPath).Length == rec.FileSize && !File.Exists(rec.FinalPath + ".aria2"))
                    {
                        rec.Status = "Completed";
                        rec.Error = null;
                        _index.Set(rec);
                        continue;
                    }
                    if (File.Exists(rec.FinalPath)) File.Delete(rec.FinalPath);
                    if (File.Exists(rec.FinalPath + ".aria2")) File.Delete(rec.FinalPath + ".aria2");
                }
                rec.Status = "Interrupted";
                rec.Error = "上次会话未完成，请重试";
                _index.Set(rec);
            }
            catch (Exception ex)
            {
                Logger.Info("清理未完成下载失败：" + ex.GetType().Name);
            }
        }
    }

    public async Task LoadMoreAsync()
    {
        if (!HasMore) return;
        await LoadPageAsync(_lifetimeCts.Token);
        ApplyFilters();
        StatusMessage = $"已加载 {_currentSourceItems.Count} 项";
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
        var exe = Aria2Client.FindExecutable();
        if (exe == null) throw new ApiException("未找到内置 aria2c.exe，请重新解压完整的发行包。");
        await _aria2.StartAsync(exe, DownloadRoot, _settings.Settings.MaxConcurrentDownloads, _lifetimeCts.Token);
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

    /// <summary>增量同步可见任务，避免进度轮询时清空重建列表导致闪烁。</summary>
    private void RefreshVisibleTasks()
    {
        var desired = Tasks.Where(MatchesTaskFilter).ToList();
        for (int i = VisibleTasks.Count - 1; i >= 0; i--)
        {
            if (!desired.Contains(VisibleTasks[i])) VisibleTasks.RemoveAt(i);
        }
        for (int i = 0; i < desired.Count; i++)
        {
            var task = desired[i];
            if (i < VisibleTasks.Count && ReferenceEquals(VisibleTasks[i], task)) continue;
            int old = VisibleTasks.IndexOf(task);
            if (old >= 0) VisibleTasks.Move(old, i);
            else VisibleTasks.Insert(i, task);
        }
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
        StatusMessage = $"已加入下载队列：{selected.Count} 项";
        NotifyStateChanged();
        Pump();
    }

    private void Pump()
    {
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
        try
        {
            var pick = PathService.ChooseTargetPath(DownloadRoot, model);
            task.FinalPath = pick.Path;
            task.Dir = Path.GetDirectoryName(pick.Path) ?? DownloadRoot;
            task.OutFileName = Path.GetFileName(pick.Path);
            if (pick.AlreadyComplete)
            {
                MarkCompleted(task, pick.Path);
                return;
            }
            Directory.CreateDirectory(task.Dir);
            for (int attempt = 0; attempt < maxAttempts && !done; attempt++)
            {
                task.Attempt = attempt + 1;
                try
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

                    var url = await _api.ResolveDownloadUrlAsync(model, task.ModeType, task.DeviceId, ct);
                    task.Gid = await _aria2.AddUriAsync(url, task.OutFileName, task.Dir, ct);
                    while (true)
                    {
                        await Task.Delay(450, ct);
                        if (task.CancelRequested) throw new OperationCanceledException();
                        Aria2Status st;
                        try { st = await _aria2.TellStatusAsync(task.Gid, ct); }
                        catch (ApiException) { continue; }
                        if (st.TotalLength > 0)
                        {
                            task.Progress = Math.Clamp((double)st.CompletedLength / st.TotalLength, 0, 1);
                            item.Progress = task.Progress;
                        }
                        task.Speed = st.DownloadSpeed;
                        if (st.Status == "paused")
                        {
                            task.State = DownloadState.Paused;
                            item.State = DownloadState.Paused;
                        }
                        else if (st.Status is "active" or "waiting")
                        {
                            task.State = DownloadState.Downloading;
                            item.State = DownloadState.Downloading;
                        }
                        else if (st.Status == "complete")
                        {
                            if (File.Exists(task.FinalPath) && new FileInfo(task.FinalPath).Length == model.FileSize)
                            {
                                MarkCompleted(task, task.FinalPath);
                                done = true;
                                break;
                            }
                            throw new IOException("下载完成但文件大小与云端不一致");
                        }
                        else if (st.Status is "error" or "removed")
                        {
                            throw new IOException("aria2 下载中断（错误码 " + st.ErrorCode + "）");
                        }
                        task.NotifyAll();
                        item.Notify();
                        NotifyStateChanged();
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    Logger.Info("下载尝试失败（第 " + (attempt + 1) + " 次）：" + ex.GetType().Name);
                    task.ErrorMessage = ex is ApiException ae ? ae.Message : "下载失败";
                    await StopAndCleanupAsync(task);
                    if (attempt < maxAttempts - 1) await Task.Delay(1200 + attempt * 500, ct);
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
            Fail(task, ex is ApiException ae ? ae.Message : "下载失败");
        }
        finally
        {
            _running.Remove(task);
            Pump();
        }
    }

    private async Task StopAndCleanupAsync(DownloadTaskViewModel task)
    {
        try
        {
            if (!string.IsNullOrEmpty(task.Gid))
                await _aria2.ForceRemoveAsync(task.Gid, CancellationToken.None);
        }
        catch { }
        await Task.Delay(150);
        try
        {
            if (!string.IsNullOrEmpty(task.FinalPath))
            {
                if (File.Exists(task.FinalPath)) File.Delete(task.FinalPath);
                if (File.Exists(task.FinalPath + ".aria2")) File.Delete(task.FinalPath + ".aria2");
            }
        }
        catch (Exception ex)
        {
            Logger.Info("清理未完成文件失败：" + ex.GetType().Name);
        }
    }

    private void MarkCompleted(DownloadTaskViewModel task, string path)
    {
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

    public async Task PauseTaskAsync(DownloadTaskViewModel task)
    {
        if (string.IsNullOrEmpty(task.Gid) || !_aria2.IsRunning) return;
        try { await _aria2.PauseAsync(task.Gid); }
        catch (ApiException ex) { task.ErrorMessage = ex.Message; task.NotifyAll(); }
    }

    public async Task ResumeTaskAsync(DownloadTaskViewModel task)
    {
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
    }
}
