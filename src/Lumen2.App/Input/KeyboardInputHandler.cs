using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Input;
using Lumen2.App.ViewModels;
using Lumen2.App.Views;

namespace Lumen2.App.Input;

/// <summary>Routes keyboard shortcuts and photo/video navigation keys cleanly through <see cref="MainViewModel"/>.</summary>
public sealed class KeyboardInputHandler
{
    private readonly MainViewModel _vm;
    private readonly Func<PhotoViewer?>? _photoViewerProvider;
    private readonly Func<PdfViewer?>? _pdfViewerProvider;

    /// <summary>Creates a keyboard shortcut router for <paramref name="viewModel"/>.</summary>
    public KeyboardInputHandler(
        MainViewModel viewModel,
        Func<PhotoViewer?>? photoViewerProvider = null,
        Func<PdfViewer?>? pdfViewerProvider = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _vm = viewModel;
        _photoViewerProvider = photoViewerProvider;
        _pdfViewerProvider = pdfViewerProvider;
    }

    /// <summary>Handles WPF KeyDown events from the main window or fullscreen overlay.</summary>
    public void OnKeyDown(object sender, KeyEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var focused = Keyboard.FocusedElement as DependencyObject;
        var isTextFocused = focused is TextBoxBase or PasswordBox or ComboBoxItem ||
            focused is ComboBox { IsDropDownOpen: true };
        var isPlaylistFocused = focused is ListBox or ListBoxItem || FindVisualParent<ListBox>(focused) is not null;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (HandleKey(key, Keyboard.Modifiers, isTextFocused, isPlaylistFocused))
        {
            e.Handled = true;
        }
    }

    /// <summary>Processes a key gesture deterministically (testable without an active Win32 focus loop).</summary>
    public bool HandleKey(Key key, ModifierKeys modifiers, bool isTextInputFocused = false, bool isPlaylistFocused = false)
    {
        if (isTextInputFocused)
        {
            if (key == Key.Escape && !string.IsNullOrEmpty(_vm.Playlist.SearchText))
            {
                _vm.Playlist.SearchText = string.Empty;
                return true;
            }

            return key == Key.Escape;
        }

        if (isPlaylistFocused && HandlePlaylistKey(key))
        {
            return true;
        }

        if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            if (key == Key.D)
            {
                _vm.OpenSubDubStudioCommand.Execute(null);
                return true;
            }

            if (key == Key.O)
            {
                _vm.OpenFileCommand.Execute(null);
                return true;
            }

            if (key == Key.L)
            {
                _vm.LoadPlaylistCommand.Execute(null);
                return true;
            }
        }

        if (modifiers == ModifierKeys.Control)
        {
            return HandleControlShortcut(key);
        }

        if (modifiers == ModifierKeys.Alt)
        {
            return HandleAltShortcut(key);
        }

        if (modifiers is not (ModifierKeys.None or ModifierKeys.Shift))
        {
            return false;
        }

        if (modifiers == ModifierKeys.None && TryGetFavoriteSlot(key, out var slot))
        {
            _ = _vm.Playlist.MoveToFavoriteSlotAsync(slot);
            return true;
        }

        return HandleUnmodifiedKey(key, modifiers);
    }

    private bool HandlePlaylistKey(Key key)
    {
        if (key is Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown)
        {
            return false; // Let ListBox's native selector/navigation handle these keys.
        }

        var row = _vm.Playlist.SelectedItem;
        if (row is null)
        {
            return false;
        }

        if (key == Key.Enter)
        {
            if (row.IsGroupHeader)
            {
                row.ToggleExpandCommand?.Execute(null);
            }
            else if (row.Item is not null)
            {
                _vm.Playlist.PlayItem(row.Item);
            }

            return true;
        }

        if (row.IsGroupHeader && key is (Key.Left or Key.Right))
        {
            row.ToggleExpandCommand?.Execute(null);
            return true;
        }

        return false;
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child is not null)
        {
            child = VisualTreeHelper.GetParent(child);
            if (child is T match)
            {
                return match;
            }
        }

        return null;
    }

    private bool HandleAltShortcut(Key key)
    {
        switch (key)
        {
            case Key.Enter:
                _vm.ToggleFullscreenCommand.Execute(null);
                return true;
            case Key.Left:
                _vm.AdjustLiveTranslationTimingOffset(-200);
                return true;
            case Key.Right:
                _vm.AdjustLiveTranslationTimingOffset(200);
                return true;
            case Key.Up:
                _vm.AdjustSubtitleVerticalMargin(20);
                return true;
            case Key.Down:
                _vm.AdjustSubtitleVerticalMargin(-20);
                return true;
            case Key.D0:
                _vm.ResetLiveTranslationTimingOffset();
                return true;
            case Key.OemPlus:
                _vm.AdjustLiveTranslationFontSize(2);
                return true;
            case Key.OemMinus:
                _vm.AdjustLiveTranslationFontSize(-2);
                return true;
            default:
                return false;
        }
    }

    private bool HandleControlShortcut(Key key)
    {
        switch (key)
        {
            case Key.Z:
                _vm.Playlist.ExecuteUndo();
                return true;
            case Key.J:
                _vm.Playlist.LocatePlayingCommand.Execute(null);
                return true;
            case Key.O:
                _vm.OpenFolderCommand.Execute(null);
                return true;
            case Key.U:
                _vm.OpenUrlCommand.Execute(null);
                return true;
            case Key.S:
                _vm.SavePlaylistCommand.Execute(null);
                return true;
            case Key.Delete:
                _vm.Playlist.RemoveSelected();
                return true;
            case Key.L:
                _vm.ToggleTranscriptDrawerCommand.Execute(null);
                return true;
            case Key.R:
                _vm.Playback.RotateVideoCommand.Execute(null);
                _vm.ShowOsd($"Rotation: {_vm.Playback.VideoRotateDegrees}\u00B0");
                return true;
            case Key.OemComma:
                _vm.OpenSettingsCommand.Execute(null);
                return true;
            case Key.Left:
                _vm.Playback.SeekRelative(-30);
                return true;
            case Key.Right:
                _vm.Playback.SeekRelative(30);
                return true;
            default:
                return false;
        }
    }

    private bool HandleUnmodifiedKey(Key key, ModifierKeys modifiers)
    {
        var cfg = _vm.ConfigService.GetSnapshot();
        var photoViewer = _photoViewerProvider?.Invoke();
        var pdfViewer = _pdfViewerProvider?.Invoke();

        switch (key)
        {
            case Key.T:
                if (modifiers == ModifierKeys.Shift)
                {
                    bool nextTop = !cfg.SubPositionTop;
                    _vm.ConfigService.Update(c => c.SubPositionTop = nextTop);
                    _vm.ShowOsd(nextTop ? "Live Subtitles: Top" : "Live Subtitles: Bottom");
                }
                else
                {
                    _vm.ToggleLiveTranslationCommand.Execute(null);
                }

                return true;
            case Key.Space:
            case Key.K:
                if (_vm.IsPhotoMode)
                {
                    return photoViewer?.ToggleAnimationPlayPause() == true;
                }

                if (_vm.IsPdfMode && key == Key.Space)
                {
                    if (modifiers == ModifierKeys.Shift)
                    {
                        pdfViewer?.PreviousPage();
                    }
                    else
                    {
                        pdfViewer?.NextPage();
                    }

                    return true;
                }

                _vm.TogglePlayPauseCommand.Execute(null);
                return true;
            case Key.S:
                _vm.StopCommand.Execute(null);
                return true;
            case Key.Escape:
                if (_vm.IsFullscreen)
                {
                    _vm.IsFullscreen = false;
                }
                else if (_vm.IsThumbnailGridVisible)
                {
                    _vm.IsThumbnailGridVisible = false;
                }
                else
                {
                    _vm.StopCommand.Execute(null);
                }

                return true;
            case Key.Left:
                if (_vm.IsPhotoMode)
                {
                    _vm.PreviousCommand.Execute(null);
                }
                else if (_vm.IsPdfMode)
                {
                    pdfViewer?.PreviousPage();
                }
                else
                {
                    _vm.Playback.SeekRelative(modifiers == ModifierKeys.Shift ? -1 : -cfg.SeekSeconds);
                }

                return true;
            case Key.Right:
                if (_vm.IsPhotoMode)
                {
                    _vm.NextCommand.Execute(null);
                }
                else if (_vm.IsPdfMode)
                {
                    pdfViewer?.NextPage();
                }
                else
                {
                    _vm.Playback.SeekRelative(modifiers == ModifierKeys.Shift ? 1 : cfg.SeekSeconds);
                }

                return true;
            case Key.Up:
                if (_vm.IsPhotoMode)
                {
                    photoViewer?.ZoomIn();
                }
                else if (_vm.IsPdfMode)
                {
                    pdfViewer?.ZoomIn();
                }
                else
                {
                    _vm.Playback.AdjustVolume(cfg.VolumeStep);
                }

                return true;
            case Key.Down:
                if (_vm.IsPhotoMode)
                {
                    photoViewer?.ZoomOut();
                }
                else if (_vm.IsPdfMode)
                {
                    pdfViewer?.ZoomOut();
                }
                else
                {
                    _vm.Playback.AdjustVolume(-cfg.VolumeStep);
                }

                return true;
            case Key.OemPlus:
            case Key.Add:
                if (_vm.IsPhotoMode)
                {
                    photoViewer?.ZoomIn();
                    return true;
                }

                if (_vm.IsPdfMode)
                {
                    pdfViewer?.ZoomIn();
                    return true;
                }

                return false;
            case Key.OemMinus:
            case Key.Subtract:
                if (_vm.IsPhotoMode)
                {
                    photoViewer?.ZoomOut();
                    return true;
                }

                if (_vm.IsPdfMode)
                {
                    pdfViewer?.ZoomOut();
                    return true;
                }

                return false;
            case Key.Home when _vm.IsPdfMode:
                pdfViewer?.GoToPage(0);
                return true;
            case Key.End when _vm.IsPdfMode:
                if (pdfViewer is { PageCount: > 0 })
                {
                    pdfViewer.GoToPage(pdfViewer.PageCount - 1);
                }

                return true;
            case Key.M:
                _vm.Playback.ToggleMuteCommand.Execute(null);
                return true;
            case Key.F:
            case Key.F11:
                _vm.ToggleFullscreenCommand.Execute(null);
                return true;
            case Key.B:
                _vm.ToggleSidebarCommand.Execute(null);
                return true;
            case Key.L:
                _vm.TogglePlaylistCommand.Execute(null);
                return true;
            case Key.G:
                _vm.ToggleThumbnailGridCommand.Execute(null);
                return true;
            case Key.N:
                _vm.NextCommand.Execute(null);
                return true;
            case Key.PageDown:
                if (_vm.IsPdfMode)
                {
                    pdfViewer?.NextPage();
                }
                else
                {
                    _vm.NextCommand.Execute(null);
                }

                return true;
            case Key.P:
                _vm.PreviousCommand.Execute(null);
                return true;
            case Key.PageUp:
                if (_vm.IsPdfMode)
                {
                    pdfViewer?.PreviousPage();
                }
                else
                {
                    _vm.PreviousCommand.Execute(null);
                }

                return true;
            case Key.V:
                _vm.Playback.CycleSubtitlesCommand.Execute(null);
                return true;
            case Key.A:
                _vm.Playback.CycleAudioCommand.Execute(null);
                return true;
            case Key.OemOpenBrackets:
                _vm.Playback.StepSpeedDown();
                _vm.ShowOsd($"Speed: {_vm.Playback.SpeedText}");
                return true;
            case Key.OemCloseBrackets:
                _vm.Playback.CycleSpeedCommand.Execute(null);
                _vm.ShowOsd($"Speed: {_vm.Playback.SpeedText}");
                return true;
            case Key.Back:
                _vm.Playback.ResetSpeedCommand.Execute(null);
                _vm.ShowOsd($"Speed: {_vm.Playback.SpeedText}");
                return true;
            case Key.OemPeriod:
                _vm.Playback.StepForwardCommand.Execute(null);
                return true;
            case Key.OemComma:
                _vm.Playback.StepBackwardCommand.Execute(null);
                return true;
            case Key.R:
                if (_vm.IsPhotoMode)
                {
                    photoViewer?.RotateClockwise();
                    return true;
                }

                if (_vm.IsPdfMode)
                {
                    pdfViewer?.RotateClockwise();
                    return true;
                }

                return false;
            case Key.D0:
            case Key.NumPad0:
                if (_vm.IsPhotoMode)
                {
                    photoViewer?.ResetZoom();
                    return true;
                }

                if (_vm.IsPdfMode)
                {
                    pdfViewer?.ResetZoom();
                    return true;
                }

                return false;
            case Key.I:
                _vm.ShowMediaInfoCommand.Execute(null);
                return true;
            case Key.F1:
                _vm.ShowShortcutsCommand.Execute(null);
                return true;
            case Key.OemQuestion when modifiers == ModifierKeys.Shift:
                _vm.ShowShortcutsCommand.Execute(null);
                return true;
            case Key.Delete:
                if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
                {
                    _vm.Playlist.RemoveSelected();
                    return true;
                }
                RecycleTargetSelection();
                return true;
            default:
                return false;
        }
    }

    private void RecycleTargetSelection()
    {
        var selected = _vm.Playlist.Items
            .Where(r => r.IsSelected && !r.IsGroupHeader)
            .Select(r => r.FilePath)
            .ToList();

        if (selected.Count == 0 && _vm.CurrentMediaItem is { } active && !string.IsNullOrWhiteSpace(active.FilePath))
        {
            selected.Add(active.FilePath);
        }

        if (selected.Count > 0)
        {
            _ = _vm.Playlist.RecyclePathsAsync(selected);
        }
    }

    internal static bool TryGetFavoriteSlot(Key key, out int slotNumber)
    {
        slotNumber = key switch
        {
            >= Key.D1 and <= Key.D9 => (key - Key.D1) + 1,
            >= Key.NumPad1 and <= Key.NumPad9 => (key - Key.NumPad1) + 1,
            _ => 0
        };
        return slotNumber is >= 1 and <= 9;
    }
}
