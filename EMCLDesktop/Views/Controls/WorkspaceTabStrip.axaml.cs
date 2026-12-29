using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using EMCLDesktop.ViewModels;

namespace EMCLDesktop.Views.Controls;

public partial class WorkspaceTabStrip : UserControl
{
    private WorkspaceTabs? workspaces;
    public event Action<Control, WorkspaceTab>? RenameRequested;

    public WorkspaceTabStrip()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (workspaces is not null) workspaces.PropertyChanged -= WorkspacesChanged;
            workspaces = DataContext as WorkspaceTabs;
            if (workspaces is not null) workspaces.PropertyChanged += WorkspacesChanged;
        };
    }

    private void WorkspacesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(WorkspaceTabs.SelectedTab)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (workspaces?.SelectedTab is { } tab) TabItems.ContainerFromItem(tab)?.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    private void ScrollTabs(object? sender, PointerWheelEventArgs e)
    {
        if (TabScroll.ScrollBarMaximum.X <= 0 || e.Delta.Y == 0) return;
        TabScroll.Offset = new Vector(TabScroll.Offset.X - e.Delta.Y * 80, 0);
        e.Handled = true;
    }

    private void NewClick(object? sender, RoutedEventArgs e) => workspaces?.NewTab();

    private void SelectClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: WorkspaceTab tab }) workspaces?.Select(tab);
    }

    private void CloseClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: WorkspaceTab tab }) workspaces?.Close(tab);
    }

    private void RenameClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: WorkspaceTab tab })
            RenameRequested?.Invoke(TabItems.ContainerFromItem(tab) ?? this, tab);
    }
}
