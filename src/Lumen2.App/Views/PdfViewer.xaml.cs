using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Lumen2.App.Helpers;
using Lumen2.App.ViewModels;
using Lumen2.Services;

namespace Lumen2.App.Views;

/// <summary>Sidebar page item inside <see cref="PdfViewer"/>.</summary>
public sealed class PdfPageThumbnailItem : ViewModelBase
{
    private BitmapSource? _thumbnail;
    private bool _isCurrent;

    /// <summary>Zero-based PDF page index.</summary>
    public uint PageIndex { get; init; }

    /// <summary>One-based display label.</summary>
    public string PageLabel => (PageIndex + 1).ToString(CultureInfo.InvariantCulture);

    /// <summary>Rendered page thumbnail bitmap.</summary>
    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set => SetField(ref _thumbnail, value);
    }

    /// <summary>True when this page is currently displayed.</summary>
    public bool IsCurrent
    {
        get => _isCurrent;
        set => SetField(ref _isCurrent, value);
    }
}

/// <summary>
/// Pure-WPF PDF viewer backed by non-locking Windows built-in <see cref="Windows.Data.Pdf.PdfDocument"/>
/// with multi-page navigation, page thumbnail strip, crisp zoom/fit, rotation, and pan support.
/// </summary>
public partial class PdfViewer : UserControl
{
    internal const double MinZoom = 0.25;
    internal const double MaxZoom = 5.0;
    private const int ThumbWindowHalfSize = 60;
    private const int ThumbRetainThreshold = 180;
    private const int ThumbRetainHalfSize = 90;

    private enum FitMode
    {
        Manual = 0,
        FitPage = 1,
        FitWidth = 2
    }

    private readonly BulkObservableCollection<PdfPageThumbnailItem> _pageThumbnails = [];
    private PdfDocumentHelper.LoadedPdfSession? _session;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _pageRenderCts;
    private CancellationTokenSource? _thumbRenderCts;
    private int _currentPageIndex;
    private int _lastThumbWindowCenter = -1;
    private int _rotationDegrees;
    private double _zoom = 1.0;
    private FitMode _fitMode = FitMode.FitPage;
    private bool _isThumbnailsVisible = true;
    private bool _suppressThumbSelection;
    private bool _isPanning;
    private Point _panStartPoint;
    private double _panStartHOffset;
    private double _panStartVOffset;

    /// <summary>Initializes the PDF viewer control.</summary>
    public PdfViewer()
    {
        InitializeComponent();
        PageThumbnailListBox.ItemsSource = _pageThumbnails;
        PageThumbnailListBox.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(PageThumbnailListBox_ScrollChanged));
        Unloaded += (_, _) => Clear();
        PageScrollViewer.SizeChanged += (_, _) =>
        {
            if (_session is not null && _fitMode != FitMode.Manual)
            {
                ApplyFitModeAndRender();
            }
        };
    }

    /// <summary>Raised when the user asks for the previous playlist item.</summary>
    public event Action? PreviousFileRequested;

    /// <summary>Raised when the user asks for the next playlist item.</summary>
    public event Action? NextFileRequested;

    /// <summary>Total number of pages in the currently open PDF, or 0.</summary>
    public int PageCount => _session?.PageCount ?? 0;

    /// <summary>Zero-based active page index.</summary>
    public int CurrentPageIndex => _currentPageIndex;

    /// <summary>Current zoom scale multiplier.</summary>
    public double CurrentZoom => _zoom;

    /// <summary>Current clockwise rotation angle in degrees (0, 90, 180, 270).</summary>
    public int RotationDegrees => _rotationDegrees;

    /// <summary>Loads the PDF at <paramref name="filePath"/> asynchronously without holding an OS file lock.</summary>
    public async void LoadPdf(string? filePath)
    {
        await LoadPdfAsync(filePath).ConfigureAwait(true);
    }

    /// <summary>Asynchronously loads <paramref name="filePath"/> and renders the first page plus page thumbnails.</summary>
    public async Task LoadPdfAsync(string? filePath, CancellationToken ct = default)
    {
        Clear();

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return;
        }

        _loadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var loadCt = _loadCts.Token;

        PdfTitleText.Text = Path.GetFileName(filePath);
        StatusOverlayText.Text = "Loading PDF...";
        StatusOverlayText.Visibility = Visibility.Visible;

        PdfDocumentHelper.LoadedPdfSession? session;
        try
        {
            session = await PdfDocumentHelper.LoadSessionAsync(filePath, password: null, loadCt)
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (loadCt.IsCancellationRequested || session is null || session.PageCount <= 0)
        {
            session?.Dispose();
            if (!loadCt.IsCancellationRequested)
            {
                StatusOverlayText.Text = "Unable to open PDF (file may be damaged or password-protected).";
                StatusOverlayText.Visibility = Visibility.Visible;
            }

            return;
        }

        _session = session;
        _currentPageIndex = 0;
        _lastThumbWindowCenter = -1;
        _rotationDegrees = 0;
        _fitMode = FitMode.FitPage;
        StatusOverlayText.Visibility = Visibility.Collapsed;

        int pageCount = (int)session.Document.PageCount;
        var builtThumbs = new List<PdfPageThumbnailItem>(pageCount);
        for (uint i = 0; i < session.Document.PageCount; i++)
        {
            builtThumbs.Add(new PdfPageThumbnailItem
            {
                PageIndex = i,
                IsCurrent = i == 0
            });
        }

        _pageThumbnails.ReplaceAll(builtThumbs);
        UpdatePageIndicator();
        ApplyFitModeAndRender();
        StartThumbnailRendering(session, loadCt, centerIndex: 0, force: true);
    }

    /// <summary>Clears active PDF state and disposes all in-memory page buffers.</summary>
    public void Clear()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;

        _pageRenderCts?.Cancel();
        _pageRenderCts?.Dispose();
        _pageRenderCts = null;

        _thumbRenderCts?.Cancel();
        _thumbRenderCts?.Dispose();
        _thumbRenderCts = null;

        _session?.Dispose();
        _session = null;

        _pageThumbnails.Clear();
        _currentPageIndex = 0;
        _lastThumbWindowCenter = -1;
        _rotationDegrees = 0;
        _zoom = 1.0;

        PageImage.Source = null;
        PagePaperBorder.Visibility = Visibility.Collapsed;
        StatusOverlayText.Visibility = Visibility.Collapsed;
        StatusOverlayText.Text = string.Empty;
        PdfTitleText.Text = string.Empty;
        TotalPagesText.Text = " / 0";
        PageNumberTextBox.Text = "0";
        UpdateZoomDisplay(1.0);
    }

    /// <summary>Advances to the next PDF page if available.</summary>
    public bool NextPage()
    {
        if (_session is null || _currentPageIndex + 1 >= _session.PageCount)
        {
            return false;
        }

        GoToPage(_currentPageIndex + 1);
        return true;
    }

    /// <summary>Navigates back to the previous PDF page if available.</summary>
    public bool PreviousPage()
    {
        if (_session is null || _currentPageIndex <= 0)
        {
            return false;
        }

        GoToPage(_currentPageIndex - 1);
        return true;
    }

    /// <summary>Jumps to the specified zero-based <paramref name="pageIndex"/>.</summary>
    public void GoToPage(int pageIndex)
    {
        if (_session is null || _session.PageCount <= 0)
        {
            return;
        }

        int clamped = Math.Clamp(pageIndex, 0, _session.PageCount - 1);
        _currentPageIndex = clamped;
        UpdatePageIndicator();
        MarkCurrentThumbnail(clamped);
        if (_pageThumbnails.Count > ThumbRetainThreshold && _loadCts is { } activeLoadCts)
        {
            StartThumbnailRendering(_session, activeLoadCts.Token, centerIndex: clamped, force: false);
        }
        PageScrollViewer.ScrollToVerticalOffset(0);
        if (_fitMode != FitMode.Manual)
        {
            ApplyFitModeAndRender();
        }
        else
        {
            _ = RenderActivePageAsync();
        }
    }

    /// <summary>Zooms into the active PDF page smoothly.</summary>
    public void ZoomIn()
    {
        _fitMode = FitMode.Manual;
        SetZoom(_zoom * 1.2);
    }

    /// <summary>Zooms out from the active PDF page smoothly.</summary>
    public void ZoomOut()
    {
        _fitMode = FitMode.Manual;
        SetZoom(_zoom / 1.2);
    }

    /// <summary>Resets PDF zoom to 100% actual size.</summary>
    public void ResetZoom()
    {
        _fitMode = FitMode.Manual;
        SetZoom(1.0);
    }

    /// <summary>Fits the entire current page inside the viewport.</summary>
    public void FitPage()
    {
        _fitMode = FitMode.FitPage;
        ApplyFitModeAndRender();
    }

    /// <summary>Fits the current page width cleanly inside the viewport.</summary>
    public void FitWidth()
    {
        _fitMode = FitMode.FitWidth;
        ApplyFitModeAndRender();
    }

    /// <summary>Rotates PDF page rendering clockwise in 90-degree increments.</summary>
    public void RotateClockwise()
    {
        _rotationDegrees = (_rotationDegrees + 90) % 360;
        if (_fitMode != FitMode.Manual)
        {
            ApplyFitModeAndRender();
        }
        else
        {
            _ = RenderActivePageAsync();
        }
    }

    private void SetZoom(double nextZoom)
    {
        _zoom = Math.Clamp(nextZoom, MinZoom, MaxZoom);
        UpdateZoomDisplay(_zoom);
        if (_session is not null)
        {
            _ = RenderActivePageAsync();
        }
    }

    private void ApplyFitModeAndRender()
    {
        if (_session is null)
        {
            return;
        }

        var (pageW, pageH) = GetEffectivePageLogicalSize(_currentPageIndex);
        double viewportW = Math.Max(120, PageScrollViewer.ActualWidth - 56);
        double viewportH = Math.Max(120, PageScrollViewer.ActualHeight - 96);

        double nextZoom = _fitMode switch
        {
            FitMode.FitWidth => viewportW / pageW,
            FitMode.FitPage => Math.Min(viewportW / pageW, viewportH / pageH),
            _ => _zoom
        };

        _zoom = Math.Clamp(nextZoom, MinZoom, MaxZoom);
        UpdateZoomDisplay(_zoom);
        _ = RenderActivePageAsync();
    }

    private (double Width, double Height) GetEffectivePageLogicalSize(int pageIndex)
    {
        if (_session is null || pageIndex < 0 || pageIndex >= _session.PageCount)
        {
            return (612, 792);
        }

        var size = _session.TryGetPageSizeDip((uint)pageIndex);
        if (size is not { } dims)
        {
            return (612, 792);
        }

        return _rotationDegrees is 90 or 270 ? (dims.Height, dims.Width) : (dims.Width, dims.Height);
    }

    private async Task RenderActivePageAsync()
    {
        if (_session is null)
        {
            return;
        }

        _pageRenderCts?.Cancel();
        _pageRenderCts?.Dispose();
        _pageRenderCts = new CancellationTokenSource();
        var ct = _pageRenderCts.Token;

        var session = _session;
        int pageIndex = _currentPageIndex;
        int rotation = _rotationDegrees;
        double zoom = _zoom;

        var size = session.TryGetPageSizeDip((uint)pageIndex);
        if (size is not { } pageDims)
        {
            return;
        }

        double rawW = pageDims.Width;
        double rawH = pageDims.Height;
        double dpiScale = Math.Max(1.0, VisualTreeHelper.GetDpi(this).DpiScaleX);

        uint renderW = (uint)Math.Clamp(Math.Round(rawW * zoom * dpiScale), 64, PdfDocumentHelper.MaxRenderEdgePixels);
        uint renderH = (uint)Math.Clamp(Math.Round(rawH * zoom * dpiScale), 64, PdfDocumentHelper.MaxRenderEdgePixels);

        byte[]? pngBytes;
        try
        {
            pngBytes = await session
                .RenderPageToPngBytesAsync((uint)pageIndex, renderW, renderH, ct)
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            if (!ct.IsCancellationRequested && ReferenceEquals(_session, session))
            {
                StatusOverlayText.Text = "Unable to render PDF page.";
                StatusOverlayText.Visibility = Visibility.Visible;
            }

            return;
        }

        if (ct.IsCancellationRequested || pngBytes is null || !ReferenceEquals(_session, session))
        {
            return;
        }

        BitmapSource? bitmap = await Task.Run(() => ImageHelper.LoadBitmapFromBytes(pngBytes), ct)
            .ConfigureAwait(true);
        if (ct.IsCancellationRequested || bitmap is null || !ReferenceEquals(_session, session))
        {
            return;
        }

        if (rotation != 0)
        {
            var rotated = new TransformedBitmap(bitmap, new RotateTransform(rotation));
            rotated.Freeze();
            bitmap = rotated;
        }

        double displayW = (rotation is 90 or 270 ? rawH : rawW) * zoom;
        double displayH = (rotation is 90 or 270 ? rawW : rawH) * zoom;

        StatusOverlayText.Visibility = Visibility.Collapsed;
        PageImage.Width = displayW;
        PageImage.Height = displayH;
        PageImage.Source = bitmap;
        PagePaperBorder.Visibility = Visibility.Visible;
    }

    private void StartThumbnailRendering(
        PdfDocumentHelper.LoadedPdfSession session,
        CancellationToken loadCt,
        int centerIndex = 0,
        bool force = true)
    {
        if (_pageThumbnails.Count == 0)
        {
            return;
        }

        int clampedCenter = Math.Clamp(centerIndex, 0, _pageThumbnails.Count - 1);
        if (!force && Math.Abs(clampedCenter - _lastThumbWindowCenter) < 16)
        {
            return;
        }

        _lastThumbWindowCenter = clampedCenter;
        _thumbRenderCts?.Cancel();
        _thumbRenderCts?.Dispose();
        _thumbRenderCts = CancellationTokenSource.CreateLinkedTokenSource(loadCt);
        var ct = _thumbRenderCts.Token;

        if (_pageThumbnails.Count > ThumbRetainThreshold)
        {
            var (retainStart, retainEnd) = ThumbnailWindowHelper.ComputeRange(clampedCenter, _pageThumbnails.Count, ThumbRetainHalfSize);
            for (int i = 0; i < _pageThumbnails.Count; i++)
            {
                if ((i < retainStart || i > retainEnd) && _pageThumbnails[i].Thumbnail is not null)
                {
                    _pageThumbnails[i].Thumbnail = null;
                }
            }
        }

        var (loadStart, loadEnd) = ThumbnailWindowHelper.ComputeRange(clampedCenter, _pageThumbnails.Count, ThumbWindowHalfSize);
        var order = ThumbnailWindowHelper.BuildOutwardIndices(clampedCenter, loadStart, loadEnd);
        var items = new List<PdfPageThumbnailItem>(order.Count);
        foreach (int idx in order)
        {
            var entry = _pageThumbnails[idx];
            if (entry.Thumbnail is null)
            {
                items.Add(entry);
            }
        }

        if (items.Count == 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            foreach (var entry in items)
            {
                if (ct.IsCancellationRequested || !ReferenceEquals(_session, session))
                {
                    break;
                }

                try
                {
                    byte[]? png = await session
                        .RenderPageToPngBytesAsync(entry.PageIndex, targetWidth: 160, targetHeight: 0, ct)
                        .ConfigureAwait(false);
                    BitmapSource? bmp = png is not null ? ImageHelper.LoadBitmapFromBytes(png) : null;
                    if (bmp is null || ct.IsCancellationRequested)
                    {
                        continue;
                    }

                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (!ct.IsCancellationRequested && ReferenceEquals(_session, session))
                        {
                            entry.Thumbnail = bmp;
                        }
                    });
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception)
                {
                    // Skip broken page thumbnail gracefully.
                }
            }
        }, ct);
    }

    private void PageThumbnailListBox_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_session is null ||
            _loadCts is not { } activeLoadCts ||
            _pageThumbnails.Count <= ThumbRetainThreshold ||
            (e.VerticalChange == 0 && e.ViewportHeightChange == 0))
        {
            return;
        }

        if (e.ExtentHeight > 0)
        {
            double fraction = (e.VerticalOffset + (e.ViewportHeight * 0.5)) / e.ExtentHeight;
            int estimatedCenter = (int)Math.Round(fraction * _pageThumbnails.Count);
            StartThumbnailRendering(_session, activeLoadCts.Token, estimatedCenter, force: false);
        }
    }

    private void UpdatePageIndicator()
    {
        int count = PageCount;
        PageNumberTextBox.Text = count > 0
            ? (_currentPageIndex + 1).ToString(CultureInfo.InvariantCulture)
            : "0";
        TotalPagesText.Text = string.Create(CultureInfo.InvariantCulture, $" / {count}");
    }

    private void UpdateZoomDisplay(double zoom)
    {
        ZoomPercentText.Text = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(zoom * 100):0}%");
    }

    private void MarkCurrentThumbnail(int activeIndex)
    {
        _suppressThumbSelection = true;
        try
        {
            PdfPageThumbnailItem? match = null;
            foreach (var item in _pageThumbnails)
            {
                bool isCurrent = (int)item.PageIndex == activeIndex;
                item.IsCurrent = isCurrent;
                if (isCurrent)
                {
                    match = item;
                }
            }

            if (match is not null)
            {
                PageThumbnailListBox.SelectedItem = match;
                PageThumbnailListBox.ScrollIntoView(match);
            }
        }
        finally
        {
            _suppressThumbSelection = false;
        }
    }

    private void CommitPageNumberJump()
    {
        if (_session is null)
        {
            return;
        }

        if (int.TryParse(PageNumberTextBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int oneBased))
        {
            GoToPage(oneBased - 1);
        }
        else
        {
            UpdatePageIndicator();
        }
    }

    private void ToggleThumbnailsButton_Click(object sender, RoutedEventArgs e)
    {
        _isThumbnailsVisible = !_isThumbnailsVisible;
        ThumbnailsColumn.Width = _isThumbnailsVisible ? new GridLength(138) : new GridLength(0);
        ThumbnailPaneBorder.Visibility = _isThumbnailsVisible ? Visibility.Visible : Visibility.Collapsed;
        if (_session is not null && _fitMode != FitMode.Manual)
        {
            Dispatcher.BeginInvoke(ApplyFitModeAndRender);
        }
    }

    private void PrevFileButton_Click(object sender, RoutedEventArgs e) => PreviousFileRequested?.Invoke();

    private void NextFileButton_Click(object sender, RoutedEventArgs e) => NextFileRequested?.Invoke();

    private void PrevPageButton_Click(object sender, RoutedEventArgs e) => PreviousPage();

    private void NextPageButton_Click(object sender, RoutedEventArgs e) => NextPage();

    private void ZoomOutButton_Click(object sender, RoutedEventArgs e) => ZoomOut();

    private void ZoomInButton_Click(object sender, RoutedEventArgs e) => ZoomIn();

    private void FitWidthButton_Click(object sender, RoutedEventArgs e) => FitWidth();

    private void FitPageButton_Click(object sender, RoutedEventArgs e) => FitPage();

    private void ActualSizeButton_Click(object sender, RoutedEventArgs e) => ResetZoom();

    private void RotateButton_Click(object sender, RoutedEventArgs e) => RotateClockwise();

    private void PageThumbnailListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressThumbSelection || PageThumbnailListBox.SelectedItem is not PdfPageThumbnailItem item)
        {
            return;
        }

        GoToPage((int)item.PageIndex);
    }

    private void PageNumberTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitPageNumberJump();
            e.Handled = true;
        }
    }

    private void PageNumberTextBox_LostFocus(object sender, RoutedEventArgs e) => CommitPageNumberJump();

    private void PageScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_session is null)
        {
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            _fitMode = FitMode.Manual;
            double factor = e.Delta > 0 ? 1.15 : 1.0 / 1.15;
            SetZoom(_zoom * factor);
            e.Handled = true;
            return;
        }

        // At scroll top/bottom boundaries when fitted, allow convenient wheel page turn.
        if (PageScrollViewer.ScrollableHeight <= 1.0)
        {
            if (e.Delta < 0)
            {
                NextPage();
            }
            else if (e.Delta > 0)
            {
                PreviousPage();
            }

            e.Handled = true;
        }
    }

    private void PageScrollViewer_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            if (_fitMode == FitMode.FitPage)
            {
                ResetZoom();
            }
            else
            {
                FitPage();
            }

            e.Handled = true;
            return;
        }

        if (PageScrollViewer.ScrollableWidth <= 0 && PageScrollViewer.ScrollableHeight <= 0)
        {
            return;
        }

        _isPanning = true;
        _panStartPoint = e.GetPosition(PageScrollViewer);
        _panStartHOffset = PageScrollViewer.HorizontalOffset;
        _panStartVOffset = PageScrollViewer.VerticalOffset;
        PageScrollViewer.CaptureMouse();
    }

    private void PageScrollViewer_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning)
        {
            return;
        }

        var current = e.GetPosition(PageScrollViewer);
        PageScrollViewer.ScrollToHorizontalOffset(_panStartHOffset - (current.X - _panStartPoint.X));
        PageScrollViewer.ScrollToVerticalOffset(_panStartVOffset - (current.Y - _panStartPoint.Y));
    }

    private void PageScrollViewer_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPanning)
        {
            return;
        }

        _isPanning = false;
        PageScrollViewer.ReleaseMouseCapture();
    }
}
