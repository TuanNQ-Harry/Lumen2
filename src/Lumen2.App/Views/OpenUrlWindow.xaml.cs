using System.Windows;
using System.Windows.Input;

namespace Lumen2.App.Views;

/// <summary>Modal prompt for opening a media stream or URL.</summary>
public partial class OpenUrlWindow : Window
{
    /// <summary>Initializes the URL prompt dialog.</summary>
    public OpenUrlWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => UrlTextBox.Focus();
    }

    /// <summary>Validated media URL entered by the user.</summary>
    public string? EnteredUrl { get; private set; }

    private void OpenButton_Click(object sender, RoutedEventArgs e) => TryAccept();

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void UrlTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            TryAccept();
            e.Handled = true;
        }
    }

    private void TryAccept()
    {
        var raw = UrlTextBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(raw) || !Uri.TryCreate(raw, UriKind.Absolute, out _))
        {
            ErrorText.Text = "Please enter a valid URL (e.g., https://... or rtsp://...).";
            ErrorText.Visibility = Visibility.Visible;
            return;
        }

        EnteredUrl = raw;
        DialogResult = true;
        Close();
    }
}
