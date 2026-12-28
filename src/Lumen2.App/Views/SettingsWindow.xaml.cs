using System.Windows;
using Lumen2.App.ViewModels;

namespace Lumen2.App.Views;

/// <summary>Modal settings dialog built with pure WPF dark styling.</summary>
public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel _viewModel;

    /// <summary>Initializes the settings window bound to <paramref name="viewModel"/>.</summary>
    public SettingsWindow(SettingsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        _viewModel.CloseRequested += OnCloseRequested;
        Closed += (_, _) =>
        {
            _viewModel.CloseRequested -= OnCloseRequested;
            _viewModel.DisposePreviewPlayer();
        };
    }

    private void OnCloseRequested()
    {
        DialogResult = true;
        Close();
    }
}
