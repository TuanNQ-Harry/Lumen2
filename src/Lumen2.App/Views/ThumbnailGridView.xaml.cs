using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Lumen2.App.Services;
using Lumen2.App.ViewModels;
using Lumen2.Core.Models;

namespace Lumen2.App.Views;

/// <summary>Thumbnail card grid browser for folders with video and image media.</summary>
public partial class ThumbnailGridView : UserControl
{
    private readonly ObservableCollection<ThumbnailItemViewModel> _cards = [];
    private ImageCacheService? _imageCache;
    private CancellationTokenSource? _loadCts;
    private string? _activePlayingPath;

    /// <summary>Initializes the thumbnail grid control.</summary>
    public ThumbnailGridView()
    {
        InitializeComponent();
        ThumbnailListBox.ItemsSource = _cards;
    }

    /// <summary>Raised when a thumbnail card is double-clicked.</summary>
    public event Action<ThumbnailItemViewModel>? ItemActivated;

    /// <summary>Raised when thumbnail selection changes.</summary>
    public event Action<IReadOnlyList<string>>? SelectionChangedPaths;

    /// <summary>Attaches an <see cref="ImageCacheService"/> used for asynchronous card thumbnails.</summary>
    public void SetImageCache(ImageCacheService imageCache)
    {
        _imageCache = imageCache;
    }

    /// <summary>Populates grid cards from playlist items without eager bulk decoding.</summary>
    public void SetItems(IEnumerable<PlaylistItem> items, string? currentPlayingPath = null)
    {
        CancelPendingLoads();
        _activePlayingPath = currentPlayingPath;
        _cards.Clear();

        foreach (var item in items)
        {
            var card = new ThumbnailItemViewModel(item)
            {
                IsPlaying = !string.IsNullOrWhiteSpace(currentPlayingPath) &&
                            string.Equals(item.FilePath, currentPlayingPath, StringComparison.OrdinalIgnoreCase)
            };

            if (_imageCache is not null &&
                _imageCache.TryGetCached(item.FilePath, 240, out var cached) &&
                cached is not null)
            {
                card.Thumbnail = cached;
            }

            _cards.Add(card);
        }

        GridHeaderText.Text = string.Create(CultureInfo.InvariantCulture, $"Thumbnails ({_cards.Count})");
        Dispatcher.BeginInvoke(LoadVisibleThumbnails);
    }

    /// <summary>Updates the active playing highlight across cards.</summary>
    public void SetPlayingPath(string? filePath)
    {
        _activePlayingPath = filePath;
        foreach (var card in _cards)
        {
            card.IsPlaying = !string.IsNullOrWhiteSpace(filePath) &&
                             string.Equals(card.FilePath, filePath, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Returns the currently selected file paths in the grid.</summary>
    public IReadOnlyList<string> GetSelectedPaths() =>
        ThumbnailListBox.SelectedItems
            .OfType<ThumbnailItemViewModel>()
            .Select(c => c.FilePath)
            .ToList();

    private void CancelPendingLoads()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
    }

    private void LoadVisibleThumbnails()
    {
        if (_imageCache is null || _cards.Count == 0)
        {
            return;
        }

        CancelPendingLoads();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        var candidates = GetVisibleOrInitialCards().Where(c => c.Thumbnail is null).ToList();
        if (candidates.Count == 0)
        {
            return;
        }

        var cache = _imageCache;
        _ = Task.Run(async () =>
        {
            foreach (var card in candidates)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                var bmp = await cache
                    .GetThumbnailBitmapAsync(card.FilePath, card.MediaType, card.Item.Duration, 240, ct)
                    .ConfigureAwait(false);

                if (bmp is null || ct.IsCancellationRequested)
                {
                    continue;
                }

                await Dispatcher.InvokeAsync(() =>
                {
                    if (!ct.IsCancellationRequested)
                    {
                        card.Thumbnail = bmp;
                    }
                });
            }
        }, ct);
    }

    private IEnumerable<ThumbnailItemViewModel> GetVisibleOrInitialCards()
    {
        if (FindScrollViewer(ThumbnailListBox) is not { } sv || sv.ViewportHeight <= 0)
        {
            return _cards.Take(40);
        }

        var visible = new List<ThumbnailItemViewModel>();
        var viewportBounds = new Rect(0, 0, ThumbnailListBox.ActualWidth, ThumbnailListBox.ActualHeight);

        foreach (var card in _cards)
        {
            if (ThumbnailListBox.ItemContainerGenerator.ContainerFromItem(card) is not ListBoxItem container)
            {
                continue;
            }

            if (container.ActualHeight <= 0)
            {
                continue;
            }

            var topLeft = container.TransformToAncestor(ThumbnailListBox).Transform(new Point(0, 0));
            var itemBounds = new Rect(topLeft, new Size(container.ActualWidth, container.ActualHeight));
            if (viewportBounds.IntersectsWith(itemBounds))
            {
                visible.Add(card);
            }
        }

        return visible.Count > 0 ? visible : _cards.Take(40);
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer sv)
            {
                return sv;
            }

            var nested = FindScrollViewer(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private void ThumbnailListBox_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange != 0 || e.ViewportHeightChange != 0)
        {
            LoadVisibleThumbnails();
        }
    }

    private void ThumbnailListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ThumbnailListBox.SelectedItem is ThumbnailItemViewModel card)
        {
            ItemActivated?.Invoke(card);
        }
    }

    private void ThumbnailListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SelectionChangedPaths?.Invoke(GetSelectedPaths());
    }
}
