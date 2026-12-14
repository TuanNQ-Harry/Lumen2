using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Lumen2.App.Helpers;
using Lumen2.App.Services;
using Lumen2.App.ViewModels;
using Lumen2.Core.Models;

namespace Lumen2.App.Views;

/// <summary>Thumbnail card grid browser for folders with video and image media.</summary>
public partial class ThumbnailGridView : UserControl
{
    private readonly BulkObservableCollection<ThumbnailItemViewModel> _cards = [];
    private readonly Dictionary<string, ThumbnailItemViewModel> _cardsByPath = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, List<ThumbnailItemViewModel>>? _duplicateCardsByPath;
    private readonly DispatcherTimer _scrollDebounceTimer;
    private ImageCacheService? _imageCache;
    private CancellationTokenSource? _loadCts;
    private ThumbnailItemViewModel? _playingCard;
    private string? _activePlayingPath;

    /// <summary>Initializes the thumbnail grid control.</summary>
    public ThumbnailGridView()
    {
        InitializeComponent();
        ThumbnailListBox.ItemsSource = _cards;
        _scrollDebounceTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(60)
        };
        _scrollDebounceTimer.Tick += (_, _) =>
        {
            _scrollDebounceTimer.Stop();
            LoadVisibleThumbnails();
        };
        Unloaded += (_, _) =>
        {
            _scrollDebounceTimer.Stop();
            CancelPendingLoads();
        };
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
        _scrollDebounceTimer.Stop();
        CancelPendingLoads();
        _activePlayingPath = currentPlayingPath;
        _playingCard = null;
        _cardsByPath.Clear();
        _duplicateCardsByPath?.Clear();

        var itemList = items as IReadOnlyList<PlaylistItem> ?? items.ToList();
        var built = new List<ThumbnailItemViewModel>(itemList.Count);
        _cardsByPath.EnsureCapacity(itemList.Count);

        foreach (var item in itemList)
        {
            bool isPlaying = !string.IsNullOrWhiteSpace(currentPlayingPath) &&
                             string.Equals(item.FilePath, currentPlayingPath, StringComparison.OrdinalIgnoreCase);
            var card = new ThumbnailItemViewModel(item)
            {
                IsPlaying = isPlaying
            };

            if (_imageCache is not null &&
                _imageCache.TryGetCached(item.FilePath, 240, out var cached) &&
                cached is not null)
            {
                card.Thumbnail = cached;
            }

            built.Add(card);
            if (_cardsByPath.TryAdd(card.FilePath, card))
            {
                if (isPlaying)
                {
                    _playingCard = card;
                }
            }
            else
            {
                _duplicateCardsByPath ??= new Dictionary<string, List<ThumbnailItemViewModel>>(StringComparer.OrdinalIgnoreCase);
                if (!_duplicateCardsByPath.TryGetValue(card.FilePath, out var dupes))
                {
                    dupes = [];
                    _duplicateCardsByPath[card.FilePath] = dupes;
                }

                dupes.Add(card);
            }
        }

        _cards.ReplaceAll(built);
        GridHeaderText.Text = string.Create(CultureInfo.InvariantCulture, $"Thumbnails ({_cards.Count})");
        Dispatcher.BeginInvoke(LoadVisibleThumbnails);
    }

    /// <summary>Updates the active playing highlight across cards.</summary>
    public void SetPlayingPath(string? filePath)
    {
        _activePlayingPath = filePath;

        if (_playingCard is not null &&
            (string.IsNullOrWhiteSpace(filePath) ||
             !string.Equals(_playingCard.FilePath, filePath, StringComparison.OrdinalIgnoreCase)))
        {
            SetCardPlayingState(_playingCard.FilePath, false);
            _playingCard = null;
        }

        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        if (_cardsByPath.TryGetValue(filePath, out var match))
        {
            SetCardPlayingState(filePath, true);
            _playingCard = match;
        }
    }

    private void SetCardPlayingState(string filePath, bool isPlaying)
    {
        if (_cardsByPath.TryGetValue(filePath, out var card))
        {
            card.IsPlaying = isPlaying;
        }

        if (_duplicateCardsByPath is not null &&
            _duplicateCardsByPath.TryGetValue(filePath, out var dupes))
        {
            foreach (var dupe in dupes)
            {
                dupe.IsPlaying = isPlaying;
            }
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
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = 4,
            CancellationToken = ct
        };

        _ = Task.Run(async () =>
        {
            try
            {
                await Parallel.ForEachAsync(candidates, parallelOptions, async (card, itemCt) =>
                {
                    var bmp = await cache
                        .GetThumbnailBitmapAsync(card.FilePath, card.MediaType, card.Item.Duration, 240, itemCt)
                        .ConfigureAwait(false);

                    if (bmp is null || itemCt.IsCancellationRequested)
                    {
                        return;
                    }

                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (!itemCt.IsCancellationRequested)
                        {
                            card.Thumbnail = bmp;
                        }
                    });
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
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

        if (FindItemsPanel(sv) is { } itemsPanel)
        {
            int childCount = VisualTreeHelper.GetChildrenCount(itemsPanel);
            for (int i = 0; i < childCount; i++)
            {
                if (VisualTreeHelper.GetChild(itemsPanel, i) is ListBoxItem container &&
                    container.DataContext is ThumbnailItemViewModel card &&
                    IsContainerInViewport(container, viewportBounds))
                {
                    visible.Add(card);
                }
            }
        }
        else if (_cards.Count <= 200)
        {
            foreach (var card in _cards)
            {
                if (ThumbnailListBox.ItemContainerGenerator.ContainerFromItem(card) is ListBoxItem container &&
                    IsContainerInViewport(container, viewportBounds))
                {
                    visible.Add(card);
                }
            }
        }

        return visible.Count > 0 ? visible : _cards.Take(40);
    }

    private bool IsContainerInViewport(ListBoxItem container, Rect viewportBounds)
    {
        if (container.ActualHeight <= 0)
        {
            return false;
        }

        var topLeft = container.TransformToAncestor(ThumbnailListBox).Transform(new Point(0, 0));
        var itemBounds = new Rect(topLeft, new Size(container.ActualWidth, container.ActualHeight));
        return viewportBounds.IntersectsWith(itemBounds);
    }

    private static Panel? FindItemsPanel(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Panel panel && panel.IsItemsHost)
            {
                return panel;
            }

            var nested = FindItemsPanel(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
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
            _scrollDebounceTimer.Stop();
            _scrollDebounceTimer.Start();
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
