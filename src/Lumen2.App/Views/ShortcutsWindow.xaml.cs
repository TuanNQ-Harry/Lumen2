using System.Windows;

namespace Lumen2.App.Views;

/// <summary>Modal keyboard and mouse shortcut reference dialog styled to match the Lumen2 dark theme.</summary>
public partial class ShortcutsWindow : Window
{
    /// <summary>Creates the shortcut cheatsheet window.</summary>
    public ShortcutsWindow()
    {
        InitializeComponent();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
