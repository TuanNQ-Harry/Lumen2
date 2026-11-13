using System.Windows;
using Lumen2.App.ViewModels;

namespace Lumen2.App.Input;

/// <summary>Handles file and folder drag-and-drop onto the player window.</summary>
public sealed class DragDropHandler
{
    private readonly MainViewModel _vm;

    /// <summary>Creates a drag-and-drop handler wired to <paramref name="viewModel"/>.</summary>
    public DragDropHandler(MainViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _vm = viewModel;
    }

    /// <summary>Attaches drop handlers to a WPF element.</summary>
    public void Attach(UIElement target)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.AllowDrop = true;
        target.DragOver += OnDragOver;
        target.Drop += OnDrop;
    }

    private static void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = ResolveDragEffect(e.Data);
        if (e.Effects != DragDropEffects.None)
        {
            e.Handled = true;
        }
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Handled = true;
            _ = HandleFileDropAsync(e.Data);
        }
    }

    /// <summary>Determines drag feedback effect cleanly for an incoming <see cref="IDataObject"/>.</summary>
    internal static DragDropEffects ResolveDragEffect(IDataObject? data) =>
        data is not null && data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;

    /// <summary>Processes dropped file or folder paths cleanly through <see cref="MainViewModel"/>.</summary>
    internal async Task<bool> HandleFileDropAsync(IDataObject? data)
    {
        if (data?.GetData(DataFormats.FileDrop) is not string[] droppedPaths || droppedPaths.Length == 0)
        {
            return false;
        }

        await _vm.OpenPathsAsync(droppedPaths, autoplayFirst: true).ConfigureAwait(false);
        return true;
    }
}
