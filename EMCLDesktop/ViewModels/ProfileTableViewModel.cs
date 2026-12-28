using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using EMCL.Core.Values;
using EMCL.Objects.ProfileGeneric;
using EMCLDesktop.Services;
using EMCLDesktop.Services.TableQuery;
using SortKey = EMCLDesktop.Services.TableQuery.SortKey;

namespace EMCLDesktop.ViewModels;

public sealed partial class ProfileColumnViewModel(string obis, string name,
    OctetStringFormat? initialFormat = null) : ObservableObject
{
    private readonly List<ProfileCellViewModel> octetCells = [];

    public string Obis { get; } = obis;
    public string Name { get; } = name;
    public CaptureObject? Capture { get; init; }
    public QueryColumn Descriptor { get; private set; } = new(0, name, obis, ColumnType.Unknown);
    [ObservableProperty] public partial string SortLabel { get; internal set; } = "";
    internal Action<bool>? SortRequested { get; set; }
    public IReadOnlyList<OctetStringFormat> OctetFormats => OctetStringFormat.ReadOptions;
    [ObservableProperty] public partial bool HasOctets { get; private set; }
    [ObservableProperty]
    public partial OctetStringFormat? OctetFormat { get; set; } = initialFormat ?? OctetStringFormat.Hex;

    internal void Describe(int number, IReadOnlyList<ProfileRowViewModel> rows)
    {
        var type = ColumnType.Unknown;
        foreach (var row in rows)
        {
            if (row.Cells.Count < number) continue;
            var cellType = row.Cells[number - 1].QueryValue switch
            {
                decimal or double => ColumnType.Number,
                DateTimeOffset => ColumnType.DateTime,
                DateOnly => ColumnType.Date,
                TimeOnly => ColumnType.Time,
                bool => ColumnType.Boolean,
                string => ColumnType.Text,
                _ => ColumnType.Unknown
            };
            if (cellType == ColumnType.Unknown) continue;
            if (type != ColumnType.Unknown && type != cellType)
            {
                type = ColumnType.Mixed;
                break;
            }
            type = cellType;
        }
        Descriptor = new(number, Name, Obis == "—" ? null : Obis, type);
    }

    internal void RegisterOctetCell(ProfileCellViewModel cell)
    {
        octetCells.Add(cell);
        HasOctets = true;
    }

    partial void OnOctetFormatChanged(OctetStringFormat? value)
    {
        foreach (var cell in octetCells) cell.RefreshFormat();
    }
}

public sealed class ProfileCellViewModel : ObservableObject, IQueryCell
{
    private readonly string text;
    private readonly ProfileColumnViewModel? column;

    public ProfileCellViewModel(string value)
    {
        text = value;
        QueryValue = value;
    }

    internal ProfileCellViewModel(DlmsValue? value, ProfileColumnViewModel column)
    {
        Source = value;
        if (value is null)
        {
            text = "—";
            return;
        }
        if (DlmsDisplay.IsNumeric(value.Type))
        {
            text = DlmsDisplay.NumericDecimal(value);
            NumericHexValue = DlmsDisplay.NumericHex(value);
            QueryValue = value.Type is DlmsType.Float32 or DlmsType.Float64
                ? (object)Convert.ToDouble(value.Value, CultureInfo.InvariantCulture)
                : Convert.ToDecimal(value.Value, CultureInfo.InvariantCulture);
            return;
        }

        text = DlmsDisplay.Value(value);
        if (value.Type == DlmsType.OctetString)
        {
            this.column = column;
            column.RegisterOctetCell(this);
        }
        QueryValue = value.Type switch
        {
            DlmsType.Boolean => value.Value,
            DlmsType.VisibleString or DlmsType.Utf8String => text,
            DlmsType.Date or DlmsType.Time or DlmsType.DateTime => ReadDate(value),
            DlmsType.OctetString when column.OctetFormat == OctetStringFormat.DlmsDateTime => ReadDate(value),
            DlmsType.OctetString => text,
            _ => null
        };
        if (value.Type == DlmsType.DateTime && QueryValue is DateTimeOffset date &&
            value.Bytes[CosemDateTimeFields.Hundredths] != CosemDateTimeFields.Unspecified &&
            CosemDateTime.FromValue(value).Deviation != CosemDateTimeFields.UnspecifiedDeviation)
            text = date.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
    }

    public DlmsValue? Source { get; }
    public object? QueryValue { get; }
    public string DisplayText => HasNumber ? $"{Value}\n{NumericHexValue}" : Value;
    public string NumericHexValue { get; } = "";
    public bool HasNumber => NumericHexValue.Length != 0;

    public string Value => Source is { Type: DlmsType.OctetString } octets &&
        column?.OctetFormat is { } format && format != OctetStringFormat.Hex
        ? DlmsDisplay.OctetPreview(octets, format) ?? $"{DlmsDisplay.UnavailableOctetPreview(format)}. HEX\n{text}"
        : text;

    internal void RefreshFormat() => OnPropertyChanged(nameof(Value));

    private static object? ReadDate(DlmsValue value)
    {
        var bytes = value.Bytes;
        try
        {
            if (value.Type == DlmsType.Date && bytes.Length == DlmsValueSizes.Date)
                return new DateOnly((bytes[0] << 8) | bytes[1], bytes[2], bytes[3]);
            if (value.Type == DlmsType.Time && bytes.Length == DlmsValueSizes.Time)
                return new TimeOnly(bytes[0], bytes[1], bytes[2], bytes[3] * 10);
            if (bytes.Length != DlmsValueSizes.DateTime) return null;

            var date = CosemDateTime.FromValue(value);
            bool localTime = date.Deviation == CosemDateTimeFields.UnspecifiedDeviation;
            bool wholeSeconds = bytes[CosemDateTimeFields.Hundredths] == CosemDateTimeFields.Unspecified;
            if (!localTime && !wholeSeconds)
                return date.ToDateTimeOffset();

            // Compare local clock fields and whole seconds without changing the source octets.
            var local = bytes.ToArray();
            if (localTime)
            {
                local[CosemDateTimeFields.DeviationHigh] = 0;
                local[CosemDateTimeFields.DeviationLow] = 0;
            }
            if (wholeSeconds) local[CosemDateTimeFields.Hundredths] = 0;
            return new CosemDateTime(local).ToDateTimeOffset();
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            // Keep special DLMS fields visible, but omit them from ordered comparisons.
            return null;
        }
    }
}

public sealed record ProfileRowViewModel(int Number, IReadOnlyList<ProfileCellViewModel> Cells);

internal sealed record ProfileTableSettings(IReadOnlyList<CaptureObject?> Captures,
    string Expression, IReadOnlyList<SortKey> SortKeys);

public sealed class ProfileTableViewModel : ObservableObject
{
    private const int PageSize = 100;
    private readonly IReadOnlyList<ProfileRowViewModel> allRows;
    private IReadOnlyList<ProfileRowViewModel> resultRows;
    private QueryNode? filter;
    private readonly List<SortKey> sortKeys = [];

    public ProfileTableViewModel(IReadOnlyList<ProfileColumnViewModel> columns,
        IReadOnlyList<ProfileRowViewModel> rows)
    {
        Columns = columns;
        allRows = resultRows = rows;
        for (int i = 0; i < columns.Count; i++)
        {
            var column = columns[i];
            column.Describe(i + 1, rows);
            column.SortRequested = append => ToggleSort(column.Descriptor.Number, append);
            column.PropertyChanged += ColumnChanged;
        }
        QueryColumns = columns.Select(column => column.Descriptor).ToArray();
        Validate = text => ValueComparison.Prepare(ExpressionParser.Parse(text, QueryColumns), QueryColumns);
        Suggest = SearchSuggestions.Get;
        Apply = ApplySearch;
        GoToPage = SelectPage;
    }

    public IReadOnlyList<ProfileColumnViewModel> Columns { get; }
    public IReadOnlyList<QueryColumn> QueryColumns { get; }
    public string Expression { get; private set; } = "";
    public Func<string, QueryResult> Validate { get; }
    public Func<string, int, IReadOnlyList<QueryColumn>, IReadOnlyList<SearchSuggestion>> Suggest { get; }
    public Action<string, QueryNode?> Apply { get; }
    public Action<int> GoToPage { get; }
    public int TotalRowCount => allRows.Count;
    public int RowCount => resultRows.Count;
    public int CurrentPage { get; private set; } = 1;
    public int PageCount => RowCount == 0 ? 1 : (RowCount - 1) / PageSize + 1;
    private int Offset => (CurrentPage - 1) * PageSize;
    public IReadOnlyList<ProfileRowViewModel> Rows =>
        resultRows.Skip(Offset).Take(PageSize).ToArray();
    public string PageRange => RowCount == 0 ? "Строк нет" :
        $"Строки {Offset + 1}–{Offset + Math.Min(PageSize, RowCount - Offset)} из {RowCount}";
    public string PageSummary => RowCount == 0 ? "Строк нет" :
        $"Страница {CurrentPage} из {PageCount} · {PageRange}";
    public bool CanPreviousPage => CurrentPage > 1;
    public bool CanNextPage => CurrentPage < PageCount;

    public void PreviousPage() => SelectPage(CurrentPage - 1);
    public void NextPage() => SelectPage(CurrentPage + 1);

    public void SelectPage(int page)
    {
        if (page < 1 || page > PageCount || page == CurrentPage) return;
        CurrentPage = page;
        NotifyPageChanged();
    }

    private void ApplySearch(string text, QueryNode? root)
    {
        Expression = text;
        filter = root;
        OnPropertyChanged(nameof(Expression));
        RefreshRows();
    }

    public void ToggleSort(int column, bool append)
    {
        if (column < 1 || column > Columns.Count) return;
        int index = sortKeys.FindIndex(key => key.Column == column);
        var previous = index < 0 ? null : sortKeys[index];
        if (!append) sortKeys.Clear();
        else if (index >= 0) sortKeys.RemoveAt(index);
        if (previous == null)
            sortKeys.Add(new(column, false));
        else if (!previous.Descending)
            sortKeys.Insert(append ? index : 0, previous with { Descending = true });

        UpdateSortLabels();
        RefreshRows();
    }

    internal ProfileTableSettings CaptureSettings() =>
        new(Columns.Select(column => column.Capture).ToArray(), Expression, sortKeys.ToArray());

    internal void RestoreSettings(ProfileTableSettings? settings)
    {
        if (settings == null || settings.Captures.Any(capture => capture == null) ||
            !settings.Captures.SequenceEqual(Columns.Select(column => column.Capture))) return;
        sortKeys.Clear();
        sortKeys.AddRange(settings.SortKeys);
        UpdateSortLabels();
        var result = Validate(settings.Expression);
        ApplySearch(result.Error == null ? settings.Expression : "", result.Root);
    }

    private void UpdateSortLabels()
    {
        foreach (var column in Columns) column.SortLabel = "";
        for (int i = 0; i < sortKeys.Count; i++)
        {
            var key = sortKeys[i];
            Columns[key.Column - 1].SortLabel = $"{(key.Descending ? "↓" : "↑")} {i + 1}";
        }
    }

    private void ColumnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProfileColumnViewModel.OctetFormat) &&
            sender is ProfileColumnViewModel column && RowFilter.UsesDisplayText(filter, column.Descriptor.Number))
            RefreshRows();
    }

    private void RefreshRows()
    {
        var matches = filter == null ? allRows : allRows.Where(row => RowFilter.Matches(filter, row.Cells)).ToArray();
        resultRows = RowSort.Sort(matches, sortKeys, row => row.Cells);
        CurrentPage = 1;
        OnPropertyChanged(nameof(RowCount));
        OnPropertyChanged(nameof(PageCount));
        NotifyPageChanged();
    }

    private void NotifyPageChanged()
    {
        OnPropertyChanged(nameof(Rows));
        OnPropertyChanged(nameof(CurrentPage));
        OnPropertyChanged(nameof(PageRange));
        OnPropertyChanged(nameof(PageSummary));
        OnPropertyChanged(nameof(CanPreviousPage));
        OnPropertyChanged(nameof(CanNextPage));
    }
}
