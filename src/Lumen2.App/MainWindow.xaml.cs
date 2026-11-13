using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using Lumen2.App.Helpers;
using Lumen2.App.Input;
using Lumen2.App.Services;
using Lumen2.App.ViewModels;
using Lumen2.App.Views;
using Lumen2.Core.Models;
using Lumen2.Services;
using Lumen2.Translation;

namespace Lumen2.App;

/// <summary>Primary pure-WPF application window integrating sidebar, playback stage, photo viewer, thumbnail grid, and playlist.</summary>
public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly ImageCacheService _imageCache;
    private readonly WhisperModelManager _modelManager;
    private readonly GpuService _gpuService;
    private readonly MediaProbeService _probeService;
    private readonly KeyboardInputHandler _keyboardHandler;
    private readonly ContextMenuHandler _contextMenuHandler;
    private readonly WindowInteropHandler _interopHandler;
    private readonly DragDropHandler _dragDropHandler;

    private WindowState _preFullscreenState = WindowState.Normal;
    private WindowStyle _preFullscreenStyle = WindowStyle.SingleBorderWindow;
    private ResizeMode _preFullscreenResizeMode = ResizeMode.CanResize;
    private Rect _preMiniBounds = new(100, 100, 1280, 720);
    private Window? _floatingFullscreenBar;
    private DateTime _lastPreviewUtc = DateTime.MinValue;
    private bool _windowCleanedUp;

    /// <summary>Initializes the main window with DI-provided ViewModels and services.</summary>
    public MainWindow(
        MainViewModel viewModel,
        ImageCacheService imageCache,
        WhisperModelManager modelManager,
        GpuService gpuService,
        MediaProbeService probeService)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(imageCache);
        ArgumentNullException.ThrowIfNull(modelManager);
        ArgumentNullException.ThrowIfNull(gpuService);
        ArgumentNullException.ThrowIfNull(probeService);

        _vm = viewModel;
        _imageCache = imageCache;
        _modelManager = modelManager;
        _gpuService = gpuService;
        _probeService = probeService;

        DataContext = _vm;
        InitializeComponent();

        _keyboardHandler = new KeyboardInputHandler(_vm, () => PhotoViewerControl);
        _contextMenuHandler = new ContextMenuHandler(_vm);
        _interopHandler = new WindowInteropHandler(_vm);
        _dragDropHandler = new DragDropHandler(_vm);

        _interopHandler.Attach(this);
        _dragDropHandler.Attach(this);

        RestoreWindowGeometry();
        WireEvents();
    }

    private void RestoreWindowGeometry()
    {
        var cfg = _vm.ConfigService.GetSnapshot();
        if (cfg.WindowWidth >= 640 && cfg.WindowHeight >= 400)
        {
            Width = cfg.WindowWidth;
            Height = cfg.WindowHeight;
        }

        if (!double.IsNaN(cfg.WindowLeft) && !double.IsNaN(cfg.WindowTop) &&
            cfg.WindowLeft >= -2000 && cfg.WindowTop >= -2000)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = cfg.WindowLeft;
            Top = cfg.WindowTop;
        }

        if (cfg.FolderTreeWidth >= 100)
        {
            SidebarColumn.Width = new GridLength(cfg.FolderTreeWidth);
        }

        if (cfg.PlaylistWidth >= 140)
        {
            PlaylistColumn.Width = new GridLength(cfg.PlaylistWidth);
        }
    }

    private void WireEvents()
    {
        SidebarFolderTree.ItemContextMenuRequested += (folder, target) =>
        {
            var menu = _contextMenuHandler.BuildFolderContextMenu(folder);
            menu.PlacementTarget = target;
            menu.IsOpen = true;
        };

        ThumbnailGridControl.SetImageCache(_imageCache);
        ThumbnailGridControl.ItemActivated += card => _vm.Playlist.PlayItem(card.Item);

        PhotoViewerControl.PreviousRequested += () => _vm.PlayPrevious();
        PhotoViewerControl.NextRequested += () => _vm.PlayNext();
        PhotoViewerControl.StripImageSelected += path =>
        {
            var idx = _vm.Playlist.FindIndexByPath(path);
            if (idx >= 0)
            {
                _vm.Playlist.PlayAt(idx);
            }
        };

        _vm.PhotoLoadRequested += (path, siblings) =>
        {
            PhotoViewerControl.SetImageStrip(siblings, path);
            PhotoViewerControl.LoadImage(path);
        };
        _vm.PhotoCleared += () => PhotoViewerControl.Clear();
        _vm.ThumbnailGridRefreshRequested += () =>
            ThumbnailGridControl.SetItems(_vm.Playlist.Model.Items, _vm.CurrentMediaItem?.FilePath);
        _vm.PlayingPathChanged += path =>
        {
            if (_vm.IsVideoSurfaceVisible)
            {
                EnsureVideoHostInitialized();
            }

            ThumbnailGridControl.SetPlayingPath(path);
        };

        _vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.IsAlwaysOnTop))
            {
                Topmost = _vm.IsAlwaysOnTop;
            }
        };

        _vm.FullscreenChanged += ApplyFullscreenState;
        _vm.MiniPlayerChanged += ApplyMiniPlayerState;
        _vm.SettingsRequested += OpenSettingsDialog;
        _vm.MediaInfoRequested += OpenMediaInfoDialog;
        _vm.OpenUrlRequested += OpenUrlDialog;

        VideoHostBorder.IsVisibleChanged += (_, _) =>
        {
            if (VideoHostBorder.IsVisible)
            {
                EnsureVideoHostInitialized();
            }
        };
    }

    private void EnsureVideoHostInitialized()
    {
        if (_vm.Playback.IsInitialized)
        {
            return;
        }

        VideoHostBorder.UpdateLayout();
        if (VideoHost.VideoHwnd != IntPtr.Zero)
        {
            _vm.Playback.Initialize((long)VideoHost.VideoHwnd);
        }
    }

    private void ApplyFullscreenState(bool enable)
    {
        if (enable)
        {
            _preFullscreenState = WindowState;
            _preFullscreenStyle = WindowStyle;
            _preFullscreenResizeMode = ResizeMode;

            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            ShowFloatingFullscreenControls();
        }
        else
        {
            HideFloatingFullscreenControls();
            ResizeMode = _preFullscreenResizeMode;
            WindowStyle = _preFullscreenStyle;
            WindowState = _preFullscreenState;
        }
    }

    private void ApplyMiniPlayerState(bool enable)
    {
        if (enable)
        {
            _preMiniBounds = new Rect(Left, Top, Width, Height);
            Width = 480;
            Height = 320;
            Topmost = true;
        }
        else
        {
            Topmost = _vm.IsAlwaysOnTop;
            Left = _preMiniBounds.Left;
            Top = _preMiniBounds.Top;
            Width = _preMiniBounds.Width;
            Height = _preMiniBounds.Height;
        }
    }

    private void ShowFloatingFullscreenControls()
    {
        if (_floatingFullscreenBar is null)
        {
            _floatingFullscreenBar = BuildFloatingControlWindow();
        }

        var workWidth = SystemParameters.PrimaryScreenWidth;
        var workHeight = SystemParameters.PrimaryScreenHeight;
        _floatingFullscreenBar.Left = (workWidth - _floatingFullscreenBar.Width) / 2.0;
        _floatingFullscreenBar.Top = workHeight - _floatingFullscreenBar.Height - 28;
        _floatingFullscreenBar.Show();
    }

    private void HideFloatingFullscreenControls()
    {
        _floatingFullscreenBar?.Hide();
    }

    private Window BuildFloatingControlWindow()
    {
        var bar = new Window
        {
            Owner = this,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = true,
            Width = 680,
            Height = 62,
            Background = (System.Windows.Media.Brush)FindResource("BgSecondaryBrush"),
            Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush"),
            DataContext = _vm
        };

        var panel = new Border
        {
            BorderBrush = (System.Windows.Media.Brush)FindResource("BorderSubtleBrush"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8, 12, 8)
        };

        var row = new DockPanel { LastChildFill = true };
        var leftButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        leftButtons.Children.Add(CreateBarButton("\uE892", _vm.PreviousCommand, "Previous (P)"));
        leftButtons.Children.Add(CreateBarButton("\uE768", _vm.TogglePlayPauseCommand, "Play / Pause (Space)"));
        leftButtons.Children.Add(CreateBarButton("\uE71A", _vm.StopCommand, "Stop (S)"));
        leftButtons.Children.Add(CreateBarButton("\uE893", _vm.NextCommand, "Next (N)"));
        DockPanel.SetDock(leftButtons, Dock.Left);
        row.Children.Add(leftButtons);

        var rightButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var translateToggle = new ToggleButton
        {
            Content = "ZH\u2192EN",
            Command = _vm.ToggleLiveTranslationCommand,
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(6, 0, 6, 0),
            ToolTip = "Live Translate (T)"
        };
        translateToggle.SetBinding(ToggleButton.IsCheckedProperty, new Binding(nameof(MainViewModel.IsLiveTranslationEnabled))
        {
            Mode = BindingMode.OneWay
        });
        rightButtons.Children.Add(translateToggle);
        rightButtons.Children.Add(CreateBarButton("\uE73F", _vm.ToggleFullscreenCommand, "Exit Fullscreen (Esc / F)"));
        DockPanel.SetDock(rightButtons, Dock.Right);
        row.Children.Add(rightButtons);

        var slider = new Slider
        {
            Minimum = 0,
            Margin = new Thickness(12, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        slider.SetBinding(RangeBase.MaximumProperty, new Binding("Playback.Duration") { Mode = BindingMode.OneWay });
        slider.SetBinding(RangeBase.ValueProperty, new Binding("Playback.Position") { Mode = BindingMode.TwoWay });
        row.Children.Add(slider);

        panel.Child = row;
        bar.Content = panel;
        bar.PreviewKeyDown += _keyboardHandler.OnKeyDown;
        return bar;
    }

    private Button CreateBarButton(string iconGlyph, ICommand command, string toolTip) => new()
    {
        Style = (Style)FindResource("IconButtonStyle"),
        Content = iconGlyph,
        Command = command,
        ToolTip = toolTip,
        Margin = new Thickness(0, 0, 2, 0)
    };

    private void OpenSettingsDialog()
    {
        using var settingsVm = new SettingsViewModel(_vm.ConfigService, _modelManager, _gpuService);
        var window = new SettingsWindow(settingsVm) { Owner = this };
        window.ShowDialog();
    }

    private void OpenMediaInfoDialog(PlaylistItem item)
    {
        var vm = new MediaInfoViewModel(item, _probeService);
        var window = new MediaInfoWindow(vm) { Owner = this };
        window.ShowDialog();
    }

    private void OpenUrlDialog()
    {
        var dialog = new OpenUrlWindow { Owner = this };
        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.EnteredUrl))
        {
            _ = _vm.OpenStreamUrlAsync(dialog.EnteredUrl);
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e) => _keyboardHandler.OnKeyDown(sender, e);

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_vm.IsFullscreen && !_vm.IsMiniPlayer && WindowState == WindowState.Normal)
        {
            _vm.ConfigService.Update(cfg =>
            {
                cfg.WindowLeft = Left;
                cfg.WindowTop = Top;
                cfg.WindowWidth = Width;
                cfg.WindowHeight = Height;
                cfg.FolderTreeWidth = SidebarColumn.ActualWidth > 40 ? SidebarColumn.ActualWidth : cfg.FolderTreeWidth;
                cfg.PlaylistWidth = PlaylistColumn.ActualWidth > 40 ? PlaylistColumn.ActualWidth : cfg.PlaylistWidth;
            });
        }

        CleanupWindowResources();
    }

    /// <inheritdoc />
    protected override void OnClosed(EventArgs e)
    {
        CleanupWindowResources();
        base.OnClosed(e);
    }

    private void CleanupWindowResources()
    {
        if (_windowCleanedUp)
        {
            return;
        }

        _windowCleanedUp = true;
        _floatingFullscreenBar?.Close();
        _floatingFullscreenBar = null;
        _interopHandler.Dispose();
        _vm.Dispose();
    }

    private void StageGrid_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        var menu = _contextMenuHandler.BuildVideoContextMenu();
        menu.PlacementTarget = StageGrid;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void PlaylistListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (PlaylistListBox.SelectedItem is PlaylistItemViewModel { IsGroupHeader: false, Item: not null } row)
        {
            _vm.Playlist.PlayItem(row.Item);
        }
    }

    private void PlaylistListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        foreach (var item in e.AddedItems.OfType<PlaylistItemViewModel>())
        {
            item.IsSelected = true;
        }

        foreach (var item in e.RemovedItems.OfType<PlaylistItemViewModel>())
        {
            item.IsSelected = false;
        }
    }

    private void PlaylistListBox_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        var selectedPaths = PlaylistListBox.SelectedItems
            .OfType<PlaylistItemViewModel>()
            .Where(r => !r.IsGroupHeader && !string.IsNullOrWhiteSpace(r.FilePath))
            .Select(r => r.FilePath)
            .ToList();

        var menu = _contextMenuHandler.BuildPlaylistContextMenu(selectedPaths);
        menu.PlacementTarget = PlaylistListBox;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void SeekSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) =>
        _vm.Playback.BeginSeekDrag();

    private void SeekSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) =>
        _vm.Playback.EndSeekDrag(SeekSlider.Value);

    private async void SeekSlider_MouseMove(object sender, MouseEventArgs e)
    {
        var duration = _vm.Playback.Duration;
        if (duration <= 0 || SeekSlider.ActualWidth <= 0 || !_vm.IsVideoSurfaceVisible)
        {
            SeekPreviewPopup.IsOpen = false;
            return;
        }

        var pos = e.GetPosition(SeekSlider);
        var ratio = Math.Clamp(pos.X / SeekSlider.ActualWidth, 0d, 1d);
        var targetSeconds = ratio * duration;

        SeekPreviewPopup.HorizontalOffset = Math.Clamp(pos.X - 86, 0, Math.Max(0, SeekSlider.ActualWidth - 172));
        SeekPreviewTimeText.Text = DisplayFormatHelper.FormatDuration(targetSeconds);
        SeekPreviewPopup.IsOpen = true;

        var now = DateTime.UtcNow;
        if ((now - _lastPreviewUtc).TotalMilliseconds < 180)
        {
            return;
        }

        _lastPreviewUtc = now;
        var bmp = await _vm.GetSeekPreviewBitmapAsync(targetSeconds).ConfigureAwait(true);
        if (bmp is not null && SeekPreviewPopup.IsOpen)
        {
            SeekPreviewImage.Source = bmp;
        }
    }

    private void SeekSlider_MouseLeave(object sender, MouseEventArgs e) =>
        SeekPreviewPopup.IsOpen = false;
}
