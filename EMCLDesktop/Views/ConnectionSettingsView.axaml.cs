using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using System.Linq;
using EMCLDesktop.ViewModels;

namespace EMCLDesktop.Views;

public partial class ConnectionSettingsView : UserControl
{
    public event System.Action<string>? CurrentSectionChanged;

    public void NavigateTo(string section)
    {
        var target = section switch
        {
            "Connection" => ConnectionSection,
            "Address" => AddressSection,
            "Association" => AssociationSection,
            "HighGMAC" => HighGmacSection,
            "Exchange" => ExchangeSection,
            "Advanced" => AdvancedSection,
            _ => null
        };
        if (target?.TranslatePoint(new Point(), SettingsScroll) is not { } position) return;
        SettingsScroll.Offset = new Vector(0, SettingsScroll.Offset.Y + position.Y);
        UpdateCurrentSection();
    }

    private void SettingsScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (e.Source == SettingsScroll) UpdateCurrentSection();
    }

    private void UpdateCurrentSection()
    {
        if (SettingsScroll.Viewport.Height <= 0) return;
        var sections = new (string Name, Control Section)[]
        {
            ("Connection", ConnectionSection), ("Address", AddressSection),
            ("Association", AssociationSection), ("HighGMAC", HighGmacSection),
            ("Exchange", ExchangeSection), ("Advanced", AdvancedSection)
        };
        double maxOffset = System.Math.Max(0, SettingsScroll.Extent.Height - SettingsScroll.Viewport.Height);
        string current = "Connection";
        if (maxOffset > 0 && SettingsScroll.Offset.Y >= maxOffset - 1)
            current = "Advanced";
        else
            foreach (var (name, section) in sections)
                if (section.IsVisible && section.TranslatePoint(new Point(), SettingsScroll) is { } position && position.Y <= 1)
                    current = name;
        CurrentSectionChanged?.Invoke(current);
    }

    private void ToggleConformanceClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel) return;
        var select = viewModel.ConformanceOptions.Any(option => !option.IsSelected);
        foreach (var option in viewModel.ConformanceOptions) option.IsSelected = select;
    }

    public ConnectionSettingsView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (DataContext is MainViewModel viewModel && viewModel.IsSerial)
                viewModel.RefreshSerialPortsCommand.Execute(null);
        };
    }
}
