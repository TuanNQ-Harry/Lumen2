using System.Windows;
using Microsoft.Win32;
using Lumen2.App.ViewModels;

namespace Lumen2.App.Views;

/// <summary>Non-modal six-tab Sub &amp; Dub Studio window.</summary>
public partial class SubDubStudioWindow : Window
{
    private readonly SubDubStudioViewModel _viewModel;
    private readonly Action<string>? _exportCallback;

    public SubDubStudioWindow(SubDubStudioViewModel viewModel, Action<string>? exportCallback = null)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _exportCallback = exportCallback;
        InitializeComponent();
        DataContext = viewModel;
        RestoreStudioBounds();
        _viewModel.ExportDubRequested += OnExportDubRequested;
        Closed += OnClosed;
    }

    private void RestoreStudioBounds()
    {
        var c = _viewModel.ConfigService.GetSnapshot();
        if (double.IsFinite(c.StudioWindowWidth) && c.StudioWindowWidth >= MinWidth) Width = c.StudioWindowWidth;
        if (double.IsFinite(c.StudioWindowHeight) && c.StudioWindowHeight >= MinHeight) Height = c.StudioWindowHeight;
        var area = SystemParameters.WorkArea;
        if (double.IsFinite(c.StudioWindowLeft) && double.IsFinite(c.StudioWindowTop) && c.StudioWindowLeft + 80 > area.Left && c.StudioWindowLeft < area.Right - 80 && c.StudioWindowTop + 40 > area.Top && c.StudioWindowTop < area.Bottom - 40) { Left = c.StudioWindowLeft; Top = c.StudioWindowTop; }
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }

    private void OnExportDubRequested()
    {
        var dialog = new SaveFileDialog
        {
            Filter = "Matroska Video (*.mkv)|*.mkv|MP4 Video (*.mp4)|*.mp4",
            FileName = "dubbed.mkv"
        };
        if (dialog.ShowDialog(this) == true)
        {
            _exportCallback?.Invoke(dialog.FileName);
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        var area = SystemParameters.WorkArea;
        bool validBounds = double.IsFinite(Left) && double.IsFinite(Top) && double.IsFinite(Width) && double.IsFinite(Height) &&
                           Width >= MinWidth && Height >= MinHeight && Left + 80 > area.Left && Left < area.Right - 80 && Top + 40 > area.Top && Top < area.Bottom - 40;
        _viewModel.ConfigService.Update(x =>
        {
            if (validBounds)
            {
                x.StudioWindowLeft = Left;
                x.StudioWindowTop = Top;
                x.StudioWindowWidth = Width;
                x.StudioWindowHeight = Height;
            }
        });
        _viewModel.ExportDubRequested -= OnExportDubRequested;
        _viewModel.Dispose();
    }
}
