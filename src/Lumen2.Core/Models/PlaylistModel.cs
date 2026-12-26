namespace Lumen2.Core.Models;

/// <summary>
/// Manages the playlist: item collection, stable sorting, group ordering,
/// current index tracking, and deterministic next-item selection.
/// </summary>
public sealed class PlaylistModel
{
    private readonly List<PlaylistItem> _items = new();
    private SortMode _sortMode = SortMode.NameAsc;
    private SortMode? _groupSortMode;
    private bool _groupByFolder = true;
    private bool _groupByParentFolder;
    private string? _parentRootFolder;
    private int _currentIndex = -1;
    private Dictionary<string, int>? _pathIndex;
    private bool _pathIndexDirty = true;

    /// <summary>Read-only view of items in current sort order.</summary>
    public IReadOnlyList<PlaylistItem> Items => _items;

    public SortMode CurrentSortMode => _sortMode;

    /// <summary>Optional explicit sort mode for folder and parent-folder headers; <see langword="null"/> follows <see cref="CurrentSortMode"/>.</summary>
    public SortMode? CurrentGroupSortMode => _groupSortMode;

    /// <summary>Effective sort mode applied to folder and parent-folder groups.</summary>
    public SortMode EffectiveGroupSortMode => _groupSortMode ?? _sortMode;

    public bool GroupByFolder
    {
        get => _groupByFolder;
        set
        {
            if (_groupByFolder == value) return;
            _groupByFolder = value;
            if (value)
            {
                _groupByParentFolder = false;
            }
            ReapplySort();
        }
    }

    /// <summary>
    /// When true, groups files by the parent of their containing folder (grandparent grouping).
    /// E.g., files in C:\Videos\Series\Season1 and C:\Videos\Series\Season2 group under "Series".
    /// </summary>
    public bool GroupByParentFolder
    {
        get => _groupByParentFolder;
        set
        {
            if (_groupByParentFolder == value) return;
            _groupByParentFolder = value;
            if (value)
            {
                _groupByFolder = false;
            }
            ReapplySort();
        }
    }

    /// <summary>
    /// Optional root folder boundary used when <see cref="GroupByParentFolder"/> scans nested subfolders under one parent directory.
    /// </summary>
    public string? ParentRootFolder
    {
        get => _parentRootFolder;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (string.Equals(_parentRootFolder, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _parentRootFolder = normalized;
            if (_groupByParentFolder)
            {
                ReapplySort();
            }
        }
    }

    public int CurrentIndex
    {
        get => _currentIndex;
        set => _currentIndex = Math.Clamp(value, -1, _items.Count - 1);
    }

    public PlaylistItem? CurrentItem =>
        _currentIndex >= 0 && _currentIndex < _items.Count ? _items[_currentIndex] : null;

    public int Count => _items.Count;

    /// <summary>
    /// Replaces all items and applies the current sort mode.
    /// </summary>
    public void SetItems(IEnumerable<PlaylistItem> items) =>
        SetItemsCore(items, parentRootFolder: null);

    /// <summary>
    /// Replaces all items loaded from a folder scan while retaining <paramref name="parentRootFolder"/> for parent-folder grouping.
    /// </summary>
    public void SetFolderItems(string? parentRootFolder, IEnumerable<PlaylistItem> items) =>
        SetItemsCore(items, parentRootFolder);

    private void SetItemsCore(IEnumerable<PlaylistItem> items, string? parentRootFolder)
    {
        ArgumentNullException.ThrowIfNull(items);
        _parentRootFolder = string.IsNullOrWhiteSpace(parentRootFolder) ? null : parentRootFolder.Trim();
        _items.Clear();
        _items.AddRange(items);
        ApplySort();
        _pathIndexDirty = true;
        _currentIndex = _items.Count > 0 ? 0 : -1;
        _pathIndexDirty = true;
    }

    /// <summary>
    /// Replaces all items with an already-sorted sequence produced off the UI thread.
    /// </summary>
    public void ReplacePreSortedItems(IReadOnlyList<PlaylistItem> sortedItems, string? parentRootFolder = null)
    {
        ArgumentNullException.ThrowIfNull(sortedItems);
        _parentRootFolder = string.IsNullOrWhiteSpace(parentRootFolder) ? null : parentRootFolder.Trim();
        _items.Clear();
        if (sortedItems.Count > 0)
        {
            _items.EnsureCapacity(sortedItems.Count);
            _items.AddRange(sortedItems);
        }

        _currentIndex = _items.Count > 0 ? 0 : -1;
    }

    /// <summary>
    /// Appends items and re-sorts while preserving the active item selection.
    /// </summary>
    public void AddItems(IEnumerable<PlaylistItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var current = CurrentItem;
        _items.AddRange(items);
        ApplySort();
        _pathIndexDirty = true;

        if (current is not null)
        {
            _currentIndex = IndexOfReference(current);
            if (_currentIndex < 0 && _items.Count > 0)
            {
                _currentIndex = 0;
            }
        }
        else if (_currentIndex < 0 && _items.Count > 0)
        {
            _currentIndex = 0;
        }
    }

    /// <summary>
    /// Changes file sort mode and re-sorts while preserving the current item selection.
    /// </summary>
    public void SetSortMode(SortMode mode)
    {
        if (_sortMode == mode) return;
        _sortMode = mode;
        ReapplySort();
    }

    /// <summary>
    /// Changes group header sort mode independently of file sorting (<see langword="null"/> follows file sort mode).
    /// </summary>
    public void SetGroupSortMode(SortMode? mode)
    {
        if (_groupSortMode == mode) return;
        _groupSortMode = mode;
        if (_groupByFolder || _groupByParentFolder)
        {
            ReapplySort();
        }
    }

    /// <summary>
    /// Reapplies the active sort after mutable metadata such as duration or resolution changes.
    /// Preserves the exact current item occurrence by reference.
    /// </summary>
    public void ReapplySort()
    {
        var current = CurrentItem;
        ApplySort();

        if (current is not null)
        {
            _currentIndex = IndexOfReference(current);
            if (_currentIndex < 0 && _items.Count > 0)
            {
                _currentIndex = 0;
            }
        }
    }

    /// <summary>
    /// Removes the item at <paramref name="index"/> and returns the deterministic next index.
    /// </summary>
    public int RemoveAtAndGetNext(int index)
    {
        if (index < 0 || index >= _items.Count)
        {
            return _currentIndex;
        }

        _items.RemoveAt(index);
        _pathIndexDirty = true;

        if (_items.Count == 0)
        {
            _currentIndex = -1;
            return -1;
        }

        if (index == _currentIndex)
        {
            _currentIndex = Math.Min(index, _items.Count - 1);
        }
        else if (index < _currentIndex)
        {
            _currentIndex--;
        }

        return _currentIndex;
    }

    /// <summary>
    /// Removes the current item and advances deterministically. Returns the new current index (-1 if empty).
    /// </summary>
    public int RemoveCurrentAndAdvance() => RemoveAtAndGetNext(_currentIndex);

    /// <summary>
    /// Removes all items whose file path is in <paramref name="paths"/> in a single O(N) pass,
    /// preserving the current item if it survives or advancing deterministically if it was removed.
    /// </summary>
    /// <returns>The number of items removed from the playlist.</returns>
    public int RemoveItems(IReadOnlySet<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0 || _items.Count == 0)
        {
            return 0;
        }

        var lookup = EnsureCaseInsensitiveSet(paths);
        int originalCurrentIndex = _currentIndex;
        var currentItem = CurrentItem;
        int writeIndex = 0;
        int newCurrentIndex = -1;
        int firstSurvivingAfterCurrent = -1;
        bool currentWasRemoved = false;

        for (int readIndex = 0; readIndex < _items.Count; readIndex++)
        {
            var item = _items[readIndex];
            if (lookup.Contains(item.FilePath))
            {
                if (readIndex == originalCurrentIndex)
                {
                    currentWasRemoved = true;
                }

                continue;
            }

            if (currentItem is not null && ReferenceEquals(item, currentItem))
            {
                newCurrentIndex = writeIndex;
            }
            else if (currentWasRemoved && firstSurvivingAfterCurrent < 0 && readIndex > originalCurrentIndex)
            {
                firstSurvivingAfterCurrent = writeIndex;
            }

            _items[writeIndex++] = item;
        }

        int removedCount = _items.Count - writeIndex;
        if (removedCount == 0)
        {
            return 0;
        }

        _items.RemoveRange(writeIndex, removedCount);
        _pathIndexDirty = true;

        if (_items.Count == 0)
        {
            _currentIndex = -1;
        }
        else if (newCurrentIndex >= 0)
        {
            _currentIndex = newCurrentIndex;
        }
        else if (currentWasRemoved)
        {
            _currentIndex = firstSurvivingAfterCurrent >= 0
                ? firstSurvivingAfterCurrent
                : _items.Count - 1;
        }
        else if (originalCurrentIndex >= _items.Count)
        {
            _currentIndex = _items.Count - 1;
        }

        return removedCount;
    }

    public int RemoveDuplicates()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var current = CurrentItem;
        var originalCount = _items.Count;
        _items.RemoveAll(item => !seen.Add(item.FilePath));
        _pathIndexDirty = true;
        _currentIndex = current is null ? (_items.Count > 0 ? 0 : -1) : IndexOfReference(current);
        if (_currentIndex < 0 && _items.Count > 0) _currentIndex = 0;
        return originalCount - _items.Count;
    }

    /// <summary>
    /// Moves to the next item (wrapping around). Returns the new index, or -1 if empty.
    /// </summary>
    public int MoveNext()
    {
        if (_items.Count == 0) return -1;
        _currentIndex = (_currentIndex + 1) % _items.Count;
        return _currentIndex;
    }

    /// <summary>
    /// Moves to the previous item (wrapping around). Returns the new index, or -1 if empty.
    /// </summary>
    public int MovePrevious()
    {
        if (_items.Count == 0) return -1;
        _currentIndex = _currentIndex - 1 < 0 ? _items.Count - 1 : _currentIndex - 1;
        return _currentIndex;
    }

    private int IndexOfReference(PlaylistItem target)
    {
        for (int i = 0; i < _items.Count; i++)
        {
            if (ReferenceEquals(_items[i], target))
            {
                return i;
            }
        }

        return -1;
    }

    private static IReadOnlySet<string> EnsureCaseInsensitiveSet(IReadOnlySet<string> paths)
    {
        if (paths is HashSet<string> hs && ReferenceEquals(hs.Comparer, StringComparer.OrdinalIgnoreCase))
        {
            return hs;
        }

        if (paths is System.Collections.Frozen.FrozenSet<string> fs &&
            ReferenceEquals(fs.Comparer, StringComparer.OrdinalIgnoreCase))
        {
            return fs;
        }

        return new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
    }

    private void ApplySort()
    {
        if (_items.Count <= 1)
        {
            return;
        }

        var snapshot = _items.ToList();
        if (_sortMode == SortMode.Manual && !_groupByFolder && !_groupByParentFolder)
        {
            return;
        }
        _items.Clear();

        var groupSortMode = _groupSortMode ?? _sortMode;
        if (_groupByParentFolder)
        {
            AppendFolderTreeSorted(snapshot, groupSortMode);
            return;
        }

        if (_groupByFolder)
        {
            var folderGroups = snapshot.GroupBy(i => i.FolderPath, StringComparer.OrdinalIgnoreCase);
            AppendSortedGroups(folderGroups, groupSortMode, _parentRootFolder);
            return;
        }

        _items.AddRange(SortItems(snapshot, _sortMode));
    }

    private sealed class FolderTreeSortNode(string path)
    {
        public string Path { get; } = path;
        public List<PlaylistItem> DirectItems { get; } = [];
        public Dictionary<string, FolderTreeSortNode> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
        public IEnumerable<PlaylistItem> AllItems => DirectItems.Concat(Children.Values.SelectMany(c => c.AllItems));
        public long TotalSize => AllItems.Sum(i => i.FileSize);
        public double TotalDuration => AllItems.Sum(i => i.Duration is > 0 ? i.Duration.Value : 0d);
        public bool HasDuration => AllItems.Any(i => i.Duration is > 0);
        public long MaxResolution => AllItems.Select(i => i.ResolutionPixelCount ?? 0L).DefaultIfEmpty().Max();
    }

    private void AppendFolderTreeSorted(IReadOnlyList<PlaylistItem> items, SortMode groupSortMode)
    {
        var folders = items.Select(i => i.FolderPath).Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var baseFolder = _parentRootFolder;
        if (string.IsNullOrWhiteSpace(baseFolder) && folders.Count > 0)
        {
            baseFolder = folders[0];
            foreach (var folder in folders.Skip(1))
            {
                while (!IsSameOrDescendantFolder(folder, baseFolder))
                {
                    var parent = Path.GetDirectoryName(baseFolder);
                    if (string.IsNullOrWhiteSpace(parent) || string.Equals(parent, baseFolder, StringComparison.OrdinalIgnoreCase))
                    {
                        baseFolder = null;
                        break;
                    }

                    baseFolder = parent;
                }
            }

            if (baseFolder is not null && folders.All(f => string.Equals(f, baseFolder, StringComparison.OrdinalIgnoreCase)))
            {
                baseFolder = Path.GetDirectoryName(baseFolder);
            }
        }

        var synthetic = new FolderTreeSortNode(baseFolder ?? string.Empty);
        foreach (var item in items)
        {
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
                if (baseFolder is not null && string.Equals(current, baseFolder, StringComparison.OrdinalIgnoreCase)) break;
                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrWhiteSpace(parent) || (baseFolder is not null && !IsSameOrDescendantFolder(current, baseFolder))) break;
                current = parent;
            }

            var node = synthetic;
            foreach (var path in chain)
            {
                if (!node.Children.TryGetValue(path, out var child))
                {
                    child = new FolderTreeSortNode(path);
                    node.Children[path] = child;
                }

                node = child;
            }

            node.DirectItems.Add(item);
        }

        var roots = baseFolder is not null ? [synthetic] : synthetic.Children.Values.ToList();
        foreach (var root in SortTreeNodes(roots, groupSortMode))
        {
            AppendFolderTreeSortedNode(root, groupSortMode);
        }
    }

    private void AppendFolderTreeSortedNode(FolderTreeSortNode node, SortMode groupSortMode)
    {
        // Keep descendants together; direct files are emitted after child folders for compatibility with parent-folder scans.
        foreach (var child in SortTreeNodes(node.Children.Values, groupSortMode))
        {
            AppendFolderTreeSortedNode(child, groupSortMode);
        }

        _items.AddRange(SortItems(node.DirectItems, _sortMode));
    }

    private static IEnumerable<FolderTreeSortNode> SortTreeNodes(IEnumerable<FolderTreeSortNode> nodes, SortMode mode)
    {
        var list = nodes.ToList();
        return mode switch
        {
            SortMode.SizeAsc => list.OrderBy(n => n.TotalSize).ThenBy(n => GetGroupName(n.Path), NaturalSortComparer.Instance),
            SortMode.SizeDesc => list.OrderByDescending(n => n.TotalSize).ThenBy(n => GetGroupName(n.Path), NaturalSortComparer.Instance),
            SortMode.DurationAsc => list.OrderBy(n => !n.HasDuration).ThenBy(n => n.TotalDuration).ThenBy(n => GetGroupName(n.Path), NaturalSortComparer.Instance),
            SortMode.DurationDesc => list.OrderBy(n => !n.HasDuration).ThenByDescending(n => n.TotalDuration).ThenBy(n => GetGroupName(n.Path), NaturalSortComparer.Instance),
            SortMode.ResolutionAsc => list.OrderBy(n => !n.AllItems.Any(i => i.ResolutionPixelCount.HasValue)).ThenBy(n => n.MaxResolution).ThenBy(n => GetGroupName(n.Path), NaturalSortComparer.Instance),
            SortMode.ResolutionDesc => list.OrderBy(n => !n.AllItems.Any(i => i.ResolutionPixelCount.HasValue)).ThenByDescending(n => n.MaxResolution).ThenBy(n => GetGroupName(n.Path), NaturalSortComparer.Instance),
            SortMode.NameDesc => list.OrderByDescending(n => GetGroupName(n.Path), NaturalSortComparer.Instance),
            _ => list.OrderBy(n => GetGroupName(n.Path), NaturalSortComparer.Instance)
        };
    }

    private void AppendSortedGroups(
        IEnumerable<IGrouping<string, PlaylistItem>> groups,
        SortMode groupSortMode,
        string? parentRootFolder)
    {
        foreach (var group in SortGroups(groups, groupSortMode, parentRootFolder))
        {
            _items.AddRange(SortItems(group, _sortMode));
        }
    }

    /// <summary>
    /// Resolves the parent group folder key for <paramref name="item"/>, keeping nested subfolders grouped under <see cref="ParentRootFolder"/> when set.
    /// </summary>
    public string ResolveParentGroupKey(PlaylistItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!string.IsNullOrEmpty(_parentRootFolder) &&
            IsSameOrDescendantFolder(item.FolderPath, _parentRootFolder))
        {
            return _parentRootFolder;
        }

        return GetParentFolderKey(item);
    }

    /// <summary>Returns true when <paramref name="candidateFolder"/> is equal to or nested beneath <paramref name="rootFolder"/>.</summary>
    public static bool IsSameOrDescendantFolder(string? candidateFolder, string? rootFolder)
    {
        if (string.IsNullOrWhiteSpace(candidateFolder) || string.IsNullOrWhiteSpace(rootFolder))
        {
            return false;
        }

        var cand = candidateFolder.AsSpan().Trim();
        var root = rootFolder.AsSpan().Trim();
        while (cand.Length > 0 && IsSeparator(cand[^1])) cand = cand[..^1];
        while (root.Length > 0 && IsSeparator(root[^1])) root = root[..^1];
        if (cand.Equals(root, StringComparison.OrdinalIgnoreCase)) return true;
        if (root.Length == 0 || cand.Length <= root.Length) return false;
        for (int i = 0; i < root.Length; i++)
        {
            char left = cand[i], right = root[i];
            if (IsSeparator(left) && IsSeparator(right)) continue;
            if (char.ToUpperInvariant(left) != char.ToUpperInvariant(right)) return false;
        }
        return IsSeparator(cand[root.Length]);
    }

    private static bool IsSeparator(char value) => value is '\\' or '/';

    /// <summary>Returns the current item's index by path using a lazy case-insensitive index.</summary>
    public int FindIndexByPath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return -1;
        if (_pathIndexDirty || _pathIndex is null)
        {
            _pathIndex = new Dictionary<string, int>(_items.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _items.Count; i++) _pathIndex.TryAdd(_items[i].FilePath, i);
            _pathIndexDirty = false;
        }
        return _pathIndex.TryGetValue(filePath, out int index) ? index : -1;
    }

    private static string GetParentFolderKey(PlaylistItem item)
    {
        var parent = Path.GetDirectoryName(item.FolderPath);
        return string.IsNullOrEmpty(parent) ? item.FolderPath : parent;
    }

    private static IReadOnlyList<IGrouping<string, PlaylistItem>> SortGroups(
        IEnumerable<IGrouping<string, PlaylistItem>> groups,
        SortMode mode,
        string? parentRootFolder)
    {
        var groupList = groups as IReadOnlyList<IGrouping<string, PlaylistItem>> ?? groups.ToList();
        int count = groupList.Count;
        if (count <= 1)
        {
            return groupList;
        }

        if (mode is SortMode.ResolutionAsc or SortMode.ResolutionDesc)
        {
            return SortGroupsByResolution(groupList, descending: mode == SortMode.ResolutionDesc, parentRootFolder);
        }

        bool needSize = mode is SortMode.SizeAsc or SortMode.SizeDesc;
        bool needDuration = mode is SortMode.DurationAsc or SortMode.DurationDesc;

        // Precompute sort keys (aggregate size/duration and normalized name) once per group.
        var entries = new GroupSortEntry[count];
        for (int i = 0; i < count; i++)
        {
            var group = groupList[i];
            long totalSize = 0;
            double totalDuration = 0;
            bool hasDuration = false;
            if (needSize)
            {
                foreach (var item in group)
                {
                    totalSize += item.FileSize;
                }
            }
            else if (needDuration)
            {
                foreach (var item in group)
                {
                    if (item.Duration is > 0)
                    {
                        totalDuration += item.Duration.Value;
                        hasDuration = true;
                    }
                }
            }

            entries[i] = new GroupSortEntry(
                group,
                GetGroupSortName(group.Key, parentRootFolder),
                totalSize,
                totalDuration,
                hasDuration);
        }

        Array.Sort(entries, (a, b) => CompareGroupSortEntries(a, b, mode));

        var sorted = new IGrouping<string, PlaylistItem>[count];
        for (int i = 0; i < count; i++)
        {
            sorted[i] = entries[i].Group;
        }

        return sorted;
    }

    private readonly record struct GroupSortEntry(
        IGrouping<string, PlaylistItem> Group,
        string SortName,
        long TotalSize,
        double TotalDuration,
        bool HasDuration);

    private static int CompareGroupSortEntries(GroupSortEntry a, GroupSortEntry b, SortMode mode)
    {
        if (mode is SortMode.DurationAsc or SortMode.DurationDesc && a.HasDuration != b.HasDuration)
        {
            return a.HasDuration ? -1 : 1;
        }

        int primary = mode switch
        {
            SortMode.NameAsc => NaturalSortComparer.Instance.Compare(a.SortName, b.SortName),
            SortMode.NameDesc => NaturalSortComparer.Instance.Compare(b.SortName, a.SortName),
            SortMode.SizeAsc => a.TotalSize.CompareTo(b.TotalSize),
            SortMode.SizeDesc => b.TotalSize.CompareTo(a.TotalSize),
            SortMode.DurationAsc => a.TotalDuration.CompareTo(b.TotalDuration),
            SortMode.DurationDesc => b.TotalDuration.CompareTo(a.TotalDuration),
            _ => NaturalSortComparer.Instance.Compare(a.SortName, b.SortName)
        };

        return primary != 0
            ? primary
            : NaturalSortComparer.Instance.Compare(a.Group.Key, b.Group.Key);
    }

    private static IReadOnlyList<IGrouping<string, PlaylistItem>> SortGroupsByResolution(
        IReadOnlyList<IGrouping<string, PlaylistItem>> groupList,
        bool descending,
        string? parentRootFolder)
    {
        // Pre-compute each group's representative resolution once to avoid redundant work in OrderBy/ThenBy.
        var entries = new ResolutionGroupSortEntry[groupList.Count];
        for (int i = 0; i < entries.Length; i++)
        {
            var group = groupList[i];
            var resolution = GetGroupResolution(group, descending);
            entries[i] = new ResolutionGroupSortEntry(
                group,
                resolution?.Area ?? 0L,
                resolution?.Width ?? 0,
                resolution?.Height ?? 0,
                resolution is null,
                GetGroupSortName(group.Key, parentRootFolder));
        }

        Array.Sort(entries, (a, b) =>
        {
            int result = a.Unknown.CompareTo(b.Unknown);
            if (result != 0) return result;
            result = descending ? b.Area.CompareTo(a.Area) : a.Area.CompareTo(b.Area);
            if (result != 0) return result;
            result = descending ? b.Width.CompareTo(a.Width) : a.Width.CompareTo(b.Width);
            if (result != 0) return result;
            result = descending ? b.Height.CompareTo(a.Height) : a.Height.CompareTo(b.Height);
            if (result != 0) return result;
            result = NaturalSortComparer.Instance.Compare(a.SortName, b.SortName);
            return result != 0 ? result : StringComparer.OrdinalIgnoreCase.Compare(a.Group.Key, b.Group.Key);
        });

        var sorted = new IGrouping<string, PlaylistItem>[entries.Length];
        for (int i = 0; i < sorted.Length; i++) sorted[i] = entries[i].Group;
        return sorted;
    }

    private readonly record struct ResolutionGroupSortEntry(
        IGrouping<string, PlaylistItem> Group, long Area, int Width, int Height, bool Unknown, string SortName);

    private static string GetGroupSortName(string key, string? parentRootFolder)
    {
        if (!string.IsNullOrEmpty(parentRootFolder) &&
            IsSameOrDescendantFolder(key, parentRootFolder) &&
            !string.Equals(
                key.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                parentRootFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetRelativePath(parentRootFolder, key);
        }

        return GetGroupName(key);
    }

    private static string GetGroupName(string key)
    {
        var name = Path.GetFileName(key);
        return string.IsNullOrEmpty(name) ? key : name;
    }

    private static (long Area, int Width, int Height)? GetGroupResolution(
        IEnumerable<PlaylistItem> items,
        bool descending)
    {
        (long Area, int Width, int Height)? best = null;
        foreach (var item in items)
        {
            if (item.ResolutionPixelCount is not long area ||
                item.PixelWidth is not int width ||
                item.PixelHeight is not int height)
            {
                continue;
            }

            var candidate = (area, width, height);
            if (best is null ||
                (descending ? candidate.CompareTo(best.Value) > 0 : candidate.CompareTo(best.Value) < 0))
            {
                best = candidate;
            }
        }

        return best;
    }

    private static IEnumerable<PlaylistItem> SortItems(IEnumerable<PlaylistItem> items, SortMode mode)
    {
        // Use LINQ OrderBy/ThenBy rather than List.Sort so equal keys preserve relative order stably.
        return mode switch
        {
            SortMode.NameAsc => items.OrderBy(i => i.FileName, NaturalSortComparer.Instance),
            SortMode.NameDesc => items.OrderByDescending(i => i.FileName, NaturalSortComparer.Instance),
            SortMode.SizeAsc => items.OrderBy(i => i.FileSize).ThenBy(i => i.FileName, NaturalSortComparer.Instance),
            SortMode.SizeDesc => items.OrderByDescending(i => i.FileSize).ThenBy(i => i.FileName, NaturalSortComparer.Instance),
            SortMode.DurationAsc => items
                .OrderBy(i => !i.Duration.HasValue)
                .ThenBy(i => i.Duration ?? 0d)
                .ThenBy(i => i.FileName, NaturalSortComparer.Instance),
            SortMode.DurationDesc => items
                .OrderBy(i => !i.Duration.HasValue)
                .ThenByDescending(i => i.Duration ?? 0d)
                .ThenBy(i => i.FileName, NaturalSortComparer.Instance),
            SortMode.ResolutionAsc => items
                .OrderBy(i => !i.ResolutionPixelCount.HasValue)
                .ThenBy(i => i.ResolutionPixelCount ?? 0L)
                .ThenBy(i => i.FileName, NaturalSortComparer.Instance),
            SortMode.ResolutionDesc => items
                .OrderBy(i => !i.ResolutionPixelCount.HasValue)
                .ThenByDescending(i => i.ResolutionPixelCount ?? 0L)
                .ThenBy(i => i.FileName, NaturalSortComparer.Instance),
            SortMode.Manual => items,
            SortMode.DateModifiedDesc => items.OrderBy(i => !i.LastModifiedUtc.HasValue)
                .ThenByDescending(i => i.LastModifiedUtc).ThenBy(i => i.FileName, NaturalSortComparer.Instance),
            SortMode.DateModifiedAsc => items.OrderBy(i => !i.LastModifiedUtc.HasValue)
                .ThenBy(i => i.LastModifiedUtc).ThenBy(i => i.FileName, NaturalSortComparer.Instance),
            _ => items.OrderBy(i => i.FileName, NaturalSortComparer.Instance)
        };
    }
}
