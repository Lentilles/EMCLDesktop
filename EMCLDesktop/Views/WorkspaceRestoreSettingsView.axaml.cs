using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using EMCLDesktop.Services;

namespace EMCLDesktop.Views;

public partial class WorkspaceRestoreSettingsView : UserControl
{
    public WorkspaceRestoreSettingsView()
    {
        InitializeComponent();
        DataContext = ApplicationSettings.Default;
        IsVisible = Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime;
    }
}
