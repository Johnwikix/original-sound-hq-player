using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.WinUI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View;

namespace WinUIMusicPlayer.ViewModel;

public partial class AddFolderViewModel : ObservableObject
{
    public ObservableCollection<Folder> FolderList { get; } = [];
    public Visibility LoadingVisibility { get; private set => SetProperty(ref field, value); } = Visibility.Collapsed;
    public Visibility EmptyVisibility { get; private set => SetProperty(ref field, value); } = Visibility.Collapsed;
    public Visibility ListVisibility { get; private set => SetProperty(ref field, value); } = Visibility.Collapsed;
    public bool IsScanning => LibraryOperationGate.IsBusy;
    private bool NotScanning => !IsScanning;

    private readonly AppViewModel _appViewModel;
    private readonly MusicDatabaseService _database;
    private readonly ILogger<AddFolderViewModel> _logger;
    private readonly FolderAccessService _folderAccess;
    private Task? _initialLoad;
    private Task? _folderLoadTask;
    private CancellationTokenSource? _folderRead;
    private Task _operationTask = Task.CompletedTask;
    private bool _active;
    private bool _started;
    private bool _stopped;
    private bool _needsReconcile;
    private int _folderLoadVersion;

    public AddFolderViewModel(MusicDatabaseService database, AppViewModel appViewModel, ILogger<AddFolderViewModel> logger, FolderAccessService folderAccess)
    {
        _database = database;
        _appViewModel = appViewModel;
        _logger = logger;
        _folderAccess = folderAccess;
    }

    public void Start()
    {
        if (_started || _stopped) return;
        _started = true;
        LibraryOperationGate.Changed += OnOperationChanged;
        _appViewModel.SongsSourceChanged += OnSongsChanged;
    }

    public void Activate()
    {
        if (_stopped || _active) return;
        Start();
        _active = true;
        _initialLoad = LoadFoldersAsync();
    }

    public void Deactivate()
    {
        _active = false;
        if (IsScanning) return; // 已接受的扫描仍要等待读取/提交完成。
        _folderLoadVersion++;
        _folderRead?.Cancel();
    }

    public async Task StopAsync()
    {
        _stopped = true;
        _active = false;
        _folderLoadVersion++;
        if (!IsScanning) _folderRead?.Cancel();
        LibraryOperationGate.Changed -= OnOperationChanged;
        _appViewModel.SongsSourceChanged -= OnSongsChanged;
        if (_folderLoadTask is not null) await _folderLoadTask;
        await _operationTask;
    }

    private void OnSongsChanged()
    {
        if (_active && !IsScanning) _initialLoad = LoadFoldersAsync();
    }

    private void OnOperationChanged()
    {
        var dispatcher = App.MainWindow?.DispatcherQueue;
        if (dispatcher is null) return;
        if (dispatcher.HasThreadAccess) NotifyCommands();
        else dispatcher.TryEnqueue(NotifyCommands);
    }

    private void NotifyCommands()
    {
        if (_stopped) return;
        OnPropertyChanged(nameof(IsScanning));
        AddFolderCommand.NotifyCanExecuteChanged();
        FolderCommands.NotifyCanExecuteChanged();
        if (IsScanning) _folderLoadVersion++;
        else if (_active) _initialLoad = LoadFoldersAsync();
    }

    private Task LoadFoldersAsync()
    {
        _folderLoadVersion++;
        if (_folderLoadTask is { IsCompleted: false }) return _folderLoadTask;
        return _folderLoadTask = LoadFoldersCoreAsync();
    }

    private async Task LoadFoldersCoreAsync()
    {
        while (!_stopped)
        {
            int version = _folderLoadVersion;
            using var request = new CancellationTokenSource();
            _folderRead = request;
            try
            {
                var folders = await _database.GetFoldersWithSongCountsAsync(request.Token);
                if (_stopped) return;
                if (version != _folderLoadVersion) continue;
                var existing = new Dictionary<int, Folder>(FolderList.Count);
                foreach (var folder in FolderList) existing.TryAdd(folder.Id, folder);
                for (int i = 0; i < folders.Count; i++)
                {
                    var folder = folders[i];
                    if (folder.IsExternalImport)
                    {
                        folder.Name = ToolUtils.GetString("ExternalImportsFolderName");
                        folder.Path = string.Empty;
                    }
                    if (existing.TryGetValue(folder.Id, out var current) &&
                        current.Name == folder.Name && current.Path == folder.Path && current.Type == folder.Type)
                    {
                        current.SongCount = folder.SongCount;
                        folders[i] = current;
                    }
                }
                ObservableListUpdates.Apply(FolderList, CollectionsMarshal.AsSpan(folders));
                SetVisualState(false);
                return;
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested)
            {
                if (!_active && !IsScanning) return;
            }
            catch (Exception ex) { _logger.LogError(ex, "加载文件夹失败"); return; }
            finally { if (ReferenceEquals(_folderRead, request)) _folderRead = null; }
        }
    }

    private void SetVisualState(bool loading)
    {
        LoadingVisibility = loading ? Visibility.Visible : Visibility.Collapsed;
        EmptyVisibility = !loading && FolderList.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ListVisibility = !loading && FolderList.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public async Task OpenFolderAsync(string path)
    {
        try
        {
            await _folderAccess.OpenAsync(path);
        }
        catch (Exception ex)
        {
            // FolderCommands 的快捷入口不等待此任务，异常必须在这里观察。
            _logger.LogError(ex, "打开文件夹失败: {Path}", path);
        }
    }

    [RelayCommand(CanExecute = nameof(NotScanning))]
    public Task AddFolderAsync() => AddFolderWithLoadingAsync();

    public Task AddFolderWithLoadingAsync() => RunOperationAsync(async () =>
    {
        var result = await _folderAccess.PickAsync(App.MainWindow.AppWindow.Id, AppData.HWnd);
        if (result is not null)
            await AddFolderMusicAsync(result);
    });

    public Task DropFoldersAsync(IReadOnlyList<IStorageItem> folders) => RunOperationAsync(async () =>
    {
        foreach (var item in folders)
        {
            // 视图已按 IsOfType(Folder) 筛选；WinRT 接口包装对象不保证能通过 CLR 类型判断。
            // 按路径解析，与选择器入口一致，避免发布后静默跳过文件夹。
            await AddFolderMusicAsync(await StorageFolder.GetFolderFromPathAsync(item.Path));
        }
    });

    public Task RescanFolderWithLoadingAsync(int folderId) => RunOperationAsync(() => RescanFolderWithProgressAsync(folderId));

    private async Task RescanFolderWithProgressAsync(int folderId)
    {
        // Existing songs remain visible; new songs use the same committed-batch callback as adding.
        _needsReconcile = true;
        var folder = await _database.GetFolder(folderId);
        if (folder is null) return;
        var progress = _appViewModel.Progress;
        // 分母取库内现有行数：重扫以复查既有文件为主，新增/缺失文件只让百分比近似；
        // 外部导入虚拟行是哨兵路径且只做存在性对账，无计数回调，保持不定进度。
        int total = folder.IsExternalImport ? 0 : await _database.CountSongsInFolderAsync(folder.Path);
        progress.Begin(ProgressCenter.Keys.LibraryRescanning, ToolUtils.GetString("ProgressRescanning"));
        if (total > 0) progress.Report(ProgressCenter.Keys.LibraryRescanning, 0);
        long checkedCount = 0;
        int lastPercent = 0;
        var gate = new object();
        try
        {
            await Task.Run(() => _database.RescanFolder(folderId, ApplyBatchAsync, count =>
            {
                // 枚举跳过与批次提交在不同线程推进计数；整数百分点前进才上报，避免逐文件派发 UI 更新。
                int percent;
                lock (gate)
                {
                    checkedCount += count;
                    if (total == 0) return;
                    percent = (int)Math.Min(99, checkedCount * 100 / total);
                    if (percent <= lastPercent) return;
                    lastPercent = percent;
                }
                progress.Report(ProgressCenter.Keys.LibraryRescanning, percent);
            }));
        }
        finally
        {
            progress.Complete(ProgressCenter.Keys.LibraryRescanning);
        }
    }

    public Task RemoveFolderWithLoadingAsync(int folderId) => RunOperationAsync(async () =>
    {
        var xamlRoot = App.Services.GetRequiredService<MainPage>().XamlRoot;
        var folder = await _database.GetFolder(folderId);
        if (folder is null) return;
        // 虚拟行移除的是全部外部导入歌曲，确认文案与普通文件夹区分。
        string titleKey = folder.IsExternalImport ? "RemoveExternalImportsTitle" : "RemoveFolderTitle";
        if (xamlRoot is null || !await DialogHelper.ShowConfirmAsync(xamlRoot, titleKey)) return;
        _needsReconcile = true;
        SetVisualState(true);
        await Task.Run(() => _database.RemoveFolder(folderId));
    });

    private Task RunOperationAsync(Func<Task> operation)
    {
        if (_stopped || !_operationTask.IsCompleted) return Task.CompletedTask;
        _operationTask = RunOperationCoreAsync(operation);
        return _operationTask;
    }

    private async Task RunOperationCoreAsync(Func<Task> operation)
    {
        if (_stopped) return;
        if (IsScanning) return;
        using var lease = await LibraryOperationGate.EnterAsync();
        if (_stopped) return;
        _needsReconcile = false;
        try
        {
            await (_initialLoad ??= LoadFoldersAsync());
            await operation();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "文件夹操作失败，已提交的扫描批次保留，可重新扫描继续");
        }
        finally
        {
            try
            {
                // Also reconcile partially committed scans after an enumeration/metadata/database failure.
                if (_needsReconcile)
                {
                    await _appViewModel.RefreshLibraryChangesAsync();
                    await LoadFoldersAsync();
                }
            }
            finally { SetVisualState(false); }
        }
    }

    private Task AddFolderMusicAsync(StorageFolder folder)
    {
        _needsReconcile = true;
        return Task.Run(() =>
        _database.CheckFolderBeforeAdd(folder,
            onFolderInserted: added => App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
            {
                FolderList.Add(added);
                SetVisualState(false);
            }),
            onBatchInserted: ApplyBatchAsync));
    }

    /// <summary>在 UI 线程发布导入歌曲，并从数据库同步文件夹行、归属计数与空状态。</summary>
    internal async Task PublishImportedAsync(Music music)
    {
        if (_stopped) return;
        // 在首次 await 前检查并发布，避免并发打开同一文件造成重复歌曲。
        if (_appViewModel.FindById(music.Id) is null)
        {
            _appViewModel.AppendSongsBatch([music]);
            _appViewModel.NotifySongsSourceChanged();
        }
        // 首次导入可能刚创建虚拟行，不能仅对已有 FolderList 递增计数。
        await LoadFoldersAsync();
    }

    /// <summary>扫描批次的发布路径：歌曲索引增量 + 各扫描根计数递增；
    /// 外部导入虚拟行的计数按归属（不落在任何扫描根内的批次条目）同步递增。</summary>
    internal Task ApplyBatchAsync(IReadOnlyList<Music> batch) =>
        App.MainWindow.DispatcherQueue.EnqueueAsync(() =>
        {
            _appViewModel.AppendSongsBatch(batch);
            Folder? external = null;
            foreach (var folder in FolderList)
            {
                if (folder.IsExternalImport) { external = folder; continue; }
                int count = 0;
                foreach (var music in batch)
                    if (LibraryPath.IsWithin(music.Path, folder.Path)) count++;
                folder.SongCount += count;
            }
            if (external is null) return;
            int externalCount = 0;
            foreach (var music in batch)
            {
                bool owned = true;
                foreach (var folder in FolderList)
                {
                    if (folder.IsExternalImport) continue;
                    if (LibraryPath.IsWithin(music.Path, folder.Path)) { owned = false; break; }
                }
                if (owned) externalCount++;
            }
            if (externalCount > 0) external.SongCount += externalCount;
        });
}
