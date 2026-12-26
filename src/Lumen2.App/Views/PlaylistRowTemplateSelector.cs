using System.Windows;
using System.Windows.Controls;
using Lumen2.App.ViewModels;

namespace Lumen2.App.Views;

public sealed class PlaylistRowTemplateSelector : DataTemplateSelector
{
    public DataTemplate? GroupHeaderTemplate { get; set; }
    public DataTemplate? MediaItemTemplate { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container) =>
        item is PlaylistItemViewModel row && row.IsGroupHeader ? GroupHeaderTemplate : MediaItemTemplate;
}
