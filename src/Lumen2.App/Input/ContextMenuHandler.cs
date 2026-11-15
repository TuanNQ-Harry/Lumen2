using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using Lumen2.App.ViewModels;
using Microsoft.Win32;

namespace Lumen2.App.Input;

/// <summary>Builds pure-WPF dark context menus for video playback, playlist rows, and folder tree items.</summary>
public sealed class ContextMenuHandler
{
    private readonly MainViewModel _vm;

    /// <summary>Creates a context menu builder bound to <paramref name="viewModel"/>.</summary>
    public ContextMenuHandler(MainViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _vm = viewModel;
    }

    /// <summary>Builds the context menu shown over the video stage.</summary>
    public ContextMenu BuildVideoContextMenu()
    {
        var menu = new ContextMenu();

        menu.Items.Add(CreateItem("Play / Pause", "Space", () => _vm.TogglePlayPauseCommand.Execute(null)));
        menu.Items.Add(CreateItem("Stop", "S", () => _vm.StopCommand.Execute(null)));
        menu.Items.Add(CreateItem("Previous", "P", () => _vm.PreviousCommand.Execute(null)));
        menu.Items.Add(CreateItem("Next", "N", () => _vm.NextCommand.Execute(null)));
        menu.Items.Add(new Separator());

        var translateLabel = _vm.IsLiveTranslationEnabled ? "Disable Live ZH\u2192EN Translation" : "Enable Live ZH\u2192EN Translation";
        menu.Items.Add(CreateItem(translateLabel, "T", () => _vm.ToggleLiveTranslationCommand.Execute(null)));
        menu.Items.Add(CreateItem("Load External Subtitle...", null, PromptExternalSubtitle));
        menu.Items.Add(CreateItem("Cycle Subtitles", "V", () => _vm.Playback.CycleSubtitlesCommand.Execute(null)));
        menu.Items.Add(CreateItem("Cycle Audio Track", "A", () => _vm.Playback.CycleAudioCommand.Execute(null)));
        menu.Items.Add(new Separator());

        menu.Items.Add(CreateItem("Toggle A-B Loop", null, () => _vm.Playback.ToggleAbLoopCommand.Execute(null)));
        menu.Items.Add(CreateItem("Screenshot", null, () => _vm.Playback.ScreenshotCommand.Execute(null)));
        menu.Items.Add(CreateItem("Media Info...", "I", () => _vm.ShowMediaInfoCommand.Execute(null)));
        menu.Items.Add(new Separator());

        menu.Items.Add(CreateItem("Open Folder...", "Ctrl+O", () => _vm.OpenFolderCommand.Execute(null)));
        menu.Items.Add(CreateItem("Open Stream URL...", "Ctrl+U", () => _vm.OpenUrlCommand.Execute(null)));
        menu.Items.Add(CreateItem("Settings...", "Ctrl+,", () => _vm.OpenSettingsCommand.Execute(null)));
        menu.Items.Add(CreateItem("Set Lumen2 as Default Media App", null, RegisterFileAssociations));

        return menu;
    }

    /// <summary>Builds the context menu for selected playlist items or cards.</summary>
    public ContextMenu BuildPlaylistContextMenu(IReadOnlyList<string> selectedPaths)
    {
        ArgumentNullException.ThrowIfNull(selectedPaths);
        var menu = new ContextMenu();

        if (selectedPaths.Count == 1)
        {
            var singlePath = selectedPaths[0];
            menu.Items.Add(CreateItem("Play", "Enter", () =>
            {
                var idx = _vm.Playlist.FindIndexByPath(singlePath);
                if (idx >= 0)
                {
                    _vm.Playlist.PlayAt(idx);
                }
            }));
            menu.Items.Add(CreateItem("Media Info...", "I", () => _vm.ShowMediaInfoCommand.Execute(null)));
            menu.Items.Add(CreateItem("Show in Explorer", null, () => RevealInExplorer(singlePath)));
            menu.Items.Add(new Separator());
        }

        if (selectedPaths.Count > 0)
        {
            var moveMenu = new MenuItem { Header = "Move to Favorite" };
            var favorites = _vm.ConfigService.GetSnapshot().FavoriteFolders;
            var hasConfiguredSlot = false;

            if (favorites is not null)
            {
                for (var i = 0; i < favorites.Length; i++)
                {
                    var folder = favorites[i];
                    if (string.IsNullOrWhiteSpace(folder))
                    {
                        continue;
                    }

                    hasConfiguredSlot = true;
                    var slot = i + 1;
                    var folderName = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar));
                    var label = string.Create(CultureInfo.InvariantCulture, $"[{slot}] {(string.IsNullOrWhiteSpace(folderName) ? folder : folderName)}");
                    moveMenu.Items.Add(CreateItem(label, string.Create(CultureInfo.InvariantCulture, $"Num {slot}"), () =>
                        _ = _vm.Playlist.MoveToFavoriteSlotAsync(slot, selectedPaths)));
                }
            }

            if (!hasConfiguredSlot)
            {
                moveMenu.Items.Add(CreateItem("No favorite folders configured...", null, () => _vm.OpenSettingsCommand.Execute(null)));
            }

            menu.Items.Add(moveMenu);
            menu.Items.Add(CreateItem("Remove from Playlist", null, () => _vm.Playlist.RemovePaths(selectedPaths)));
            menu.Items.Add(CreateItem("Move to Recycle Bin", "Del", () => _ = _vm.Playlist.RecyclePathsAsync(selectedPaths)));
            menu.Items.Add(new Separator());
        }

        menu.Items.Add(CreateItem("Sort by Name", null, () => _vm.Playlist.SortMode = Core.Models.SortMode.NameAsc));
        menu.Items.Add(CreateItem("Sort by Size", null, () => _vm.Playlist.SortMode = Core.Models.SortMode.SizeDesc));
        menu.Items.Add(CreateItem("Sort by Duration", null, () => _vm.Playlist.SortMode = Core.Models.SortMode.DurationDesc));
        menu.Items.Add(CreateItem("Sort by Resolution", null, () => _vm.Playlist.SortMode = Core.Models.SortMode.ResolutionDesc));
        menu.Items.Add(CreateItem("Toggle Group by Folder", null, () => _vm.Playlist.GroupByFolder = !_vm.Playlist.GroupByFolder));

        if (_vm.Playlist.CanUndo)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(CreateItem("Undo Last Move", "Ctrl+Z", () => _vm.Playlist.ExecuteUndo()));
        }

        return menu;
    }

    /// <summary>Builds the context menu for a folder node in the sidebar tree.</summary>
    public ContextMenu BuildFolderContextMenu(FolderTreeItem folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        var menu = new ContextMenu();
        menu.Items.Add(CreateItem("Open in Playlist", null, () => _ = _vm.OpenFolderAsync(folder.FullPath)));
        menu.Items.Add(CreateItem("Count Media Files", null, () => _ = folder.ComputeStatsAsync()));
        menu.Items.Add(CreateItem("Open in Windows Explorer", null, () => OpenFolderInExplorer(folder.FullPath)));
        return menu;
    }

    private void PromptExternalSubtitle()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Load External Subtitle",
            Filter = "Subtitle Files (*.srt;*.ass;*.ssa;*.vtt)|*.srt;*.ass;*.ssa;*.vtt|All Files (*.*)|*.*"
        };

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FileName))
        {
            _vm.Playback.LoadExternalSubtitle(dialog.FileName);
            _vm.ShowOsd($"Subtitle loaded: {Path.GetFileName(dialog.FileName)}");
        }
    }

    private void RegisterFileAssociations()
    {
        var status = FileAssociationHelper.RegisterAndOpenDefaultApps();
        _vm.ShowOsd(status.OverriddenByUserChoiceCount > 0
            ? $"Registered ({status.DefaultCount}/{status.TotalCount} active) — select Set default in Windows Settings"
            : $"Lumen2 set as default for {status.TotalCount} media extensions");
    }

    private static void RevealInExplorer(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return;
        }

        var fullPath = Path.GetFullPath(filePath);
        if (SHParseDisplayName(fullPath, IntPtr.Zero, out var pidl, 0, out _) == 0 && pidl != IntPtr.Zero)
        {
            try
            {
                if (SHOpenFolderAndSelectItems(pidl, 0, IntPtr.Zero, 0) == 0)
                {
                    return;
                }
            }
            finally
            {
                ILFree(pidl);
            }
        }

        var parentDir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(parentDir) && Directory.Exists(parentDir))
        {
            OpenFolderInExplorer(parentDir);
        }
    }

    private static void OpenFolderInExplorer(string folderPath)
    {
        if (!Directory.Exists(folderPath))
        {
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = Path.GetFullPath(folderPath),
            UseShellExecute = true
        });
    }

    // Verified Win32 shlobj_core.h (shell32.dll) signatures: SHParseDisplayName, SHOpenFolderAndSelectItems, ILFree
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(
        string pszName,
        IntPtr pbc,
        out IntPtr ppidl,
        uint sfgaoIn,
        out uint psfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(
        IntPtr pidlFolder,
        uint cidl,
        IntPtr apidl,
        uint dwFlags);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    private static MenuItem CreateItem(string header, string? shortcutText, Action onClick)
    {
        var item = new MenuItem
        {
            Header = header,
            InputGestureText = shortcutText ?? string.Empty
        };
        item.Click += (_, _) => onClick();
        return item;
    }
}
