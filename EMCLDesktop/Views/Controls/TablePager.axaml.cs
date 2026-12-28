using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace EMCLDesktop.Views.Controls;

public partial class TablePager : UserControl
{
    public static readonly StyledProperty<int> CurrentPageProperty =
        AvaloniaProperty.Register<TablePager, int>(nameof(CurrentPage), 1);
    public static readonly StyledProperty<int> PageCountProperty =
        AvaloniaProperty.Register<TablePager, int>(nameof(PageCount), 1);
    public static readonly StyledProperty<int> RowCountProperty =
        AvaloniaProperty.Register<TablePager, int>(nameof(RowCount));
    public static readonly StyledProperty<string> PageRangeProperty =
        AvaloniaProperty.Register<TablePager, string>(nameof(PageRange), "Строк нет");
    public static readonly StyledProperty<Action<int>?> GoToPageProperty =
        AvaloniaProperty.Register<TablePager, Action<int>?>(nameof(GoToPage));

    public int CurrentPage { get => GetValue(CurrentPageProperty); set => SetValue(CurrentPageProperty, value); }
    public int PageCount { get => GetValue(PageCountProperty); set => SetValue(PageCountProperty, value); }
    public int RowCount { get => GetValue(RowCountProperty); set => SetValue(RowCountProperty, value); }
    public string PageRange { get => GetValue(PageRangeProperty); set => SetValue(PageRangeProperty, value); }
    public Action<int>? GoToPage { get => GetValue(GoToPageProperty); set => SetValue(GoToPageProperty, value); }

    public TablePager()
    {
        InitializeComponent();
        PageInput.AddHandler(KeyDownEvent, PageKeyDown, RoutingStrategies.Tunnel);
        PageInput.LostFocus += (_, _) => ResetInput();
        PageInput.TextChanging += (_, _) => ErrorLabel.IsVisible = false;
        UpdateNavigation();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (PageInput is null) return;
        if (change.Property == PageRangeProperty)
            RangeLabel.Text = PageRange;
        else if (change.Property == CurrentPageProperty || change.Property == PageCountProperty ||
                 change.Property == RowCountProperty || change.Property == GoToPageProperty)
            UpdateNavigation();
    }

    private void UpdateNavigation()
    {
        bool enabled = RowCount > 0 && GoToPage is not null;
        PageInput.IsEnabled = enabled;
        Previous.IsEnabled = enabled && CurrentPage > 1;
        Next.IsEnabled = enabled && CurrentPage < PageCount;
        Total.Text = $"из {PageCount}";
        RangeLabel.Text = PageRange;
        ResetInput();
    }

    private void ResetInput()
    {
        ErrorLabel.IsVisible = false;
        PageInput.Text = CurrentPage.ToString(CultureInfo.InvariantCulture);
    }

    private void PageKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            ResetInput();
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (!TryParsePage(PageInput.Text, PageCount, out int page))
        {
            ErrorLabel.Text = $"Введите целый номер страницы от 1 до {PageCount}.";
            ErrorLabel.IsVisible = true;
            PageInput.SelectAll();
            return;
        }
        GoToPage?.Invoke(page);
        ResetInput();
        PageInput.SelectAll();
    }

    internal static bool TryParsePage(string? input, int pageCount, out int page) =>
        int.TryParse(input?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out page)
        && page >= 1 && page <= pageCount;

    private void PreviousClick(object? sender, RoutedEventArgs e) => GoToPage?.Invoke(CurrentPage - 1);
    private void NextClick(object? sender, RoutedEventArgs e) => GoToPage?.Invoke(CurrentPage + 1);
}
