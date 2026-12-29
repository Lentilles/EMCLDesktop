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

    private static string Describe(ComparisonPacket? packet) => packet is null ? "—" :
        $"№ {packet.FirstFrameId} · {packet.Key.Direction} · {packet.Key.Kind} {packet.Key.Target?.Obis}";
}

public sealed record ComparisonByte(InspectorByteViewModel? Left, InspectorByteViewModel? Right, bool Changed,
    Thickness DifferenceBorder);
public sealed record ComparisonByteRow(string LeftOffset, string RightOffset, IReadOnlyList<ComparisonByte> Cells);

public sealed partial class LogComparisonViewModel : ObservableObject, IDisposable
{
    private bool disposed;
    private ParsedLog? leftLog, rightLog;
    private const int BytesPerRow = 8;
    private const int RowsPerPage = 32;
    private ByteDifference[] bytes = [];
    private const int BytesPerPage = BytesPerRow * RowsPerPage;
    private readonly List<(int Left, int Right)> pageStarts = [];
    private int page;
    private PacketComparisonStructure? structure;

    [ObservableProperty] public partial string LeftText { get; set; } = "";
    [ObservableProperty] public partial string RightText { get; set; } = "";
    [ObservableProperty] public partial string LeftStatus { get; private set; } = "";
    [ObservableProperty] public partial string RightStatus { get; private set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(VisibleStatus))]
    public partial string Status { get; private set; } = "";
    [ObservableProperty] public partial bool IsInputExpanded { get; set; } = true;
    [ObservableProperty] public partial bool IsComparing { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowPacketBytes), nameof(ShowBoth), nameof(ByteRowSpan))]
    public partial bool ShowBytes { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowPacketBytes), nameof(ShowBoth), nameof(VisibleStatus), nameof(FieldRow), nameof(FieldRowSpan))]
    public partial bool ShowObjects { get; set; }
    public bool ShowPacketBytes => ShowBytes && !ShowObjects;
    public bool ShowBoth => !ShowBytes && !ShowObjects;
    public int ByteRowSpan => ShowBytes ? 3 : 1;
    public int FieldRow => ShowObjects ? 0 : 2;
    public int FieldRowSpan => ShowObjects ? 3 : 1;
    public string VisibleStatus => ShowObjects && ObjectStatus.Length > 0 ? ObjectStatus : Status;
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
    public bool CanGoForward => page + 1 < pageStarts.Count;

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
        SelectedRow = null;
        Rows = [];
        SelectedObject = null;
        Objects = [];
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
            Rows = rows;
            SelectedRow = Rows.FirstOrDefault();
            Objects = objects.Rows;
            SelectedObject = Objects.FirstOrDefault();
            ObjectStatus = Objects.Count == 0 ? "Объекты с OBIS не найдены." :
                $"Объектов: {Objects.Count} · С различиями: {Objects.Count(item => item.Changed)}";
            if (objects.InvalidLeft + objects.InvalidRight != 0)
                ObjectStatus += $" · Ошибочных записей слева: {objects.InvalidLeft}, справа: {objects.InvalidRight}";
            IsInputExpanded = Rows.Count == 0;
            Status = Rows.Count == 0 ? "Пакеты не найдены." :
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
        if (!ShowObjects) ShowDetails();
    }
    partial void OnShowBytesChanged(bool value)
    {
        foreach (var row in Rows) row.SetMode(value);
        UpdateDetailStatus();
    }

    private void ShowDetails()
    {
        SelectedField = null;
        structure = null;
        Fields = [];
        bytes = [];
        page = 0;
        pageStarts.Clear();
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
            for (int i = 0; i < bytes.Length; i++)
            {
                if (i % BytesPerPage == 0) pageStarts.Add((left, right));
                if (bytes[i].Left.HasValue) left++;
                if (bytes[i].Right.HasValue) right++;
            }
        }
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
        SelectedField = structure.OwnerOf(value);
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
        var left = field.LeftField?.Ranges.FirstOrDefault();
        var right = field.RightField?.Ranges.FirstOrDefault();
        if (left is { Length: > 0 }) return pageStarts.FindLastIndex(start => start.Left <= left.Value.Offset);
        if (right is { Length: > 0 }) return pageStarts.FindLastIndex(start => start.Right <= right.Value.Offset);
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
        int start = page * BytesPerPage;
        int end = Math.Min(bytes.Length, start + BytesPerPage);
        var (a, b) = pageStarts.Count == 0 ? (0, 0) : pageStarts[page];
        var rows = new List<ComparisonByteRow>();
        for (int i = start; i < end; i += BytesPerRow)
        {
            var cells = new List<ComparisonByte>(BytesPerRow);
            var row = new ComparisonByteRow($"{a:X6}", $"{b:X6}", cells);
            for (int j = i; j < Math.Min(end, i + BytesPerRow); j++)
            {
                var item = bytes[j];
                var border = PacketStructure.RangeBorder(j > i && bytes[j - 1].Changed,
                    j + 1 < Math.Min(end, i + BytesPerRow) && bytes[j + 1].Changed);
                cells.Add(new(item.Left.HasValue ? structure!.Left.ByteAt(a++) : null,
                    item.Right.HasValue ? structure!.Right.ByteAt(b++) : null, item.Changed, border));
            }
            rows.Add(row);
        }
        ByteRows = rows;
        Highlight();
        PageText = bytes.Length == 0 ? "" : $"{page + 1} / {pageStarts.Count}";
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
