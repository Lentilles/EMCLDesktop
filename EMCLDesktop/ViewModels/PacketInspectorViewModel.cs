using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EMCLDesktop.Services;
using EMCLDesktop.Services.PacketInspection;

namespace EMCLDesktop.ViewModels;

public sealed partial class PacketItemViewModel(InspectedPacket packet) : ObservableObject
{
    public InspectedPacket Packet { get; private set; } = packet;
    private string? AssemblyTitle => Packet.Framing switch
    {
        InspectedPacket.AssembledHdlcFraming when Packet.Kind != Packet.Framing => $"Полный PDU · {Packet.Kind}",
        InspectedPacket.AssembledHdlcFraming => "Полный PDU",
        InspectedPacket.AssembledValueFraming => InspectedPacket.AssembledValueFraming,
        _ => null
    };
    public string Summary
    {
        get
        {
            if (AssemblyTitle is not { } title) return Packet.Summary;
            return Packet.Timestamp.Length > 0 ? $"№ {Packet.Id} · {Packet.Timestamp} · {title}" : $"№ {Packet.Id} · {title}";
        }
    }
    public string Details => Packet.Details;
    public bool IsAssembled => AssemblyTitle is not null;
    public bool HasError => Packet.HasError;
    public bool IsIncomplete => Packet.IsIncomplete;
    public void Update(InspectedPacket value)
    {
        Packet = value;
        OnPropertyChanged(nameof(Summary)); OnPropertyChanged(nameof(Details));
        OnPropertyChanged(nameof(IsAssembled));
        OnPropertyChanged(nameof(HasError)); OnPropertyChanged(nameof(IsIncomplete));
    }
}

public sealed partial class InspectorFieldViewModel : ObservableObject
{
    public InspectionField Field { get; }
    public InspectorFieldViewModel? Parent { get; }
    public string Label => Field.Label;
    public bool IsError => Field.IsError;
    public IReadOnlyList<InspectorFieldViewModel> Children { get; }
    internal int ByteCount { get; }
    internal bool IsAssemblySource => Parent?.Field.Name == InspectedPacket.AssemblySourcesFieldName;
    [ObservableProperty] public partial bool IsHighlighted { get; set; }
    [ObservableProperty] public partial bool IsExpanded { get; set; } = true;

    public InspectorFieldViewModel(InspectionField field, InspectorFieldViewModel? parent = null)
    {
        Field = field; Parent = parent;
        ByteCount = field.ByteCount;
        IsExpanded = parent is null;
        Children = field.Children.Select(child => new InspectorFieldViewModel(child, this)).ToArray();
    }
    public IEnumerable<InspectorFieldViewModel> Flatten()
    {
        yield return this;
        foreach (var child in Children)
            foreach (var field in child.Flatten()) yield return field;
    }
}

public sealed partial class InspectorByteViewModel(int offset, byte value, InspectorFieldViewModel? owner, bool isError = false) : ObservableObject
{
    public int Offset { get; } = offset;
    public string Hex { get; } = value.ToString("X2");
    public InspectorFieldViewModel? Owner { get; } = owner;
    public bool IsError { get; } = isError;
    public string Description => $"+0x{Offset:X6} ({Offset}) · {Hex}\n{Owner?.Label ?? "Поле не определено"}" +
        (IsError ? "\nОшибка в этом поле" : "");
    [ObservableProperty] public partial bool IsHighlighted { get; set; }
    [ObservableProperty] public partial Thickness ByteBorderThickness { get; set; } = new(1);
}

public sealed record InspectorByteRow(string Offset, IReadOnlyList<InspectorByteViewModel> Bytes);
public sealed record RelatedPacketViewModel(long Id, string Title);

public sealed partial class PacketInspectorViewModel : ObservableObject, IDisposable
{
    private const int BytesPerPage = 256;
    private const int CaptureBatchSize = 512;
    private readonly DiagnosticTrace trace;
    private PacketAnalyzer liveAnalyzer = new(5_000);
    private readonly Dictionary<long, PacketItemViewModel> livePacketIndex = [];
    private readonly PacketCollection livePackets = [];
    private readonly PacketCollection textPackets = [];
    private PacketAssemblyLayout liveAssemblyLayout = PacketAssemblyLayout.Empty;
    private PacketAssemblyLayout textAssemblyLayout = PacketAssemblyLayout.Empty;
    private readonly DispatcherTimer timer;
    private readonly CancellationTokenSource shutdown = new();
    private readonly CancellationToken stopToken;
    private readonly Dictionary<int, (long Id, InspectionField? Field, int Page)> selections = [];
    private IReadOnlyList<InspectorFieldViewModel> flatFields = [];
    private IReadOnlyList<InspectionRange> errorRanges = [];
    private InspectorFieldViewModel?[] byteOwners = [];
    private InspectorFieldViewModel? hoveredField;
    private int dirty = 1, refreshing, liveSession = -1, bytePage, textVersion;
    private long lastCapture;
    private long liveClearedThroughCaptureId;
    private bool disposed, liveFaulted;
    private string liveStatus = "";
    private InspectionSecurity? inspectionSecurity;
    private int securityVersion;
    [ObservableProperty] public partial bool DecryptionEnabled { get; set; }
    [ObservableProperty] public partial string DecryptionAuthenticationKey { get; set; } = "";
    [ObservableProperty] public partial string DecryptionBlockKey { get; set; } = "";
    [ObservableProperty] public partial string DecryptionDedicatedKey { get; set; } = "";
    [ObservableProperty] public partial string DecryptionClientTitle { get; set; } = "";
    [ObservableProperty] public partial string DecryptionServerTitle { get; set; } = "";
    [ObservableProperty] public partial string DecryptionStatus { get; set; } = "";
    private string textStatus = "Вставьте лог с HEX-пакетами и нажмите «Разобрать».";
    private string lastSearchText = "";

    public IReadOnlyList<int> PacketLimitOptions { get; } = [500, 2_000, 5_000, 10_000, 50_000];
    [ObservableProperty] public partial int PacketLimit { get; set; } = 5_000;
    [ObservableProperty] public partial int SourceIndex { get; set; }
    [ObservableProperty] public partial bool IsActive { get; set; }
    [ObservableProperty] public partial bool IsAnalyzing { get; set; }
    [ObservableProperty] public partial bool IsInputExpanded { get; set; } = true;
    [ObservableProperty] public partial string InputText { get; set; } = "";
    [ObservableProperty] public partial string AnalysisStatus { get; set; } = "";
    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty] public partial string SearchStatus { get; set; } = "";
    [ObservableProperty] public partial PacketItemViewModel? SelectedPacket { get; set; }
    [ObservableProperty] public partial InspectorFieldViewModel? SelectedField { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasFieldPreview))]
    public partial IReadOnlyList<InspectorFieldPreviewRow> FieldPreview { get; private set; } = [];
    public bool HasFieldPreview => FieldPreview.Count > 0;
    public ObservableCollection<PacketItemViewModel> Packets => IsLive ? livePackets : textPackets;
    public PacketAssemblyLayout AssemblyLayout => IsLive ? liveAssemblyLayout : textAssemblyLayout;
    public ObservableCollection<InspectorFieldViewModel> Fields { get; } = [];
    public ObservableCollection<InspectorByteRow> ByteRows { get; } = [];
    public ObservableCollection<RelatedPacketViewModel> RelatedPackets { get; } = [];
    public bool IsLive => SourceIndex == 0;
    public bool IsText => SourceIndex == 1;
    public bool HasPacket => SelectedPacket is not null;
    public bool HasPackets => Packets.Count > 0;
    public string PacketTitle => SelectedPacket?.Summary ?? "Выберите пакет";
    public string PacketOrigin => SelectedPacket?.Packet.Origin ?? "";
    public string PacketSource => SelectedPacket?.Packet.SourceText is { } text && text.Length > 65536
        ? text[..65536] + "\n… отображение исходного текста сокращено" : SelectedPacket?.Packet.SourceText ?? "";
    public InspectorFieldViewModel? ActiveField => hoveredField ?? SelectedField;
    public string FieldName => ActiveField?.Field.Name ?? "Наведите на поле или байт";
    public string FieldValue => ActiveField?.Field.Value ?? "";
    public string FieldRanges => ActiveField is { } active
        ? active.Field.Ranges.Count == 0 ? "У поля нет байтов в этом пакете"
            : string.Join(", ", active.Field.Ranges.Take(24).Select(r => $"+0x{r.Offset:X6}…+0x{r.Offset + r.Length - 1:X6}")) +
              (active.Field.Ranges.Count > 24 ? ", …" : "") + $" · {active.Field.ByteCount} байт"
        : "";
    public string ByteHighlightText => ActiveField is null ? FieldName
        : ReferenceEquals(ActiveField, SelectedField) ? FieldRanges : $"{FieldName} · {FieldRanges}";
    public string BytePageText => SelectedPacket is { } selected
        ? $"Байты {bytePage * BytesPerPage}–{Math.Min(selected.Packet.Bytes.Length, (bytePage + 1) * BytesPerPage) - 1} из {selected.Packet.Bytes.Length} · смещения от 0"
        : "";
    public bool CanPreviousPage => bytePage > 0;
    public bool CanNextPage => SelectedPacket is { } selected && (bytePage + 1) * BytesPerPage < selected.Packet.Bytes.Length;

    public PacketInspectorViewModel(DiagnosticTrace trace)
    {
        this.trace = trace;
        stopToken = shutdown.Token;
        timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        timer.Tick += OnTimerTick;
        trace.Changed += OnTraceChanged;
    }

    private void OnTraceChanged() => Interlocked.Exchange(ref dirty, 1);
    private async void OnTimerTick(object? sender, EventArgs args) => await RefreshLiveAsync();

    partial void OnIsActiveChanged(bool value)
    {
        if (value) { timer.Start(); _ = RefreshLiveAsync(); }
        else timer.Stop();
    }

    partial void OnSourceIndexChanging(int value)
    {
        if (SelectedPacket is { } selected)
            selections[SourceIndex] = (selected.Packet.Id, SelectedField?.Field, bytePage);
    }
    partial void OnSourceIndexChanged(int value)
    {
        lastSearchText = "";
        SearchStatus = "";
        OnPropertyChanged(nameof(IsLive)); OnPropertyChanged(nameof(IsText));
        AnalysisStatus = IsLive ? liveStatus : textStatus;
        SelectedPacket = selections.TryGetValue(value, out var selection)
            ? Packets.FirstOrDefault(p => p.Packet.Id == selection.Id) : Packets.FirstOrDefault();
        if (selection.Field is { } field)
        {
            SelectedField = FindField(field) ?? SelectedField;
            bytePage = Math.Clamp(selection.Page, 0, Math.Max(0, ((SelectedPacket?.Packet.Bytes.Length ?? 0) - 1) / BytesPerPage));
            BuildBytePage();
        }
        OnPropertyChanged(nameof(Packets));
        OnPropertyChanged(nameof(AssemblyLayout));
        OnPropertyChanged(nameof(HasPackets));
        if (IsLive && IsActive) _ = RefreshLiveAsync();
    }
    partial void OnPacketLimitChanged(int value)
    {
        Interlocked.Exchange(ref dirty, 1);
        if (IsLive && IsActive) _ = RefreshLiveAsync();
        if (IsText)
        {
            textStatus = "Лимит изменён. Нажмите «Разобрать», чтобы применить его к тексту.";
            AnalysisStatus = textStatus;
        }
    }

    partial void OnInputTextChanged(string value)
    {
        textVersion++;
        textStatus = "Текст изменён. Нажмите «Разобрать», чтобы обновить результат.";
        if (IsText) AnalysisStatus = textStatus;
    }

    partial void OnSearchTextChanged(string value)
    {
        lastSearchText = "";
        SearchStatus = "";
    }

    public bool FindPacket(bool backwards = false)
    {
        string query = SearchText.Trim();
        if (query.Length == 0) { SearchStatus = "Введите текст или HEX."; return false; }
        if (Packets.Count == 0) { SearchStatus = "Нет пакетов для поиска."; return false; }

        string compact = string.Concat(query.Where(c => !char.IsWhiteSpace(c)));
        string? hex = compact.Length >= 2 && compact.Length % 2 == 0 && compact.All(Uri.IsHexDigit)
            ? compact : null;
        bool newQuery = !string.Equals(lastSearchText, query, StringComparison.Ordinal);
        int selected = SelectedPacket is null ? -1 : Packets.IndexOf(SelectedPacket);
        int start = newQuery || selected < 0 ? (backwards ? Packets.Count - 1 : 0)
            : (selected + (backwards ? -1 : 1) + Packets.Count) % Packets.Count;
        lastSearchText = query;
        for (int step = 0; step < Packets.Count; step++)
        {
            int index = (start + (backwards ? -step : step) + Packets.Count) % Packets.Count;
            var item = Packets[index];
            if (!PacketMatches(item, query, hex)) continue;
            SelectedPacket = item;
            SearchStatus = $"Пакет {index + 1} из {Packets.Count}";
            return true;
        }
        SearchStatus = "Совпадений нет.";
        return false;
    }

    private static bool PacketMatches(PacketItemViewModel item, string query, string? hex)
    {
        static bool Contains(string value, string search) => value.Contains(search, StringComparison.OrdinalIgnoreCase);
        static bool MatchesField(InspectionField field, string search) =>
            Contains(field.Name, search) || Contains(field.Value, search) || field.Children.Any(child => MatchesField(child, search));
        var packet = item.Packet;
        return Contains(item.Summary, query) || Contains(item.Details, query) ||
            Contains(packet.ValueText, query) || Contains(packet.Origin, query) ||
            packet.Fields.Any(field => MatchesField(field, query)) ||
            hex is not null && Convert.ToHexString(packet.Bytes).Contains(hex, StringComparison.OrdinalIgnoreCase);
    }

    [RelayCommand] private void ApplyDecryption()
    {
        try
        {
            inspectionSecurity = DecryptionEnabled ? new InspectionSecurity(DecryptionAuthenticationKey,
                DecryptionBlockKey, DecryptionDedicatedKey, DecryptionClientTitle, DecryptionServerTitle) : null;
            securityVersion++;
            textVersion++;
            liveSession = -1;
            lastCapture = 0;
            Interlocked.Exchange(ref dirty, 1);
            DecryptionStatus = DecryptionEnabled ? "Параметры применены. Для текста нажмите «Разобрать»." : "Расшифровка отключена.";
            if (IsLive && IsActive) _ = RefreshLiveAsync();
        }
        catch (ArgumentException error) { DecryptionStatus = error.Message; }
    }

    [RelayCommand] private void LiveSource() => SourceIndex = 0;
    [RelayCommand] private void TextSource() => SourceIndex = 1;

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task AnalyzeTextAsync(CancellationToken cancellationToken)
    {
        using var analysis = CancellationTokenSource.CreateLinkedTokenSource(stopToken, cancellationToken);
        string input = InputText;
        int version = textVersion;
        int packetLimit = PacketLimit;
        var security = inspectionSecurity;
        IsAnalyzing = true;
        textStatus = "Разбор лога…";
        if (IsText) AnalysisStatus = textStatus;
        try
        {
            var result = await Task.Run(() =>
            {
                var packets = PacketAnalyzer.AnalyzeText(input, out int ignored, out long total, analysis.Token, packetLimit, security);
                return (Packets: packets, Ignored: ignored, Total: total, AssemblyLayout: PacketAssemblyLayout.Create(packets));
            }, analysis.Token);
            analysis.Token.ThrowIfCancellationRequested();
            if (disposed || version != textVersion || packetLimit != PacketLimit) return;
            selections.Remove(1);
            textAssemblyLayout = result.AssemblyLayout;
            textPackets.ReplaceAll(result.Packets.Select(packet => new PacketItemViewModel(packet)));
            if (result.Packets.Count > 0) IsInputExpanded = false;
            textStatus = result.Packets.Count == 0 ? "HEX-пакеты не найдены. Поддерживаются HDLC, Wrapper и DLMS APDU."
                : $"Показано {result.Packets.Count} из {result.Total} пакетов" +
                  (result.Total > result.Packets.Count ? $" · ранние скрыты: {result.Total - result.Packets.Count}" : "") +
                  $"; ошибок в списке: {result.Packets.Count(p => p.HasError)}; пропущено текстовых строк: {result.Ignored}.";
            if (IsText)
            {
                SelectedPacket = textPackets.FirstOrDefault();
                AnalysisStatus = textStatus;
                OnPropertyChanged(nameof(AssemblyLayout));
                OnPropertyChanged(nameof(HasPackets));
            }
        }
        catch (OperationCanceledException) when (disposed) { }
        catch (OperationCanceledException) when (analysis.IsCancellationRequested)
        {
            textStatus = "Разбор лога отменён.";
            if (IsText) AnalysisStatus = textStatus;
        }
        catch (Exception error)
        {
            textStatus = $"Не удалось разобрать лог: {error.Message}";
            if (IsText && !disposed) AnalysisStatus = textStatus;
        }
        finally { if (!disposed) IsAnalyzing = false; }
    }

    public async Task RefreshLiveAsync()
    {
        if (disposed || !IsLive || !IsActive || Interlocked.Exchange(ref refreshing, 1) != 0) return;
        try
        {
            if (Interlocked.Exchange(ref dirty, 0) == 0) return;
            int version = securityVersion;
            var security = inspectionSecurity;
            long clearedThroughCaptureId = trace.ClearedThroughCaptureId;
            int currentSession = trace.CurrentSessionId;
            var captures = trace.CapturesAfter(lastCapture, CaptureBatchSize, currentSession);
            int session = currentSession;
            bool reset = liveSession != session || liveClearedThroughCaptureId != clearedThroughCaptureId;
            if (reset)
            {
                liveAnalyzer = new(PacketLimit, security);
                liveSession = session;
                liveClearedThroughCaptureId = clearedThroughCaptureId;
                liveFaulted = false;
            }
            if (liveFaulted) return;
            int packetLimit = PacketLimit;
            var previousAssemblyLayout = liveAssemblyLayout;
            var update = await Task.Run(() =>
            {
                liveAnalyzer.SetPacketLimit(packetLimit);
                foreach (var capture in captures.Where(c => c.SessionId == session))
                {
                    stopToken.ThrowIfCancellationRequested();
                    liveAnalyzer.Feed(new(capture.Bytes.ToArray(), capture.Direction, capture.Framing,
                        capture.Timestamp.ToString("HH:mm:ss.fff"),
                        $"Подключение {capture.SessionId} · {capture.Transport} · фрагмент {capture.Id}",
                        $"{capture.Timestamp:yyyy-MM-dd HH:mm:ss.fff} {capture.Transport} {capture.Direction}: {Convert.ToHexString(capture.Bytes.Span)}",
                        capture.SessionId));
                }
                long firstId = liveAnalyzer.FirstPacketId;
                var changed = liveAnalyzer.TakeChanges();
                var layout = reset || previousAssemblyLayout.HasExpiredSources(firstId) ||
                             changed.Any(packet => packet.AssemblySourcePacketIds.Count > 0)
                    ? PacketAssemblyLayout.Create(liveAnalyzer.Snapshot())
                    : previousAssemblyLayout;
                return (FirstId: firstId, Changed: changed, AssemblyLayout: layout);
            }, stopToken);
            if (disposed || trace.ClearedThroughCaptureId != clearedThroughCaptureId || trace.CurrentSessionId != session || version != securityVersion) return;
            if (captures.Count > 0) lastCapture = captures[^1].Id;
            if (captures.Count == CaptureBatchSize) Interlocked.Exchange(ref dirty, 1);
            if (reset) { livePackets.Clear(); livePacketIndex.Clear(); selections.Remove(0); }
            ReconcileLive(update.FirstId, update.Changed);
            if (!ReferenceEquals(liveAssemblyLayout, update.AssemblyLayout))
            {
                liveAssemblyLayout = update.AssemblyLayout;
                if (IsLive) OnPropertyChanged(nameof(AssemblyLayout));
            }
            liveStatus = "";
            if (IsLive)
            {
                if (reset || SelectedPacket is null) SelectedPacket = livePackets.FirstOrDefault();
                AnalysisStatus = liveStatus;
                OnPropertyChanged(nameof(HasPackets));
            }
        }
        catch (OperationCanceledException) when (disposed) { }
        catch (Exception error)
        {
            liveFaulted = true;
            liveStatus = $"Анализ приостановлен: {error.Message}";
            if (IsLive && !disposed) AnalysisStatus = liveStatus;
        }
        finally { Interlocked.Exchange(ref refreshing, 0); }
    }

    private void ReconcileLive(long firstId, IReadOnlyList<InspectedPacket> changed)
    {
        var selected = SelectedPacket;
        var selectedField = SelectedField?.Field;
        int selectedPage = bytePage;
        int removeCount = 0;
        while (removeCount < livePackets.Count && livePackets[removeCount].Packet.Id < firstId)
        {
            livePacketIndex.Remove(livePackets[removeCount].Packet.Id);
            removeCount++;
        }
        bool selectionSurvives = selected is not null && livePacketIndex.ContainsKey(selected.Packet.Id);
        livePackets.RemoveFirst(removeCount);
        var added = new List<PacketItemViewModel>();
        foreach (var packet in changed)
        {
            if (livePacketIndex.TryGetValue(packet.Id, out var existing))
            {
                existing.Update(packet);
                if (ReferenceEquals(SelectedPacket, existing)) PopulateSelected();
            }
            else
            {
                var item = new PacketItemViewModel(packet);
                added.Add(item);
                livePacketIndex.Add(packet.Id, item);
            }
        }
        livePackets.AddRange(added);
        if (selectionSurvives && !ReferenceEquals(SelectedPacket, selected))
        {
            SelectedPacket = selected;
            if (selectedField is not null) SelectedField = FindField(selectedField);
            bytePage = Math.Clamp(selectedPage, 0, Math.Max(0, ((selected?.Packet.Bytes.Length ?? 0) - 1) / BytesPerPage));
            BuildBytePage();
        }
        else if (!selectionSurvives && ReferenceEquals(SelectedPacket, selected) && selected is not null)
            SelectedPacket = null;
    }

    partial void OnSelectedPacketChanged(PacketItemViewModel? value)
    {
        bytePage = 0;
        SelectedField = null;
        PopulateSelected();
    }

    private void PopulateSelected()
    {
        var previous = SelectedField?.Field;
        hoveredField = null;
        Fields.Clear(); RelatedPackets.Clear();
        if (SelectedPacket is { } selected)
        {
            InspectionField? assemblySources = null;
            foreach (var field in selected.Packet.Fields)
            {
                if (field.Name == InspectedPacket.AssemblySourcesFieldName) assemblySources = field;
                else Fields.Add(new(field));
            }
            // Correlated OBIS and scaled values may not be present in the response's own wire fields.
            // Keep that information in the structure without inventing byte ranges for request metadata.
            var wireFields = Fields.SelectMany(f => f.Flatten()).ToArray();
            var context = new List<InspectionField>();
            if (selected.Packet.Target is { } target && !wireFields.Any(f => f.Field.Name == "OBIS / logical name"))
                context.Add(new("OBIS из запроса", target.Description, [], []));
            if (selected.Packet.DataValue is { } value && selected.Packet.ValueText != DlmsDisplay.Value(value))
            {
                var encodedValue = wireFields.FirstOrDefault(f => f.Field.Name is "Полученное значение" or "Собранное значение");
                context.Add(new("Значение с scaler/unit", selected.Packet.ValueText, encodedValue?.Field.Ranges ?? [], []));
            }
            if (context.Count > 0) Fields.Add(new(new("Контекст обмена", "", [], context)) { IsExpanded = true });
            if (!string.IsNullOrEmpty(selected.Packet.Diagnostic))
                Fields.Add(new(new("Диагностика", selected.Packet.Diagnostic, [], [])));
            if (assemblySources is not null)
                Fields.Add(new(assemblySources) { IsExpanded = false });
            var availablePacketIds = selected.Packet.RelatedPacketIds.Count > 0
                ? Packets.Select(packet => packet.Packet.Id).ToHashSet() : null;
            foreach (long id in selected.Packet.RelatedPacketIds)
                if (availablePacketIds!.Contains(id))
                    RelatedPackets.Add(new(id, $"Перейти к № {id}"));
        }
        flatFields = Fields.SelectMany(f => f.Flatten()).ToArray();
        errorRanges = flatFields.Where(field => field.IsError).SelectMany(field => field.Field.Ranges).ToArray();
        byteOwners = new InspectorFieldViewModel?[SelectedPacket?.Packet.Bytes.Length ?? 0];
        // Prefer the most specific protocol field, using the source frame for unparsed bytes.
        foreach (var field in flatFields)
        {
            foreach (var range in field.Field.Ranges)
                for (int offset = Math.Max(0, range.Offset); offset < Math.Min(byteOwners.Length, range.Offset + range.Length); offset++)
                    if (byteOwners[offset] is not { } owner || !field.IsAssemblySource && field.ByteCount <= owner.ByteCount)
                        byteOwners[offset] = field;
        }
        SelectedField = previous is null ? null : FindField(previous);
        SelectedField ??= Fields.FirstOrDefault(f => f.Field.Name == InspectionField.AssociationObjectsName) ??
                          flatFields.FirstOrDefault(f => f.Field.Name == "OBIS / logical name") ??
                          flatFields.FirstOrDefault(f => f.Field.Name is "Полученное значение" or "Собранное значение") ?? flatFields.FirstOrDefault();
        BuildBytePage();
        foreach (string name in new[] { nameof(HasPacket), nameof(PacketTitle), nameof(PacketOrigin), nameof(PacketSource) }) OnPropertyChanged(name);
        UpdateHighlight();
    }

    private InspectorFieldViewModel? FindField(InspectionField model) => flatFields.FirstOrDefault(f =>
        f.Field.Name == model.Name && f.Field.Ranges.SequenceEqual(model.Ranges));

    partial void OnSelectedFieldChanged(InspectorFieldViewModel? value)
    {
        FieldPreview = InspectorFieldPreviewRow.Create(value?.Field);
        hoveredField = null;
        for (var parent = value?.Parent; parent is not null; parent = parent.Parent) parent.IsExpanded = true;
        if (value?.Field.Ranges.FirstOrDefault() is { Length: > 0 } range && range.Offset / BytesPerPage != bytePage)
        {
            bytePage = range.Offset / BytesPerPage;
            BuildBytePage();
        }
        UpdateHighlight();
    }

    public void HoverField(InspectorFieldViewModel? field)
    {
        if (ReferenceEquals(hoveredField, field)) return;
        hoveredField = field;
        if (field is not null && field.Field.Ranges.Count > 0 && !field.Field.Ranges.Any(r =>
                r.Offset < (bytePage + 1) * BytesPerPage && r.Offset + r.Length > bytePage * BytesPerPage))
        {
            bytePage = field.Field.Ranges[0].Offset / BytesPerPage;
            BuildBytePage();
        }
        UpdateHighlight();
    }
    public void HoverByte(InspectorByteViewModel? value)
    {
        if (value?.Owner is { IsAssemblySource: false } field)
            for (var parent = field.Parent; parent is not null; parent = parent.Parent) parent.IsExpanded = true;
        HoverField(value?.Owner);
    }
    public void SelectByte(InspectorByteViewModel value)
    {
        hoveredField = null;
        SelectedField = value.Owner;
        UpdateHighlight();
    }

    private void UpdateHighlight()
    {
        var active = ActiveField?.Field;
        foreach (var field in flatFields)
            field.IsHighlighted = active is not null && field.Field.Ranges.Count > 0 && field.Field.Ranges.SequenceEqual(active.Ranges);
        foreach (var row in ByteRows)
        {
            for (var i = 0; i < row.Bytes.Count; i++)
            {
                var value = row.Bytes[i];
                value.IsHighlighted = active?.Contains(value.Offset) == true;
                var previousHighlighted = i > 0 && active?.Contains(row.Bytes[i - 1].Offset) == true;
                var nextHighlighted = i + 1 < row.Bytes.Count && active?.Contains(row.Bytes[i + 1].Offset) == true;
                value.ByteBorderThickness = value.IsHighlighted
                    ? new Thickness(previousHighlighted ? 0 : 1, 1, nextHighlighted ? 0 : 1, 1)
                    : new Thickness(1);
            }
        }
        OnPropertyChanged(nameof(ActiveField)); OnPropertyChanged(nameof(FieldName));
        OnPropertyChanged(nameof(FieldValue)); OnPropertyChanged(nameof(FieldRanges));
        OnPropertyChanged(nameof(ByteHighlightText));
    }

    private void BuildBytePage()
    {
        ByteRows.Clear();
        if (SelectedPacket is { } selected)
        {
            bytePage = Math.Clamp(bytePage, 0, Math.Max(0, (selected.Packet.Bytes.Length - 1) / BytesPerPage));
            int end = Math.Min(selected.Packet.Bytes.Length, (bytePage + 1) * BytesPerPage);
            for (int offset = bytePage * BytesPerPage; offset < end; offset += 16)
            {
                var values = Enumerable.Range(offset, Math.Min(16, end - offset))
                    .Select(i => new InspectorByteViewModel(i, selected.Packet.Bytes[i], byteOwners[i],
                        errorRanges.Any(range => range.Contains(i)))).ToArray();
                ByteRows.Add(new($"{offset:X6}", values));
            }
        }
        OnPropertyChanged(nameof(BytePageText)); OnPropertyChanged(nameof(CanPreviousPage)); OnPropertyChanged(nameof(CanNextPage));
        UpdateHighlight();
    }

    [RelayCommand] private void PreviousBytePage() { if (CanPreviousPage) { bytePage--; BuildBytePage(); } }
    [RelayCommand] private void NextBytePage() { if (CanNextPage) { bytePage++; BuildBytePage(); } }
    [RelayCommand] private void SelectRelated(RelatedPacketViewModel related) =>
        SelectedPacket = Packets.FirstOrDefault(p => p.Packet.Id == related.Id) ?? SelectedPacket;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        timer.Stop(); timer.Tick -= OnTimerTick; trace.Changed -= OnTraceChanged;
        shutdown.Cancel();
        shutdown.Dispose();
    }
}
