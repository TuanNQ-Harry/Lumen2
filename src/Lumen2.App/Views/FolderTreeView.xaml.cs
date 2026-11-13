using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Lumen2.App.ViewModels;

namespace Lumen2.App.Views;

/// <summary>Sidebar folder tree browser built with pure WPF.</summary>
public partial class FolderTreeView : UserControl
{
    /// <summary>Initializes the folder tree view.</summary>
    public FolderTreeView()
    {
        InitializeComponent();
    }

    /// <summary>Raised when the user right-clicks a folder node.</summary>
    public event Action<FolderTreeItem, FrameworkElement>? ItemContextMenuRequested;

    private void DirectoryTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (DataContext is FolderTreeViewModel vm && e.NewValue is FolderTreeItem item)
        {
            vm.SelectedItem = item;
        }
    }

    private void DirectoryTree_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        while (source is not null && source is not TreeViewItem)
        {
            source = VisualTreeHelper.GetParent(source);
        }

        if (source is TreeViewItem tvi && tvi.DataContext is FolderTreeItem folder)
        {
            tvi.IsSelected = true;
            ItemContextMenuRequested?.Invoke(folder, tvi);
            e.Handled = true;
        }
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is FolderTreeViewModel vm)
        {
            vm.LoadRoots();
        }
    }
}
