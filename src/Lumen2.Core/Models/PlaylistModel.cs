namespace Lumen2.Core.Models;

/// <summary>
/// Manages the playlist: item collection, stable sorting, group ordering,
/// current index tracking, and deterministic next-item selection.
/// </summary>
public sealed class PlaylistModel
{
    private readonly List<PlaylistItem> _items = new();
    private SortMode _sortMode = SortMode.NameAsc;
    private bool _groupByFolder = true;
    private bool _groupByParentFolder;
    private int _currentIndex = -1;

    /// <summary>Read-only view of items in current sort order.</summary>
    public IReadOnlyList<PlaylistItem> Items => _items;

    public SortMode CurrentSortMode => _sortMode;

    public bool GroupByFolder
    {
        get => _groupByFolder;
        set
        {
            if (_groupByFolder == value) return;
            _groupByFolder = value;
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
            ReapplySort();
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
    public void SetItems(IEnumerable<PlaylistItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        _items.Clear();
        _items.AddRange(items);
        ApplySort();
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
    /// Changes sort mode and re-sorts while preserving the current item selection.
    /// </summary>
    public void SetSortMode(SortMode mode)
    {
        if (_sortMode == mode) return;
        _sortMode = mode;
        ReapplySort();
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

        if (_items.Count == 0)
        {
            _currentIndex = -1;
            return -1;
        }

        int nextIndex = Math.Min(index, _items.Count - 1);
        _currentIndex = nextIndex;
        return nextIndex;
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
        _items.Clear();

        if (_groupByParentFolder)
        {
            var parentGroups = snapshot.GroupBy(GetParentFolderKey, StringComparer.OrdinalIgnoreCase);
            foreach (var parentGroup in SortGroups(parentGroups, _sortMode))
            {
                var subGroups = parentGroup.GroupBy(i => i.FolderPath, StringComparer.OrdinalIgnoreCase);
                AppendSortedGroups(subGroups);
            }

            return;
        }

        if (_groupByFolder)
        {
            var folderGroups = snapshot.GroupBy(i => i.FolderPath, StringComparer.OrdinalIgnoreCase);
            AppendSortedGroups(folderGroups);
            return;
        }

        _items.AddRange(SortItems(snapshot, _sortMode));
    }

    private void AppendSortedGroups(IEnumerable<IGrouping<string, PlaylistItem>> groups)
    {
        foreach (var group in SortGroups(groups, _sortMode))
        {
            _items.AddRange(SortItems(group, _sortMode));
        }
    }

    private static string GetParentFolderKey(PlaylistItem item)
    {
        var parent = Path.GetDirectoryName(item.FolderPath);
        return string.IsNullOrEmpty(parent) ? item.FolderPath : parent;
    }

    private static IReadOnlyList<IGrouping<string, PlaylistItem>> SortGroups(
        IEnumerable<IGrouping<string, PlaylistItem>> groups,
        SortMode mode)
    {
        var groupList = groups as IReadOnlyList<IGrouping<string, PlaylistItem>> ?? groups.ToList();
        if (groupList.Count <= 1)
        {
            return groupList;
        }

        if (mode is SortMode.ResolutionAsc or SortMode.ResolutionDesc)
        {
            return SortGroupsByResolution(groupList, descending: mode == SortMode.ResolutionDesc);
        }

        return mode switch
        {
            SortMode.NameAsc => groupList
                .OrderBy(g => GetGroupName(g.Key), NaturalSortComparer.Instance)
                .ToList(),
            SortMode.NameDesc => groupList
                .OrderByDescending(g => GetGroupName(g.Key), NaturalSortComparer.Instance)
                .ToList(),
            SortMode.SizeAsc => groupList
                .OrderBy(g => g.Sum(i => i.FileSize))
                .ThenBy(g => GetGroupName(g.Key), NaturalSortComparer.Instance)
                .ToList(),
            SortMode.SizeDesc => groupList
                .OrderByDescending(g => g.Sum(i => i.FileSize))
                .ThenBy(g => GetGroupName(g.Key), NaturalSortComparer.Instance)
                .ToList(),
            SortMode.DurationAsc => groupList
                .OrderBy(g => g.Sum(i => i.Duration ?? 0d))
                .ThenBy(g => GetGroupName(g.Key), NaturalSortComparer.Instance)
                .ToList(),
            SortMode.DurationDesc => groupList
                .OrderByDescending(g => g.Sum(i => i.Duration ?? 0d))
                .ThenBy(g => GetGroupName(g.Key), NaturalSortComparer.Instance)
                .ToList(),
            _ => groupList
                .OrderBy(g => GetGroupName(g.Key), NaturalSortComparer.Instance)
                .ToList()
        };
    }

    private static IReadOnlyList<IGrouping<string, PlaylistItem>> SortGroupsByResolution(
        IReadOnlyList<IGrouping<string, PlaylistItem>> groupList,
        bool descending)
    {
        // Pre-compute each group's representative resolution once to avoid redundant work in OrderBy/ThenBy.
        var groupResolutions = new Dictionary<string, (long Area, int Width, int Height)?>(
            groupList.Count,
            StringComparer.OrdinalIgnoreCase);

        foreach (var group in groupList)
        {
            groupResolutions[group.Key] = GetGroupResolution(group, descending);
        }

        if (descending)
        {
            return groupList
                .OrderBy(g => groupResolutions[g.Key] is null)
                .ThenByDescending(g => groupResolutions[g.Key]?.Area ?? 0L)
                .ThenByDescending(g => groupResolutions[g.Key]?.Width ?? 0)
                .ThenByDescending(g => groupResolutions[g.Key]?.Height ?? 0)
                .ThenBy(g => GetGroupName(g.Key), NaturalSortComparer.Instance)
                .ToList();
        }

        return groupList
            .OrderBy(g => groupResolutions[g.Key] is null)
            .ThenBy(g => groupResolutions[g.Key]?.Area ?? 0L)
            .ThenBy(g => groupResolutions[g.Key]?.Width ?? 0)
            .ThenBy(g => groupResolutions[g.Key]?.Height ?? 0)
            .ThenBy(g => GetGroupName(g.Key), NaturalSortComparer.Instance)
            .ToList();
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
            SortMode.SizeAsc => items.OrderBy(i => i.FileSize),
            SortMode.SizeDesc => items.OrderByDescending(i => i.FileSize),
            SortMode.DurationAsc => items
                .OrderBy(i => !i.Duration.HasValue)
                .ThenBy(i => i.Duration ?? 0d),
            SortMode.DurationDesc => items
                .OrderBy(i => !i.Duration.HasValue)
                .ThenByDescending(i => i.Duration ?? 0d),
            SortMode.ResolutionAsc => items
                .OrderBy(i => !i.ResolutionPixelCount.HasValue)
                .ThenBy(i => i.ResolutionPixelCount ?? 0L)
                .ThenBy(i => i.FileName, NaturalSortComparer.Instance),
            SortMode.ResolutionDesc => items
                .OrderBy(i => !i.ResolutionPixelCount.HasValue)
                .ThenByDescending(i => i.ResolutionPixelCount ?? 0L)
                .ThenBy(i => i.FileName, NaturalSortComparer.Instance),
            _ => items.OrderBy(i => i.FileName, NaturalSortComparer.Instance)
        };
    }
}
