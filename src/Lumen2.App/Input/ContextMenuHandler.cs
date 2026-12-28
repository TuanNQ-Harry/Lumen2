using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using Lumen2.App.ViewModels;
using Lumen2.Core.Models;
using Lumen2.Translation;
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
        menu.Items.Add(CreateItem(_vm.IsFullscreen ? "Exit Fullscreen" : "Fullscreen", "F / F11", () => _vm.ToggleFullscreenCommand.Execute(null)));
        menu.Items.Add(new Separator());

        var cfg = _vm.ConfigService.GetSnapshot();
        var pairBadge = $"{TranslationLanguages.GetShortBadge(cfg.TranslationSourceLanguage)}\u2192{TranslationLanguages.GetShortBadge(cfg.TranslationTargetLanguage)}";
        var translateLabel = _vm.IsLiveTranslationEnabled ? $"Disable Live {pairBadge} Translation" : $"Enable Live {pairBadge} Translation";
        menu.Items.Add(CreateItem(translateLabel, "T", () => _vm.ToggleLiveTranslationCommand.Execute(null)));
        menu.Items.Add(BuildLiveTranslationSubmenu(cfg));
        menu.Items.Add(BuildSubtitleTrackSubmenu());
        menu.Items.Add(BuildAudioTrackSubmenu());
        menu.Items.Add(BuildVideoTransformSubmenu());
        menu.Items.Add(BuildPlaybackSpeedSubmenu());
        menu.Items.Add(new Separator());

        menu.Items.Add(CreateItem("Toggle A-B Loop", null, () => _vm.Playback.ToggleAbLoopCommand.Execute(null)));
        menu.Items.Add(CreateItem("Screenshot", null, () => _vm.Playback.ScreenshotCommand.Execute(null)));
        menu.Items.Add(CreateItem("Media Info...", "I", () => _vm.ShowMediaInfoCommand.Execute(null)));
        menu.Items.Add(new Separator());

        menu.Items.Add(CreateItem("Open File...", "Ctrl+Shift+O", () => _vm.OpenFileCommand.Execute(null)));
        menu.Items.Add(CreateItem("Open Folder...", "Ctrl+O", () => _vm.OpenFolderCommand.Execute(null)));
        menu.Items.Add(CreateItem("Open Stream URL...", "Ctrl+U", () => _vm.OpenUrlCommand.Execute(null)));
        menu.Items.Add(CreateItem("Load Playlist (.m3u8 / .m3u)...", "Ctrl+Shift+L", () => _vm.LoadPlaylistCommand.Execute(null)));
        menu.Items.Add(CreateItem("Keyboard Shortcuts...", "F1", () => _vm.ShowShortcutsCommand.Execute(null)));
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
            menu.Items.Add(CreateItem("Media Info...", "I", () => _vm.ShowMediaInfoForPath(singlePath)));
            PlaylistItem? item = _vm.Playlist.Model.Items.FirstOrDefault(i => string.Equals(i.FilePath, singlePath, StringComparison.OrdinalIgnoreCase));
            if (item is { IsImage: false, IsDocument: false })
                menu.Items.Add(CreateItem("Pre-process for Dubbing", null, () => _ = _vm.PreprocessVideoAsync(item.FilePath)));
            menu.Items.Add(CreateItem("Show in Explorer", null, () => RevealInExplorer(singlePath)));
            menu.Items.Add(new Separator());
        }

        if (selectedPaths.Count > 0)
        {
            menu.Items.Add(CreateItem("Copy File Path(s)", null, () => Clipboard.SetText(string.Join(Environment.NewLine, selectedPaths))));
            menu.Items.Add(CreateItem("Remove Duplicates", null, () => _vm.Playlist.RemoveDuplicates()));
            menu.Items.Add(CreateItem("Save Selected as Playlist (.m3u8)...", null, () => SaveSelectedPlaylist(selectedPaths)));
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
        menu.Items.Add(CreateItem("Sort by Name (Z-A)", null, () => _vm.Playlist.SortMode = Core.Models.SortMode.NameDesc));
        menu.Items.Add(CreateItem("Sort by Size", null, () => _vm.Playlist.SortMode = Core.Models.SortMode.SizeDesc));
        menu.Items.Add(CreateItem("Sort by Duration", null, () => _vm.Playlist.SortMode = Core.Models.SortMode.DurationDesc));
        menu.Items.Add(CreateItem("Sort by Resolution", null, () => _vm.Playlist.SortMode = Core.Models.SortMode.ResolutionDesc));

        var groupSortMenu = new MenuItem { Header = "Sort Groups By" };
        groupSortMenu.Items.Add(CreateItem("Same as File", null, () => _vm.Playlist.GroupSortMode = null));
        groupSortMenu.Items.Add(CreateItem("Size (Largest First)", null, () => _vm.Playlist.GroupSortMode = Core.Models.SortMode.SizeDesc));
        groupSortMenu.Items.Add(CreateItem("Size (Smallest First)", null, () => _vm.Playlist.GroupSortMode = Core.Models.SortMode.SizeAsc));
        groupSortMenu.Items.Add(CreateItem("Name (A-Z)", null, () => _vm.Playlist.GroupSortMode = Core.Models.SortMode.NameAsc));
        groupSortMenu.Items.Add(CreateItem("Name (Z-A)", null, () => _vm.Playlist.GroupSortMode = Core.Models.SortMode.NameDesc));
        groupSortMenu.Items.Add(CreateItem("Duration (Longest)", null, () => _vm.Playlist.GroupSortMode = Core.Models.SortMode.DurationDesc));
        groupSortMenu.Items.Add(CreateItem("Resolution (Highest)", null, () => _vm.Playlist.GroupSortMode = Core.Models.SortMode.ResolutionDesc));
        menu.Items.Add(groupSortMenu);

        menu.Items.Add(CreateItem("Toggle Group by Folder", null, () => _vm.Playlist.GroupByFolder = !_vm.Playlist.GroupByFolder));
        menu.Items.Add(CreateItem("Toggle Group by Parent Folder (Subfolders)", null, () => _vm.Playlist.GroupByParentFolder = !_vm.Playlist.GroupByParentFolder));
        menu.Items.Add(new Separator());
        menu.Items.Add(CreateItem("Load Playlist (.m3u8 / .m3u)...", "Ctrl+Shift+L", () => _vm.LoadPlaylistCommand.Execute(null)));
        menu.Items.Add(CreateItem("Save Playlist (.m3u8)...", "Ctrl+S", () => _vm.SavePlaylistCommand.Execute(null)));

        var openFavMenu = BuildOpenFavoriteFolderSubmenu();
        if (openFavMenu is not null)
        {
            menu.Items.Add(openFavMenu);
        }

        if (_vm.Playlist.CanUndo)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(CreateItem("Undo Last Move", "Ctrl+Z", () => _vm.Playlist.ExecuteUndo()));
        }

        return menu;
    }

    private void SaveSelectedPlaylist(IReadOnlyList<string> paths)
    {
        var dialog = new SaveFileDialog { Filter = "M3U8 playlist|*.m3u8", DefaultExt = ".m3u8", AddExtension = true };
        if (dialog.ShowDialog() == true)
        {
            _vm.Playlist.SaveSelectedPlaylist(dialog.FileName, paths);
            _vm.ShowOsd($"Playlist saved: {Path.GetFileName(dialog.FileName)}");
        }
    }

    /// <summary>Builds the context menu for a playlist folder-tree header.</summary>
    public ContextMenu BuildPlaylistGroupContextMenu(PlaylistItemViewModel group)
    {
        ArgumentNullException.ThrowIfNull(group);
        var path = group.GroupFolderPath;
        var menu = new ContextMenu();
        menu.Items.Add(CreateItem("Play Folder Recursively", null, () => _vm.Playlist.PlayFolderRecursively(path)));
        menu.Items.Add(CreateItem("Select All in Folder", null, () => _vm.Playlist.SelectAllInFolder(path)));
        menu.Items.Add(CreateItem("Remove Folder from Playlist", null, () => _vm.Playlist.RemoveFolderFromPlaylist(path)));
        menu.Items.Add(CreateItem("Open Folder in Explorer", null, () => OpenFolderInExplorer(path)));
        menu.Items.Add(new Separator());
        menu.Items.Add(CreateItem("Collapse All", null, () => _vm.Playlist.CollapseAllGroups()));
        menu.Items.Add(CreateItem("Expand All", null, () => _vm.Playlist.ExpandAllGroups()));
        return menu;
    }

    /// <summary>Builds the context menu for a folder node in the sidebar tree.</summary>
    public ContextMenu BuildFolderContextMenu(FolderTreeItem folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        var menu = new ContextMenu();
        menu.Items.Add(CreateItem("Open in Playlist", null, () => _ = _vm.OpenFolderAsync(folder.FullPath)));
        menu.Items.Add(CreateItem("Open Folder + Subfolders in Playlist", null, () => _ = _vm.OpenParentFolderWithSubfoldersAsync(folder.FullPath)));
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

    private MenuItem BuildLiveTranslationSubmenu(AppConfig cfg)
    {
        var liveMenu = new MenuItem { Header = "Live Translation Options" };

        var modeLabel = cfg.TranslationInputMode == TranslationInputMode.BurnedSubtitleOcr ? "OCR" : "Audio";
        var modeMenu = new MenuItem { Header = $"Recognition Source ({modeLabel})" };
        modeMenu.Items.Add(CreateCheckableItem(
            "Speech Audio (Whisper)",
            null,
            cfg.TranslationInputMode == TranslationInputMode.SpeechWhisper,
            () =>
            {
                _vm.ConfigService.Update(c => c.TranslationInputMode = TranslationInputMode.SpeechWhisper);
                _vm.ShowOsd("Recognition Source: Speech Audio (Whisper)");
            }));
        modeMenu.Items.Add(CreateCheckableItem(
            "Burned-In Subtitles (OCR)",
            null,
            cfg.TranslationInputMode == TranslationInputMode.BurnedSubtitleOcr,
            () =>
            {
                _vm.ConfigService.Update(c => c.TranslationInputMode = TranslationInputMode.BurnedSubtitleOcr);
                _vm.ShowOsd("Recognition Source: Burned-In Subtitles (OCR)");
            }));
        liveMenu.Items.Add(modeMenu);

        var sourceMenu = new MenuItem { Header = $"Input Language ({TranslationLanguages.GetShortBadge(cfg.TranslationSourceLanguage)})" };
        foreach (var opt in TranslationLanguages.SourceCatalog)
        {
            var isSelected = string.Equals(cfg.TranslationSourceLanguage, opt.Code, StringComparison.OrdinalIgnoreCase);
            sourceMenu.Items.Add(CreateCheckableItem(opt.DisplayName, null, isSelected, () =>
            {
                _vm.ConfigService.Update(c => c.TranslationSourceLanguage = opt.Code);
                _vm.ShowOsd($"Input Language: {opt.DisplayName}");
            }));
        }

        liveMenu.Items.Add(sourceMenu);

        var targetMenu = new MenuItem { Header = $"Output Language ({TranslationLanguages.GetShortBadge(cfg.TranslationTargetLanguage)})" };
        foreach (var opt in TranslationLanguages.TargetCatalog)
        {
            var isSelected = string.Equals(cfg.TranslationTargetLanguage, opt.Code, StringComparison.OrdinalIgnoreCase);
            targetMenu.Items.Add(CreateCheckableItem(opt.DisplayName, null, isSelected, () =>
            {
                _vm.ConfigService.Update(c => c.TranslationTargetLanguage = opt.Code);
                _vm.ShowOsd($"Output Language: {opt.DisplayName}");
            }));
        }

        liveMenu.Items.Add(targetMenu);
        var dubbingMenu = new MenuItem { Header = "Dubbing" };
        dubbingMenu.Items.Add(new MenuItem { Header = "Dub to VI (One-Click)", Command = _vm.DubToViCommand });
        dubbingMenu.Items.Add(CreateCheckableItem("Enable Live Dubbing", null, _vm.IsLiveDubbingEnabled, _vm.ToggleLiveDubbing));
        var outputMenu = new MenuItem { Header = "Output Mode" };
        foreach (var mode in new[] { ("Dubbing + Subtitles", "DubbingAndSubtitles"), ("Dubbing Only", "DubbingOnly"), ("Subtitles Only", "SubtitlesOnly") })
            outputMenu.Items.Add(CreateCheckableItem(mode.Item1, null, cfg.DubbingOutputMode == mode.Item2, () => _vm.SetDubbingOutputMode(mode.Item2)));
        dubbingMenu.Items.Add(outputMenu);
        var duckMenu = new MenuItem { Header = "Ducking Level" };
        foreach (var preset in new[] { ("Subtle (-18 dB / 15%)", 15), ("Strong (-28 dB / 4%)", 4), ("Full Mute (0%)", 0), ("None (100%)", 100) })
            duckMenu.Items.Add(CreateCheckableItem(preset.Item1, null, cfg.DubbingDuckLevelPercent == preset.Item2, () => _vm.SetDubbingDuckLevel(preset.Item2)));
        dubbingMenu.Items.Add(duckMenu);
        var voiceMenu = new MenuItem { Header = "Voice" };
        voiceMenu.Items.Add(CreateCheckableItem("Auto (Language Default)", null, string.IsNullOrWhiteSpace(cfg.DubbingVoiceId), () => _vm.SetDubbingVoiceId(string.Empty)));
        foreach (var voice in VoiceCatalog.GetVoicesForBackendAndLanguage(cfg.DubbingBackend, cfg.TranslationTargetLanguage))
            voiceMenu.Items.Add(CreateCheckableItem(voice.DisplayName, null, string.Equals(cfg.DubbingVoiceId, voice.VoiceId, StringComparison.OrdinalIgnoreCase), () => _vm.SetDubbingVoiceId(voice.VoiceId)));
        dubbingMenu.Items.Add(voiceMenu);
        dubbingMenu.Items.Add(new Separator());
        dubbingMenu.Items.Add(new MenuItem { Header = "Pre-dub Next 5 Minutes", Command = _vm.PreDubNextFiveMinutesCommand });
        dubbingMenu.Items.Add(new MenuItem { Header = "Pre-dub All Buffered Cues", Command = _vm.PreDubAllBufferedCommand });
        dubbingMenu.Items.Add(new MenuItem { Header = "Pre-process Full Video for Dubbing", Command = _vm.PreprocessFullVideoCommand });
        dubbingMenu.Items.Add(new MenuItem { Header = "Save Dubbed Video (.mkv/.mp4)...", Command = _vm.MuxDubbedVideoCommand });
        dubbingMenu.Items.Add(new MenuItem { Header = "Export Dubbed Audio...", Command = _vm.ExportDubbedAudioCommand });
        liveMenu.Items.Add(dubbingMenu);
        liveMenu.Items.Add(new Separator());

        liveMenu.Items.Add(CreateCheckableItem(
            "Show Live Transcript Drawer",
            "Ctrl+L",
            _vm.IsTranscriptDrawerOpen,
            () => _vm.ToggleTranscriptDrawerCommand.Execute(null)));
        liveMenu.Items.Add(new Separator());
        liveMenu.Items.Add(CreateCheckableItem(
            "Place Subtitles at Top",
            "Shift+T",
            cfg.SubPositionTop,
            () =>
            {
                bool next = !_vm.ConfigService.GetSnapshot().SubPositionTop;
                _vm.ConfigService.Update(c => { c.SubPositionTop = next; c.SubVerticalPositionPercent = 0; });
                _vm.ShowOsd(next ? "Live Subtitles: Top" : "Live Subtitles: Bottom");
            }));
        liveMenu.Items.Add(CreateCheckableItem(
            "High-Contrast Outline Backing",
            null,
            cfg.SubBackgroundBox,
            () =>
            {
                bool next = !_vm.ConfigService.GetSnapshot().SubBackgroundBox;
                _vm.ConfigService.Update(c => c.SubBackgroundBox = next);
                _vm.ShowOsd(next ? "Subtitle Backing: High Contrast" : "Subtitle Backing: Standard");
            }));
        liveMenu.Items.Add(CreateCheckableItem(
            "Isolate Speech Frequencies (80 Hz - 7.6 kHz)",
            null,
            cfg.TranslationSpeechFilter,
            () =>
            {
                bool next = !_vm.ConfigService.GetSnapshot().TranslationSpeechFilter;
                _vm.ConfigService.Update(c => c.TranslationSpeechFilter = next);
                _vm.ShowOsd(next ? "Speech Filter: On" : "Speech Filter: Off");
            }));
        liveMenu.Items.Add(CreateCheckableItem(
            "Enhanced Voice Clarity Filter (Denoiser)",
            null,
            cfg.TranslationEnhancedAudio,
            () =>
            {
                bool next = !_vm.ConfigService.GetSnapshot().TranslationEnhancedAudio;
                _vm.ConfigService.Update(c => c.TranslationEnhancedAudio = next);
                _vm.ShowOsd(next ? "Enhanced Voice Clarity: On" : "Enhanced Voice Clarity: Off");
            }));
        liveMenu.Items.Add(CreateCheckableItem(
            "Keep Active Across Playlist Videos",
            null,
            cfg.TranslationKeepEnabledAcrossVideos,
            () =>
            {
                bool next = !_vm.ConfigService.GetSnapshot().TranslationKeepEnabledAcrossVideos;
                _vm.ConfigService.Update(c => c.TranslationKeepEnabledAcrossVideos = next);
                _vm.ShowOsd(next ? "Keep Live Translation Across Videos: On" : "Keep Live Translation Across Videos: Off");
            }));

        liveMenu.Items.Add(new Separator());

        var positionMenu = new MenuItem { Header = "Subtitle Position" };
        positionMenu.Items.Add(CreateItem("Move Up (-5%)", null, () => _vm.AdjustSubtitleVerticalPositionPercent(-5)));
        positionMenu.Items.Add(CreateItem("Move Down (+5%)", null, () => _vm.AdjustSubtitleVerticalPositionPercent(5)));
        positionMenu.Items.Add(CreateItem("Move Up (-1%)", null, () => _vm.AdjustSubtitleVerticalPositionPercent(-1)));
        positionMenu.Items.Add(CreateItem("Move Down (+1%)", null, () => _vm.AdjustSubtitleVerticalPositionPercent(1)));
        foreach (var preset in new (string Label, int Percent)[]
        {
            ("1% (Top Edge)", 1), ("10% (Top)", 10), ("25%", 25), ("50% (Middle)", 50),
            ("75%", 75), ("85%", 85), ("92% (Bottom)", 92), ("100% (Bottom Edge)", 100)
        })
        {
            int percent = preset.Percent;
            positionMenu.Items.Add(CreateCheckableItem(preset.Label, null, cfg.SubVerticalPositionPercent == percent,
                () => _vm.SetSubtitleVerticalPositionPercent(percent)));
        }
        positionMenu.Items.Add(CreateItem("Reset to Auto (0)", null, () => _vm.SetSubtitleVerticalPositionPercent(0)));
        positionMenu.Items.Add(new Separator());
        positionMenu.Items.Add(CreateItem("Move Higher (+20 px)", "Alt+Up", () => _vm.AdjustSubtitleVerticalMargin(20)));
        positionMenu.Items.Add(CreateItem("Move Lower (-20 px)", "Alt+Down", () => _vm.AdjustSubtitleVerticalMargin(-20)));
        positionMenu.Items.Add(CreateItem("Reset Default Edge (0 px)", null, () =>
        {
            _vm.ConfigService.Update(c => c.SubMarginVertical = 0);
            _vm.ShowOsd("Subtitle Vertical Offset: 0 px");
        }));
        liveMenu.Items.Add(positionMenu);

        var syncMenu = new MenuItem { Header = "Live Timing Sync" };
        syncMenu.Items.Add(CreateItem("Earlier (-0.2s)", "Alt+Left", () => _vm.AdjustLiveTranslationTimingOffset(-200)));
        syncMenu.Items.Add(CreateItem("Later (+0.2s)", "Alt+Right", () => _vm.AdjustLiveTranslationTimingOffset(200)));
        syncMenu.Items.Add(CreateItem("Reset Sync (0.0s)", null, () =>
        {
            _vm.ConfigService.Update(c => c.TranslationTimingOffsetMs = 0);
            _vm.ShowOsd("Live Subtitle Sync: 0.0s");
        }));
        liveMenu.Items.Add(syncMenu);

        var sizeMenu = new MenuItem { Header = "Subtitle Size" };
        sizeMenu.Items.Add(CreateItem("Smaller (-4 px)", null, () => AdjustLiveFontSize(-4)));
        sizeMenu.Items.Add(CreateItem("Larger (+4 px)", null, () => AdjustLiveFontSize(4)));
        sizeMenu.Items.Add(CreateItem("Auto Default", null, () =>
        {
            _vm.ConfigService.Update(c => c.SubFontSize = 0);
            _vm.ShowOsd("Subtitle Size: Auto");
        }));
        liveMenu.Items.Add(sizeMenu);

        var modelMenu = new MenuItem { Header = "Whisper Model" };
        string modelDir = WhisperModelManager.GetDefaultModelsDirectory();
        foreach (var option in TranslationModelOption.Catalog)
        {
            var isInstalled = File.Exists(Path.Combine(modelDir, option.FileName));
            var isSelected = string.Equals(cfg.TranslationModel, option.FileName, StringComparison.OrdinalIgnoreCase);
            var label = isInstalled ? option.DisplayName : $"{option.DisplayName} (Not installed...)";
            modelMenu.Items.Add(CreateCheckableItem(
                label,
                null,
                isSelected,
                () =>
                {
                    if (!isInstalled)
                    {
                        _vm.OpenSettingsCommand.Execute(null);
                        return;
                    }

                    _vm.ConfigService.Update(c => c.TranslationModel = option.FileName);
                    _vm.ShowOsd($"Whisper Model: {option.DisplayName}");
                }));
        }

        liveMenu.Items.Add(modelMenu);
        return liveMenu;
    }

    private MenuItem BuildSubtitleTrackSubmenu()
    {
        var subMenu = new MenuItem { Header = "Subtitles" };
        subMenu.Items.Add(CreateItem("Load External Subtitle...", null, PromptExternalSubtitle));
        subMenu.Items.Add(CreateItem("Cycle Subtitles", "V", () => _vm.Playback.CycleSubtitlesCommand.Execute(null)));

        var tracks = _vm.Playback.GetSubtitleTracks();
        if (tracks.Count > 0)
        {
            subMenu.Items.Add(new Separator());
            subMenu.Items.Add(CreateCheckableItem("Disable Embedded Subtitles", null, !tracks.Any(static t => t.IsSelected), () =>
            {
                _vm.Playback.SelectSubtitleTrack(0);
                _vm.ShowOsd("Subtitles: Off");
            }));
            foreach (var track in tracks)
            {
                subMenu.Items.Add(CreateCheckableItem(track.DisplayLabel, null, track.IsSelected, () =>
                {
                    _vm.Playback.SelectSubtitleTrack(track.Id);
                    _vm.ShowOsd($"Subtitle: {track.DisplayLabel}");
                }));
            }
        }

        subMenu.Items.Add(new Separator());
        subMenu.Items.Add(CreateItem("Delay +0.1s", null, () =>
        {
            _vm.Playback.IncreaseSubDelayCommand.Execute(null);
            _vm.ShowOsd(string.Create(CultureInfo.InvariantCulture, $"Sub Delay: {_vm.Playback.SubtitleDelay:+0.0;-0.0;0.0}s"));
        }));
        subMenu.Items.Add(CreateItem("Delay -0.1s", null, () =>
        {
            _vm.Playback.DecreaseSubDelayCommand.Execute(null);
            _vm.ShowOsd(string.Create(CultureInfo.InvariantCulture, $"Sub Delay: {_vm.Playback.SubtitleDelay:+0.0;-0.0;0.0}s"));
        }));
        subMenu.Items.Add(CreateItem("Reset Audio & Sub Delays", null, () =>
        {
            _vm.Playback.ResetDelaysCommand.Execute(null);
            _vm.ShowOsd("Delays: Reset (0.0s)");
        }));
        return subMenu;
    }

    private MenuItem BuildAudioTrackSubmenu()
    {
        var audioMenu = new MenuItem { Header = "Audio" };
        audioMenu.Items.Add(CreateItem("Cycle Audio Track", "A", () => _vm.Playback.CycleAudioCommand.Execute(null)));
        audioMenu.Items.Add(CreateCheckableItem(
            "Normalize Quiet Dialogue (dynaudnorm)",
            null,
            _vm.Playback.IsDialogueNormalized,
            () =>
            {
                _vm.Playback.ToggleDialogueNormalizeCommand.Execute(null);
                _vm.ShowOsd(_vm.Playback.IsDialogueNormalized ? "Dialogue Normalize: On" : "Dialogue Normalize: Off");
            }));

        var tracks = _vm.Playback.GetAudioTracks();
        if (tracks.Count > 0)
        {
            audioMenu.Items.Add(new Separator());
            foreach (var track in tracks)
            {
                audioMenu.Items.Add(CreateCheckableItem(track.DisplayLabel, null, track.IsSelected, () =>
                {
                    _vm.Playback.SelectAudioTrack(track.Id);
                    _vm.ShowOsd($"Audio: {track.DisplayLabel}");
                }));
            }
        }

        audioMenu.Items.Add(new Separator());
        audioMenu.Items.Add(CreateItem("Audio Delay +0.1s", null, () =>
        {
            _vm.Playback.IncreaseAudioDelayCommand.Execute(null);
            _vm.ShowOsd(string.Create(CultureInfo.InvariantCulture, $"Audio Delay: {_vm.Playback.AudioDelay:+0.0;-0.0;0.0}s"));
        }));
        audioMenu.Items.Add(CreateItem("Audio Delay -0.1s", null, () =>
        {
            _vm.Playback.DecreaseAudioDelayCommand.Execute(null);
            _vm.ShowOsd(string.Create(CultureInfo.InvariantCulture, $"Audio Delay: {_vm.Playback.AudioDelay:+0.0;-0.0;0.0}s"));
        }));
        return audioMenu;
    }

    private MenuItem BuildVideoTransformSubmenu()
    {
        var videoMenu = new MenuItem { Header = "Video Transform" };
        videoMenu.Items.Add(CreateItem(
            string.Create(CultureInfo.InvariantCulture, $"Rotate 90\u00B0 Clockwise ({_vm.Playback.VideoRotateDegrees}\u00B0)"),
            "Ctrl+R",
            () =>
            {
                _vm.Playback.RotateVideoCommand.Execute(null);
                _vm.ShowOsd($"Rotation: {_vm.Playback.VideoRotateDegrees}\u00B0");
            }));
        videoMenu.Items.Add(CreateCheckableItem(
            "Crop to Fill (Pan & Scan)",
            null,
            _vm.Playback.IsCroppedFill,
            () =>
            {
                _vm.Playback.ToggleCropFillCommand.Execute(null);
                _vm.ShowOsd(_vm.Playback.IsCroppedFill ? "Video Crop: Fill" : "Video Crop: Fit");
            }));
        return videoMenu;
    }

    private MenuItem? BuildOpenFavoriteFolderSubmenu()
    {
        var favorites = _vm.ConfigService.GetSnapshot().FavoriteFolders;
        if (favorites is null)
        {
            return null;
        }

        var openMenu = new MenuItem { Header = "Open Favorite Folder" };
        var added = 0;
        for (var i = 0; i < favorites.Length; i++)
        {
            var folder = favorites[i];
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            {
                continue;
            }

            var slot = i + 1;
            var name = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar));
            var label = string.Create(CultureInfo.InvariantCulture, $"[{slot}] {(string.IsNullOrWhiteSpace(name) ? folder : name)}");
            openMenu.Items.Add(CreateItem(label, null, () => _ = _vm.OpenFolderAsync(folder)));
            added++;
        }

        return added > 0 ? openMenu : null;
    }

    private MenuItem BuildPlaybackSpeedSubmenu()
    {
        var speedMenu = new MenuItem { Header = "Playback Speed" };
        double currentSpeed = _vm.Playback.Speed;
        foreach (double rate in new[] { 0.5, 0.75, 1.0, 1.25, 1.5, 2.0, 3.0 })
        {
            var label = string.Create(CultureInfo.InvariantCulture, $"{rate:0.##}x");
            speedMenu.Items.Add(CreateCheckableItem(
                label,
                Math.Abs(rate - 1.0) < 0.01 ? "Backspace" : null,
                Math.Abs(currentSpeed - rate) < 0.02,
                () =>
                {
                    _vm.Playback.SetSpeed(rate);
                    _vm.ShowOsd($"Speed: {label}");
                }));
        }

        return speedMenu;
    }

    private void AdjustLiveFontSize(int delta)
    {
        var cfg = _vm.ConfigService.GetSnapshot();
        int baseSize = cfg.SubFontSize > 0 ? cfg.SubFontSize : 40;
        int next = Math.Clamp(baseSize + delta, 18, 96);
        _vm.ConfigService.Update(c => c.SubFontSize = next);
        _vm.ShowOsd(string.Create(CultureInfo.InvariantCulture, $"Subtitle Size: {next} px"));
    }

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

    private static MenuItem CreateCheckableItem(string header, string? shortcutText, bool isChecked, Action onClick)
    {
        var item = new MenuItem
        {
            Header = header,
            InputGestureText = shortcutText ?? string.Empty,
            IsCheckable = true,
            IsChecked = isChecked
        };
        item.Click += (_, _) => onClick();
        return item;
    }
}
