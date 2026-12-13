using Avalonia.Controls;
using Avalonia.Interactivity;

namespace EMCLDesktop.Views;

public partial class CustomObjectDialog : UserControl
{
    public CustomObjectDialog() => InitializeComponent();

    internal event EventHandler? CloseRequested;
    internal event EventHandler? AddRequested;
    internal void FocusObis() => ObisInput.Focus();

    private void CloseClick(object? sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);
    private void AddClick(object? sender, RoutedEventArgs e) => AddRequested?.Invoke(this, EventArgs.Empty);
}
