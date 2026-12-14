using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Lumen2.App.Helpers;
using Lumen2.App.ViewModels;

namespace Lumen2.App.Views;

/// <summary>Hardware-accelerated WPF photo viewer with zoom, pan, rotation, animated WebP/GIF support, and thumbnail strip.</summary>
public partial class PhotoViewer : UserControl
{
    internal const double MinZoom = 0.01;
    internal const double MaxZoom = 12.0;
    internal const int MaxDisplayEdgePixels = 8192;
    private const int StripWindowHalfSize = 60;
    private const int StripRetainThreshold = 180;
    private const int StripRetainHalfSize = 90;

    private readonly BulkObservableCollection<PhotoStripItem> _stripItems = [];
    private readonly Dictionary<string, int> _stripIndexByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _animationTimer;
    private AnimatedImagePlayer? _animatedPlayer;
    private bool _isAnimationPlaying;
    private BitmapSource? _currentBitmap;
    private PhotoStripItem? _activeStripItem;
    private int _activeStripIndex;
    private int _lastWindowCenter = -1;
    private double _zoom = 1.0;
    private double _rotationDegrees;
    private bool _isFitToWindow = true;
    private bool _isPanning;
    private Point _panStartPoint;
    private Point _panStartOffset;
    private bool _suppressStripSelection;
    private CancellationTokenSource? _stripLoadCts;

    /// <summary>Initializes the photo viewer control.</summary>
    public PhotoViewer()
    {
        InitializeComponent();
        StripListBox.ItemsSource = _stripItems;
        StripListBox.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(StripListBox_ScrollChanged));
        _animationTimer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher);
        _animationTimer.Tick += OnAnimationTick;
        Unloaded += (_, _) =>
        {
            StopAndDisposeAnimation();
            CancelStripLoading();
        };
        ViewerViewport.SizeChanged += (_, _) =>
        {
            UpdateImageLayout();
            if (_isFitToWindow)
            {
                FitToWindow();
            }
        };
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    UpdateImageLayout();
                    if (_isFitToWindow)
                    {
                        FitToWindow();
                    }
                }, DispatcherPriority.Loaded);
            }
        };
    }

    /// <summary>Raised when the user asks for the previous item.</summary>
    public event Action? PreviousRequested;

    /// <summary>Raised when the user asks for the next item.</summary>
    public event Action? NextRequested;

    /// <summary>Raised when the user selects a specific photo from the bottom strip.</summary>
    public event Action<string>? StripImageSelected;

    /// <summary>Current zoom factor.</summary>
    public double CurrentZoom => _zoom;

    /// <summary>Current rotation angle in degrees (0, 90, 180, 270).</summary>
    public double RotationDegrees => _rotationDegrees;

    /// <summary>True while an animated image (such as animated WebP) is currently loaded.</summary>
    public bool HasAnimatedImage => _animatedPlayer is not null;

    /// <summary>True when an animated image is actively playing frames.</summary>
    public bool IsAnimationPlaying => _isAnimationPlaying;

    /// <summary>Displays the image (static or animated WebP/GIF) at <paramref name="filePath"/> and fits it to the viewport.</summary>
    public void LoadImage(string? filePath)
    {
        StopAndDisposeAnimation();
        _rotationDegrees = 0;
        ImageRotateTransform.Angle = 0;
        ImageTranslateTransform.X = 0;
        ImageTranslateTransform.Y = 0;
        _isFitToWindow = true;

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            _currentBitmap = null;
            MainImage.Source = null;
            PhotoTitleText.Text = string.Empty;
            UpdateZoomDisplay(1.0);
            return;
        }

        AnimatedImagePlayer? animated = AnimatedImagePlayer.TryCreate(filePath);
        if (animated is not null)
        {
            var first = animated.ResetToFirstFrame();
            if (first is not null)
            {
                _animatedPlayer = animated;
                _currentBitmap = first.Value.Frame;
                MainImage.Source = _currentBitmap;
                PlayPauseAnimButton.Visibility = Visibility.Visible;
                SetAnimationPlaybackState(playing: true);
                _animationTimer.Interval = first.Value.Delay;
                _animationTimer.Start();
            }
            else
            {
                animated.Dispose();
                _currentBitmap = ImageHelper.LoadBitmap(filePath, maxEdgePixels: MaxDisplayEdgePixels);
                MainImage.Source = _currentBitmap;
            }
        }
        else
        {
            _currentBitmap = ImageHelper.LoadBitmap(filePath, maxEdgePixels: MaxDisplayEdgePixels);
            MainImage.Source = _currentBitmap;
        }

        PhotoTitleText.Text = Path.GetFileName(filePath);
        MarkCurrentStripItem(filePath);
        FitToWindow();
        if (GetViewportStageSize() is { Width: <= 0 } or { Height: <= 0 })
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_isFitToWindow)
                {
                    FitToWindow();
                }
            }, DispatcherPriority.Loaded);
        }
    }

    /// <summary>Toggles pause/resume when displaying an animated WebP/GIF sequence.</summary>
    public bool ToggleAnimationPlayPause()
    {
        if (_animatedPlayer is null)
        {
            return false;
        }

        if (_isAnimationPlaying)
        {
            _animationTimer.Stop();
            SetAnimationPlaybackState(playing: false);
        }
        else
        {
            SetAnimationPlaybackState(playing: true);
            _animationTimer.Start();
        }

        return true;
    }

    /// <summary>Populates the bottom filmstrip from the active folder's image paths.</summary>
    public void SetImageStrip(IEnumerable<string> imagePaths, string? activePath)
    {
        var pathList = imagePaths as IReadOnlyList<string> ?? imagePaths.ToList();

        if (!AreSameStripPaths(pathList))
        {
            CancelStripLoading();
            _activeStripItem = null;
            _activeStripIndex = 0;
            _lastWindowCenter = -1;
            _stripIndexByPath.Clear();
            _stripIndexByPath.EnsureCapacity(pathList.Count);

            var built = new List<PhotoStripItem>(pathList.Count);
            for (int i = 0; i < pathList.Count; i++)
            {
                var path = pathList[i];
                var item = new PhotoStripItem
                {
                    FilePath = path,
                    FileName = Path.GetFileName(path),
                    IsCurrent = !string.IsNullOrWhiteSpace(activePath) &&
                                string.Equals(path, activePath, StringComparison.OrdinalIgnoreCase)
                };
                built.Add(item);
                _stripIndexByPath.TryAdd(path, i);
            }

            _stripItems.ReplaceAll(built);
            FilmstripBorder.Visibility = _stripItems.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        }

        MarkCurrentStripItem(activePath);
        if (_stripItems.Count == 0)
        {
            return;
        }

        ScheduleStripWindowRender(_activeStripIndex, force: _lastWindowCenter < 0);
    }

    /// <summary>Clears image source and strip thumbnails.</summary>
    public void Clear()
    {
        StopAndDisposeAnimation();
        CancelStripLoading();
        _activeStripItem = null;
        _activeStripIndex = 0;
        _lastWindowCenter = -1;
        _stripIndexByPath.Clear();
        _stripItems.Clear();
        _currentBitmap = null;
        _zoom = 1.0;
        _isFitToWindow = true;
        _rotationDegrees = 0;
        ImageScaleTransform.ScaleX = 1;
        ImageScaleTransform.ScaleY = 1;
        ImageRotateTransform.Angle = 0;
        ImageTranslateTransform.X = 0;
        ImageTranslateTransform.Y = 0;
        MainImage.Source = null;
        MainImage.Width = double.NaN;
        MainImage.Height = double.NaN;
        UpdateZoomDisplay(1.0);
        PhotoTitleText.Text = string.Empty;
        FilmstripBorder.Visibility = Visibility.Collapsed;
    }

    private bool AreSameStripPaths(IReadOnlyList<string> pathList)
    {
        if (pathList.Count != _stripItems.Count)
        {
            return false;
        }

        for (int i = 0; i < pathList.Count; i++)
        {
            if (!string.Equals(_stripItems[i].FilePath, pathList[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private void CancelStripLoading()
    {
        _stripLoadCts?.Cancel();
        _stripLoadCts?.Dispose();
        _stripLoadCts = null;
    }

    private void ScheduleStripWindowRender(int centerIndex, bool force = false)
    {
        if (_stripItems.Count == 0)
        {
            return;
        }

        int clampedCenter = Math.Clamp(centerIndex, 0, _stripItems.Count - 1);
        if (!force && Math.Abs(clampedCenter - _lastWindowCenter) < 12)
        {
            return;
        }

        _lastWindowCenter = clampedCenter;
        CancelStripLoading();
        _stripLoadCts = new CancellationTokenSource();
        var ct = _stripLoadCts.Token;

        if (_stripItems.Count > StripRetainThreshold)
        {
            var (retainStart, retainEnd) = ThumbnailWindowHelper.ComputeRange(clampedCenter, _stripItems.Count, StripRetainHalfSize);
            for (int i = 0; i < _stripItems.Count; i++)
            {
                if ((i < retainStart || i > retainEnd) && _stripItems[i].Thumbnail is not null)
                {
                    _stripItems[i].Thumbnail = null;
                }
            }
        }

        var (loadStart, loadEnd) = ThumbnailWindowHelper.ComputeRange(clampedCenter, _stripItems.Count, StripWindowHalfSize);
        var order = ThumbnailWindowHelper.BuildOutwardIndices(clampedCenter, loadStart, loadEnd);
        var pending = new List<PhotoStripItem>(order.Count);
        foreach (int idx in order)
        {
            var entry = _stripItems[idx];
            if (entry.Thumbnail is null)
            {
                pending.Add(entry);
            }
        }

        if (pending.Count == 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            foreach (var entry in pending)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                var thumb = ImageHelper.LoadBitmap(entry.FilePath, decodePixelWidth: 96);
                if (thumb is null || ct.IsCancellationRequested)
                {
                    continue;
                }

                Dispatcher.BeginInvoke(() =>
                {
                    if (!ct.IsCancellationRequested)
                    {
                        entry.Thumbnail = thumb;
                    }
                });
            }
        }, ct);
    }

    private void StripListBox_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_stripItems.Count <= StripRetainThreshold || (e.HorizontalChange == 0 && e.ViewportWidthChange == 0))
        {
            return;
        }

        if (e.ExtentWidth > 0)
        {
            double fraction = (e.HorizontalOffset + (e.ViewportWidth * 0.5)) / e.ExtentWidth;
            int estimatedCenter = (int)Math.Round(fraction * _stripItems.Count);
            ScheduleStripWindowRender(estimatedCenter);
        }
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        if (_animatedPlayer is null || !_isAnimationPlaying)
        {
            _animationTimer.Stop();
            return;
        }

        var next = _animatedPlayer.MoveNextFrame();
        if (next is null)
        {
            _animationTimer.Stop();
            SetAnimationPlaybackState(playing: false);
            return;
        }

        _currentBitmap = next.Value.Frame;
        MainImage.Source = _currentBitmap;
        _animationTimer.Interval = next.Value.Delay;
    }

    private void SetAnimationPlaybackState(bool playing)
    {
        _isAnimationPlaying = playing;
        PlayPauseAnimButton.Content = playing ? "\uE769" : "\uE768";
    }

    private void StopAndDisposeAnimation()
    {
        _animationTimer.Stop();
        _isAnimationPlaying = false;
        PlayPauseAnimButton.Visibility = Visibility.Collapsed;
        _animatedPlayer?.Dispose();
        _animatedPlayer = null;
    }

    /// <summary>Zooms in smoothly around the image center.</summary>
    public void ZoomIn()
    {
        _isFitToWindow = false;
        SetZoom(_zoom * 1.2);
    }

    /// <summary>Zooms out smoothly around the image center.</summary>
    public void ZoomOut()
    {
        _isFitToWindow = false;
        SetZoom(_zoom / 1.2);
    }

    /// <summary>Resets zoom to 100% (1:1 pixel scale) centered in the viewport.</summary>
    public void ResetZoom()
    {
        _isFitToWindow = false;
        ImageTranslateTransform.X = 0;
        ImageTranslateTransform.Y = 0;
        SetZoom(1.0);
    }

    /// <summary>Scales and centers the current image to fit within the viewport bounds.</summary>
    public void FitToWindow()
    {
        _isFitToWindow = true;
        ImageTranslateTransform.X = 0;
        ImageTranslateTransform.Y = 0;
        UpdateImageLayout();

        var (stageW, stageH) = GetViewportStageSize();
        if (_currentBitmap is null || stageW <= 0 || stageH <= 0)
        {
            SetZoom(1.0);
            return;
        }

        var availableWidth = Math.Max(64, stageW - 24);
        var availableHeight = Math.Max(64, stageH - 24);

        var rotated90 = ((int)Math.Abs(_rotationDegrees) % 180) == 90;
        var imgWidth = rotated90 ? _currentBitmap.PixelHeight : _currentBitmap.PixelWidth;
        var imgHeight = rotated90 ? _currentBitmap.PixelWidth : _currentBitmap.PixelHeight;

        var fitScale = CalculateFitScale(imgWidth, imgHeight, availableWidth, availableHeight);
        SetZoom(fitScale);
    }

    private void UpdateImageLayout()
    {
        if (_currentBitmap is null)
        {
            MainImage.Width = double.NaN;
            MainImage.Height = double.NaN;
            return;
        }

        double imgWidth = _currentBitmap.PixelWidth;
        double imgHeight = _currentBitmap.PixelHeight;
        MainImage.Width = imgWidth;
        MainImage.Height = imgHeight;

        var (stageW, stageH) = GetViewportStageSize();
        if (stageW > 0 && stageH > 0)
        {
            Canvas.SetLeft(MainImage, (stageW - imgWidth) * 0.5);
            Canvas.SetTop(MainImage, (stageH - imgHeight) * 0.5);
        }
        else
        {
            Canvas.SetLeft(MainImage, 0);
            Canvas.SetTop(MainImage, 0);
        }
    }

    private (double Width, double Height) GetViewportStageSize()
    {
        if (ViewerViewport.ActualWidth > 0 && ViewerViewport.ActualHeight > 0)
        {
            return (ViewerViewport.ActualWidth, ViewerViewport.ActualHeight);
        }

        if (ActualWidth > 0 && ActualHeight > 0)
        {
            double height = FilmstripBorder.Visibility == Visibility.Visible
                ? Math.Max(64, ActualHeight - FilmstripBorder.Height)
                : ActualHeight;
            return (ActualWidth, height);
        }

        return (0, 0);
    }

    /// <summary>Rotates the image clockwise by 90 degrees.</summary>
    public void RotateClockwise()
    {
        _rotationDegrees = NormalizeRotation(_rotationDegrees + 90);
        ImageRotateTransform.Angle = _rotationDegrees;
        if (_isFitToWindow)
        {
            FitToWindow();
        }
    }

    internal static double CalculateFitScale(double imageWidth, double imageHeight, double viewportWidth, double viewportHeight)
    {
        if (imageWidth <= 0 || imageHeight <= 0 || viewportWidth <= 0 || viewportHeight <= 0)
        {
            return 1.0;
        }

        var scaleX = viewportWidth / imageWidth;
        var scaleY = viewportHeight / imageHeight;
        return ClampZoom(Math.Min(1.0, Math.Min(scaleX, scaleY)));
    }

    internal static double ClampZoom(double zoom) => Math.Clamp(zoom, MinZoom, MaxZoom);

    internal static double NormalizeRotation(double angleDegrees)
    {
        var normalized = angleDegrees % 360;
        return normalized < 0 ? normalized + 360 : normalized;
    }

    private void SetZoom(double newZoom)
    {
        _zoom = ClampZoom(newZoom);
        ImageScaleTransform.ScaleX = _zoom;
        ImageScaleTransform.ScaleY = _zoom;
        UpdateZoomDisplay(_zoom);
    }

    private void UpdateZoomDisplay(double zoom)
    {
        ZoomPercentText.Text = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(zoom * 100):0}%");
    }

    private void MarkCurrentStripItem(string? activePath)
    {
        _suppressStripSelection = true;
        try
        {
            if (_activeStripItem is not null)
            {
                _activeStripItem.IsCurrent = false;
                _activeStripItem = null;
            }

            PhotoStripItem? match = null;
            if (!string.IsNullOrWhiteSpace(activePath) &&
                _stripIndexByPath.TryGetValue(activePath, out int index) &&
                index >= 0 &&
                index < _stripItems.Count)
            {
                match = _stripItems[index];
                match.IsCurrent = true;
                _activeStripItem = match;
                _activeStripIndex = index;
            }

            if (match is not null)
            {
                StripListBox.SelectedItem = match;
                StripListBox.ScrollIntoView(match);
            }
        }
        finally
        {
            _suppressStripSelection = false;
        }
    }

    private void ViewerViewport_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_currentBitmap is null)
        {
            return;
        }

        _isFitToWindow = false;
        var factor = e.Delta > 0 ? 1.15 : 1.0 / 1.15;
        SetZoom(_zoom * factor);
        e.Handled = true;
    }

    private void ViewerViewport_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            if (_isFitToWindow)
            {
                ResetZoom();
            }
            else
            {
                FitToWindow();
            }

            e.Handled = true;
            return;
        }

        _isPanning = true;
        _panStartPoint = e.GetPosition(ViewerViewport);
        _panStartOffset = new Point(ImageTranslateTransform.X, ImageTranslateTransform.Y);
        ViewerViewport.CaptureMouse();
    }

    private void ViewerViewport_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning)
        {
            return;
        }

        var current = e.GetPosition(ViewerViewport);
        ImageTranslateTransform.X = _panStartOffset.X + (current.X - _panStartPoint.X);
        ImageTranslateTransform.Y = _panStartOffset.Y + (current.Y - _panStartPoint.Y);
    }

    private void ViewerViewport_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPanning)
        {
            return;
        }

        _isPanning = false;
        ViewerViewport.ReleaseMouseCapture();
    }

    private void PrevButton_Click(object sender, RoutedEventArgs e) => PreviousRequested?.Invoke();

    private void NextButton_Click(object sender, RoutedEventArgs e) => NextRequested?.Invoke();

    private void ZoomOutButton_Click(object sender, RoutedEventArgs e) => ZoomOut();

    private void ZoomInButton_Click(object sender, RoutedEventArgs e) => ZoomIn();

    private void FitButton_Click(object sender, RoutedEventArgs e) => FitToWindow();

    private void ActualSizeButton_Click(object sender, RoutedEventArgs e) => ResetZoom();

    private void RotateButton_Click(object sender, RoutedEventArgs e) => RotateClockwise();

    private void PlayPauseAnimButton_Click(object sender, RoutedEventArgs e) => ToggleAnimationPlayPause();

    private void StripListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressStripSelection || StripListBox.SelectedItem is not PhotoStripItem item)
        {
            return;
        }

        StripImageSelected?.Invoke(item.FilePath);
    }
}
