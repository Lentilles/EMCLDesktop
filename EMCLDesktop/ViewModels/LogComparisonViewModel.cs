using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EMCLDesktop.Services.PacketInspection;

namespace EMCLDesktop.ViewModels;

public sealed class LogComparisonRow : ObservableObject
{
    internal PacketPair Pair { get; }
    private readonly bool hasFieldDifferences;
    private readonly bool hasByteDifferences;
    private bool showBytes;

    internal LogComparisonRow(PacketPair pair, bool showBytes)
    {
        Pair = pair;
        this.showBytes = showBytes;
        hasFieldDifferences = pair.CanCompareFields && !PacketDifferences.FieldsMatch(pair.Left!.Packet, pair.Right!.Packet);
        hasByteDifferences = pair.IsPaired && !pair.BytesMatch;
    }

    internal void SetMode(bool bytes)
    {
        if (showBytes == bytes) return;
        showBytes = bytes;
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(Changed));
    }

    public string Left => Describe(Pair.Left);
    public string Right => Describe(Pair.Right);
    public bool Changed => !Pair.IsPaired || (showBytes ? hasByteDifferences : hasFieldDifferences);
    public string Status => Pair.Ambiguous ? "Неоднозначно" : Pair.Left is null ? "Только справа" :
        Pair.Right is null ? "Только слева" : !showBytes && !Pair.CanCompareFields ? "Нет полей" :
        Changed ? "Различия" : "Совпадает";

    internal bool Matches(PacketSearch search) =>
        search.Contains(Status) ||
        Pair.Left is { } left && (search.Contains(Left) || search.Matches(left.Packet, left.Bytes)) ||
        Pair.Right is { } right && (search.Contains(Right) || search.Matches(right.Packet, right.Bytes));

    private static string Describe(ComparisonPacket? packet) => packet is null ? "—" :
        $"№ {packet.FirstFrameId} · {packet.Key.Direction} · {packet.Key.Kind} {packet.Key.Target?.Obis}";
}

public sealed record ComparisonByte(InspectorByteViewModel? Left, InspectorByteViewModel? Right, bool Changed,
    Thickness DifferenceBorder);
public sealed record ComparisonByteRow(string LeftOffset, string RightOffset, IReadOnlyList<ComparisonByte> Cells);

public sealed partial class LogComparisonViewModel : ObservableObject, IDisposable
{
    private bool disposed;
    private bool searchStarted;
    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty] public partial string SearchStatus { get; private set; } = "";
    private ParsedLog? leftLog, rightLog;
    private const int BytesPerRow = 8;
    private const int RowsPerPage = 32;
    private ByteDifference[] bytes = [];
    private IReadOnlyList<LogComparisonRow> allRows = [];
    private IReadOnlyList<ObjectComparisonRow> allObjects = [];
    private readonly List<(int Index, InspectionRange Left, InspectionRange Right)> byteLines = [];
    private int PageCount => (byteLines.Count + RowsPerPage - 1) / RowsPerPage;
    private int page;
    private PacketComparisonStructure? structure;

    [ObservableProperty] public partial string LeftText { get; set; } = "";
    [ObservableProperty] public partial string RightText { get; set; } = "";
    [ObservableProperty] public partial string LeftStatus { get; private set; } = "";
    [ObservableProperty] public partial string RightStatus { get; private set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(VisibleStatus))]
    public partial string Status { get; private set; } = "";
    [ObservableProperty] public partial bool IsInputExpanded { get; set; } = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(VisibleStatus))]
    public partial bool IsComparing { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowPacketBytes), nameof(ShowBoth), nameof(ByteRowSpan))]
    public partial bool ShowBytes { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowPacketBytes), nameof(ShowBoth), nameof(VisibleStatus), nameof(FieldRow), nameof(FieldRowSpan))]
    public partial bool ShowObjects { get; set; }
    [ObservableProperty] public partial bool DifferencesOnly { get; set; }
    public bool ShowPacketBytes => ShowBytes && !ShowObjects;
    public bool ShowBoth => !ShowBytes && !ShowObjects;
    public int ByteRowSpan => ShowBytes ? 3 : 1;
    public int FieldRow => ShowObjects ? 0 : 2;
    public int FieldRowSpan => ShowObjects ? 3 : 1;
    public string VisibleStatus
    {
        get
        {
            var summary = ShowObjects && ObjectStatus.Length > 0 ? ObjectStatus : Status;
            if (!DifferencesOnly || IsComparing) return summary;
            int total = ShowObjects ? allObjects.Count : allRows.Count;
            int visible = ShowObjects ? Objects.Count : Rows.Count;
            return total == 0 ? summary : visible == 0 ? "Различий нет." : $"Показано: {visible} из {total} · {summary}";
        }
    }
    [ObservableProperty] public partial IReadOnlyList<ObjectComparisonRow> Objects { get; private set; } = [];
    [ObservableProperty] public partial ObjectComparisonRow? SelectedObject { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(VisibleStatus))]
    public partial string ObjectStatus { get; private set; } = "";
    [ObservableProperty] public partial IReadOnlyList<LogComparisonRow> Rows { get; private set; } = [];
    [ObservableProperty] public partial LogComparisonRow? SelectedRow { get; set; }
    [ObservableProperty] public partial string DetailStatus { get; private set; } = "";
    [ObservableProperty] public partial IReadOnlyList<FieldDifference> Fields { get; private set; } = [];
    [ObservableProperty] public partial FieldDifference? SelectedField { get; set; }
    [ObservableProperty] public partial IReadOnlyList<ComparisonByteRow> ByteRows { get; private set; } = [];
    [ObservableProperty] public partial int HighlightedRow { get; private set; } = -1;
    [ObservableProperty] public partial string PageText { get; private set; } = "";
    public bool CanGoBack => page > 0;
    public bool CanGoForward => page + 1 < PageCount;

    partial void OnSearchTextChanged(string value) => ResetSearch();

    private void ResetSearch()
    {
        searchStarted = false;
        SearchStatus = "";
    }

    public bool FindPacket(bool backwards = false)
    {
        string query = SearchText.Trim();
        if (query.Length == 0) { SearchStatus = "Введите текст или HEX."; return false; }
        if (Rows.Count == 0) { SearchStatus = "Нет пакетов для поиска."; return false; }

        var search = new PacketSearch(query);
        int index = backwards ? 0 : -1;
        if (searchStarted && SelectedRow is not null)
        {
            for (int i = 0; i < Rows.Count; i++)
                if (Rows[i] == SelectedRow) { index = i; break; }
        }
        int step = backwards ? -1 : 1;
        for (int i = 0; i < Rows.Count; i++)
        {
            index = (index + step + Rows.Count) % Rows.Count;
            if (!Rows[index].Matches(search)) continue;
            SelectedRow = Rows[index];
            searchStarted = true;
            SearchStatus = $"Строка {index + 1} из {Rows.Count}";
            return true;
        }
        SearchStatus = "Совпадений нет.";
        return false;
    }

    partial void OnLeftTextChanged(string value)
    {
        leftLog = null;
        LeftStatus = "";
        Reset();
    }

    partial void OnRightTextChanged(string value)
    {
        rightLog = null;
        RightStatus = "";
        Reset();
    }

    private void Reset()
    {
        CompareCommand.Cancel();
        ResetSearch();
        SelectedRow = null;
        allRows = Rows = [];
        SelectedObject = null;
        allObjects = Objects = [];
        ObjectStatus = "";
        Status = "";
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task CompareAsync(CancellationToken token)
    {
        if (disposed || string.IsNullOrWhiteSpace(LeftText) || string.IsNullOrWhiteSpace(RightText))
        {
            Status = "Вставьте оба DLMS-лога.";
            return;
        }

        string left = LeftText, right = RightText;
        var cachedLeft = leftLog;
        var cachedRight = rightLog;
        IsComparing = true;
        Status = "Сравнение…";
        try
        {
            bool showBytes = ShowBytes;
            var (result, rows, objects) = await Task.Run(() =>
            {
                var a = cachedLeft ?? ParsedLog.Parse(left, PacketAnalyzer.MaxPackets, token);
                var b = cachedRight ?? ParsedLog.Parse(right, PacketAnalyzer.MaxPackets, token);
                var comparison = LogComparison.Compare(a, b, token);
                var items = new List<LogComparisonRow>(comparison.Pairs.Count);
                foreach (var pair in comparison.Pairs)
                {
                    token.ThrowIfCancellationRequested();
                    items.Add(new(pair, showBytes));
                }
                return (comparison, items, ObjectComparison.Create(comparison, token));
            }, token);
            token.ThrowIfCancellationRequested();
            leftLog = result.Left;
            rightLog = result.Right;
            LeftStatus = Describe(leftLog);
            RightStatus = Describe(rightLog);
            if (showBytes != ShowBytes)
                foreach (var row in rows) row.SetMode(ShowBytes);
            allRows = rows;
            allObjects = objects.Rows;
            ApplyFilter();
            ObjectStatus = allObjects.Count == 0 ? "Объекты с OBIS не найдены." :
                $"Объектов: {allObjects.Count} · С различиями: {allObjects.Count(item => item.Changed)}";
            if (objects.InvalidLeft + objects.InvalidRight != 0)
                ObjectStatus += $" · Ошибочных записей слева: {objects.InvalidLeft}, справа: {objects.InvalidRight}";
            IsInputExpanded = allRows.Count == 0;
            Status = allRows.Count == 0 ? "Пакеты не найдены." :
                $"Пар: {result.Pairs.Count(p => p.IsPaired)} · Без пары: {result.Pairs.Count(p => !p.IsPaired && !p.Ambiguous)} · Неоднозначно: {result.Pairs.Count(p => p.Ambiguous)}";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!disposed && left == LeftText && right == RightText) Status = "Сравнение отменено.";
        }
        catch (Exception error)
        {
            if (!disposed && !token.IsCancellationRequested) Status = $"Не удалось сравнить логи: {error.Message}";
        }
        finally
        {
            IsComparing = false;
        }
    }

    private static string Describe(ParsedLog log) =>
        $"Пакетов: {log.Packets.Count} из {log.TotalPackets} · Пропущено строк: {log.IgnoredLines}" +
        (log.TotalPackets > log.Packets.Count ? $" · За пределами лимита: {log.TotalPackets - log.Packets.Count}" : "");

    partial void OnShowObjectsChanged(bool value) => ShowDetails();
    partial void OnSelectedObjectChanged(ObjectComparisonRow? value)
    {
        if (ShowObjects) ShowDetails();
    }
    partial void OnSelectedRowChanged(LogComparisonRow? value)
    {
        SearchStatus = "";
        if (!ShowObjects) ShowDetails();
    }
    partial void OnShowBytesChanged(bool value)
    {
        ResetSearch();
        foreach (var row in allRows) row.SetMode(value);
        if (DifferencesOnly) ApplyFilter();
        else UpdateDetailStatus();
    }

    partial void OnDifferencesOnlyChanged(bool value) => ApplyFilter();

    private void ApplyFilter()
    {
        ResetSearch();
        var packet = SelectedRow;
        var obj = SelectedObject;
        Rows = DifferencesOnly ? allRows.Where(row => row.Changed).ToArray() : allRows;
        Objects = DifferencesOnly ? allObjects.Where(row => row.Changed).ToArray() : allObjects;
        SelectedRow = packet is not null && Rows.Contains(packet) ? packet : Rows.FirstOrDefault();
        SelectedObject = obj is not null && Objects.Contains(obj) ? obj : Objects.FirstOrDefault();
        if (ShowObjects ? obj == SelectedObject : packet == SelectedRow) ShowDetails();
        OnPropertyChanged(nameof(VisibleStatus));
    }

    private void ShowDetails()
    {
        SelectedField = null;
        structure = null;
        Fields = [];
        bytes = [];
        page = 0;
        byteLines.Clear();
        var pair = SelectedRow?.Pair;
        if (ShowObjects)
        {
            Fields = SelectedObject?.Details().ToArray() ?? [];
        }
        else if (pair is not null)
        {
            structure = new(pair);
            Fields = structure.Fields;
            bytes = PacketDifferences.Bytes(pair).ToArray();
            int left = 0, right = 0;
            for (int i = 0; i < bytes.Length; i += BytesPerRow)
            {
                int leftStart = left, rightStart = right;
                bool changed = false;
                for (int j = i; j < Math.Min(i + BytesPerRow, bytes.Length); j++)
                {
                    changed |= bytes[j].Changed;
                    if (bytes[j].Left.HasValue) left++;
                    if (bytes[j].Right.HasValue) right++;
                }
                if (!DifferencesOnly || changed)
                    byteLines.Add((i, new(leftStart, left - leftStart), new(rightStart, right - rightStart)));
            }
        }
        if (DifferencesOnly) Fields = Fields.Where(field => field.Changed).ToArray();
        UpdateDetailStatus();
        UpdatePage();
    }

    private void UpdateDetailStatus()
    {
        if (ShowObjects) DetailStatus = SelectedObject?.Status ?? "";
        else if (SelectedRow is not { } row) DetailStatus = "";
        else if (!row.Pair.IsPaired) DetailStatus = row.Status;
        else DetailStatus = $"Изменено полей: {Fields.Count(field => field.Changed)} · Байтов: {bytes.Count(item => item.Changed)}";
    }

    public void SelectByte(InspectorByteViewModel? value)
    {
        if (value is null || structure is null) return;
        var field = structure.OwnerOf(value);
        SelectedField = DifferencesOnly && field?.Changed != true ? null : field;
        Highlight();
    }

    partial void OnSelectedFieldChanged(FieldDifference? value)
    {
        if (structure is null) return;
        if (value is not null && !HasVisibleByte(value))
        {
            int target = FindPage(value);
            if (target >= 0 && target != page)
            {
                page = target;
                UpdatePage();
                return;
            }
        }
        Highlight();
    }

    private int FindPage(FieldDifference field)
    {
        static bool Overlaps(InspectionField? field, InspectionRange line) =>
            line.Length > 0 && field?.Ranges.Any(range => range.Length > 0 &&
                range.Offset < line.Offset + line.Length && line.Offset < range.Offset + range.Length) == true;

        for (int i = 0; i < byteLines.Count; i++)
        {
            var line = byteLines[i];
            if (Overlaps(field.LeftField, line.Left) || Overlaps(field.RightField, line.Right))
                return i / RowsPerPage;
        }
        return -1;
    }

    private bool HasVisibleByte(FieldDifference field) => ByteRows.Any(row => row.Cells.Any(cell =>
        cell.Left is { } a && field.LeftField?.Contains(a.Offset) == true ||
        cell.Right is { } b && field.RightField?.Contains(b.Offset) == true));

    private void Highlight()
    {
        int first = -1;
        for (int i = 0; i < ByteRows.Count; i++)
        {
            var row = ByteRows[i];
            PacketStructure.Highlight(row.Cells.Select(cell => cell.Left).OfType<InspectorByteViewModel>().ToArray(),
                SelectedField?.LeftField);
            PacketStructure.Highlight(row.Cells.Select(cell => cell.Right).OfType<InspectorByteViewModel>().ToArray(),
                SelectedField?.RightField);
            if (first < 0 && row.Cells.Any(cell => cell.Left?.IsHighlighted == true || cell.Right?.IsHighlighted == true))
                first = i;
        }
        HighlightedRow = first;
    }

    [RelayCommand]
    private void PreviousPage()
    {
        if (!CanGoBack) return;
        page--;
        UpdatePage();
    }

    [RelayCommand]
    private void NextPage()
    {
        if (!CanGoForward) return;
        page++;
        UpdatePage();
    }

    private void UpdatePage()
    {
        int start = page * RowsPerPage;
        var rows = new List<ComparisonByteRow>();
        for (int r = start; r < Math.Min(start + RowsPerPage, byteLines.Count); r++)
        {
            var (i, left, right) = byteLines[r];
            int a = left.Offset, b = right.Offset;
            int end = Math.Min(bytes.Length, i + BytesPerRow);
            var cells = new List<ComparisonByte>(BytesPerRow);
            var row = new ComparisonByteRow($"{a:X6}", $"{b:X6}", cells);
            for (int j = i; j < end; j++)
            {
                var item = bytes[j];
                var border = PacketStructure.RangeBorder(j > i && bytes[j - 1].Changed,
                    j + 1 < end && bytes[j + 1].Changed);
                cells.Add(new(item.Left.HasValue ? structure!.Left.ByteAt(a++) : null,
                    item.Right.HasValue ? structure!.Right.ByteAt(b++) : null, item.Changed, border));
            }
            rows.Add(row);
        }
        ByteRows = rows;
        Highlight();
        PageText = PageCount == 0 ? "" : $"{page + 1} / {PageCount}";
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CompareCommand.Cancel();
    }
}
