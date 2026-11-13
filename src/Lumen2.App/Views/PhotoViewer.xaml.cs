using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Lumen2.App.Helpers;
using Lumen2.App.ViewModels;

namespace Lumen2.App.Views;

/// <summary>Hardware-accelerated WPF photo viewer with zoom, pan, rotation, and thumbnail strip.</summary>
public partial class PhotoViewer : UserControl
{
    internal const double MinZoom = 0.05;
    internal const double MaxZoom = 12.0;

    private readonly ObservableCollection<PhotoStripItem> _stripItems = [];
    private BitmapSource? _currentBitmap;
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
        SizeChanged += (_, _) =>
        {
            if (_isFitToWindow)
            {
                FitToWindow();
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

    /// <summary>Displays the image at <paramref name="filePath"/> and fits it to the viewport.</summary>
    public void LoadImage(string? filePath)
    {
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

        _currentBitmap = ImageHelper.LoadBitmap(filePath);
        MainImage.Source = _currentBitmap;
        PhotoTitleText.Text = Path.GetFileName(filePath);
        MarkCurrentStripItem(filePath);
        FitToWindow();
    }

    /// <summary>Populates the bottom filmstrip from the active folder's image paths.</summary>
    public void SetImageStrip(IEnumerable<string> imagePaths, string? activePath)
    {
        _stripLoadCts?.Cancel();
        _stripLoadCts?.Dispose();
        _stripLoadCts = new CancellationTokenSource();
        var ct = _stripLoadCts.Token;

        _stripItems.Clear();
        foreach (var path in imagePaths)
        {
            _stripItems.Add(new PhotoStripItem
            {
                FilePath = path,
                FileName = Path.GetFileName(path),
                IsCurrent = string.Equals(path, activePath, StringComparison.OrdinalIgnoreCase)
            });
        }

        FilmstripBorder.Visibility = _stripItems.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        MarkCurrentStripItem(activePath);

        if (_stripItems.Count == 0)
        {
            return;
        }

        var snapshot = _stripItems.ToList();
        _ = Task.Run(() =>
        {
            foreach (var entry in snapshot)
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

    /// <summary>Clears image source and strip thumbnails.</summary>
    public void Clear()
    {
        _stripLoadCts?.Cancel();
        _stripItems.Clear();
        _currentBitmap = null;
        MainImage.Source = null;
        PhotoTitleText.Text = string.Empty;
        FilmstripBorder.Visibility = Visibility.Collapsed;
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

        if (_currentBitmap is null || ActualWidth <= 0 || ActualHeight <= 0)
        {
            SetZoom(1.0);
            return;
        }

        var availableHeight = FilmstripBorder.Visibility == Visibility.Visible
            ? Math.Max(64, ActualHeight - FilmstripBorder.Height - 24)
            : Math.Max(64, ActualHeight - 24);
        var availableWidth = Math.Max(64, ActualWidth - 24);

        var rotated90 = ((int)Math.Abs(_rotationDegrees) % 180) == 90;
        var imgWidth = rotated90 ? _currentBitmap.PixelHeight : _currentBitmap.PixelWidth;
        var imgHeight = rotated90 ? _currentBitmap.PixelWidth : _currentBitmap.PixelHeight;

        var fitScale = CalculateFitScale(imgWidth, imgHeight, availableWidth, availableHeight);
        SetZoom(fitScale);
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
            PhotoStripItem? match = null;
            foreach (var item in _stripItems)
            {
                var isCurrent = !string.IsNullOrWhiteSpace(activePath) &&
                                string.Equals(item.FilePath, activePath, StringComparison.OrdinalIgnoreCase);
                item.IsCurrent = isCurrent;
                if (isCurrent)
                {
                    match = item;
                }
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

    private void StripListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressStripSelection || StripListBox.SelectedItem is not PhotoStripItem item)
        {
            return;
        }

        StripImageSelected?.Invoke(item.FilePath);
    }
}
