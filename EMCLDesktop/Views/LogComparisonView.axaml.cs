using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using EMCLDesktop.ViewModels;

namespace EMCLDesktop.Views;

public partial class LogComparisonView : UserControl
{
    public LogComparisonView() => InitializeComponent();

    private void FindNextClick(object? sender, RoutedEventArgs e) => FindPacket(false);
    private void FindPreviousClick(object? sender, RoutedEventArgs e) => FindPacket(true);

    private void PacketSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        FindPacket(e.KeyModifiers.HasFlag(KeyModifiers.Shift));
        e.Handled = true;
    }

    private void FindPacket(bool backwards)
    {
        if (DataContext is LogComparisonViewModel vm && vm.FindPacket(backwards))
            PacketList.ScrollIntoView(vm.SelectedRow!);
    }

    private void LeftByteClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ComparisonByte cell }) SelectByte(cell.Left);
    }

    private void RightByteClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ComparisonByte cell }) SelectByte(cell.Right);
    }

    private void SelectByte(InspectorByteViewModel? value)
    {
        if (DataContext is not LogComparisonViewModel vm || value is null) return;
        vm.SelectByte(value);
        if (vm.SelectedField is { } field && FieldList.IsVisible) FieldList.ScrollIntoView(field);
    }

    private void FieldSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not LogComparisonViewModel vm || !vm.ShowBoth) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (vm.HighlightedRow >= 0 && vm.HighlightedRow < ByteList.ItemCount)
                ByteList.ScrollIntoView(vm.HighlightedRow);
        }, DispatcherPriority.Loaded);
    }
}
