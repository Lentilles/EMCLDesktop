using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using EMCLDesktop.Services.TableQuery;

namespace EMCLDesktop.Views.Controls;

public partial class TableSearch : UserControl
{
    public static readonly StyledProperty<IReadOnlyList<QueryColumn>> ColumnsProperty =
        AvaloniaProperty.Register<TableSearch, IReadOnlyList<QueryColumn>>(nameof(Columns), []);
    public static readonly StyledProperty<string> ExpressionProperty =
        AvaloniaProperty.Register<TableSearch, string>(nameof(Expression), "");
    public static readonly StyledProperty<Func<string, QueryResult>?> ValidateProperty =
        AvaloniaProperty.Register<TableSearch, Func<string, QueryResult>?>(nameof(Validate));
    public static readonly StyledProperty<Action<string, QueryNode?>?> ApplyProperty =
        AvaloniaProperty.Register<TableSearch, Action<string, QueryNode?>?>(nameof(Apply));
    public static readonly StyledProperty<Func<string, int, IReadOnlyList<QueryColumn>, IReadOnlyList<SearchSuggestion>>?> SuggestProperty =
        AvaloniaProperty.Register<TableSearch, Func<string, int, IReadOnlyList<QueryColumn>, IReadOnlyList<SearchSuggestion>>?>(nameof(Suggest));

    public IReadOnlyList<QueryColumn> Columns { get => GetValue(ColumnsProperty); set => SetValue(ColumnsProperty, value); }
    public string Expression { get => GetValue(ExpressionProperty); set => SetValue(ExpressionProperty, value); }
    public Func<string, QueryResult>? Validate { get => GetValue(ValidateProperty); set => SetValue(ValidateProperty, value); }
    public Action<string, QueryNode?>? Apply { get => GetValue(ApplyProperty); set => SetValue(ApplyProperty, value); }
    public Func<string, int, IReadOnlyList<QueryColumn>, IReadOnlyList<SearchSuggestion>>? Suggest
    {
        get => GetValue(SuggestProperty);
        set => SetValue(SuggestProperty, value);
    }

    private IDisposable? pending;
    private int revision;
    private bool syncing;

    public TableSearch()
    {
        InitializeComponent();
        SearchBox.PropertyChanged += SearchBoxChanged;
        SearchBox.AddHandler(KeyDownEvent, SearchKeyDown, RoutingStrategies.Tunnel);
        SearchBox.LostFocus += (_, _) => SuggestionsPopup.IsOpen = false;
        SuggestionsList.AddHandler(PointerPressedEvent, SuggestionPressed, RoutingStrategies.Tunnel);
        AttachedToVisualTree += (_, _) => SyncExpression();
        DetachedFromVisualTree += (_, _) =>
        {
            CancelPending();
            SuggestionsPopup.IsOpen = false;
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (SearchBox is null) return;
        if (change.Property == ExpressionProperty || change.Property == ColumnsProperty ||
            change.Property == ApplyProperty || change.Property == ValidateProperty)
            SyncExpression();
        else if (change.Property == SuggestProperty)
            SuggestionsPopup.IsOpen = false;
    }

    private void SyncExpression()
    {
        CancelPending();
        SuggestionsPopup.IsOpen = false;
        ErrorLabel.IsVisible = false;
        syncing = true;
        try
        {
            SearchBox.Text = Expression ?? "";
            ClearButton.IsVisible = !string.IsNullOrEmpty(SearchBox.Text);
        }
        finally
        {
            syncing = false;
        }
    }

    private void CancelPending()
    {
        revision++;
        pending?.Dispose();
        pending = null;
    }

    private void SearchBoxChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (syncing) return;
        if (change.Property == TextBox.TextProperty)
        {
            CancelPending();
            ErrorLabel.IsVisible = false;
            string text = SearchBox.Text ?? "";
            ClearButton.IsVisible = text.Length > 0;
            int current = revision;
            pending = DispatcherTimer.RunOnce(() => CheckExpression(text, current), TimeSpan.FromMilliseconds(300));
        }
        else if (change.Property != TextBox.CaretIndexProperty) return;

        ShowSuggestions();
    }

    private void CheckExpression(string text, int current)
    {
        if (revision != current || Validate is null) return;
        pending = null;
        var result = Validate(text);
        if (revision != current) return;
        if (result.Error is { } error)
        {
            ErrorLabel.Text = $"Позиция {error.Start + 1} · {error.Message}";
            ErrorLabel.IsVisible = true;
            return;
        }
        Apply?.Invoke(text, result.Root);
    }

    private void ShowSuggestions(bool requested = false)
    {
        string text = SearchBox.Text ?? "";
        var suggestions = SearchBox.IsFocused && (requested || text.Length > 0)
            ? Suggest?.Invoke(text, Math.Clamp(SearchBox.CaretIndex, 0, text.Length), Columns)
            : null;
        if (suggestions is not { Count: > 0 })
        {
            SuggestionsPopup.IsOpen = false;
            return;
        }
        SuggestionsList.ItemsSource = suggestions;
        SuggestionsList.SelectedIndex = 0;
        SuggestionsPopup.IsOpen = true;
    }

    private void SearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.Control)
            ShowSuggestions(requested: true);
        else if (!SuggestionsPopup.IsOpen) return;
        else if (e.Key == Key.Escape)
            SuggestionsPopup.IsOpen = false;
        else if (e.Key is Key.Down or Key.Up)
        {
            int step = e.Key == Key.Down ? 1 : -1;
            SuggestionsList.SelectedIndex = Math.Clamp(SuggestionsList.SelectedIndex + step, 0, SuggestionsList.ItemCount - 1);
            SuggestionsList.ScrollIntoView(SuggestionsList.SelectedIndex);
        }
        else if ((e.Key is Key.Enter or Key.Tab) && SuggestionsList.SelectedItem is SearchSuggestion selected)
            InsertSuggestion(selected);
        else return;
        e.Handled = true;
    }

    private void SuggestionPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is not Visual source ||
            source.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is not SearchSuggestion suggestion)
            return;
        e.Handled = true;
        InsertSuggestion(suggestion);
    }

    private void InsertSuggestion(SearchSuggestion suggestion)
    {
        string text = SearchBox.Text ?? "";
        SuggestionsPopup.IsOpen = false;
        SearchBox.Text = text.Remove(suggestion.Start, suggestion.Length).Insert(suggestion.Start, suggestion.Insertion);
        SearchBox.CaretIndex = suggestion.Start + (suggestion.CaretOffset ?? suggestion.Insertion.Length);
        SearchBox.ClearSelection();
        SearchBox.Focus();
    }

    private void ClearClick(object? sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        SearchBox.Focus();
    }
}
