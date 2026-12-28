using System.Collections.ObjectModel;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.IO.Enumeration;
using System.Windows;
using System.Windows.Input;
using Lumen2.App.Helpers;
using Lumen2.Core.Models;
using Lumen2.Services;

namespace Lumen2.App.ViewModels;

/// <summary>Repeat behavior when playlist playback reaches the end.</summary>
public enum RepeatMode
{
    /// <summary>Stop after the last item.</summary>
    None = 0,

    /// <summary>Wrap around to the first item.</summary>
    All = 1,

    /// <summary>Repeat the current item.</summary>
    One = 2
}

/// <summary>Visible playlist item filter criteria.</summary>
public enum PlaylistMediaFilter
{
    /// <summary>Show all media items.</summary>
    All = 0,

    /// <summary>Show only video files and streams.</summary>
    Videos = 1,

    /// <summary>Show only image / GIF files.</summary>
    Images = 2,

    /// <summary>Show only items not yet watched past 90%.</summary>
    Unwatched = 3
    ,Audio = 4
    ,Docs = 5
}

/// <summary>Labeled selectable group-sorting option (<see cref="Mode"/> = <see langword="null"/> follows file sort).</summary>
public sealed record GroupSortOption(string Label, SortMode? Mode)
{
    /// <inheritdoc />
    public override string ToString() => Label;
}

/// <summary>Manages playlist items, sorting, folder grouping, 9-slot quick-move, and undo history.</summary>
public sealed class PlaylistViewModel : ViewModelBase
{
    private readonly ConfigService _configService;
    private readonly FileOperationService _fileOperations;
    private readonly IPlaylistIoService _playlistIo;
    private readonly MediaLibraryStore? _libraryStore;
    private readonly PerformanceLogService? _perfLog;
    private readonly Func<string, bool>? _confirmMove;
    private readonly Action<Action>? _uiDispatch;

    private readonly PlaylistModel _playlist = new();
    private readonly HashSet<string> _collapsedGroups = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> _watchProgressByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Stack<UndoMoveRecord> _undoStack = new();

    private PlaylistItemViewModel? _selectedItem;
    private string _searchText = string.Empty;
    private SortMode _sortMode;
    private SortMode? _groupSortMode;
    private RepeatMode _repeatMode = RepeatMode.All;
    private bool _isShuffled;
    private bool _groupByFolder;
    private bool _groupByParentFolder;
    private PlaylistMediaFilter _mediaFilter = PlaylistMediaFilter.All;
    private readonly List<PlaylistItem> _shuffleDeck = [];
    private readonly List<PlaylistItem> _shuffleHistory = [];
    private int _shuffleHistoryIndex = -1;

    private sealed record UndoMoveEntry(FileMoveResult MoveResult, PlaylistItem OriginalItem, bool WasPlaying);
    private sealed record UndoMoveRecord(IReadOnlyList<UndoMoveEntry> Entries);

    private readonly record struct DisplayRowDescriptor(
        bool IsGroupHeader,
        string GroupFolderPath,
        int GroupItemCount,
        bool IsExpanded,
        PlaylistItem? Item,
        int VisibleIndex,
        double WatchProgress,
        int GroupDepth = 0,
        string? DisplayTitleOverride = null,
        string? CollapseKey = null,
        long GroupTotalSizeBytes = 0,
        int GroupDirectFileCount = 0,
        int GroupSubfolderCount = 0,
        double GroupTotalDurationSeconds = 0d);

    private sealed class FolderTreeNode(string path)
    {
        public string Path { get; } = path;
        public List<PlaylistItem> DirectItems { get; } = [];
        public Dictionary<string, FolderTreeNode> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
        private int _recursiveCount;
        private long _recursiveSize;
        public int RecursiveCount => _recursiveCount;
        public long RecursiveSize => _recursiveSize;
        public double RecursiveDuration => DirectItems.Sum(i => i.Duration is > 0 ? i.Duration.Value : 0d) + Children.Values.Sum(n => n.RecursiveDuration);
        public bool HasKnownDuration => DirectItems.Any(i => i.Duration is > 0) || Children.Values.Any(n => n.HasKnownDuration);

        public void ComputeTotals()
        {
            foreach (var child in Children.Values)
            {
                child.ComputeTotals();
            }

            _recursiveCount = DirectItems.Count + Children.Values.Sum(n => n.RecursiveCount);
            _recursiveSize = SumItemSizes(DirectItems) + Children.Values.Sum(n => n.RecursiveSize);
        }
    }

    /// <summary>Creates a new PlaylistViewModel wired to Lumen2 services.</summary>
    public PlaylistViewModel(
        ConfigService configService,
        FileOperationService fileOperations,
        IPlaylistIoService playlistIo,
        MediaLibraryStore? libraryStore = null,
        PerformanceLogService? perfLog = null,
        Func<string, bool>? confirmMove = null,
        Action<Action>? uiDispatch = null)
    {
        ArgumentNullException.ThrowIfNull(configService);
        ArgumentNullException.ThrowIfNull(fileOperations);
        ArgumentNullException.ThrowIfNull(playlistIo);

        _configService = configService;
        _fileOperations = fileOperations;
        _playlistIo = playlistIo;
        _libraryStore = libraryStore;
        _perfLog = perfLog;
        _confirmMove = confirmMove;
        _uiDispatch = uiDispatch;

        var snapshot = _configService.GetSnapshot();
        _sortMode = snapshot.LastSortMode;
        _groupSortMode = snapshot.LastGroupSortMode;
        _isShuffled = snapshot.PlaylistShuffle;
        _repeatMode = Enum.IsDefined(typeof(RepeatMode), snapshot.PlaylistRepeatMode)
            ? (RepeatMode)snapshot.PlaylistRepeatMode
            : RepeatMode.All;
        _groupByFolder = snapshot.PlaylistGroupByFolder;
        _groupByParentFolder = snapshot.PlaylistGroupByParentFolder;
        if (_groupByParentFolder)
        {
            _groupByFolder = false;
        }
        _playlist.GroupByFolder = _groupByFolder;
        _playlist.GroupByParentFolder = _groupByParentFolder;
        _playlist.SetGroupSortMode(_groupSortMode);
        _playlist.SetSortMode(_sortMode);

        ToggleShuffleCommand = new RelayCommand(() => IsShuffled = !IsShuffled);
        CycleRepeatCommand = new RelayCommand(CycleRepeat);
        ToggleGroupByFolderCommand = new RelayCommand(() => GroupByFolder = !GroupByFolder);
        ToggleGroupByParentFolderCommand = new RelayCommand(() => GroupByParentFolder = !GroupByParentFolder);
        CollapseAllGroupsCommand = new RelayCommand(CollapseAllGroups);
        ExpandAllGroupsCommand = new RelayCommand(ExpandAllGroups);
        LocatePlayingCommand = new RelayCommand(LocatePlaying);
        ClearPlaylistCommand = new RelayCommand(ClearAll);
        UndoMoveCommand = new RelayCommand(() => ExecuteUndo(), () => CanUndo);
        RemoveSelectedCommand = new RelayCommand(RemoveSelected);
        SetMediaFilterCommand = new RelayCommand(param =>
        {
            if (param is PlaylistMediaFilter filter)
            {
                MediaFilter = filter;
            }
            else if (param is string str && Enum.TryParse<PlaylistMediaFilter>(str, ignoreCase: true, out var parsed))
            {
                MediaFilter = parsed;
            }
        });
    }

    /// <summary>Raised when an item should begin playback.</summary>
    public event Action<PlaylistItem>? PlayRequested;

    /// <summary>Raised when Repeat-One should seek the current media instead of reloading it.</summary>
    public event Action<PlaylistItem>? RepeatCurrentRequested;

    /// <summary>Awaited before modifying or deleting the active playing file on disk.</summary>
    public event Func<Task>? StopPlaybackBeforeFileActionAsync;

    /// <summary>Raised when playlist clearing or removal leaves no active item.</summary>
    public event Action? PlaylistEmptied;

    /// <summary>Raised when a non-fatal status notification should appear.</summary>
    public event Action<string>? StatusMessage;

    /// <summary>Raised after the active row is ready for the view to scroll into view.</summary>
    public event Action<PlaylistItem>? ScrollToRowRequested;

    /// <summary>Raised when sorting switches to a mode needing missing media duration/dimension metadata.</summary>
    public event Action<SortMode>? SortMetadataNeeded;

    /// <summary>Underlying core playlist model.</summary>
    public PlaylistModel Model => _playlist;

    private readonly global::Lumen2.App.Helpers.BulkObservableCollection<PlaylistItemViewModel> _items = [];
    private readonly Dictionary<string, PlaylistItemViewModel> _rowsByPath = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _refreshCts;
    private int _refreshGeneration;
    private Dictionary<string, List<PlaylistItemViewModel>>? _duplicateRowsByPath;
    private PlaylistItemViewModel? _playingRow;
    private int _indexedMutationVersion = -1;

    /// <summary>Visible playlist rows (media items and optional folder headers).</summary>
    public ObservableCollection<PlaylistItemViewModel> Items => _items;

    /// <summary>Media items currently visible under search and media filters.</summary>
    public IReadOnlyList<PlaylistItem> VisibleMediaItems => GetFilteredMediaItems();

    public void ResetUndoHistory()
    {
        _undoStack.Clear();
        OnPropertyChanged(nameof(CanUndo));
        (UndoMoveCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    /// <summary>Currently selected row in the playlist.</summary>
    public PlaylistItemViewModel? SelectedItem
    {
        get => _selectedItem;
        set => SetField(ref _selectedItem, value);
    }

    /// <summary>Live search query filtering visible playlist entries.</summary>
    public string SearchText
    {
        get => _searchText;
        set
        {
            var normalized = value ?? string.Empty;
            if (SetField(ref _searchText, normalized))
            {
                ResetShuffleState();
                OnPropertyChanged(nameof(ItemCountText));
                OnPropertyChanged(nameof(IsNoMatches));
                if (SynchronizationContext.Current is System.Windows.Threading.DispatcherSynchronizationContext)
                {
                    _ = DebouncedRefreshPlaylistItemsAsync();
                }
                else
                {
                    RefreshPlaylistItems();
                }
            }
        }
    }

    /// <summary>Active file sort mode.</summary>
    public SortMode SortMode
    {
        get => _sortMode;
        set
        {
            if (SetField(ref _sortMode, value))
            {
                _playlist.SetSortMode(value);
                _configService.Update(cfg => cfg.LastSortMode = value);
                if (value is SortMode.DurationAsc or SortMode.DurationDesc or SortMode.ResolutionAsc or SortMode.ResolutionDesc)
                {
                    SortMetadataNeeded?.Invoke(value);
                }

                RefreshPlaylistItems();
            }
        }
    }

    /// <summary>Optional group header sort mode (<see langword="null"/> follows <see cref="SortMode"/>).</summary>
    public SortMode? GroupSortMode
    {
        get => _groupSortMode;
        set
        {
            if (SetField(ref _groupSortMode, value))
            {
                _playlist.SetGroupSortMode(value);
                _configService.Update(cfg => cfg.LastGroupSortMode = value);
                OnPropertyChanged(nameof(SelectedGroupSortOption));
                if (value is SortMode.DurationAsc or SortMode.DurationDesc or SortMode.ResolutionAsc or SortMode.ResolutionDesc)
                {
                    SortMetadataNeeded?.Invoke(value.Value);
                }

                RefreshPlaylistItems();
            }
        }
    }

    /// <summary>Available options for ordering folder and parent-folder headers independently from file sorting.</summary>
    public IReadOnlyList<GroupSortOption> GroupSortOptions { get; } =
    [
        new("Same as File", null),
        .. Enum.GetValues<SortMode>().Select(m => new GroupSortOption(GetSortModeLabel(m), m))
    ];

    /// <summary>Selected UI option wrapper corresponding to <see cref="GroupSortMode"/>.</summary>
    public GroupSortOption SelectedGroupSortOption
    {
        get => GroupSortOptions.FirstOrDefault(o => o.Mode == _groupSortMode) ?? GroupSortOptions[0];
        set => GroupSortMode = value?.Mode;
    }

    /// <summary>True when either folder grouping or parent-folder grouping is active.</summary>
    public bool IsGrouped => _groupByFolder || _groupByParentFolder;

    /// <summary>True when file or effective folder sorting depends on probed metadata.</summary>
    public bool NeedsMetadataSort => _sortMode is SortMode.DurationAsc or SortMode.DurationDesc or SortMode.ResolutionAsc or SortMode.ResolutionDesc ||
        (IsGrouped && (_playlist.EffectiveGroupSortMode is SortMode.DurationAsc or SortMode.DurationDesc or SortMode.ResolutionAsc or SortMode.ResolutionDesc));

    /// <summary>Repeat behavior at end of playlist.</summary>
    public RepeatMode RepeatMode
    {
        get => _repeatMode;
        set
        {
            if (SetField(ref _repeatMode, value))
            {
                OnPropertyChanged(nameof(RepeatModeLabel));
                OnPropertyChanged(nameof(RepeatGlyph));
                _configService.Update(c => c.PlaylistRepeatMode = (int)value);
            }
        }
    }

    /// <summary>Short UI label for repeat button.</summary>
    public string RepeatModeLabel => RepeatMode switch
    {
        RepeatMode.All => "Repeat: All",
        RepeatMode.One => "Repeat: One",
        _ => "Repeat: Off"
    };
    public string RepeatGlyph => RepeatMode switch { RepeatMode.One => "\uE8ED", _ => "\uE8EE" };

    /// <summary>True when shuffle order is enabled.</summary>
    public bool IsShuffled
    {
        get => _isShuffled;
        set
        {
            if (SetField(ref _isShuffled, value))
            {
                ResetShuffleState();
                _configService.Update(c => c.PlaylistShuffle = value);
            }
        }
    }

    /// <summary>True when items are visually grouped by containing folder.</summary>
    public bool GroupByFolder
    {
        get => _groupByFolder;
        set
        {
            if (value && _groupByParentFolder)
            {
                _groupByParentFolder = false;
                _playlist.GroupByParentFolder = false;
                _configService.Update(c => c.PlaylistGroupByParentFolder = false);
                OnPropertyChanged(nameof(GroupByParentFolder));
            }

            if (SetField(ref _groupByFolder, value))
            {
                _playlist.GroupByFolder = value;
                _configService.Update(c => c.PlaylistGroupByFolder = value);
                OnPropertyChanged(nameof(IsGrouped));
                RefreshPlaylistItems();
            }
        }
    }

    /// <summary>True when items are grouped under parent folders showing subfolders and nested files.</summary>
    public bool GroupByParentFolder
    {
        get => _groupByParentFolder;
        set
        {
            if (value && _groupByFolder)
            {
                _groupByFolder = false;
                _playlist.GroupByFolder = false;
                _configService.Update(c => c.PlaylistGroupByFolder = false);
                OnPropertyChanged(nameof(GroupByFolder));
            }

            if (SetField(ref _groupByParentFolder, value))
            {
                _playlist.GroupByParentFolder = value;
                _configService.Update(c => c.PlaylistGroupByParentFolder = value);
                OnPropertyChanged(nameof(IsGrouped));
                RefreshPlaylistItems();
            }
        }
    }

    /// <summary>Active media category filter (All / Videos / Images / Unwatched).</summary>
    public PlaylistMediaFilter MediaFilter
    {
        get => _mediaFilter;
        set
        {
            if (SetField(ref _mediaFilter, value))
            {
                OnPropertyChanged(nameof(IsFilterAll));
                OnPropertyChanged(nameof(IsFilterVideos));
                OnPropertyChanged(nameof(IsFilterImages));
                OnPropertyChanged(nameof(IsFilterUnwatched));
                OnPropertyChanged(nameof(IsFilterAudio));
                OnPropertyChanged(nameof(IsFilterDocs));
                OnPropertyChanged(nameof(ItemCountText));
                OnPropertyChanged(nameof(IsNoMatches));
                ResetShuffleState();
                RefreshPlaylistItems();
            }
        }
    }

    /// <summary>True when showing all playlist items.</summary>
    public bool IsFilterAll => _mediaFilter == PlaylistMediaFilter.All;

    /// <summary>True when filtering to videos only.</summary>
    public bool IsFilterVideos => _mediaFilter == PlaylistMediaFilter.Videos;

    /// <summary>True when filtering to images/GIFs only.</summary>
    public bool IsFilterImages => _mediaFilter == PlaylistMediaFilter.Images;

    /// <summary>True when filtering to unwatched/in-progress items (&lt;90%).</summary>
    public bool IsFilterUnwatched => _mediaFilter == PlaylistMediaFilter.Unwatched;
    public bool IsFilterAudio => _mediaFilter == PlaylistMediaFilter.Audio;
    public bool IsFilterDocs => _mediaFilter == PlaylistMediaFilter.Docs;

    /// <summary>Switches the active media category filter.</summary>
    public ICommand SetMediaFilterCommand { get; }

    /// <summary>True when at least one quick-move operation can be undone.</summary>
    public bool CanUndo => _undoStack.Count > 0;

    /// <summary>Summary count text shown in playlist header.</summary>
    public string ItemCountText => HasActiveFilter
        ? string.Create(CultureInfo.InvariantCulture, $"{GetFilteredMediaItems().Count} / {_playlist.Count} items")
        : _playlist.Count == 1 ? "1 item" : string.Create(CultureInfo.InvariantCulture, $"{_playlist.Count} items");

    private bool HasActiveFilter => !string.IsNullOrWhiteSpace(_searchText) || _mediaFilter != PlaylistMediaFilter.All;

    public bool IsNoMatches => HasActiveFilter && _playlist.Count > 0 && Items.Count == 0;

    /// <summary>Available sort options.</summary>
    public IReadOnlyList<SortMode> SortModes { get; } = Enum.GetValues<SortMode>();

    public static string GetSortModeLabel(SortMode mode) => mode switch
    {
        SortMode.NameAsc => "Name (A–Z)", SortMode.NameDesc => "Name (Z–A)",
        SortMode.SizeAsc => "Size (Smallest)", SortMode.SizeDesc => "Size (Largest)",
        SortMode.DurationAsc => "Duration (Shortest)", SortMode.DurationDesc => "Duration (Longest)",
        SortMode.ResolutionAsc => "Resolution (Lowest)", SortMode.ResolutionDesc => "Resolution (Highest)",
        SortMode.Manual => "Manual Order", SortMode.DateModifiedDesc => "Date Modified (Newest)",
        SortMode.DateModifiedAsc => "Date Modified (Oldest)", _ => mode.ToString()
    };

    /// <summary>Toggles playlist shuffle.</summary>
    public ICommand ToggleShuffleCommand { get; }

    /// <summary>Cycles RepeatMode (All -> One -> None).</summary>
    public ICommand CycleRepeatCommand { get; }

    /// <summary>Toggles folder grouping.</summary>
    public ICommand ToggleGroupByFolderCommand { get; }

    /// <summary>Toggles parent-folder grouping with subfolders and nested files.</summary>
    public ICommand ToggleGroupByParentFolderCommand { get; }

    /// <summary>Collapses every currently grouped folder.</summary>
    public ICommand CollapseAllGroupsCommand { get; }

    /// <summary>Expands every currently grouped folder.</summary>
    public ICommand ExpandAllGroupsCommand { get; }
    public ICommand LocatePlayingCommand { get; }

    public void LocatePlaying()
    {
        var item = _playlist.CurrentItem;
        if (item is null) return;
        foreach (var key in _collapsedGroups.ToArray())
        {
            var path = key[(key.IndexOf('|') + 1)..];
            if (IsPathAncestorOrEqual(path, item.FolderPath)) _collapsedGroups.Remove(key);
        }
        RefreshPlaylistItems();
        ScrollToRowRequested?.Invoke(item);
    }

    private static bool IsPathAncestorOrEqual(string ancestor, string child)
    {
        if (string.Equals(ancestor, child, StringComparison.OrdinalIgnoreCase)) return true;
        return child.StartsWith(ancestor.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            child.StartsWith(ancestor.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public void CollapseAllGroups()
    {
        if (!IsGrouped) return;
        _collapsedGroups.Clear();
        foreach (var row in Items.Where(r => r.IsGroupHeader))
        {
            _collapsedGroups.Add(_groupByParentFolder ? $"tree|{row.GroupFolderPath}" : $"folder|{row.GroupFolderPath}");
        }

        RefreshPlaylistItems();
    }

    public void ExpandAllGroups()
    {
        _collapsedGroups.Clear();
        RefreshPlaylistItems();
    }

    public void PlayFolderRecursively(string folderPath)
    {
        var item = _playlist.Items.FirstOrDefault(i => PlaylistModel.IsSameOrDescendantFolder(i.FolderPath, folderPath));
        if (item is not null) PlayItem(item);
    }

    public void SelectAllInFolder(string folderPath)
    {
        foreach (var row in Items)
        {
            row.IsSelected = !row.IsGroupHeader && PlaylistModel.IsSameOrDescendantFolder(row.Item?.FolderPath, folderPath);
        }
    }

    public void RemoveFolderFromPlaylist(string folderPath)
    {
        var paths = _playlist.Items
            .Where(i => PlaylistModel.IsSameOrDescendantFolder(i.FolderPath, folderPath))
            .Select(i => i.FilePath)
            .ToList();
        RemovePaths(paths);
    }

    /// <summary>Clears all items from the playlist.</summary>
    public ICommand ClearPlaylistCommand { get; }

    /// <summary>Undoes the most recent Numpad quick-move.</summary>
    public ICommand UndoMoveCommand { get; }

    /// <summary>Removes currently selected items from the playlist (without deleting files).</summary>
    public ICommand RemoveSelectedCommand { get; }

    /// <summary>Finds the zero-based index of <paramref name="filePath"/> in the model, or -1.</summary>
    public int FindIndexByPath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return -1;
        }

        return _playlist.FindIndexByPath(filePath);
    }

    /// <summary>Replaces the entire playlist contents and applies the active sort mode.</summary>
    public void SetItems(IEnumerable<PlaylistItem> items)
    {
        _undoStack.Clear();
        ResetShuffleState();
        _playlist.SetItems(items);
        _playlist.SetSortMode(_sortMode);
        RefreshPlaylistItems();
    }

    /// <summary>Replaces playlist items scanned from <paramref name="rootFolderPath"/>, retaining parent-folder grouping context.</summary>
    public void SetFolderItems(string rootFolderPath, IEnumerable<PlaylistItem> items)
    {
        _undoStack.Clear();
        ResetShuffleState();
        _playlist.SetFolderItems(rootFolderPath, items);
        _playlist.SetSortMode(_sortMode);
        RefreshPlaylistItems();
    }

    /// <summary>Appends new items cleanly without clearing existing entries.</summary>
    public void AddItems(IEnumerable<PlaylistItem> items)
    {
        _playlist.AddItems(items);
        RefreshPlaylistItems();
    }

    /// <summary>Sorts and prepares a replacement playlist off the UI thread, then commits it on the UI thread.</summary>
    public Task SetItemsAsync(IReadOnlyList<PlaylistItem> items, CancellationToken ct = default) =>
        SetItemsAsyncCore(items, parentRootFolder: null, append: false, ct);

    /// <summary>Sorts and prepares folder-scanned items off the UI thread, then commits them on the UI thread.</summary>
    public Task SetFolderItemsAsync(string rootFolderPath, IReadOnlyList<PlaylistItem> items, CancellationToken ct = default) =>
        SetItemsAsyncCore(items, rootFolderPath, append: false, ct);

    /// <summary>Sorts and prepares appended items off the UI thread while preserving the active item.</summary>
    public Task AddItemsAsync(IReadOnlyList<PlaylistItem> items, CancellationToken ct = default) =>
        SetItemsAsyncCore(items, parentRootFolder: _playlist.ParentRootFolder, append: true, ct);

    private async Task SetItemsAsyncCore(
        IReadOnlyList<PlaylistItem> items,
        string? parentRootFolder,
        bool append,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(items);
        var currentItems = _playlist.Items.ToArray();
        var currentPath = append ? _playlist.CurrentItem?.FilePath : null;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var snapshot = new SortSnapshot(_sortMode, _groupSortMode, _groupByFolder, _groupByParentFolder);
            var source = append
                ? currentItems.Concat(items).ToList()
                : items.ToList();
            var sorted = await Task.Run(() => SortDetached(source, parentRootFolder, snapshot, ct), ct)
                .ConfigureAwait(false);

            if (ct.IsCancellationRequested)
            {
                return;
            }

            var live = new SortSnapshot(_sortMode, _groupSortMode, _groupByFolder, _groupByParentFolder);
            if (live != snapshot && attempt == 0)
            {
                continue;
            }

            await UiDispatcher.InvokeAsync(_uiDispatch, () =>
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                _playlist.ReplacePreSortedItems(sorted, parentRootFolder);
                if (append && !string.IsNullOrWhiteSpace(currentPath))
                {
                    var index = _playlist.FindIndexByPath(currentPath);
                    if (index >= 0)
                    {
                        _playlist.CurrentIndex = index;
                    }
                }

                if (!append)
                {
                    _undoStack.Clear();
                    ResetShuffleState();
                }
            }).ConfigureAwait(false);

            if (ct.IsCancellationRequested)
            {
                return;
            }

            await RefreshPlaylistItemsAsync(ct).ConfigureAwait(false);
            if (append && !string.IsNullOrWhiteSpace(currentPath))
            {
                await UiDispatcher.InvokeAsync(_uiDispatch, () =>
                {
                    SelectedItem = Items.FirstOrDefault(row =>
                        string.Equals(row.FilePath, currentPath, StringComparison.OrdinalIgnoreCase));
                }).ConfigureAwait(false);
            }

            return;
        }
    }

    private readonly record struct SortSnapshot(
        SortMode SortMode,
        SortMode? GroupSortMode,
        bool GroupByFolder,
        bool GroupByParentFolder);

    private static IReadOnlyList<PlaylistItem> SortDetached(
        IReadOnlyList<PlaylistItem> items,
        string? parentRootFolder,
        SortSnapshot snapshot,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var model = new PlaylistModel
        {
            GroupByFolder = snapshot.GroupByFolder,
            GroupByParentFolder = snapshot.GroupByParentFolder,
            ParentRootFolder = parentRootFolder
        };
        model.SetGroupSortMode(snapshot.GroupSortMode);
        model.SetSortMode(snapshot.SortMode);
        model.SetItems(items);
        ct.ThrowIfCancellationRequested();
        return model.Items.ToList();
    }

    /// <summary>Clears the playlist and collapsed group cache.</summary>
    public void ClearAll()
    {
        var hadItems = _playlist.Count > 0;
        _playlist.SetItems([]);
        ResetUndoHistory();
        ResetShuffleState();
        _collapsedGroups.Clear();
        RefreshPlaylistItems();
        if (hadItems)
        {
            PlaylistEmptied?.Invoke();
        }
    }

    /// <summary>Synchronizes the active playing row index without firing PlayRequested.</summary>
    internal void SyncCurrentItem(string filePath, PlaylistItem? preferredItem = null)
    {
        var idx = -1;
        if (preferredItem is not null)
        {
            for (var i = 0; i < _playlist.Items.Count; i++)
            {
                if (ReferenceEquals(_playlist.Items[i], preferredItem))
                {
                    idx = i;
                    break;
                }
            }
        }

        if (idx < 0)
        {
            idx = FindIndexByPath(filePath);
        }
        if (idx >= 0)
        {
            _playlist.CurrentIndex = idx;
            SyncPlayingStates();
        }
    }

    /// <summary>Starts or requests playback of the item at <paramref name="index"/> in the core model.</summary>
    public PlaylistItem? PlayAt(int index)
    {
        if (index < 0 || index >= _playlist.Count)
        {
            return null;
        }

        _playlist.CurrentIndex = index;
        var item = _playlist.CurrentItem;
        SyncPlayingStates();
        if (item is not null)
        {
            PlayRequested?.Invoke(item);
        }

        return item;
    }

    /// <summary>Plays a specific <see cref="PlaylistItem"/>.</summary>
    public bool PlayItem(PlaylistItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var idx = -1;
        for (var i = 0; i < _playlist.Items.Count; i++)
        {
            if (ReferenceEquals(_playlist.Items[i], item))
            {
                idx = i;
                break;
            }
        }
        if (idx < 0)
        {
            idx = FindIndexByPath(item.FilePath);
        }
        if (idx < 0)
        {
            return false;
        }

        PlayAt(idx);
        return true;
    }

    /// <summary>Advances to the next playable item respecting RepeatMode and shuffle.</summary>
    public PlaylistItem? Next(bool fromEndOfFile = false)
    {
        if (_playlist.Count == 0)
        {
            return null;
        }

        if (fromEndOfFile && RepeatMode == RepeatMode.One && _playlist.CurrentItem is { } current)
        {
            RepeatCurrentRequested?.Invoke(current);
            return current;
        }

        var visible = GetFilteredMediaItems();
        if (visible.Count == 0)
        {
            return null;
        }

        if (_isShuffled)
        {
            return NextShuffled(visible);
        }

        var currentVisibleItem = _playlist.CurrentItem;
        var currentVisibleIndex = currentVisibleItem is null ? -1 : visible.FindIndex(item => ReferenceEquals(item, currentVisibleItem));
        if (RepeatMode == RepeatMode.None && currentVisibleIndex >= visible.Count - 1)
        {
            return null;
        }

        var next = visible[(currentVisibleIndex + 1 + visible.Count) % visible.Count];
        return PlayItem(next) ? next : null;
    }

    /// <summary>Steps back to the previous item respecting RepeatMode.</summary>
    public PlaylistItem? Previous()
    {
        if (_playlist.Count == 0)
        {
            return null;
        }

        var visible = GetFilteredMediaItems();
        if (visible.Count == 0)
        {
            return null;
        }

        if (_isShuffled)
        {
            if (_shuffleHistoryIndex <= 0)
            {
                return null;
            }

            _shuffleHistoryIndex--;
            var previousShuffled = _shuffleHistory[_shuffleHistoryIndex];
            return PlayItem(previousShuffled) ? previousShuffled : null;
        }

        var currentVisibleItem = _playlist.CurrentItem;
        var currentVisibleIndex = currentVisibleItem is null ? -1 : visible.FindIndex(item => ReferenceEquals(item, currentVisibleItem));
        if (RepeatMode == RepeatMode.None && currentVisibleIndex <= 0)
        {
            return null;
        }

        var previous = visible[(currentVisibleIndex - 1 + visible.Count) % visible.Count];
        return PlayItem(previous) ? previous : null;
    }

    private List<PlaylistItem> GetFilteredMediaItems()
    {
        return _playlist.Items.Where(item =>
            MatchesMediaFilter(item) &&
            (string.IsNullOrWhiteSpace(_searchText) ||
             item.FileName.Contains(_searchText, StringComparison.OrdinalIgnoreCase) ||
             item.FilePath.Contains(_searchText, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    private PlaylistItem? NextShuffled(IReadOnlyList<PlaylistItem> visible)
    {
        if (_shuffleHistory.Count == 0)
        {
            if (_playlist.CurrentItem is { } current && visible.Contains(current))
            {
                _shuffleHistory.Add(current);
                _shuffleHistoryIndex = 0;
            }
            else
            {
                _shuffleHistoryIndex = -1;
            }

            _shuffleDeck.Clear();
            _shuffleDeck.AddRange(visible.Where(item => !_shuffleHistory.Contains(item)));
            ShuffleInPlace(_shuffleDeck);
        }

        if (_shuffleHistoryIndex < _shuffleHistory.Count - 1)
        {
            _shuffleHistoryIndex++;
            var forward = _shuffleHistory[_shuffleHistoryIndex];
            return PlayItem(forward) ? forward : null;
        }

        if (_shuffleDeck.Count == 0)
        {
            if (RepeatMode != RepeatMode.All)
            {
                return null;
            }

            ResetShuffleState();
            return NextShuffled(visible);
        }

        var next = _shuffleDeck[0];
        _shuffleDeck.RemoveAt(0);
        _shuffleHistory.Add(next);
        _shuffleHistoryIndex = _shuffleHistory.Count - 1;
        return PlayItem(next) ? next : null;
    }

    private void ResetShuffleState()
    {
        _shuffleDeck.Clear();
        _shuffleHistory.Clear();
        _shuffleHistoryIndex = -1;
    }

    private static void ShuffleInPlace(List<PlaylistItem> items)
    {
        for (var i = items.Count - 1; i > 0; i--)
        {
            var j = Random.Shared.Next(i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
    }

    /// <summary>Updates active playing row highlights across visible rows.</summary>
    public void SyncPlayingStates()
    {
        var previousPath = _playingRow?.FilePath;
        EnsureRowIndexCurrent();
        var currentPath = _playlist.CurrentItem?.FilePath;

        if (_playingRow is not null &&
            (string.IsNullOrWhiteSpace(currentPath) ||
             !string.Equals(_playingRow.FilePath, currentPath, StringComparison.OrdinalIgnoreCase)))
        {
            SetPlayingForPath(_playingRow.FilePath, false);
            _playingRow = null;
        }

        if (string.IsNullOrWhiteSpace(currentPath))
        {
            return;
        }

        if (_rowsByPath.TryGetValue(currentPath, out var nextRow))
        {
            SetPlayingForPath(currentPath, true);
            _playingRow = nextRow;
            if (!string.Equals(previousPath, currentPath, StringComparison.OrdinalIgnoreCase))
            {
                ScrollToRowRequested?.Invoke(_playlist.CurrentItem!);
            }
        }
    }

    /// <summary>Removes repeated paths while retaining the first occurrence and its order.</summary>
    public int RemoveDuplicates()
    {
        var removed = _playlist.RemoveDuplicates();
        if (removed > 0) RefreshPlaylistItems();
        return removed;
    }

    /// <summary>Removes selected rows from the playlist using O(N) batch removal.</summary>
    public void RemoveSelected()
    {
        var selectedPaths = Items
            .Where(r => r.IsSelected && !r.IsGroupHeader)
            .Select(r => r.FilePath)
            .ToList();

        if (selectedPaths.Count == 0 && SelectedItem is { IsGroupHeader: false } single)
        {
            selectedPaths.Add(single.FilePath);
        }

        if (selectedPaths.Count == 0)
        {
            return;
        }

        RemovePaths(selectedPaths);
    }

    /// <summary>Removes the specified paths from the playlist using O(N) <see cref="PlaylistModel.RemoveItems"/>.</summary>
    public int RemovePaths(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var pathSet = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        if (pathSet.Count == 0)
        {
            return 0;
        }

        var currentPath = _playlist.CurrentItem?.FilePath;
        var removed = _playlist.RemoveItems(pathSet);
        if (removed > 0)
        {
            RefreshPlaylistItems();
            if (!string.IsNullOrWhiteSpace(currentPath) && pathSet.Contains(currentPath))
            {
                if (_playlist.CurrentItem is { } next)
                {
                    PlayRequested?.Invoke(next);
                }
                else
                {
                    PlaylistEmptied?.Invoke();
                }
            }
            else if (_playlist.Count == 0)
            {
                PlaylistEmptied?.Invoke();
            }
        }

        return removed;
    }

    /// <summary>Moves files to Recycle Bin safely after awaiting playback/translation unlock, and removes them in O(N).</summary>
    public async Task<int> RecyclePathsAsync(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var list = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0)
        {
            return 0;
        }

        var currentPath = _playlist.CurrentItem?.FilePath;
        var hitsActive = !string.IsNullOrWhiteSpace(currentPath) &&
                         list.Contains(currentPath, StringComparer.OrdinalIgnoreCase);

        if (hitsActive)
        {
            await InvokeStopPlaybackBeforeFileActionAsync().ConfigureAwait(true);
        }

        var recycled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in list)
        {
            try
            {
                if (File.Exists(path))
                {
                    _fileOperations.RecycleFile(path);
                }

                recycled.Add(path);
                if (_libraryStore is not null)
                {
                    _ = _libraryStore.RemovePathAsync(path);
                }
            }
            catch (Exception ex)
            {
                StatusMessage?.Invoke($"Failed to recycle {Path.GetFileName(path)}: {ex.Message}");
            }
        }

        if (recycled.Count == 0)
        {
            return 0;
        }

        _playlist.RemoveItems(recycled);
        RefreshPlaylistItems();

        if (hitsActive && _playlist.CurrentItem is { } nextItem)
        {
            PlayRequested?.Invoke(nextItem);
        }
        else if (_playlist.Count == 0)
        {
            PlaylistEmptied?.Invoke();
        }

        StatusMessage?.Invoke(recycled.Count == 1
            ? $"Recycled {Path.GetFileName(recycled.First())}"
            : string.Create(CultureInfo.InvariantCulture, $"Recycled {recycled.Count} items"));
        return recycled.Count;
    }

    /// <summary>Moves selected items (or active item) to configured Favorite slot 1..9 after awaiting file unlock.</summary>
    public async Task<bool> MoveToFavoriteSlotAsync(int slotNumber, IEnumerable<string>? explicitPaths = null)
    {
        if (slotNumber is < 1 or > AppConfig.FavoriteSlotCount)
        {
            return false;
        }

        var config = _configService.GetSnapshot();
        var targetFolder = config.FavoriteFolders is not null && slotNumber - 1 < config.FavoriteFolders.Length
            ? config.FavoriteFolders[slotNumber - 1]
            : null;

        if (string.IsNullOrWhiteSpace(targetFolder))
        {
            StatusMessage?.Invoke(string.Create(CultureInfo.InvariantCulture, $"Favorite slot {slotNumber} is not configured in Settings."));
            return false;
        }

        var targets = ResolveTargetPaths(explicitPaths);
        if (targets.Count == 0)
        {
            return false;
        }

        if (config.ConfirmBeforeMove && _confirmMove is not null)
        {
            var prompt = targets.Count == 1
                ? $"Move '{Path.GetFileName(targets[0])}' to '{targetFolder}'?"
                : string.Create(CultureInfo.InvariantCulture, $"Move {targets.Count} files to '{targetFolder}'?");
            if (!_confirmMove(prompt))
            {
                return false;
            }
        }

        var currentPath = _playlist.CurrentItem?.FilePath;
        var hitsActive = !string.IsNullOrWhiteSpace(currentPath) &&
                         targets.Contains(currentPath, StringComparer.OrdinalIgnoreCase);

        if (hitsActive)
        {
            await InvokeStopPlaybackBeforeFileActionAsync().ConfigureAwait(true);
        }

        var movedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var undoEntries = new List<UndoMoveEntry>();
        foreach (var sourcePath in targets)
        {
            var itemIdx = FindIndexByPath(sourcePath);
            var originalItem = itemIdx >= 0
                ? _playlist.Items[itemIdx]
                : DisplayFormatHelper.CreatePlaylistItem(sourcePath);

            try
            {
                var moveResult = _fileOperations.MoveFileWithRename(sourcePath, targetFolder);
                if (string.Equals(moveResult.SourcePath, moveResult.DestinationPath, StringComparison.OrdinalIgnoreCase))
                {
                    StatusMessage?.Invoke($"'{Path.GetFileName(sourcePath)}' is already in favorite slot {slotNumber}; nothing moved.");
                    continue;
                }

                movedSet.Add(sourcePath);
                undoEntries.Add(new UndoMoveEntry(
                    moveResult,
                    originalItem,
                    WasPlaying: hitsActive && string.Equals(sourcePath, currentPath, StringComparison.OrdinalIgnoreCase)));

                if (_libraryStore is not null)
                {
                    _ = _libraryStore.RenamePathAsync(moveResult.SourcePath, moveResult.DestinationPath);
                }
            }
            catch (Exception ex)
            {
                StatusMessage?.Invoke($"Failed to move {Path.GetFileName(sourcePath)}: {ex.Message}");
            }
        }

        if (movedSet.Count == 0)
        {
            return false;
        }

        _undoStack.Push(new UndoMoveRecord(undoEntries));

        _playlist.RemoveItems(movedSet);
        RefreshPlaylistItems();
        OnPropertyChanged(nameof(CanUndo));
        (UndoMoveCommand as RelayCommand)?.RaiseCanExecuteChanged();

        StatusMessage?.Invoke(movedSet.Count == 1
            ? $"Moved {Path.GetFileName(movedSet.First())} to slot {slotNumber} (Ctrl+Z to undo)"
            : string.Create(CultureInfo.InvariantCulture, $"Moved {movedSet.Count} files to slot {slotNumber} (Ctrl+Z to undo)"));

        if (hitsActive && _playlist.CurrentItem is { } next)
        {
            PlayRequested?.Invoke(next);
        }
        else if (_playlist.Count == 0)
        {
            PlaylistEmptied?.Invoke();
        }

        return true;
    }

    private async Task InvokeStopPlaybackBeforeFileActionAsync()
    {
        var handler = StopPlaybackBeforeFileActionAsync;
        if (handler is null)
        {
            return;
        }

        foreach (var subscriber in handler.GetInvocationList().Cast<Func<Task>>())
        {
            await subscriber().ConfigureAwait(true);
        }
    }

    /// <summary>Undoes the most recent Numpad favorite move and restores the item into the playlist model.</summary>
    public bool ExecuteUndo()
    {
        if (_undoStack.Count == 0)
        {
            return false;
        }

        var record = _undoStack.Peek();

        try
        {
            var restoredItems = new List<PlaylistItem>(record.Entries.Count);
            PlaylistItem? restoredPlayingItem = null;
            foreach (var entry in record.Entries.Reverse())
            {
                var restored = _fileOperations.UndoMove(entry.MoveResult);
                var restoredItem = CloneWithPath(entry.OriginalItem, restored.DestinationPath);
                restoredItems.Add(restoredItem);
                if (entry.WasPlaying)
                {
                    restoredPlayingItem = restoredItem;
                }
                if (_libraryStore is not null)
                {
                    _ = _libraryStore.RenamePathAsync(entry.MoveResult.DestinationPath, restored.DestinationPath);
                }
            }

            _undoStack.Pop();
            OnPropertyChanged(nameof(CanUndo));
            (UndoMoveCommand as RelayCommand)?.RaiseCanExecuteChanged();
            _playlist.AddItems(restoredItems);
            RefreshPlaylistItems();

            StatusMessage?.Invoke(record.Entries.Count == 1
                ? $"Undo: restored {Path.GetFileName(restoredItems[0].FilePath)}"
                : $"Undo: restored {record.Entries.Count} items");

            if (restoredPlayingItem is not null)
            {
                PlayItem(restoredPlayingItem);
            }

            return true;
        }
        catch (Exception ex)
        {
            StatusMessage?.Invoke($"Undo failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Loads folder watch progress and cached media metadata ONLY for the active folder (zero full-library dump).</summary>
    public Task LoadFolderWatchProgressAsync(string folderPath, CancellationToken ct = default) =>
        string.IsNullOrWhiteSpace(folderPath)
            ? Task.CompletedTask
            : LoadFoldersWatchProgressAsync([folderPath], ct);

    /// <summary>Loads cached media metadata and watch progress for a bounded set of folders.</summary>
    public async Task LoadFoldersWatchProgressAsync(IReadOnlyList<string> folderPaths, CancellationToken ct = default)
    {
        if (_libraryStore is null || folderPaths.Count == 0)
        {
            return;
        }

        try
        {
            var entriesByPath = new Dictionary<string, MediaEntryRecord>(StringComparer.OrdinalIgnoreCase);
            var seenFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var folder in folderPaths)
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                if (string.IsNullOrWhiteSpace(folder) || !seenFolders.Add(folder))
                {
                    continue;
                }

                var entries = await _libraryStore.GetByFolderAsync(folder, 5000, ct).ConfigureAwait(false);
                foreach (var entry in entries)
                {
                    entriesByPath[entry.FilePath] = entry;
                }
            }

            if (ct.IsCancellationRequested || entriesByPath.Count == 0)
            {
                return;
            }

            await UiDispatcher.InvokeAsync(_uiDispatch, () =>
            {
                foreach (var entry in entriesByPath.Values)
                {
                    if (entry.Duration is > 0 && entry.LastPosition > 0)
                    {
                        _watchProgressByPath[entry.FilePath] = Math.Clamp(entry.LastPosition / entry.Duration.Value, 0d, 1d);
                    }
                }

                var updatedPaths = new List<string>();
                foreach (var item in _playlist.Items)
                {
                    if (!entriesByPath.TryGetValue(item.FilePath, out var entry))
                    {
                        continue;
                    }

                    if (entry.FileSize > 0 && item.FileSize > 0 && entry.FileSize != item.FileSize)
                    {
                        continue;
                    }

                    var itemUpdated = false;
                    if (item.FileSize <= 0 && entry.FileSize > 0)
                    {
                        item.FileSize = entry.FileSize;
                        itemUpdated = true;
                    }

                    if (!item.IsImage && item.Duration is not > 0 && entry.Duration is > 0)
                    {
                        item.Duration = entry.Duration.Value;
                        itemUpdated = true;
                    }

                    if ((item.PixelWidth is not > 0 || item.PixelHeight is not > 0) &&
                        entry.PixelWidth is > 0 &&
                        entry.PixelHeight is > 0)
                    {
                        item.PixelWidth = entry.PixelWidth;
                        item.PixelHeight = entry.PixelHeight;
                        itemUpdated = true;
                    }

                    if (itemUpdated)
                    {
                        updatedPaths.Add(item.FilePath);
                    }
                }

                ApplyWatchProgressToVisibleRows();
                if (updatedPaths.Count > 0)
                {
                    RefreshRowMetadata(updatedPaths);
                    if (NeedsMetadataSort)
                    {
                        _playlist.ReapplySort();
                        RefreshPlaylistItems();
                    }
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Hydrates deferred file sizes by reading directory entries without per-file metadata syscalls.</summary>
    public async Task HydrateMissingFileSizesAsync(CancellationToken ct = default)
    {
        Dictionary<string, Dictionary<string, PlaylistItem>> itemsByFolder = [];
        await UiDispatcher.InvokeAsync(_uiDispatch, () =>
        {
            foreach (var item in _playlist.Items)
            {
                if (item.FileSize > 0 ||
                    string.IsNullOrWhiteSpace(item.FolderPath) ||
                    item.FilePath.Length < 3 ||
                    (item.FilePath[1] != ':' && !item.FilePath.StartsWith(@"\\", StringComparison.Ordinal)))
                {
                    continue;
                }

                if (!itemsByFolder.TryGetValue(item.FolderPath, out var byPath))
                {
                    byPath = new Dictionary<string, PlaylistItem>(StringComparer.OrdinalIgnoreCase);
                    itemsByFolder[item.FolderPath] = byPath;
                }

                byPath[item.FilePath] = item;
            }
        }).ConfigureAwait(false);

        if (itemsByFolder.Count == 0)
        {
            return;
        }

        var pending = new ConcurrentQueue<(PlaylistItem Item, long Length, DateTime LastWriteUtc)>();
        var lastFlushTicks = Environment.TickCount64;
        var flushGate = new SemaphoreSlim(1, 1);

        async Task FlushPendingAsync(bool force)
        {
            if (!force && Environment.TickCount64 - Volatile.Read(ref lastFlushTicks) < 2000)
            {
                return;
            }

            await flushGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!force && Environment.TickCount64 - Volatile.Read(ref lastFlushTicks) < 2000)
                {
                    return;
                }

                var updates = new List<(PlaylistItem Item, long Length, DateTime LastWriteUtc)>();
                while (pending.TryDequeue(out var update))
                {
                    updates.Add(update);
                }

                if (updates.Count == 0)
                {
                    Volatile.Write(ref lastFlushTicks, Environment.TickCount64);
                    return;
                }

                var changedPaths = new List<string>(updates.Count);
                await UiDispatcher.InvokeAsync(_uiDispatch, () =>
                {
                    foreach (var update in updates)
                    {
                        if (update.Item.FileSize <= 0)
                        {
                            update.Item.FileSize = update.Length;
                            update.Item.LastModifiedUtc = update.LastWriteUtc;
                            changedPaths.Add(update.Item.FilePath);
                        }
                    }

                    if (changedPaths.Count > 0 && changedPaths.Count <= 2000)
                    {
                        RefreshRowMetadata(changedPaths);
                    }
                }).ConfigureAwait(false);

                Volatile.Write(ref lastFlushTicks, Environment.TickCount64);
                if (changedPaths.Count > 0)
                {
                    var sizeOrDateSort = _sortMode is SortMode.SizeAsc or SortMode.SizeDesc or SortMode.DateModifiedAsc or SortMode.DateModifiedDesc ||
                        (IsGrouped && _playlist.EffectiveGroupSortMode is SortMode.SizeAsc or SortMode.SizeDesc or SortMode.DateModifiedAsc or SortMode.DateModifiedDesc);
                    if (sizeOrDateSort)
                    {
                        await UiDispatcher.InvokeAsync(_uiDispatch, () => _playlist.ReapplySort()).ConfigureAwait(false);
                    }

                    await RefreshPlaylistItemsAsync(ct).ConfigureAwait(false);
                }
            }
            finally
            {
                flushGate.Release();
            }
        }

        try
        {
            var options = new ParallelOptions
            {
                CancellationToken = ct,
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 4)
            };

            await Parallel.ForEachAsync(itemsByFolder, options, async (folder, token) =>
            {
                try
                {
                    var enumerationOptions = new EnumerationOptions
                    {
                        IgnoreInaccessible = true,
                        RecurseSubdirectories = false,
                        AttributesToSkip = FileAttributes.Directory
                    };
                    var entries = new FileSystemEnumerable<(string FullPath, long Length, DateTime LastWriteUtc)>(
                        folder.Key,
                        static (ref FileSystemEntry entry) =>
                            (entry.ToFullPath(), entry.Length, entry.LastWriteTimeUtc.UtcDateTime),
                        enumerationOptions);

                    foreach (var entry in entries)
                    {
                        token.ThrowIfCancellationRequested();
                        if (entry.Length > 0 && folder.Value.TryGetValue(entry.FullPath, out var item))
                        {
                            pending.Enqueue((item, entry.Length, entry.LastWriteUtc));
                        }

                        if (Environment.TickCount64 - Volatile.Read(ref lastFlushTicks) >= 2000)
                        {
                            await FlushPendingAsync(force: false).ConfigureAwait(false);
                        }
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (ArgumentException) { }
            }).ConfigureAwait(false);

            await FlushPendingAsync(force: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            flushGate.Dispose();
        }
    }

    /// <summary>Updates cached normalized watch progress for a single item.</summary>
    public void UpdateWatchProgress(string filePath, double positionSeconds, double durationSeconds)
    {
        if (string.IsNullOrWhiteSpace(filePath) || durationSeconds <= 0)
        {
            return;
        }

        var progress = Math.Clamp(positionSeconds / durationSeconds, 0d, 1d);
        _watchProgressByPath[filePath] = progress;
        EnsureRowIndexCurrent();
        if (_rowsByPath.TryGetValue(filePath, out var row))
        {
            row.WatchProgress = progress;
            if (_duplicateRowsByPath is not null &&
                _duplicateRowsByPath.TryGetValue(filePath, out var dupes))
            {
                foreach (var dupe in dupes)
                {
                    dupe.WatchProgress = progress;
                }
            }
        }
    }

    /// <summary>Refreshes metadata text on rows whose item dimensions/duration changed after probing.</summary>
    public void RefreshRowMetadata(IEnumerable<string>? paths = null)
    {
        if (paths is null)
        {
            foreach (var row in _items)
            {
                if (!row.IsGroupHeader)
                {
                    row.RefreshMetadata();
                }
            }

            return;
        }

        EnsureRowIndexCurrent();
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            if (_rowsByPath.TryGetValue(path, out var row))
            {
                row.RefreshMetadata();
                if (_duplicateRowsByPath is not null &&
                    _duplicateRowsByPath.TryGetValue(path, out var dupes))
                {
                    foreach (var dupe in dupes)
                    {
                        dupe.RefreshMetadata();
                    }
                }
            }
        }
    }

    /// <summary>Rebuilds the visible UI row collection cleanly on the calling thread.</summary>
    public void RefreshPlaylistItems()
    {
        using var scope = _perfLog?.Measure("playlist", "refresh_items");
        var descriptors = BuildDescriptors();
        ApplyDescriptors(descriptors);
        OnPropertyChanged(nameof(IsNoMatches));
    }

    /// <summary>Builds sorted/grouped row descriptors on a worker thread without touching WPF UI objects.</summary>
    public async Task RefreshPlaylistItemsAsync(CancellationToken ct = default)
    {
        using var scope = _perfLog?.Measure("playlist", "refresh_items_async");
        var generation = Interlocked.Increment(ref _refreshGeneration);
        var snapshot = CaptureRefreshSnapshot();
        var descriptors = await Task.Run(() => BuildDescriptors(snapshot, ct), ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
        {
            return;
        }

        await UiDispatcher.InvokeAsync(_uiDispatch, () =>
        {
            if (generation == Volatile.Read(ref _refreshGeneration)) ApplyDescriptors(descriptors);
        }).ConfigureAwait(false);
    }

    private async Task DebouncedRefreshPlaylistItemsAsync()
    {
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        _refreshCts = new CancellationTokenSource();
        try
        {
            await Task.Delay(175, _refreshCts.Token).ConfigureAwait(false);
            await RefreshPlaylistItemsAsync(_refreshCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_refreshCts.IsCancellationRequested) { }
    }

    private RefreshSnapshot CaptureRefreshSnapshot() => new(
        _playlist.Items.ToArray(),
        new HashSet<string>(_collapsedGroups, StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, double>(_watchProgressByPath, StringComparer.OrdinalIgnoreCase),
        _searchText,
        _mediaFilter,
        _sortMode,
        _groupSortMode,
        _groupByFolder,
        _groupByParentFolder,
        _playlist.ParentRootFolder);

    private sealed record RefreshSnapshot(
        IReadOnlyList<PlaylistItem> Items,
        HashSet<string> CollapsedGroups,
        Dictionary<string, double> WatchProgress,
        string SearchText,
        PlaylistMediaFilter MediaFilter,
        SortMode SortMode,
        SortMode? GroupSortMode,
        bool GroupByFolder,
        bool GroupByParentFolder,
        string? ParentRootFolder);

    /// <summary>Saves the active playlist to an M3U8 file.</summary>
    public void SavePlaylist(string m3uPath) => _playlistIo.SaveM3u(m3uPath, _playlist.Items);
    public void SaveSelectedPlaylist(string m3uPath, IEnumerable<string> paths) => _playlistIo.SaveM3u(m3uPath, paths);

    /// <summary>Loads an M3U/M3U8 playlist file.</summary>
    public void LoadPlaylist(string m3uPath)
    {
        var loadedPaths = _playlistIo.LoadM3u(m3uPath, verifyExists: false);
        var missing = loadedPaths.Count(path => !File.Exists(path));
        var items = new List<PlaylistItem>(loadedPaths.Count);
        foreach (var path in loadedPaths)
        {
            var fi = new FileInfo(path);
            if (fi.Exists)
            {
                items.Add(new PlaylistItem(path, fi.Length));
            }
        }

        SetItems(items);
        if (missing > 0) StatusMessage?.Invoke($"Loaded {items.Count} items ({missing} missing)");
    }

    /// <summary>
    /// Asynchronously reads, stats, and pre-sorts an M3U/M3U8 playlist off the UI thread before committing rows.
    /// </summary>
    public async Task LoadPlaylistAsync(string m3uPath, CancellationToken ct = default)
    {
        var sortMode = _sortMode;
        var groupSortMode = _groupSortMode;
        var groupByFolder = _groupByFolder;
        var groupByParentFolder = _groupByParentFolder;

        var preSorted = await Task.Run(() =>
        {
            var loadedPaths = _playlistIo.LoadM3u(m3uPath, verifyExists: false);
            ct.ThrowIfCancellationRequested();

            int count = loadedPaths.Count;
            if (count == 0)
            {
                return (Items: new List<PlaylistItem>(), MissingCount: 0);
            }

            if (count > 10_000 && (sortMode is SortMode.NameAsc or SortMode.NameDesc))
            {
                // Avoid millions of synchronous NTFS stats on giant playlists. Metadata probing can fill these later.
                return (Items: loadedPaths.Select(path => new PlaylistItem(path, 0)).ToList(), MissingCount: 0);
            }

            var resolved = new PlaylistItem?[count];
            var parallelOptions = new ParallelOptions
            {
                CancellationToken = ct,
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8)
            };

            Parallel.ForEach(
                System.Collections.Concurrent.Partitioner.Create(0, count),
                parallelOptions,
                range =>
                {
                    for (int i = range.Item1; i < range.Item2; i++)
                    {
                        if ((i & 255) == 0)
                        {
                            ct.ThrowIfCancellationRequested();
                        }

                        var path = loadedPaths[i];
                        var fi = new FileInfo(path);
                        if (fi.Exists)
                        {
                            var item = new PlaylistItem(path, fi.Length) { LastModifiedUtc = fi.LastWriteTimeUtc };
                            resolved[i] = item;
                        }
                    }
                });

            var filtered = new List<PlaylistItem>(count);
            for (int i = 0; i < count; i++)
            {
                if (resolved[i] is { } item)
                {
                    filtered.Add(item);
                }
            }

            ct.ThrowIfCancellationRequested();

            int missing = count - filtered.Count;

            var sorterModel = new PlaylistModel
            {
                GroupByFolder = groupByFolder,
                GroupByParentFolder = groupByParentFolder
            };
            sorterModel.SetGroupSortMode(groupSortMode);
            sorterModel.SetSortMode(sortMode);
            sorterModel.SetItems(filtered);
            return (Items: sorterModel.Items.ToList(), MissingCount: missing);
        }, ct).ConfigureAwait(false);

        if (ct.IsCancellationRequested)
        {
            return;
        }

        await UiDispatcher.InvokeAsync(_uiDispatch, () =>
        {
            _playlist.ReplacePreSortedItems(preSorted.Items);
            ResetUndoHistory();
            ResetShuffleState();
        }).ConfigureAwait(false);
        if (preSorted.MissingCount > 0) StatusMessage?.Invoke($"Loaded {preSorted.Items.Count} items ({preSorted.MissingCount} missing)");
        if (!ct.IsCancellationRequested)
        {
            await RefreshPlaylistItemsAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Reads media file entries referenced by an M3U/M3U8 playlist without replacing the current playlist.</summary>
    public IReadOnlyList<string> ReadPlaylistEntries(string m3uPath, bool verifyExists = false) =>
        _playlistIo.LoadM3u(m3uPath, verifyExists);

    private List<DisplayRowDescriptor> BuildDescriptors(CancellationToken ct = default) => BuildDescriptors(CaptureRefreshSnapshot(), ct);

    private List<DisplayRowDescriptor> BuildDescriptors(RefreshSnapshot snapshot, CancellationToken ct = default)
    {
        var source = snapshot.Items;
        var query = snapshot.SearchText;
        var hasFilter = !string.IsNullOrWhiteSpace(query);
        bool searchPath = query.Contains('\\') || query.Contains('/');
        var filtered = new List<PlaylistItem>(source.Count);

        for (var i = 0; i < source.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = source[i];
            if (!MatchesMediaFilter(item, snapshot.MediaFilter, snapshot.WatchProgress))
            {
                continue;
            }

            var searchTarget = searchPath ? item.FilePath : item.FileName;
            if (!hasFilter || query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .All(token => searchTarget.Contains(token, StringComparison.OrdinalIgnoreCase)))
            {
                filtered.Add(item);
            }
        }

        var rows = new List<DisplayRowDescriptor>(filtered.Count + 16);
        if (!snapshot.GroupByFolder && !snapshot.GroupByParentFolder)
        {
            for (var i = 0; i < filtered.Count; i++)
            {
                var item = filtered[i];
                snapshot.WatchProgress.TryGetValue(item.FilePath, out var progress);
                rows.Add(new DisplayRowDescriptor(false, string.Empty, 0, true, item, i, progress));
            }

            return rows;
        }

        // Preserve PlaylistModel's SortMode-ordered groups and items rather than re-sorting alphabetically by folder path.
        var rowIdx = 0;
        if (snapshot.GroupByParentFolder)
        {
            AppendFolderTreeRows(filtered, rows, ref rowIdx, ct, snapshot);
            return rows;
        }

        var groups = filtered.GroupBy(i => i.FolderPath, StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();
            var collapseKey = $"folder|{group.Key}";
            var expanded = !snapshot.CollapsedGroups.Contains(collapseKey);
            var groupList = group.ToList();
            var groupTotalBytes = SumItemSizes(groupList);
            rows.Add(new DisplayRowDescriptor(
                true,
                group.Key,
                groupList.Count,
                expanded,
                null,
                rowIdx++,
                0,
                GroupDepth: 0,
                CollapseKey: collapseKey,
                GroupTotalSizeBytes: groupTotalBytes));

            if (!expanded)
            {
                continue;
            }

            foreach (var item in groupList)
            {
                snapshot.WatchProgress.TryGetValue(item.FilePath, out var progress);
                rows.Add(new DisplayRowDescriptor(false, group.Key, groupList.Count, true, item, rowIdx++, progress, GroupDepth: 0));
            }
        }

        return rows;
    }

    private static long SumItemSizes(IReadOnlyList<PlaylistItem> items)
    {
        long total = 0;
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].FileSize > 0)
            {
                total += items[i].FileSize;
            }
        }

        return total;
    }

    private void AppendFolderTreeRows(
        IReadOnlyList<PlaylistItem> items,
        List<DisplayRowDescriptor> rows,
        ref int rowIdx,
        CancellationToken ct,
        RefreshSnapshot snapshot)
    {
        var folders = items.Select(i => i.FolderPath).Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var baseFolder = snapshot.ParentRootFolder;
        if (string.IsNullOrWhiteSpace(baseFolder) && folders.Count > 0)
        {
            baseFolder = folders[0];
            foreach (var folder in folders.Skip(1))
            {
                while (!PlaylistModel.IsSameOrDescendantFolder(folder, baseFolder))
                {
                    var parent = Path.GetDirectoryName(baseFolder);
                    if (string.IsNullOrWhiteSpace(parent) || string.Equals(parent, baseFolder, StringComparison.OrdinalIgnoreCase))
                    {
                        baseFolder = null;
                        break;
                    }

                    baseFolder = parent;
                }

                if (baseFolder is null)
                {
                    break;
                }
            }

            if (baseFolder is not null && folders.All(f => string.Equals(f, baseFolder, StringComparison.OrdinalIgnoreCase)))
            {
                baseFolder = Path.GetDirectoryName(baseFolder);
            }
        }

        var synthetic = new FolderTreeNode(baseFolder ?? string.Empty);
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            var folder = item.FolderPath;
            if (string.IsNullOrWhiteSpace(folder))
            {
                synthetic.DirectItems.Add(item);
                continue;
            }

            var chain = new Stack<string>();
            var current = folder;
            while (!string.IsNullOrWhiteSpace(current))
            {
                chain.Push(current);
                if (baseFolder is not null && string.Equals(current, baseFolder, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrWhiteSpace(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase) ||
                    (baseFolder is not null && !PlaylistModel.IsSameOrDescendantFolder(current, baseFolder)))
                {
                    break;
                }

                current = parent;
            }

            var node = synthetic;
            foreach (var path in chain)
            {
                if (!node.Children.TryGetValue(path, out var child))
                {
                    child = new FolderTreeNode(path);
                    node.Children[path] = child;
                }

                node = child;
            }

            node.DirectItems.Add(item);
        }

        var roots = baseFolder is not null && (synthetic.DirectItems.Count > 0 || synthetic.Children.Count > 0)
            ? [synthetic]
            : synthetic.Children.Values.ToList();
        while (roots.Count == 1 && roots[0].DirectItems.Count == 0 && roots[0].Children.Count == 1)
        {
            roots = [roots[0].Children.Values.Single()];
        }

        synthetic.ComputeTotals();

        foreach (var root in SortFolderNodes(roots, snapshot))
        {
            AppendFolderTreeNode(root, rows, ref rowIdx, depth: 0, ct, snapshot);
        }
    }

    private void AppendFolderTreeNode(FolderTreeNode node, List<DisplayRowDescriptor> rows, ref int rowIdx, int depth, CancellationToken ct, RefreshSnapshot snapshot)
    {
        ct.ThrowIfCancellationRequested();
        var key = $"tree|{node.Path}";
        var expanded = !snapshot.CollapsedGroups.Contains(key);
        rows.Add(new DisplayRowDescriptor(
            true,
            node.Path,
            node.RecursiveCount,
            expanded,
            null,
            rowIdx++,
            0,
            depth,
            null,
            key,
            node.RecursiveSize,
            node.DirectItems.Count,
            node.Children.Count,
            node.RecursiveDuration));

        if (!expanded)
        {
            return;
        }

        foreach (var item in SortTreeItems(node.DirectItems, snapshot))
        {
            snapshot.WatchProgress.TryGetValue(item.FilePath, out var progress);
            rows.Add(new DisplayRowDescriptor(false, node.Path, node.RecursiveCount, true, item, rowIdx++, progress, depth + 1));
        }

        foreach (var child in SortFolderNodes(node.Children.Values, snapshot))
        {
            AppendFolderTreeNode(child, rows, ref rowIdx, depth + 1, ct, snapshot);
        }
    }

    private IEnumerable<PlaylistItem> SortTreeItems(IEnumerable<PlaylistItem> items, RefreshSnapshot snapshot) => snapshot.SortMode switch
    {
        SortMode.NameDesc => items.OrderByDescending(i => i.FileName, NaturalSortComparer.Instance),
        SortMode.SizeAsc => items.OrderBy(i => i.FileSize).ThenBy(i => i.FileName, NaturalSortComparer.Instance),
        SortMode.SizeDesc => items.OrderByDescending(i => i.FileSize).ThenBy(i => i.FileName, NaturalSortComparer.Instance),
        SortMode.DurationAsc => items.OrderBy(i => i.Duration is not > 0).ThenBy(i => i.Duration ?? 0d).ThenBy(i => i.FileName, NaturalSortComparer.Instance),
        SortMode.DurationDesc => items.OrderBy(i => i.Duration is not > 0).ThenByDescending(i => i.Duration ?? 0d).ThenBy(i => i.FileName, NaturalSortComparer.Instance),
        SortMode.ResolutionAsc => items.OrderBy(i => i.PixelWidth is not > 0 || i.PixelHeight is not > 0).ThenBy(i => (long)(i.PixelWidth ?? 0) * (i.PixelHeight ?? 0)).ThenBy(i => i.FileName, NaturalSortComparer.Instance),
        SortMode.ResolutionDesc => items.OrderBy(i => i.PixelWidth is not > 0 || i.PixelHeight is not > 0).ThenByDescending(i => (long)(i.PixelWidth ?? 0) * (i.PixelHeight ?? 0)).ThenBy(i => i.FileName, NaturalSortComparer.Instance),
        _ => items.OrderBy(i => i.FileName, NaturalSortComparer.Instance)
    };

    private IEnumerable<FolderTreeNode> SortFolderNodes(IEnumerable<FolderTreeNode> nodes, RefreshSnapshot snapshot)
    {
        var mode = snapshot.GroupSortMode ?? snapshot.SortMode;
        var list = nodes.ToList();
        return mode switch
        {
            SortMode.SizeAsc => list.OrderBy(n => n.RecursiveSize).ThenBy(n => n.Path, StringComparer.OrdinalIgnoreCase),
            SortMode.SizeDesc => list.OrderByDescending(n => n.RecursiveSize).ThenBy(n => n.Path, StringComparer.OrdinalIgnoreCase),
            SortMode.DurationAsc => list.OrderBy(n => !n.HasKnownDuration).ThenBy(n => n.RecursiveDuration).ThenBy(n => n.Path, StringComparer.OrdinalIgnoreCase),
            SortMode.DurationDesc => list.OrderBy(n => !n.HasKnownDuration).ThenByDescending(n => n.RecursiveDuration).ThenBy(n => n.Path, StringComparer.OrdinalIgnoreCase),
            SortMode.ResolutionAsc => list.OrderBy(n => n.Children.Count == 0 && n.DirectItems.All(i => i.PixelWidth is not > 0 || i.PixelHeight is not > 0)).ThenBy(n => n.DirectItems.Concat(n.Children.Values.SelectMany(c => c.DirectItems)).Select(i => (long)(i.PixelWidth ?? 0) * (i.PixelHeight ?? 0)).DefaultIfEmpty().Min()).ThenBy(n => n.Path, StringComparer.OrdinalIgnoreCase),
            SortMode.ResolutionDesc => list.OrderBy(n => n.DirectItems.Concat(n.Children.Values.SelectMany(c => c.DirectItems)).All(i => i.PixelWidth is not > 0 || i.PixelHeight is not > 0)).ThenByDescending(n => n.DirectItems.Concat(n.Children.Values.SelectMany(c => c.DirectItems)).Select(i => (long)(i.PixelWidth ?? 0) * (i.PixelHeight ?? 0)).DefaultIfEmpty().Max()).ThenBy(n => n.Path, StringComparer.OrdinalIgnoreCase),
            SortMode.NameDesc => list.OrderByDescending(n => n.Path, StringComparer.OrdinalIgnoreCase),
            _ => list.OrderBy(n => n.Path, StringComparer.OrdinalIgnoreCase)
        };
    }

    private void ApplyDescriptors(List<DisplayRowDescriptor> descriptors)
    {
        var currentPath = _playlist.CurrentItem?.FilePath;
        var builtRows = new List<PlaylistItemViewModel>(descriptors.Count);

        _rowsByPath.EnsureCapacity(descriptors.Count);
        _rowsByPath.Clear();
        _duplicateRowsByPath?.Clear();
        _playingRow = null;

        foreach (var desc in descriptors)
        {
            if (desc.IsGroupHeader)
            {
                var toggleKey = desc.CollapseKey ?? desc.GroupFolderPath;
                builtRows.Add(new PlaylistItemViewModel(
                    desc.GroupFolderPath,
                    desc.GroupItemCount,
                    desc.IsExpanded,
                    _ => ToggleGroupExpansion(toggleKey),
                    desc.GroupDepth,
                    desc.DisplayTitleOverride,
                    desc.GroupTotalSizeBytes,
                    desc.GroupDirectFileCount,
                    desc.GroupSubfolderCount,
                    desc.GroupTotalDurationSeconds));
                continue;
            }

            if (desc.Item is null)
            {
                continue;
            }

            bool isPlaying = !string.IsNullOrWhiteSpace(currentPath) &&
                             string.Equals(desc.Item.FilePath, currentPath, StringComparison.OrdinalIgnoreCase);
            var vm = new PlaylistItemViewModel(desc.Item, desc.VisibleIndex, desc.WatchProgress, desc.GroupDepth)
            {
                IsPlaying = isPlaying
            };
            builtRows.Add(vm);
            IndexRow(vm);
            if (isPlaying && _playingRow is null)
            {
                _playingRow = vm;
            }
        }

        _items.ReplaceAll(builtRows);
        _indexedMutationVersion = _items.MutationVersion;
        OnPropertyChanged(nameof(ItemCountText));
    }

    private void IndexRow(PlaylistItemViewModel vm)
    {
        if (string.IsNullOrWhiteSpace(vm.FilePath))
        {
            return;
        }

        if (_rowsByPath.TryAdd(vm.FilePath, vm))
        {
            return;
        }

        _duplicateRowsByPath ??= new Dictionary<string, List<PlaylistItemViewModel>>(StringComparer.OrdinalIgnoreCase);
        if (!_duplicateRowsByPath.TryGetValue(vm.FilePath, out var list))
        {
            list = [];
            _duplicateRowsByPath[vm.FilePath] = list;
        }

        list.Add(vm);
    }

    private void EnsureRowIndexCurrent()
    {
        if (_indexedMutationVersion == _items.MutationVersion)
        {
            return;
        }

        _rowsByPath.Clear();
        _duplicateRowsByPath?.Clear();
        _playingRow = null;

        foreach (var row in _items)
        {
            if (row.IsGroupHeader)
            {
                continue;
            }

            IndexRow(row);
            if (row.IsPlaying && _playingRow is null)
            {
                _playingRow = row;
            }
        }

        _indexedMutationVersion = _items.MutationVersion;
    }

    private void SetPlayingForPath(string filePath, bool isPlaying)
    {
        if (_rowsByPath.TryGetValue(filePath, out var row))
        {
            row.IsPlaying = isPlaying;
        }

        if (_duplicateRowsByPath is not null &&
            _duplicateRowsByPath.TryGetValue(filePath, out var dupes))
        {
            foreach (var dupe in dupes)
            {
                dupe.IsPlaying = isPlaying;
            }
        }
    }

    private void ApplyWatchProgressToVisibleRows()
    {
        foreach (var row in Items)
        {
            if (!row.IsGroupHeader && _watchProgressByPath.TryGetValue(row.FilePath, out var progress))
            {
                row.WatchProgress = progress;
            }
        }
    }

    private void ToggleGroupExpansion(string collapseKey)
    {
        if (!_collapsedGroups.Add(collapseKey))
        {
            _collapsedGroups.Remove(collapseKey);
        }

        RefreshPlaylistItems();
    }

    private void CycleRepeat()
    {
        RepeatMode = RepeatMode switch
        {
            RepeatMode.All => RepeatMode.One,
            RepeatMode.One => RepeatMode.None,
            _ => RepeatMode.All
        };
    }

    private List<string> ResolveTargetPaths(IEnumerable<string>? explicitPaths)
    {
        if (explicitPaths is not null)
        {
            var explicitList = explicitPaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
            if (explicitList.Count > 0)
            {
                return explicitList;
            }
        }

        var selected = Items
            .Where(r => r.IsSelected && !r.IsGroupHeader)
            .Select(r => r.FilePath)
            .ToList();
        if (selected.Count > 0)
        {
            return selected;
        }

        if (SelectedItem is { IsGroupHeader: false } singleSelected && !string.IsNullOrWhiteSpace(singleSelected.FilePath))
        {
            return [singleSelected.FilePath];
        }

        if (_playlist.CurrentItem is { } current && !string.IsNullOrWhiteSpace(current.FilePath))
        {
            return [current.FilePath];
        }

        return [];
    }

    private bool MatchesMediaFilter(PlaylistItem item) => MatchesMediaFilter(item, _mediaFilter, _watchProgressByPath);

    private static bool MatchesMediaFilter(
        PlaylistItem item,
        PlaylistMediaFilter filter,
        IReadOnlyDictionary<string, double> watchProgress) => filter switch
    {
        PlaylistMediaFilter.Videos => item.Type == MediaType.Video,
        PlaylistMediaFilter.Images => item.Type == MediaType.Image,
        PlaylistMediaFilter.Unwatched => !watchProgress.TryGetValue(item.FilePath, out double progress) || progress < 0.90,
        PlaylistMediaFilter.Audio => item.Type == MediaType.Audio,
        PlaylistMediaFilter.Docs => item.Type == MediaType.Document,
        _ => true
    };

    private static PlaylistItem CloneWithPath(PlaylistItem source, string newPath) =>
        new(newPath, source.FileSize, source.Duration, source.PixelWidth, source.PixelHeight);
}
