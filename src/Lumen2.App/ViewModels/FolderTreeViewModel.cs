using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using Lumen2.App.Helpers;
using Lumen2.Core.Models;

namespace Lumen2.App.ViewModels;

/// <summary>Represents a directory node in the sidebar folder tree with lazy child loading.</summary>
public sealed class FolderTreeItem : ViewModelBase
{
    private static readonly FolderTreeItem Placeholder = new() { Name = "Loading..." };
    private bool _isExpanded;
    private bool _isSelected;
    private string _statsText = string.Empty;
    private CancellationTokenSource? _statsCts;

    private FolderTreeItem()
    {
    }

    /// <summary>Creates a folder node for the given directory path.</summary>
    public FolderTreeItem(string fullPath, string? displayName = null, bool isDrive = false)
    {
        FullPath = fullPath;
        Name = string.IsNullOrWhiteSpace(displayName)
            ? Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            : displayName;
        if (string.IsNullOrWhiteSpace(Name))
        {
            Name = fullPath;
        }

        IsDrive = isDrive;
        Children.Add(Placeholder);
    }

    /// <summary>Display name of the folder or drive.</summary>
    public string Name { get; private set; } = string.Empty;

    /// <summary>Full filesystem path.</summary>
    public string FullPath { get; } = string.Empty;

    /// <summary>True when node represents a root drive or quick-access anchor.</summary>
    public bool IsDrive { get; }

    /// <summary>Segoe Fluent Icons glyph representing the folder kind.</summary>
    public string IconGlyph => IsDrive ? "\uEDA2" : "\uE8B7";

    /// <summary>Optional cached recursive media count label.</summary>
    public string StatsText
    {
        get => _statsText;
        private set => SetField(ref _statsText, value);
    }

    /// <summary>True when the tree node is expanded.</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetField(ref _isExpanded, value) && value)
            {
                EnsureChildrenLoaded();
            }
        }
    }

    /// <summary>True when the tree node is selected.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => SetField(ref _isSelected, value);
    }

    /// <summary>Subdirectories currently loaded under this node.</summary>
    public ObservableCollection<FolderTreeItem> Children { get; } = [];

    /// <summary>Populates immediate subdirectories when expanded for the first time.</summary>
    public void EnsureChildrenLoaded()
    {
        if (ReferenceEquals(this, Placeholder) || string.IsNullOrWhiteSpace(FullPath))
        {
            return;
        }

        if (Children.Count != 1 || !ReferenceEquals(Children[0], Placeholder))
        {
            return;
        }

        Children.Clear();
        try
        {
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
            };

            foreach (var dir in Directory.EnumerateDirectories(FullPath, "*", options)
                         .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                Children.Add(new FolderTreeItem(dir));
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or DirectoryNotFoundException)
        {
        }
    }

    /// <summary>Safely counts supported media files under this directory with permission-safe enumeration.</summary>
    public async Task ComputeStatsAsync(CancellationToken externalCt = default, Action<Action>? uiDispatch = null)
    {
        if (string.IsNullOrWhiteSpace(FullPath) || !Directory.Exists(FullPath))
        {
            return;
        }

        _statsCts?.Cancel();
        _statsCts?.Dispose();
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        _statsCts = linkedCts;
        var ct = linkedCts.Token;

        try
        {
            var count = await Task.Run(() => CountMediaFiles(FullPath, ct), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            var label = count == 0
                ? string.Empty
                : string.Create(CultureInfo.InvariantCulture, $"({count})");

            await UiDispatcher.InvokeAsync(uiDispatch, () => StatsText = label).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or DirectoryNotFoundException)
        {
        }
    }

    internal static int CountMediaFiles(string rootPath, CancellationToken ct = default)
    {
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System
        };

        var count = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(rootPath, "*.*", options))
            {
                ct.ThrowIfCancellationRequested();
                if (SupportedExtensions.IsSupported(file))
                {
                    count++;
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or DirectoryNotFoundException)
        {
        }

        return count;
    }
}

/// <summary>Manages the sidebar folder tree (pinned user folders and logical drives).</summary>
public sealed class FolderTreeViewModel : ViewModelBase
{
    private FolderTreeItem? _selectedItem;

    /// <summary>Creates the folder tree ViewModel and populates root nodes.</summary>
    public FolderTreeViewModel()
    {
        LoadRoots();
    }

    /// <summary>Top-level pinned folders and logical drives.</summary>
    public ObservableCollection<FolderTreeItem> RootFolders { get; } = [];

    /// <summary>Currently selected folder node.</summary>
    public FolderTreeItem? SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (SetField(ref _selectedItem, value) && value is not null && !string.IsNullOrWhiteSpace(value.FullPath))
            {
                FolderSelected?.Invoke(value.FullPath);
            }
        }
    }

    /// <summary>Raised when a folder node is chosen for loading.</summary>
    public event Action<string>? FolderSelected;

    /// <summary>Reloads quick-access folders and local drives.</summary>
    public void LoadRoots()
    {
        RootFolders.Clear();

        var userFolders = new (Environment.SpecialFolder Folder, string Label)[]
        {
            (Environment.SpecialFolder.DesktopDirectory, "Desktop"),
            (Environment.SpecialFolder.MyVideos, "Videos"),
            (Environment.SpecialFolder.MyPictures, "Pictures"),
            (Environment.SpecialFolder.MyMusic, "Music")
        };

        foreach (var (folder, label) in userFolders)
        {
            var path = Environment.GetFolderPath(folder);
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
            {
                RootFolders.Add(new FolderTreeItem(path, label, isDrive: true));
            }
        }

        var downloads = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads");
        if (Directory.Exists(downloads))
        {
            RootFolders.Add(new FolderTreeItem(downloads, "Downloads", isDrive: true));
        }

        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady)
                {
                    continue;
                }

                var label = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                    ? drive.Name.TrimEnd('\\')
                    : $"{drive.VolumeLabel} ({drive.Name.TrimEnd('\\')})";
                RootFolders.Add(new FolderTreeItem(drive.RootDirectory.FullName, label, isDrive: true));
            }
            catch (IOException)
            {
            }
        }
    }
}
