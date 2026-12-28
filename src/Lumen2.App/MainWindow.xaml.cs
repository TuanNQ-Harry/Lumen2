using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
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
    private Rect _preFullscreenBounds = new(100, 100, 1280, 720);
    private Rect _preMiniBounds = new(100, 100, 1280, 720);
    private double _savedSidebarWidth = 210;
    private double _savedPlaylistWidth = 300;
    private Window? _floatingFullscreenBar;
    private SubDubStudioWindow? _studioWindow;
    private System.Windows.Threading.DispatcherTimer? _fullscreenHideTimer;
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

        _keyboardHandler = new KeyboardInputHandler(_vm, () => PhotoViewerControl, () => PdfViewerControl);
        _contextMenuHandler = new ContextMenuHandler(_vm);
        _interopHandler = new WindowInteropHandler(_vm, paths => _ = _dragDropHandler!.HandleDroppedPathsSafeAsync(paths));
        _dragDropHandler = new DragDropHandler(_vm, () => _interopHandler.IsRecentNativeDrop());

        _interopHandler.Attach(this);
        _dragDropHandler.Attach(this);
        VideoHost.FilesDropped += paths =>
        {
            _interopHandler.NotifyNativeDropHandled();
            _ = _dragDropHandler.HandleDroppedPathsSafeAsync(paths);
        };
        VideoHost.MouseWheelScrolled += OnVideoSurfaceWheel;
        VideoHost.PointerMoved += OnFullscreenPointerActivity;
        VideoHost.DoubleClicked += () => _vm.ToggleFullscreenCommand.Execute(null);
        VideoHost.RightClicked += () =>
        {
            var menu = _contextMenuHandler.BuildVideoContextMenu();
            menu.PlacementTarget = VideoHostBorder;
            menu.IsOpen = true;
        };
        PreviewMouseMove += (_, _) => OnFullscreenPointerActivity();
        VideoHost.XButtonPressed += button =>
        {
            if (button == 1)
            {
                _vm.PlayPrevious();
            }
            else if (button == 2)
            {
                _vm.PlayNext();
            }
        };

        RestoreWindowGeometry();
        WireEvents();
    }

    private void RestoreWindowGeometry()
    {
        var cfg = _vm.ConfigService.GetSnapshot();
        double vLeft = SystemParameters.VirtualScreenLeft;
        double vTop = SystemParameters.VirtualScreenTop;
        double vWidth = SystemParameters.VirtualScreenWidth;
        double vHeight = SystemParameters.VirtualScreenHeight;

        if (cfg.WindowWidth >= 640 && cfg.WindowHeight >= 400)
        {
            Width = vWidth >= 640 ? Math.Clamp(cfg.WindowWidth, 640, vWidth) : cfg.WindowWidth;
            Height = vHeight >= 400 ? Math.Clamp(cfg.WindowHeight, 400, vHeight) : cfg.WindowHeight;
        }

        if (!double.IsNaN(cfg.WindowLeft) && !double.IsNaN(cfg.WindowTop) &&
            double.IsFinite(cfg.WindowLeft) && double.IsFinite(cfg.WindowTop))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            if (vWidth >= 640 && vHeight >= 400)
            {
                double maxLeft = Math.Max(vLeft, vLeft + vWidth - Math.Max(200, Math.Min(Width, vWidth)));
                double maxTop = Math.Max(vTop, vTop + vHeight - Math.Max(120, Math.Min(Height, vHeight)));
                Left = Math.Clamp(cfg.WindowLeft, vLeft, maxLeft);
                Top = Math.Clamp(cfg.WindowTop, vTop, maxTop);
            }
            else
            {
                Left = cfg.WindowLeft;
                Top = cfg.WindowTop;
            }
        }

        _savedSidebarWidth = cfg.FolderTreeWidth >= 100 ? cfg.FolderTreeWidth : 210;
        _savedPlaylistWidth = cfg.PlaylistWidth >= 140 ? cfg.PlaylistWidth : 300;
        SyncDrawerColumnWidths();
    }

    private void WireEvents()
    {
        _vm.Playlist.ScrollToRowRequested += item => Dispatcher.BeginInvoke(() =>
        {
            var row = _vm.Playlist.Items.FirstOrDefault(r => !r.IsGroupHeader && string.Equals(r.FilePath, item.FilePath, StringComparison.OrdinalIgnoreCase));
            if (row is not null) PlaylistListBox.ScrollIntoView(row);
        });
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

        PdfViewerControl.PreviousFileRequested += () => _vm.PlayPrevious();
        PdfViewerControl.NextFileRequested += () => _vm.PlayNext();

        _vm.PhotoLoadRequested += (path, siblings) =>
        {
            PhotoViewerControl.SetImageStrip(siblings, path);
            PhotoViewerControl.LoadImage(path);
        };
        _vm.PhotoCleared += () => PhotoViewerControl.Clear();
        _vm.PdfLoadRequested += path => PdfViewerControl.LoadPdf(path);
        _vm.PdfCleared += () => PdfViewerControl.Clear();
        _vm.ThumbnailGridRefreshRequested += () =>
        {
            if (_vm.IsThumbnailGridVisible)
            {
                _thumbnailGridNeedsSync = false;
                ThumbnailGridControl.SetItems(_vm.Playlist.VisibleMediaItems, _vm.CurrentMediaItem?.FilePath);
            }
            else
            {
                _thumbnailGridNeedsSync = true;
            }
        };
        _vm.PlayingPathChanged += path =>
        {
            if (_vm.IsVideoSurfaceVisible)
            {
                EnsureVideoHostInitialized();
            }

            if (_vm.IsThumbnailGridVisible)
            {
                ThumbnailGridControl.SetPlayingPath(path);
            }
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
        _vm.PropertyChanged += OnMainViewModelPropertyChanged;
        _vm.SettingsRequested += OpenSettingsDialog;
        _vm.SubDubStudioRequested += OpenSubDubStudioWindow;
        _vm.ShortcutsRequested += OpenShortcutsDialog;
        _vm.LoadPlaylistRequested += OpenLoadPlaylistDialog;
        _vm.SavePlaylistRequested += OpenSavePlaylistDialog;
        _vm.MediaInfoRequested += OpenMediaInfoDialog;
        _vm.OpenUrlRequested += OpenUrlDialog;
        _vm.RequestMuxDubbedVideo += OnRequestMuxDubbedVideo;

        _fullscreenHideTimer = new System.Windows.Threading.DispatcherTimer(
            TimeSpan.FromSeconds(2.5),
            System.Windows.Threading.DispatcherPriority.Background,
            (_, _) =>
            {
                if (_vm.IsFullscreen && _floatingFullscreenBar is not { IsMouseOver: true })
                {
                    _fullscreenHideTimer?.Stop();
                    HideFloatingFullscreenControls();
                    HideCursorInFullscreen();
                }
            },
            Dispatcher);
        _fullscreenHideTimer.Stop();

        VideoHostBorder.IsVisibleChanged += (_, _) =>
        {
            if (VideoHostBorder.IsVisible)
            {
                EnsureVideoHostInitialized();
            }
        };
        VideoHost.Loaded += (_, _) =>
        {
            if (VideoHostBorder.IsVisible)
            {
                EnsureVideoHostInitialized();
            }
        };
        VideoHost.SizeChanged += (_, _) =>
        {
            if (!_vm.Playback.IsInitialized && VideoHostBorder.IsVisible)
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
            _preFullscreenBounds = CaptureRestoreBounds();

            SyncDrawerColumnWidths();
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            if (WindowState != WindowState.Normal)
            {
                WindowState = WindowState.Normal;
            }

            // Cover full monitor pixels (including Windows taskbar) via RcMonitor + SetWindowPos instead of Maximized rcWork.
            var monitorBounds = WindowInteropHandler.GetMonitorBounds(this);
            Left = monitorBounds.Left;
            Top = monitorBounds.Top;
            Width = monitorBounds.Width;
            Height = monitorBounds.Height;
            WindowInteropHandler.ApplyMonitorFullscreenBounds(this);
            if (IsLoaded)
            {
                Activate();
            }

            _ = Dispatcher.BeginInvoke(() =>
            {
                if (_vm.IsFullscreen && !_windowCleanedUp)
                {
                    WindowInteropHandler.ApplyMonitorFullscreenBounds(this);
                }
            }, System.Windows.Threading.DispatcherPriority.Loaded);

            ShowFloatingFullscreenControls();
            ResetFullscreenHideTimer();
        }
        else
        {
            _fullscreenHideTimer?.Stop();
            RestoreCursor();
            HideFloatingFullscreenControls();
            ResizeMode = _preFullscreenResizeMode;
            WindowStyle = _preFullscreenStyle;

            if (_preFullscreenState == WindowState.Maximized)
            {
                WindowState = WindowState.Normal;
                ApplyWindowBoundsIfValid(_preFullscreenBounds);
                WindowState = WindowState.Maximized;
            }
            else
            {
                WindowState = _preFullscreenState;
                ApplyWindowBoundsIfValid(_preFullscreenBounds);
            }

            SyncDrawerColumnWidths();
        }
    }

    private bool _thumbnailGridNeedsSync;

    private void OnMainViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IsSidebarVisible)
            or nameof(MainViewModel.IsPlaylistVisible)
            or nameof(MainViewModel.IsFullscreen))
        {
            SyncDrawerColumnWidths();
        }
        else if (e.PropertyName == nameof(MainViewModel.IsThumbnailGridVisible) && _vm.IsThumbnailGridVisible)
        {
            if (_thumbnailGridNeedsSync)
            {
                _thumbnailGridNeedsSync = false;
                ThumbnailGridControl.SetItems(_vm.Playlist.Model.Items, _vm.CurrentMediaItem?.FilePath);
            }
            else
            {
                ThumbnailGridControl.SetPlayingPath(_vm.CurrentMediaItem?.FilePath);
            }
        }
    }

    private void SyncDrawerColumnWidths()
    {
        if (_vm.IsSidebarVisible)
        {
            SidebarColumn.Width = new GridLength(Math.Max(100, _savedSidebarWidth));
        }
        else
        {
            if (SidebarColumn.ActualWidth > 40)
            {
                _savedSidebarWidth = SidebarColumn.ActualWidth;
            }

            SidebarColumn.Width = new GridLength(0);
        }

        if (_vm.IsPlaylistVisible)
        {
            PlaylistColumn.Width = new GridLength(Math.Max(140, _savedPlaylistWidth));
        }
        else
        {
            if (PlaylistColumn.ActualWidth > 40)
            {
                _savedPlaylistWidth = PlaylistColumn.ActualWidth;
            }

            PlaylistColumn.Width = new GridLength(0);
        }
    }

    private Rect CaptureRestoreBounds()
    {
        if (WindowState == WindowState.Maximized &&
            RestoreBounds is { Width: > 0, Height: > 0 } restore &&
            double.IsFinite(restore.Left) &&
            double.IsFinite(restore.Top))
        {
            return restore;
        }

        double width = Width > 0 && double.IsFinite(Width) ? Width : ActualWidth;
        double height = Height > 0 && double.IsFinite(Height) ? Height : ActualHeight;
        double left = double.IsFinite(Left) ? Left : 100;
        double top = double.IsFinite(Top) ? Top : 100;
        return new Rect(left, top, Math.Max(640, width), Math.Max(400, height));
    }

    private void ApplyWindowBoundsIfValid(Rect bounds)
    {
        if (bounds is not { Width: > 0, Height: > 0 } ||
            !double.IsFinite(bounds.Left) ||
            !double.IsFinite(bounds.Top))
        {
            return;
        }

        Left = bounds.Left;
        Top = bounds.Top;
        Width = bounds.Width;
        Height = bounds.Height;
    }

    private void ApplyMiniPlayerState(bool enable)
    {
        if (enable)
        {
            _preMiniBounds = new Rect(Left, Top, Width, Height);
            bool isPortrait = _vm.IsPortraitVideoActive();
            Width = isPortrait ? 270 : 480;
            Height = isPortrait ? 480 : 270;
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
        if (PresentationSource.FromVisual(this) is null)
        {
            return;
        }

        if (_floatingFullscreenBar is null)
        {
            _floatingFullscreenBar = BuildFloatingControlWindow();
        }

        var monitorBounds = WindowInteropHandler.GetMonitorBounds(this);
        _floatingFullscreenBar.Left = monitorBounds.Left + (monitorBounds.Width - _floatingFullscreenBar.Width) / 2.0;
        _floatingFullscreenBar.Top = monitorBounds.Bottom - _floatingFullscreenBar.Height - 28;
        if (!_floatingFullscreenBar.IsVisible)
        {
            _floatingFullscreenBar.Show();
        }
    }

    private void HideFloatingFullscreenControls()
    {
        _floatingFullscreenBar?.Hide();
    }

    private void HideCursorInFullscreen()
    {
        if (PresentationSource.FromVisual(this) is null)
        {
            return;
        }

        VideoHost.HideCursorWhenIdle = true;
        Mouse.OverrideCursor = Cursors.None;
    }

    private void RestoreCursor()
    {
        VideoHost.HideCursorWhenIdle = false;
        Mouse.OverrideCursor = null;
    }

    private void OnFullscreenPointerActivity()
    {
        if (!_vm.IsFullscreen || _windowCleanedUp)
        {
            return;
        }

        RestoreCursor();
        ShowFloatingFullscreenControls();
        ResetFullscreenHideTimer();
    }

    private void ResetFullscreenHideTimer()
    {
        if (_fullscreenHideTimer is null)
        {
            return;
        }

        _fullscreenHideTimer.Stop();
        if (_vm.IsFullscreen)
        {
            _fullscreenHideTimer.Start();
        }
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
            Width = 760,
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
        var playPauseButton = CreateBarButton("\uE768", _vm.TogglePlayPauseCommand, "Play / Pause (Space)");
        playPauseButton.SetBinding(ContentControl.ContentProperty, new Binding("Playback.IsPaused")
        {
            Mode = BindingMode.OneWay,
            Converter = (System.Windows.Data.IValueConverter)FindResource("PlayPauseGlyphConverter")
        });
        leftButtons.Children.Add(playPauseButton);
        leftButtons.Children.Add(CreateBarButton("\uE71A", _vm.StopCommand, "Stop (S)"));
        leftButtons.Children.Add(CreateBarButton("\uE893", _vm.NextCommand, "Next (N)"));
        var posText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            MinWidth = 42
        };
        posText.SetBinding(TextBlock.TextProperty, new Binding("Playback.PositionText") { Mode = BindingMode.OneWay });
        leftButtons.Children.Add(posText);
        DockPanel.SetDock(leftButtons, Dock.Left);
        row.Children.Add(leftButtons);

        var rightButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var durText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            MinWidth = 42,
            TextAlignment = TextAlignment.Right
        };
        durText.SetBinding(TextBlock.TextProperty, new Binding("Playback.DurationText") { Mode = BindingMode.OneWay });
        rightButtons.Children.Add(durText);
        var translateToggle = new ToggleButton
        {
            Command = _vm.ToggleLiveTranslationCommand,
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(4, 0, 6, 0),
            ToolTip = "Live Translate (T)"
        };
        translateToggle.SetBinding(ContentControl.ContentProperty, new Binding(nameof(MainViewModel.LiveTranslationShortPair))
        {
            Mode = BindingMode.OneWay
        });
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
            IsMoveToPointEnabled = true,
            SmallChange = 5,
            LargeChange = 30,
            Margin = new Thickness(10, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        slider.SetBinding(RangeBase.MaximumProperty, new Binding("Playback.Duration") { Mode = BindingMode.OneWay });
        slider.SetBinding(RangeBase.ValueProperty, new Binding("Playback.Position") { Mode = BindingMode.TwoWay });
        slider.PreviewMouseLeftButtonDown += (_, _) => _vm.Playback.BeginSeekDrag();
        slider.PreviewMouseLeftButtonUp += (_, _) => _vm.Playback.EndSeekDrag(slider.Value);
        row.Children.Add(slider);

        panel.Child = row;
        bar.Content = panel;
        bar.PreviewKeyDown += _keyboardHandler.OnKeyDown;
        return bar;
    }

    private void OnVideoSurfaceWheel(int delta, bool isControlHeld)
    {
        var cfg = _vm.ConfigService.GetSnapshot();
        int direction = delta > 0 ? 1 : -1;
        if (isControlHeld)
        {
            int seekDelta = direction * cfg.SeekSeconds;
            _vm.Playback.SeekRelative(seekDelta);
            _vm.ShowOsd(seekDelta > 0
                ? string.Create(CultureInfo.InvariantCulture, $"Seek +{seekDelta}s")
                : string.Create(CultureInfo.InvariantCulture, $"Seek {seekDelta}s"));
            return;
        }

        _vm.Playback.AdjustVolume(direction * cfg.VolumeStep);
        _vm.ShowOsd(string.Create(CultureInfo.InvariantCulture, $"Volume: {Math.Round(_vm.Playback.Volume):0}%"));
    }

    private Button CreateBarButton(string iconGlyph, ICommand command, string toolTip) => new()
    {
        Style = (Style)FindResource("IconButtonStyle"),
        Content = iconGlyph,
        Command = command,
        ToolTip = toolTip,
        Margin = new Thickness(0, 0, 2, 0)
    };

    private void OnRequestMuxDubbedVideo(string suggestedFileName)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save Dubbed Video",
            Filter = "Matroska Video (*.mkv)|*.mkv|MP4 Video (*.mp4)|*.mp4",
            FileName = suggestedFileName
        };
        if (dialog.ShowDialog() == true) _ = _vm.MuxDubbedVideoToFileAsync(dialog.FileName);
    }

    private void OpenSettingsDialog()
    {
        SettingsWindow? window = null;
        using var settingsVm = new SettingsViewModel(
            _vm.ConfigService,
            _modelManager,
            _gpuService,
            pipelineStatusProvider: () => _vm.PipelineStatus,
            openStudioAction: () =>
            {
                if (window is not null)
                {
                    window.DialogResult = true;
                }

                Dispatcher.BeginInvoke(new Action(OpenSubDubStudioWindow));
            });
        window = new SettingsWindow(settingsVm) { Owner = this };
        window.ShowDialog();
    }

    private void OpenSubDubStudioWindow()
    {
        if (_studioWindow is { IsVisible: true } existing)
        {
            if (existing.WindowState == WindowState.Minimized)
            {
                existing.WindowState = WindowState.Normal;
            }

            existing.Activate();
            return;
        }

        var studioViewModel = new SubDubStudioViewModel(_vm.ConfigService, _vm, _modelManager);
        var studioWindow = new SubDubStudioWindow(studioViewModel, path => _ = _vm.MuxDubbedVideoToFileAsync(path)) { Owner = this };
        _studioWindow = studioWindow;
        studioWindow.Closed += (_, _) =>
        {
            if (ReferenceEquals(_studioWindow, studioWindow))
            {
                _studioWindow = null;
            }
        };
        studioWindow.Show();
    }

    private void OpenShortcutsDialog()
    {
        var window = new ShortcutsWindow { Owner = this };
        window.ShowDialog();
    }

    private void OpenLoadPlaylistDialog()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Load Saved Playlist",
            Filter = "Playlist Files (*.m3u8;*.m3u)|*.m3u8;*.m3u|M3U8 Playlist (*.m3u8)|*.m3u8|M3U Playlist (*.m3u)|*.m3u",
            Multiselect = false
        };

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FileName))
        {
            _ = LoadPlaylistFileAsync(dialog.FileName);
        }
    }

    private async Task LoadPlaylistFileAsync(string m3uPath)
    {
        try
        {
            await _vm.OpenPathsAsync([m3uPath], autoplayFirst: true).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _vm.ShowOsd($"Failed to load playlist: {ex.Message}");
        }
    }

    private void OpenSavePlaylistDialog()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save Playlist",
            Filter = "M3U8 Playlist (*.m3u8)|*.m3u8|M3U Playlist (*.m3u)|*.m3u",
            DefaultExt = ".m3u8",
            FileName = "Lumen2_Playlist.m3u8"
        };

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FileName))
        {
            _vm.SavePlaylist(dialog.FileName);
        }
    }

    private void OpenMediaInfoDialog(PlaylistItem item)
    {
        var liveStats = _vm.Playback.IsInitialized &&
                        string.Equals(item.FilePath, _vm.Playback.CurrentMediaPath, StringComparison.OrdinalIgnoreCase)
            ? _vm.Playback.GetPlaybackStats()
            : null;
        var vm = new MediaInfoViewModel(item, _probeService, liveStats);
        var window = new MediaInfoWindow(vm) { Owner = this };
        window.ShowDialog();
    }

    private async void RecentButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var recent = await _vm.GetRecentlyPlayedAsync(12).ConfigureAwait(true);
            if (_windowCleanedUp)
            {
                return;
            }

            var menu = new ContextMenu();
            if (recent.Count == 0)
            {
                menu.Items.Add(new MenuItem { Header = "No recent history yet", IsEnabled = false });
            }
            else
            {
                foreach (var entry in recent)
                {
                    var path = entry.FilePath;
                    var resumeLabel = entry.LastPosition >= 2
                        ? DisplayFormatHelper.FormatDuration(entry.LastPosition)
                        : string.Empty;
                    var item = new MenuItem
                    {
                        Header = System.IO.Path.GetFileName(path),
                        InputGestureText = resumeLabel,
                        ToolTip = path,
                        IsEnabled = System.IO.File.Exists(path)
                    };
                    item.Click += (_, _) => _ = _vm.OpenPathsAsync([path]);
                    menu.Items.Add(item);
                }
            }

            var recentPlaylists = _vm.GetRecentPlaylists();
            if (recentPlaylists.Count > 0)
            {
                menu.Items.Add(new Separator());
                menu.Items.Add(new MenuItem { Header = "Recent Playlists", IsEnabled = false });
                foreach (var playlistPath in recentPlaylists)
                {
                    var p = playlistPath;
                    var playlistItem = new MenuItem
                    {
                        Header = System.IO.Path.GetFileName(p),
                        ToolTip = p
                    };
                    playlistItem.Click += (_, _) => _ = _vm.OpenPathsAsync([p]);
                    menu.Items.Add(playlistItem);
                }
            }

            var favorites = _vm.ConfigService.GetSnapshot().FavoriteFolders;
            var favHeaderAdded = false;
            if (favorites is not null)
            {
                for (var i = 0; i < favorites.Length; i++)
                {
                    var folder = favorites[i];
                    if (string.IsNullOrWhiteSpace(folder) || !System.IO.Directory.Exists(folder))
                    {
                        continue;
                    }

                    if (!favHeaderAdded)
                    {
                        menu.Items.Add(new Separator());
                        menu.Items.Add(new MenuItem { Header = "Favorite Folders", IsEnabled = false });
                        favHeaderAdded = true;
                    }

                    var slot = i + 1;
                    var folderName = System.IO.Path.GetFileName(folder.TrimEnd(System.IO.Path.DirectorySeparatorChar));
                    var favItem = new MenuItem
                    {
                        Header = string.Create(CultureInfo.InvariantCulture, $"[{slot}] {(string.IsNullOrWhiteSpace(folderName) ? folder : folderName)}"),
                        ToolTip = folder
                    };
                    favItem.Click += (_, _) => _ = _vm.OpenFolderAsync(folder);
                    menu.Items.Add(favItem);
                }
            }

            menu.PlacementTarget = sender as UIElement ?? this;
            menu.IsOpen = true;
        }
        catch (Exception)
        {
            _vm.ShowOsd("Unable to load recent history");
        }
    }

    private void TranscriptCue_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: TimeSpan cueStart })
        {
            _vm.SeekToTranscriptCue(cueStart);
        }
    }

    private void OpenUrlDialog()
    {
        var dialog = new OpenUrlWindow { Owner = this };
        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.EnteredUrl))
        {
            _ = _vm.OpenStreamUrlAsync(dialog.EnteredUrl);
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            _vm.IsPlaylistVisible = true;
            PlaylistSearchBox.Focus();
            PlaylistSearchBox.SelectAll();
            e.Handled = true;
            return;
        }
        var focusedTextBox = Keyboard.FocusedElement as TextBox;
        _keyboardHandler.OnKeyDown(sender, e);
        if (e.Handled && e.Key == Key.Escape && focusedTextBox is not null && string.IsNullOrEmpty(_vm.Playlist.SearchText))
        {
            StageGrid.Focus();
        }
    }

    private void ClearPlaylistSearch_Click(object sender, RoutedEventArgs e)
    {
        _vm.Playlist.SearchText = string.Empty;
        PlaylistSearchBox.Focus();
    }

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
                cfg.FolderTreeWidth = _vm.IsSidebarVisible && SidebarColumn.ActualWidth > 40 ? SidebarColumn.ActualWidth : _savedSidebarWidth;
                cfg.PlaylistWidth = _vm.IsPlaylistVisible && PlaylistColumn.ActualWidth > 40 ? PlaylistColumn.ActualWidth : _savedPlaylistWidth;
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
        _vm.SubDubStudioRequested -= OpenSubDubStudioWindow;
        _studioWindow?.Close();
        _studioWindow = null;
        RestoreCursor();
        _fullscreenHideTimer?.Stop();
        _fullscreenHideTimer = null;
        _floatingFullscreenBar?.Close();
        _floatingFullscreenBar = null;
        _interopHandler.Dispose();
        _vm.Dispose();
    }

    private void StageGrid_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && (_vm.IsVideoSurfaceVisible || _vm.IsIdleMode))
        {
            _vm.ToggleFullscreenCommand.Execute(null);
            e.Handled = true;
        }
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
        var source = e.OriginalSource as DependencyObject;
        var container = source is null ? null : FindAncestor<ListBoxItem>(source);
        if (container?.DataContext is PlaylistItemViewModel { IsGroupHeader: false, Item: not null } row)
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
        if (PlaylistListBox.SelectedItem is PlaylistItemViewModel { IsGroupHeader: true })
        {
            e.Handled = true;
            return;
        }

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

    private void PlaylistListBox_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        var container = source is null ? null : FindAncestor<ListBoxItem>(source);
        if (container is null || container.DataContext is not PlaylistItemViewModel row)
        {
            return;
        }

        if (!container.IsSelected)
        {
            PlaylistListBox.SelectedItems.Clear();
            container.IsSelected = true;
        }

        if (row.IsGroupHeader)
        {
            var menu = _contextMenuHandler.BuildPlaylistGroupContextMenu(row);
            menu.PlacementTarget = container;
            menu.IsOpen = true;
            e.Handled = true;
        }
    }

    private static T? FindAncestor<T>(DependencyObject source) where T : DependencyObject
    {
        var current = source;
        while (current is not null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }

        return null;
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

        SeekPreviewPopup.HorizontalOffset = Math.Clamp(pos.X - 96, 0, Math.Max(0, SeekSlider.ActualWidth - 192));
        SeekPreviewTimeText.Text = _vm.ShowTimelineReadinessBar
            ? $"{DisplayFormatHelper.FormatDuration(targetSeconds)} • {_vm.DescribeTimelineReadinessAt(targetSeconds)}"
            : DisplayFormatHelper.FormatDuration(targetSeconds);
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
