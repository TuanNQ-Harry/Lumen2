using System.Windows;
using Lumen2.App.ViewModels;

namespace Lumen2.App.Views;

/// <summary>Modal window showing technical media file metadata.</summary>
public partial class MediaInfoWindow : Window
{
    private CancellationTokenSource? _probeCts;

    /// <summary>Initializes the metadata window for <paramref name="viewModel"/>.</summary>
    public MediaInfoWindow(MediaInfoViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        DataContext = viewModel;
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MediaInfoViewModel vm)
        {
            return;
        }

        _probeCts = new CancellationTokenSource();
        await vm.EnsureProbedAsync(_probeCts.Token).ConfigureAwait(true);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _probeCts?.Cancel();
        _probeCts?.Dispose();
        _probeCts = null;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
