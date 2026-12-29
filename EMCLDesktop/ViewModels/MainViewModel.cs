using System.Collections.ObjectModel;
using System.Globalization;
using System.IO.Ports;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EMCL.Client.Association;
using EMCL.Client.Exceptions;
using EMCL.Core.Codecs;
using EMCL.Core.Objects;
using EMCL.Core.Operations;
using EMCL.Core.Values;
using EMCL.Framing;
using EMCL.Objects.Definitions;
using EMCL.Objects.ProfileGeneric;
using EMCL.Protocol.Acse;
using EMCL.Protocol.Apdu;
using EMCL.Transport.Streams;
using EMCLDesktop.Services;

namespace EMCLDesktop.ViewModels;

public partial class MainViewModel : ViewModelBase, IAsyncDisposable
{
    private const int ObjectsTabIndex = 0;
    private const int InspectorTabIndex = 1;
    private const int TraceTabIndex = 2;
    private const int ConnectionSettingsTabIndex = 3;
    private const int ApplicationSettingsTabIndex = 4;
    private const int ComparisonTabIndex = 5;
    private const int NewTabIndex = 6;

    private MeterConnection? connection;
    private SavedCatalogAssociation? catalogAssociation;
    private Task closingConnectionTask = Task.CompletedTask;
    private MeterObjectViewModel? previousSelectedObject;
    private int selectionVersion;
    private ProtocolLimits limits = new();
    private readonly DiagnosticTrace trace = new();
    private volatile bool workspaceSelected = true;
    private bool hasWorkspaceInspector;
    private int traceRefreshPending;
    private readonly CancellationTokenSource shutdown = new();
    private TaskCompletionSource? connecting;
    private CancellationTokenSource? connectionCancellation;
    private int treeReadVersion;
    private int profileReadVersion;
    private int disposed;

    public Guid ConnectionId { get; internal set; } = Guid.NewGuid();
    public DiagnosticTrace TraceSource => trace;
    public ApplicationSettings ApplicationSettings => ApplicationSettings.Default;

    public IReadOnlyList<string> Transports { get; } = ["TCP", "Serial"];
    public ObservableCollection<string> SerialPortNames { get; } = [];
    public IReadOnlyList<int> SerialDataBitsOptions { get; } = [5, 6, 7, 8];
    public IReadOnlyList<Parity> SerialParities { get; } = Enum.GetValues<Parity>();
    public IReadOnlyList<StopBits> SerialStopBitsOptions { get; } =
        [StopBits.One, StopBits.OnePointFive, StopBits.Two];
    public IReadOnlyList<Handshake> SerialHandshakes { get; } = Enum.GetValues<Handshake>();
    public IReadOnlyList<string> Framings { get; } = ["Wrapper", "HDLC"];
    public IReadOnlyList<string> Authentications { get; } = ["None", "Low", "High", "HighGMAC"];
    public IReadOnlyList<string> PasswordFormats { get; } = ["UTF-8", "Hex", "Environment"];
    public IReadOnlyList<string> TraceFormats { get; } =
        ["Словесный", "Словесный + HEX", "Чистый HEX TX/RX"];
    public IReadOnlyList<string> AssociationVersions { get; } = ["1", "3"];
    public IReadOnlyList<ConformanceOptionViewModel> ConformanceOptions { get; } =
    [
        new("Get", DlmsConformance.Get, "Чтение атрибутов объектов."),
        new("Set", DlmsConformance.Set, "Запись значений атрибутов объектов."),
        new("Action", DlmsConformance.Action, "Вызов методов объектов."),
        new("SelectiveAccess", DlmsConformance.SelectiveAccess, "Чтение части данных атрибута по заданному условию."),
        new("BlockTransferWithGet", DlmsConformance.BlockTransferWithGet, "Передача больших ответов GET блоками."),
        new("BlockTransferWithSet", DlmsConformance.BlockTransferWithSet, "Передача больших запросов SET блоками."),
        new("BlockTransferWithAction", DlmsConformance.BlockTransferWithAction, "Передача данных ACTION блоками."),
        new("GeneralBlockTransfer", DlmsConformance.GeneralBlockTransfer, "Общий механизм передачи сообщений блоками."),
        new("DataNotification", DlmsConformance.DataNotification, "Отправка прибором уведомлений с данными."),
        new("PriorityManagement", DlmsConformance.PriorityManagement, "Поддержка приоритета запросов."),
        new("GeneralProtection", DlmsConformance.GeneralProtection, "Общий механизм защиты сообщений DLMS.")
    ];
    public ObservableCollection<MeterObjectViewModel> Objects { get; } = [];
    private readonly List<MeterObjectViewModel> customObjects = [];
    private readonly CustomObjectProfile customProfile;
    public ObservableCollection<ObjectGroupViewModel> VisibleGroups { get; } = [];
    private readonly Dictionary<(ushort ClassId, byte ClassVersion), bool> groupExpansion = [];
    private bool defaultGroupExpansion = true;

    [ObservableProperty] public partial string CustomObis { get; set; } = "";
    [ObservableProperty] public partial string CustomClassId { get; set; } = "1";
    [ObservableProperty] public partial string CustomClassVersion { get; set; } = "0";
    [ObservableProperty] public partial string CustomAttributeCount { get; set; } = "2";
    [ObservableProperty] public partial string CustomObjectError { get; set; } = "";

    [ObservableProperty] public partial string Transport { get; set; } = "TCP";
    [ObservableProperty] public partial string SerialPortName { get; set; } = "";
    [ObservableProperty] public partial string SerialPortsStatus { get; set; } = "";
    [ObservableProperty] public partial string SerialBaudRate { get; set; } = "9600";
    [ObservableProperty] public partial int SerialDataBits { get; set; } = 8;
    [ObservableProperty] public partial Parity SerialParity { get; set; } = Parity.None;
    [ObservableProperty] public partial StopBits SerialStopBits { get; set; } = StopBits.One;
    [ObservableProperty] public partial Handshake SerialHandshake { get; set; } = Handshake.None;
    [ObservableProperty] public partial bool SerialDtrEnable { get; set; }
    [ObservableProperty] public partial bool SerialRtsEnable { get; set; }
    [ObservableProperty] public partial string Host { get; set; } = "";
    [ObservableProperty] public partial string TcpPort { get; set; } = "";
    [ObservableProperty] public partial string Framing { get; set; } = "HDLC";
    [ObservableProperty] public partial string ClientAddress { get; set; } = "48";
    [ObservableProperty] public partial string ServerAddress { get; set; } = "1";
    [ObservableProperty] public partial string ServerPhysicalAddress { get; set; } = "17";
    [ObservableProperty] public partial bool ExtendedHdlcAddress { get; set; }
    [ObservableProperty] public partial bool UseHdlcLinkParameters { get; set; } = true;
    [ObservableProperty] public partial string HdlcMaxTxBytes { get; set; } =
        HdlcNegotiation.MaximumInformationBytes.ToString(CultureInfo.InvariantCulture);
    [ObservableProperty] public partial string HdlcMaxRxBytes { get; set; } =
        HdlcNegotiation.MaximumInformationBytes.ToString(CultureInfo.InvariantCulture);
    [ObservableProperty] public partial bool AreHdlcSizesLinked { get; set; } = true;
    [ObservableProperty] public partial int HdlcInformationFrameRetryCount { get; set; } =
        MeterConnectionOptions.DefaultHdlcInformationFrameRetryCount;
    [ObservableProperty] public partial string HdlcAcknowledgementTimeoutSeconds { get; set; } =
        MeterConnectionOptions.DefaultHdlcAcknowledgementTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
    [ObservableProperty] public partial string HdlcDmRetryDelaySeconds { get; set; } =
        MeterConnectionOptions.DefaultHdlcDmRetryDelaySeconds.ToString(CultureInfo.InvariantCulture);
    public HdlcRetryEditorViewModel HdlcRetryEditor { get; } = new();
    [ObservableProperty] public partial string AssociationVersion { get; set; } = "1";
    [ObservableProperty] public partial string AssociationObis { get; set; } = "0.0.40.0.0.255";
    [ObservableProperty] public partial bool UseSeparateHlsAssociationObis { get; set; }
    [ObservableProperty] public partial string HlsAssociationObis { get; set; } = "0.0.40.0.0.255";
    [ObservableProperty] public partial string Authentication { get; set; } = "High";
    [ObservableProperty] public partial string GmacAuthenticationKey { get; set; } = "";
    [ObservableProperty] public partial string GmacBlockCipherKey { get; set; } = "";
    [ObservableProperty] public partial string GmacClientSystemTitle { get; set; } = "4142434445464748";
    [ObservableProperty] public partial string GmacServerSystemTitle { get; set; } = "";
    [ObservableProperty] public partial string GmacInitialCounter { get; set; } = "";
    [ObservableProperty] public partial string Password { get; set; } = "";
    [ObservableProperty] public partial string PasswordFormat { get; set; } = "UTF-8";
    [ObservableProperty] public partial bool UseFixedInvokeC1 { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUseFixedInvokeC1))]
    public partial bool UseHighPriority { get; set; }
    [ObservableProperty] public partial bool IgnoreInvokeIdValidation { get; set; }
    [ObservableProperty] public partial string ConnectTimeoutSeconds { get; set; } = "10";
    [ObservableProperty] public partial string IdleTimeoutSeconds { get; set; } = "120";
    [ObservableProperty] public partial string KeepAliveIntervalSeconds { get; set; } = "20";
    [ObservableProperty] public partial bool KeepAliveEnabled { get; set; } = true;
    [ObservableProperty] public partial bool UseSeparateKeepAliveObis { get; set; }
    [ObservableProperty] public partial string KeepAliveObis { get; set; } = "0.0.40.0.0.255";
    [ObservableProperty] public partial string MaxReceivePduSize { get; set; } = "65535";
    [ObservableProperty] public partial bool IgnoreIdenticalObjectListEntries { get; set; } = true;
    private string status = "Укажите параметры и подключитесь к счётчику.";
    private bool hasStatusError;
    public string Status
    {
        get => status;
        set
        {
            HasStatusError = false;
            SetProperty(ref status, value);
        }
    }
    public bool HasStatusError
    {
        get => hasStatusError;
        private set => SetProperty(ref hasStatusError, value);
    }
    public void ReportError(string message)
    {
        Status = message;
        HasStatusError = !string.IsNullOrWhiteSpace(message);
    }
    [ObservableProperty] public partial string TraceText { get; set; } = "";
    [ObservableProperty] public partial int SelectedTraceFormatIndex { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool IsConnected { get; set; }
    [ObservableProperty] public partial ActiveConnectionViewModel? ActiveConnection { get; private set; }
    [ObservableProperty] public partial bool IsConnecting { get; set; }
    [ObservableProperty] public partial bool IsDisconnecting { get; set; }
    [ObservableProperty] public partial bool IsReading { get; set; }
    [ObservableProperty] public partial bool IsTreeReadInProgress { get; set; }
    [ObservableProperty] public partial int TreeReadCurrent { get; set; }
    [ObservableProperty] public partial int? TreeReadTotal { get; set; }
    [ObservableProperty] public partial string TreeReadProgressText { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProfileReadInProgress), nameof(IsProfileReadIndeterminate),
        nameof(ProfileReadProgressMaximum), nameof(ProfileReadProgressCurrent), nameof(ProfileReadProgressText))]
    private partial ProfileBufferProgress? ProfileReadProgress { get; set; }
    [ObservableProperty] public partial int SelectedTabIndex { get; set; } = ConnectionSettingsTabIndex;
    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty] public partial bool UseRegularExpression { get; set; }
    [ObservableProperty] public partial string SearchError { get; set; } = "";
    [ObservableProperty] public partial int VisibleObjectCount { get; set; }
    [ObservableProperty] public partial MeterObjectViewModel? SelectedObject { get; set; }

    public bool IsTcp => Transport == "TCP";
    public bool IsSerial => Transport == "Serial";
    public bool CanSetSerialRts => SerialHandshake is not (Handshake.RequestToSend or Handshake.RequestToSendXOnXOff);
    public bool IsHdlc => Framing == "HDLC";
    public bool HasPassword => Authentication is "Low" or "High";
    public bool IsHighGmac => Authentication == "HighGMAC";
    public bool CanUseFixedInvokeC1 => Authentication == "High" && !UseHighPriority;
    public bool HasNoSelectedObject => SelectedObject is null;
    public string ConnectionState => IsConnecting ?
        (connectionCancellation?.IsCancellationRequested == true ? "Отмена подключения…" : "Подключение…")
        : IsDisconnecting ? "Отключение…"
        : IsConnected ? "Подключено" : "Не подключено";
    public string ConnectionActionText => IsConnected || IsDisconnecting ? "Отключиться" : "Подключиться";
    public bool IsConnectionChanging => IsConnecting || IsDisconnecting;
    public bool CanSelectObjects => !IsReading && !IsBusy;
    public bool CanEditConfiguration => !IsReading && !IsBusy;
    public bool CanEditConnectionSettings => CanEditConfiguration && !IsConnected;
    public int TreeReadProgressMaximum => Math.Max(1, TreeReadTotal.GetValueOrDefault());
    public bool IsTreeReadIndeterminate => !TreeReadTotal.HasValue;
    private int? ProfileReadTotal => ProfileReadProgress?.TotalRows ?? ProfileReadProgress?.TotalBytes;
    public bool IsProfileReadInProgress => ProfileReadProgress.HasValue;
    public bool IsProfileReadIndeterminate => !ProfileReadTotal.HasValue;
    public int ProfileReadProgressMaximum => Math.Max(1, ProfileReadTotal.GetValueOrDefault());
    public int ProfileReadProgressCurrent => ProfileReadProgress switch
    {
        { TotalRows: not null } progress => progress.RowsRead,
        { TotalBytes: not null } progress => progress.BytesRead,
        _ => 0
    };
    public string ProfileReadProgressText => ProfileReadProgress switch
    {
        { TotalRows: { } total } progress => $"Чтение профиля · строк: {progress.RowsRead} из {total}",
        { TotalBytes: { } total } progress =>
            $"Чтение профиля · байт: {progress.BytesRead} из {total} · строк: {progress.RowsRead}",
        _ => "Ожидание заголовка буфера профиля…"
    };
    public bool IsObjectsTab => SelectedTabIndex == ObjectsTabIndex;
    public bool IsInspectorTab => SelectedTabIndex == InspectorTabIndex;
    public bool IsTraceTab => SelectedTabIndex == TraceTabIndex;
    public bool IsConnectionSettingsTab => SelectedTabIndex == ConnectionSettingsTabIndex;
    public bool IsApplicationSettingsTab => SelectedTabIndex == ApplicationSettingsTabIndex;
    public bool IsComparisonTab => SelectedTabIndex == ComparisonTabIndex;
    public bool IsNewTab => SelectedTabIndex == NewTabIndex;
    public string SectionTitle => SelectedTabIndex switch
    {
        InspectorTabIndex => "Инспектор",
        TraceTabIndex => "Трассировка",
        ConnectionSettingsTabIndex => "Параметры подключения",
        ApplicationSettingsTabIndex => "Настройки",
        ComparisonTabIndex => "Сравнение DLMS-логов",
        NewTabIndex => "Новая вкладка",
        _ => "Объекты"
    };

    public PacketInspectorViewModel Inspector { get; }

    public MainViewModel() : this([]) => RefreshTemplates();

    internal MainViewModel(ObservableCollection<string> savedConfigurations, CustomObjectProfile? profile = null)
    {
        customProfile = profile ?? CustomObjectProfile.Default;
        customProfile.Changed += OnCustomProfileChanged;
        customObjects.AddRange(customProfile.GetObjects());
        foreach (var obj in customObjects) Objects.Add(obj);
        ApplyObjectFilter();
        if (customProfile.LoadError is { } error) ReportError($"Не удалось загрузить пользовательские OBIS: {error}");
        SavedConfigurations = savedConfigurations;
        Inspector = new(trace);
        trace.Changed += OnTraceChanged;
        InitializeTemplateTracking();
    }

    public string GetTraceSnapshot() => trace.Snapshot();

    internal void ShowObjects() => SelectedTabIndex = ObjectsTabIndex;

    internal void ShowConnectionSettings() => SelectedTabIndex = ConnectionSettingsTabIndex;

    internal void SetWorkspaceSelected(bool selected)
    {
        workspaceSelected = selected;
        hasWorkspaceInspector = true;
        Inspector.IsActive = false;
        if (selected && IsTraceTab) TraceText = trace.Snapshot();
    }

    [RelayCommand]
    private void ClearTrace() => trace.Clear();

    partial void OnSelectedTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsObjectsTab));
        OnPropertyChanged(nameof(IsInspectorTab));
        OnPropertyChanged(nameof(IsTraceTab));
        OnPropertyChanged(nameof(IsConnectionSettingsTab));
        OnPropertyChanged(nameof(IsApplicationSettingsTab));
        OnPropertyChanged(nameof(IsComparisonTab));
        OnPropertyChanged(nameof(IsNewTab));
        OnPropertyChanged(nameof(SectionTitle));
        Inspector.IsActive = !hasWorkspaceInspector && value == InspectorTabIndex;
        if (workspaceSelected && value == TraceTabIndex) TraceText = trace.Snapshot();
    }

    private void OnTraceChanged()
    {
        if (!workspaceSelected || SelectedTabIndex != TraceTabIndex || Interlocked.Exchange(ref traceRefreshPending, 1) != 0)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref traceRefreshPending, 0);
            if (workspaceSelected && SelectedTabIndex == TraceTabIndex) TraceText = trace.Snapshot();
        });
    }

    partial void OnTransportChanged(string value)
    {
        OnPropertyChanged(nameof(IsTcp));
        OnPropertyChanged(nameof(IsSerial));
        if (IsSerial) RefreshSerialPorts();
    }

    partial void OnSerialPortNameChanged(string value)
    {
        // Keep a port loaded from JSON selectable even while its adapter is unplugged.
        if (!string.IsNullOrWhiteSpace(value) && !SerialPortNames.Contains(value))
            SerialPortNames.Add(value);
    }

    [RelayCommand]
    private void RefreshSerialPorts()
    {
        try
        {
            var ports = SerialPort.GetPortNames().Distinct(StringComparer.Ordinal)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
            var selected = SerialPortName;
            // Keep the selected item in place so refreshing does not clear the binding.
            foreach (var stale in SerialPortNames.Where(name => name != selected && !ports.Contains(name)).ToArray())
                SerialPortNames.Remove(stale);
            foreach (var port in ports)
                if (!SerialPortNames.Contains(port)) SerialPortNames.Add(port);
            if (string.IsNullOrWhiteSpace(selected) && ports.Length > 0)
                SerialPortName = ports[0];
            SerialPortsStatus = ports.Length == 0
                ? "Serial-порты не найдены. Подключите адаптер и нажмите «Обновить»."
                : !string.IsNullOrWhiteSpace(selected) && !ports.Contains(selected)
                    ? "Выбранный порт сейчас не обнаружен."
                    : "";
        }
        catch (Exception error)
        {
            SerialPortsStatus = $"Не удалось получить список портов: {error.Message}";
        }
    }

    partial void OnSerialHandshakeChanged(Handshake value)
    {
        if (!CanSetSerialRts) SerialRtsEnable = false;
        OnPropertyChanged(nameof(CanSetSerialRts));
    }
    partial void OnFramingChanged(string value) => OnPropertyChanged(nameof(IsHdlc));
    public string HdlcSizesLinkActionText => AreHdlcSizesLinked ? "Развязать MAX TX и MAX RX" : "Связать MAX TX и MAX RX";

    partial void OnAreHdlcSizesLinkedChanged(bool value)
    {
        if (value) HdlcMaxRxBytes = HdlcMaxTxBytes;
        OnPropertyChanged(nameof(HdlcSizesLinkActionText));
    }

    partial void OnHdlcMaxTxBytesChanged(string value)
    {
        if (AreHdlcSizesLinked) HdlcMaxRxBytes = value;
    }

    partial void OnHdlcMaxRxBytesChanged(string value)
    {
        if (AreHdlcSizesLinked) HdlcMaxTxBytes = value;
    }

    partial void OnSelectedTraceFormatIndexChanged(int value)
    {
        trace.DisplayFormat = value switch
        {
            1 => TraceDisplayFormat.VerbalWithHex,
            2 => TraceDisplayFormat.HexOnly,
            _ => TraceDisplayFormat.Verbal
        };
        TraceText = trace.Snapshot();
    }
    partial void OnAuthenticationChanged(string value)
    {
        OnPropertyChanged(nameof(HasPassword));
        OnPropertyChanged(nameof(IsHighGmac));
        OnPropertyChanged(nameof(CanUseFixedInvokeC1));
    }
    private void NotifyConnectionDisplayChanged()
    {
        OnPropertyChanged(nameof(ConnectionState));
        OnPropertyChanged(nameof(ConnectionActionText));
        OnPropertyChanged(nameof(IsConnectionChanging));
    }
    partial void OnIsConnectingChanged(bool value)
    {
        NotifyConnectionDisplayChanged();
        CancelConnectionCommand.NotifyCanExecuteChanged();
    }
    partial void OnIsDisconnectingChanged(bool value) => NotifyConnectionDisplayChanged();
    partial void OnIsConnectedChanged(bool value)
    {
        if (!value) ActiveConnection = null;
        NotifyConnectionDisplayChanged();
        OnPropertyChanged(nameof(CanEditConnectionSettings));
        ReadSelectedObjectCommand.NotifyCanExecuteChanged();
        ReadTreeCommand.NotifyCanExecuteChanged();
        UpdateObjectOperationAvailability();
    }
    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSelectObjects));
        OnPropertyChanged(nameof(CanEditConfiguration));
        OnPropertyChanged(nameof(CanEditConnectionSettings));
        ToggleConnectionCommand.NotifyCanExecuteChanged();
        ReadSelectedObjectCommand.NotifyCanExecuteChanged();
        ReadTreeCommand.NotifyCanExecuteChanged();
        UpdateObjectOperationAvailability();
    }
    partial void OnIsReadingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSelectObjects));
        OnPropertyChanged(nameof(CanEditConfiguration));
        OnPropertyChanged(nameof(CanEditConnectionSettings));
        ToggleConnectionCommand.NotifyCanExecuteChanged();
        ReadSelectedObjectCommand.NotifyCanExecuteChanged();
        ReadTreeCommand.NotifyCanExecuteChanged();
        UpdateObjectOperationAvailability();
    }
    partial void OnTreeReadTotalChanged(int? value)
    {
        OnPropertyChanged(nameof(TreeReadProgressMaximum));
        OnPropertyChanged(nameof(IsTreeReadIndeterminate));
    }

    private IProgress<ObjectListProgress> StartTreeReadProgress()
    {
        int version = ++treeReadVersion;
        TreeReadCurrent = 0;
        TreeReadTotal = null;
        TreeReadProgressText = "Получение ответа object_list…";
        IsTreeReadInProgress = true;
        void UpdateProgress(ObjectListProgress value)
        {
            if (!IsTreeReadInProgress || version != treeReadVersion || OperationToken.IsCancellationRequested) return;
            TreeReadCurrent = value.Current;
            TreeReadTotal = value.Total;
            TreeReadProgressText = $"Загружено {value.Current} из {value.Total} объектов";
        }

        return new OrderedProgress<ObjectListProgress>(SynchronizationContext.Current, UpdateProgress);
    }

    private sealed class OrderedProgress<T>(SynchronizationContext? context, Action<T> report) : IProgress<T>
    {
        private readonly Queue<T> pending = new();
        private bool scheduled;

        public void Report(T value)
        {
            lock (pending)
            {
                pending.Enqueue(value);
                if (scheduled) return;
                scheduled = true;
            }

            if (context is null) Drain();
            else context.Post(_ => Drain(), null);
        }

        private void Drain()
        {
            while (true)
            {
                T value;
                lock (pending)
                {
                    if (pending.Count == 0)
                    {
                        scheduled = false;
                        return;
                    }
                    value = pending.Dequeue();
                }
                report(value);
            }
        }
    }

    private void FinishTreeReadProgress()
    {
        ++treeReadVersion;
        IsTreeReadInProgress = false;
    }
    partial void OnSearchTextChanged(string value) => ApplyObjectFilter();
    partial void OnUseRegularExpressionChanged(bool value) => ApplyObjectFilter();

    public async Task<bool> LoadConfigurationAsync(Stream stream)
    {
        if (Volatile.Read(ref disposed) != 0 || IsBusy || IsReading) return false;
        using var operation = BeginOperation("загрузка конфигурации");
        IsBusy = true;
        try
        {
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: operation.Token);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new FormatException("Конфигурация должна быть объектом JSON.");
            if (root.TryGetProperty("format", out var format) &&
                format.GetString() is not (SavedConfiguration.Format or SavedConfiguration.LegacyFormat))
                throw new FormatException("Неизвестный формат конфигурации.");
            var loadWarnings = new List<string>();
            if (root.TryGetProperty("schemaVersion", out var schemaVersion) &&
                schemaVersion.GetInt32() != SavedConfiguration.Version)
                loadWarnings.Add("версия формата отличается; незнакомые поля пропущены");
            using var emptyDocument = JsonDocument.Parse("{}");
            var emptyObject = emptyDocument.RootElement;
            JsonElement ObjectOrEmpty(JsonElement parent, string name)
            {
                if (!parent.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
                    return emptyObject;
                if (value.ValueKind != JsonValueKind.Object)
                    throw new FormatException($"Раздел {name} должен быть объектом JSON.");
                return value;
            }
            MeterObjectViewModel[]? savedObjects = null;
            SavedCatalogAssociation? savedCatalogAssociation = null;
            bool preserveCatalog = !root.TryGetProperty("catalog", out var catalogElement);
            if (!preserveCatalog)
            {
                try
                {
                    var catalog = JsonSerializer.Deserialize<SavedCatalog>(
                        catalogElement.GetRawText(), SavedConfiguration.JsonOptions)
                        ?? throw new FormatException("Не удалось прочитать сохранённый каталог.");
                    savedObjects = SavedConfiguration.RestoreCatalog(catalog);
                    savedCatalogAssociation = catalog.Association;
                }
                catch (Exception error) when (error is JsonException or FormatException or ArgumentException or InvalidOperationException)
                {
                    preserveCatalog = true;
                    loadWarnings.Add("каталог не удалось прочитать и он не заменён");
                }
            }
            MeterObjectViewModel[]? importedCustomObjects = null;
            if (root.TryGetProperty("customCatalog", out var customCatalogElement))
            {
                try
                {
                    var customCatalog = JsonSerializer.Deserialize<SavedCatalog>(
                        customCatalogElement.GetRawText(), SavedConfiguration.JsonOptions)
                        ?? throw new FormatException("Не удалось прочитать пользовательский каталог.");
                    importedCustomObjects = SavedConfiguration.RestoreCatalog(customCatalog, forceCustom: true);
                }
                catch (Exception error) when (error is JsonException or FormatException or ArgumentException or InvalidOperationException)
                {
                    loadWarnings.Add("пользовательский каталог не удалось прочитать и он не изменён");
                }
            }
            bool legacy = root.TryGetProperty("connection", out var connectionSettings);
            JsonElement framingSettings;
            if (legacy)
            {
                framingSettings = connectionSettings;
            }
            else
            {
                var channel = ObjectOrEmpty(root, "channel");
                connectionSettings = ObjectOrEmpty(channel, "connection");
                framingSettings = ObjectOrEmpty(channel, "framing");
            }
            var association = ObjectOrEmpty(root, "association");
            if (connectionSettings.ValueKind != JsonValueKind.Object || framingSettings.ValueKind != JsonValueKind.Object)
                throw new FormatException("Раздел подключения должен быть объектом JSON.");
            bool partialAssociation = !association.TryGetProperty("version", out _) ||
                !association.TryGetProperty("logicalName", out _) || !association.TryGetProperty("authentication", out _);
            if (!connectionSettings.EnumerateObject().Any() || !framingSettings.EnumerateObject().Any() || partialAssociation)
                loadWarnings.Add("часть настроек отсутствует; проверьте параметры перед подключением");
            var knownRootFields = new HashSet<string>(StringComparer.Ordinal)
                { "format", "schemaVersion", "connection", "channel", "association", "limits", "catalog" };
            var knownAssociationFields = new HashSet<string>(StringComparer.Ordinal)
            {
                "version", "logicalName", "authentication", "useSeparateHlsAssociationObis", "hlsAssociationObis", "password", "passwordHex", "passwordEnvironmentVariable",
                "gmacAuthenticationKey", "gmacBlockCipherKey", "gmacClientSystemTitle", "gmacServerSystemTitle", "gmacInitialCounter",
                "useFixedInvokeC1", "useHighPriority", "ignoreInvokeIdValidation", "conformance", "requestTimeoutSeconds",
                "keepAliveEnabled", "keepAliveIntervalSeconds", "useSeparateKeepAliveObis", "keepAliveObis", "maxReceivePduSize", "ignoreIdenticalObjectListEntries"
            };
            var knownConnectionFields = new HashSet<string>(StringComparer.Ordinal)
            {
                "kind", "host", "tcpPort", "portName", "baudRate", "dataBits", "parity", "stopBits", "handshake",
                "dtrEnable", "rtsEnable", "connectTimeoutSeconds", "transport", "clientWrapperPort", "serverWrapperPort",
                "hdlcClientAddress", "hdlcServerLogicalAddress", "hdlcServerPhysicalAddress", "hdlcExtendedAddress",
                "hdlcLinkParameters", "informationFrameRetryCount", "acknowledgementTimeoutSeconds", "dmRetryDelaySeconds", "retrySteps"
            };
            var knownFramingFields = new HashSet<string>(StringComparer.Ordinal)
            {
                "kind", "clientAddress", "serverLogicalAddress", "serverPhysicalAddress", "extendedAddress",
                "clientPort", "serverPort", "hdlcLinkParameters", "informationFrameRetryCount", "acknowledgementTimeoutSeconds",
                "dmRetryDelaySeconds", "retrySteps"
            };
            if (root.EnumerateObject().Any(p => !knownRootFields.Contains(p.Name)) ||
                association.EnumerateObject().Any(p => !knownAssociationFields.Contains(p.Name)) ||
                connectionSettings.EnumerateObject().Any(p => !knownConnectionFields.Contains(p.Name)) ||
                (!legacy && framingSettings.EnumerateObject().Any(p => !knownFramingFields.Contains(p.Name))))
                loadWarnings.Add("незнакомые поля будут потеряны при повторном сохранении");
            string fallbackTransport = connectionSettings.TryGetProperty("host", out _) || connectionSettings.TryGetProperty("tcpPort", out _)
                ? "Tcp" : connectionSettings.TryGetProperty("portName", out _) ? "Serial" : Transport == "Serial" ? "Serial" : "Tcp";
            var importedTransport = !connectionSettings.EnumerateObject().Any() ? Transport : legacy ? "TCP" : GetString(connectionSettings, "kind", fallbackTransport) switch
            {
                "Tcp" => "TCP",
                "Serial" => "Serial",
                _ => throw new FormatException("Тип подключения должен быть Tcp или Serial.")
            };
            var importedHost = importedTransport == "TCP" ? GetString(connectionSettings, "host", Host) : Host;
            var importedPort = importedTransport == "TCP" ? GetInt(connectionSettings, "tcpPort", int.TryParse(TcpPort, out var previousPort) ? previousPort : 0) : 0;
            SerialPortSettings? importedSerial = null;
            if (importedTransport == "Serial")
            {
                importedSerial = new SerialPortSettings(
                    GetString(connectionSettings, "portName", SerialPortName),
                    GetInt(connectionSettings, "baudRate", int.TryParse(SerialBaudRate, out var previousBaud) ? previousBaud : 9600),
                    GetInt(connectionSettings, "dataBits", SerialDataBits),
                    Enum.Parse<Parity>(GetString(connectionSettings, "parity", SerialParity.ToString()), true),
                    Enum.Parse<StopBits>(GetString(connectionSettings, "stopBits", SerialStopBits.ToString()), true),
                    Enum.Parse<Handshake>(GetString(connectionSettings, "handshake", SerialHandshake.ToString()), true),
                    GetBool(connectionSettings, "dtrEnable", SerialDtrEnable),
                    GetBool(connectionSettings, "rtsEnable", SerialRtsEnable));
                if (connectionSettings.TryGetProperty("portName", out var importedPortName) &&
                    importedPortName.ValueKind != JsonValueKind.Null && !string.IsNullOrWhiteSpace(importedSerial.PortName))
                    importedSerial.Validate();
            }
            bool partialFraming = !legacy && !framingSettings.TryGetProperty("kind", out _);
            var importedFraming = !framingSettings.EnumerateObject().Any() || partialFraming ? Framing : legacy
                ? (GetString(framingSettings, "transport", "WrapperTcp") == "HdlcTcp" ? "HDLC" : "Wrapper")
                : (GetString(framingSettings, "kind", "Wrapper") == "Hdlc" ? "HDLC" : "Wrapper");
            string importedClient = importedFraming == "HDLC"
                ? GetInt(framingSettings, legacy ? "hdlcClientAddress" : "clientAddress", 16).ToString(CultureInfo.InvariantCulture)
                : GetInt(framingSettings, legacy ? "clientWrapperPort" : "clientPort", 16).ToString(CultureInfo.InvariantCulture);
            string importedServer = importedFraming == "HDLC"
                ? GetInt(framingSettings, legacy ? "hdlcServerLogicalAddress" : "serverLogicalAddress", 1).ToString(CultureInfo.InvariantCulture)
                : GetInt(framingSettings, legacy ? "serverWrapperPort" : "serverPort", 1).ToString(CultureInfo.InvariantCulture);
            string importedPhysical = GetOptionalInt(framingSettings,
                legacy ? "hdlcServerPhysicalAddress" : "serverPhysicalAddress")?.ToString(CultureInfo.InvariantCulture) ?? "";
            bool importedExtended = GetBool(framingSettings,
                legacy ? "hdlcExtendedAddress" : "extendedAddress", false);
            double importedIdleTimeout = GetDouble(association, "requestTimeoutSeconds", 30);
            int importedHdlcRetryCount = 0;
            HdlcRetryStep[]? importedHdlcRetrySteps = null;
            bool loadHdlcRetrySteps = !partialFraming || framingSettings.TryGetProperty("retrySteps", out _);
            HdlcLinkParameters? importedHdlcParameters = null;
            double importedHdlcAcknowledgementTimeout = MeterConnectionOptions.DefaultHdlcAcknowledgementTimeoutSeconds;
            double importedHdlcDmRetryDelay = MeterConnectionOptions.DefaultHdlcDmRetryDelaySeconds;
            if (importedFraming == "HDLC")
            {
                if (framingSettings.TryGetProperty("hdlcLinkParameters", out var parameters) && parameters.ValueKind != JsonValueKind.Null)
                {
                    importedHdlcParameters = new HdlcLinkParameters(
                        GetInt(parameters, "maximumTransmitInformationBytes", 128),
                        GetInt(parameters, "maximumReceiveInformationBytes", 128),
                        GetInt(parameters, "transmitWindowFrames", 1), GetInt(parameters, "receiveWindowFrames", 1));
                    _ = HdlcNegotiation.CreateSnrmInformation(importedHdlcParameters);
                }
                importedHdlcRetryCount = GetInt(framingSettings, "informationFrameRetryCount", 0);
                importedHdlcAcknowledgementTimeout = GetDouble(framingSettings, "acknowledgementTimeoutSeconds",
                    MeterConnectionOptions.DefaultHdlcAcknowledgementTimeoutSeconds);
                MeterConnectionOptions.ValidateHdlcRecovery(importedHdlcRetryCount,
                    importedHdlcAcknowledgementTimeout, importedIdleTimeout);
                importedHdlcDmRetryDelay = GetDouble(framingSettings, "dmRetryDelaySeconds",
                    MeterConnectionOptions.DefaultHdlcDmRetryDelaySeconds);
                MeterConnectionOptions.ValidateHdlcDmRetryDelay(importedHdlcDmRetryDelay);
                if (loadHdlcRetrySteps && framingSettings.TryGetProperty("retrySteps", out var retrySteps))
                {
                    importedHdlcRetrySteps = retrySteps.Deserialize<HdlcRetryStep[]>(SavedConfiguration.JsonOptions);
                    int effectiveRetryCount = partialFraming && !framingSettings.TryGetProperty("informationFrameRetryCount", out _)
                        ? HdlcInformationFrameRetryCount
                        : importedHdlcRetryCount;
                    HdlcRetrySequence.Validate(importedHdlcRetrySteps, effectiveRetryCount);
                }
            }
            var importedLimits = root.TryGetProperty("limits", out var limitSettings)
                ? new ProtocolLimits
                {
                    MaxMessageBytes = GetInt(limitSettings, "maxMessageBytes", 1024 * 1024),
                    MaxDepth = GetInt(limitSettings, "maxDepth", 64),
                    MaxCollectionItems = GetInt(limitSettings, "maxCollectionItems", 100000),
                    MaxBlockCount = GetInt(limitSettings, "maxBlockCount", 4096)
                }
                : new ProtocolLimits();
            importedLimits.Validate();
            var importedConformance = GetNullableString(association, "conformance") is { } conformanceText
                ? Enum.Parse<DlmsConformance>(conformanceText, true)
                : MeterConnectionOptions.SelectableConformance;
            if ((importedConformance & ~MeterConnectionOptions.SelectableConformance) != 0)
                throw new ArgumentException("Конфигурация содержит неподдерживаемые флаги Conformance.");
            bool importedUseFixedInvokeC1 = GetBool(association, "useFixedInvokeC1", false);
            bool importedUseHighPriority = GetBool(association, "useHighPriority", false);
            bool importedIgnoreInvokeIdValidation = GetBool(association, "ignoreInvokeIdValidation", false);

            string importedPassword = Password;
            string importedPasswordFormat = PasswordFormat;
            if (GetNullableString(association, "password") is { } textPassword)
            {
                importedPassword = textPassword;
                importedPasswordFormat = "UTF-8";
            }
            else if (GetNullableString(association, "passwordHex") is { } hexPassword)
            {
                importedPassword = hexPassword;
                importedPasswordFormat = "Hex";
            }
            else if (GetNullableString(association, "passwordEnvironmentVariable") is { } variable)
            {
                importedPassword = variable;
                importedPasswordFormat = "Environment";
            }

            operation.Token.ThrowIfCancellationRequested();
            IsConnected = false;
            await CloseConnectionAsync(operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            ++selectionVersion;
            SelectedObject = null;
            if (!preserveCatalog)
            {
                Objects.Clear();
                VisibleGroups.Clear();
                VisibleObjectCount = 0;
            }
            if (connectionSettings.EnumerateObject().Any())
            {
                Transport = importedTransport;
                if (importedSerial is not null)
                {
                    SerialPortName = importedSerial.PortName;
                    SerialBaudRate = importedSerial.BaudRate.ToString(CultureInfo.InvariantCulture);
                    SerialDataBits = importedSerial.DataBits;
                    SerialParity = importedSerial.Parity;
                    SerialStopBits = importedSerial.StopBits;
                    SerialHandshake = importedSerial.Handshake;
                    SerialDtrEnable = importedSerial.DtrEnable;
                    SerialRtsEnable = importedSerial.RtsEnable;
                }
                else
                {
                    Host = importedHost;
                    TcpPort = importedPort.ToString(CultureInfo.InvariantCulture);
                }
            }
            if (framingSettings.ValueKind == JsonValueKind.Object && framingSettings.EnumerateObject().Any())
            {
                Framing = importedFraming;
                if (!partialFraming || framingSettings.TryGetProperty(importedFraming == "HDLC" ? "clientAddress" : "clientPort", out _))
                    ClientAddress = importedClient;
                if (!partialFraming || framingSettings.TryGetProperty(importedFraming == "HDLC" ? "serverLogicalAddress" : "serverPort", out _))
                    ServerAddress = importedServer;
                if (!partialFraming || framingSettings.TryGetProperty("serverPhysicalAddress", out _))
                    ServerPhysicalAddress = importedPhysical;
                if (!partialFraming || framingSettings.TryGetProperty("extendedAddress", out _))
                    ExtendedHdlcAddress = importedExtended;
                if (!partialFraming || framingSettings.TryGetProperty("hdlcLinkParameters", out _))
                {
                    UseHdlcLinkParameters = importedHdlcParameters is not null;
                    // Load both directions independently before restoring the editing link.
                    AreHdlcSizesLinked = false;
                    HdlcMaxTxBytes = (importedHdlcParameters?.MaximumTransmitInformationBytes ?? HdlcNegotiation.MaximumInformationBytes).ToString(CultureInfo.InvariantCulture);
                    HdlcMaxRxBytes = (importedHdlcParameters?.MaximumReceiveInformationBytes ?? HdlcNegotiation.MaximumInformationBytes).ToString(CultureInfo.InvariantCulture);
                    AreHdlcSizesLinked = HdlcMaxTxBytes == HdlcMaxRxBytes;
                }
                if (!partialFraming || framingSettings.TryGetProperty("informationFrameRetryCount", out _))
                    HdlcInformationFrameRetryCount = importedHdlcRetryCount;
                if (!partialFraming || framingSettings.TryGetProperty("acknowledgementTimeoutSeconds", out _))
                    HdlcAcknowledgementTimeoutSeconds = importedHdlcAcknowledgementTimeout.ToString(CultureInfo.InvariantCulture);
                if (!partialFraming || framingSettings.TryGetProperty("dmRetryDelaySeconds", out _))
                    HdlcDmRetryDelaySeconds = importedHdlcDmRetryDelay.ToString(CultureInfo.InvariantCulture);
                if (loadHdlcRetrySteps)
                    HdlcRetryEditor.Load(importedHdlcRetrySteps);
            }
            if (connectionSettings.TryGetProperty("connectTimeoutSeconds", out _))
                ConnectTimeoutSeconds = GetDouble(connectionSettings, "connectTimeoutSeconds", 10)
                    .ToString(CultureInfo.InvariantCulture);
            if (association.EnumerateObject().Any())
            {
                AssociationVersion = GetInt(association, "version", int.TryParse(AssociationVersion, out var previousVersion) ? previousVersion : 1).ToString(CultureInfo.InvariantCulture);
                AssociationObis = GetString(association, "logicalName", AssociationObis);
                if (!partialAssociation || association.TryGetProperty("useSeparateHlsAssociationObis", out _))
                    UseSeparateHlsAssociationObis = GetBool(association, "useSeparateHlsAssociationObis", false);
                if (!partialAssociation || association.TryGetProperty("hlsAssociationObis", out _))
                    HlsAssociationObis = GetString(association, "hlsAssociationObis", "0.0.40.0.0.255");
                Authentication = GetString(association, "authentication", Authentication);
                GmacAuthenticationKey = GetString(association, "gmacAuthenticationKey", GmacAuthenticationKey);
                GmacBlockCipherKey = GetString(association, "gmacBlockCipherKey", GmacBlockCipherKey);
                GmacClientSystemTitle = GetString(association, "gmacClientSystemTitle", GmacClientSystemTitle);
                GmacServerSystemTitle = GetString(association, "gmacServerSystemTitle", GmacServerSystemTitle);
                GmacInitialCounter = GetString(association, "gmacInitialCounter", GmacInitialCounter);
                if (!partialAssociation || association.TryGetProperty("useFixedInvokeC1", out _))
                    UseFixedInvokeC1 = importedUseFixedInvokeC1;
                if (!partialAssociation || association.TryGetProperty("useHighPriority", out _))
                    UseHighPriority = importedUseHighPriority;
                if (!partialAssociation || association.TryGetProperty("ignoreInvokeIdValidation", out _))
                    IgnoreInvokeIdValidation = importedIgnoreInvokeIdValidation;
                Password = importedPassword;
                PasswordFormat = importedPasswordFormat;
                if (!partialAssociation || association.TryGetProperty("requestTimeoutSeconds", out _))
                    IdleTimeoutSeconds = importedIdleTimeout.ToString(CultureInfo.InvariantCulture);
                if (!partialAssociation || association.TryGetProperty("keepAliveEnabled", out _))
                    KeepAliveEnabled = GetBool(association, "keepAliveEnabled", true);
                if (!partialAssociation || association.TryGetProperty("keepAliveIntervalSeconds", out _))
                    KeepAliveIntervalSeconds = GetDouble(association, "keepAliveIntervalSeconds", 20)
                        .ToString(CultureInfo.InvariantCulture);
                bool hasKeepAliveObis = association.TryGetProperty("keepAliveObis", out _);
                if (!partialAssociation || hasKeepAliveObis)
                    KeepAliveObis = GetString(association, "keepAliveObis", "0.0.40.0.0.255");
                if (association.TryGetProperty("useSeparateKeepAliveObis", out _))
                    UseSeparateKeepAliveObis = GetBool(association, "useSeparateKeepAliveObis", false);
                else if (!partialAssociation || hasKeepAliveObis)
                    UseSeparateKeepAliveObis = hasKeepAliveObis && !string.IsNullOrWhiteSpace(KeepAliveObis);
                if (!partialAssociation || association.TryGetProperty("maxReceivePduSize", out _))
                    MaxReceivePduSize = GetInt(association, "maxReceivePduSize", 65535)
                        .ToString(CultureInfo.InvariantCulture);
                if (!partialAssociation || association.TryGetProperty("conformance", out _))
                    foreach (var option in ConformanceOptions)
                        option.IsSelected = (importedConformance & option.Flag) == option.Flag;
                if (!partialAssociation || association.TryGetProperty("ignoreIdenticalObjectListEntries", out _))
                    IgnoreIdenticalObjectListEntries = GetBool(association, "ignoreIdenticalObjectListEntries", false);
            }
            if (root.TryGetProperty("limits", out _)) limits = importedLimits;
            if (savedObjects != null)
            {
                catalogAssociation = savedCatalogAssociation;
                if (catalogAssociation is null && byte.TryParse(AssociationVersion, out byte version) &&
                    ushort.TryParse(ClientAddress, out ushort clientAddress))
                    catalogAssociation = new(version, AssociationObis.Trim(), clientAddress, Authentication);
                foreach (var obj in savedObjects.Where(obj => !obj.IsCustom)) Objects.Add(obj);
                ImportLegacyCustomObjects(savedObjects.Where(obj => obj.IsCustom), loadWarnings);
            }
            if (importedCustomObjects != null) ImportLegacyCustomObjects(importedCustomObjects, loadWarnings);
            RefreshCustomObjects();
            if (savedObjects != null)
            {
                Status = $"Настройки и каталог загружены из JSON: {Objects.Count} объектов. Для работы со счётчиком подключитесь.";
            }
            else
            {
                Status = "Настройки загружены из JSON. Проверьте поля и подключитесь.";
            }
            if (loadWarnings.Count > 0)
                Status += " " + string.Join("; ", loadWarnings) + ".";
            return true;
        }
        catch (Exception) when (operation.IsCancellationRequested)
        {
            Status = "Загрузка конфигурации отменена.";
            return false;
        }
        catch (Exception error)
        {
            ReportError($"Не удалось загрузить конфигурацию: {error.Message}");
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public Task SaveConfigurationAsync(Stream stream) =>
        SaveConfigurationAsync(stream, "сохранение конфигурации", reportFileStatus: true);

    internal Task SaveUpdateSnapshotAsync(Stream stream) =>
        SaveConfigurationAsync(stream, "сохранение состояния перед обновлением");

    internal Task SaveTemplateSnapshotAsync(Stream stream) => SaveConfigurationAsync(stream, "создание шаблона");

    private async Task SaveConfigurationAsync(Stream stream, string operationName, bool reportFileStatus = false)
    {
        if (IsBusy || IsReading)
            throw new InvalidOperationException("Дождитесь завершения текущей операции.");
        var options = ParseOptions();
        using var operation = BeginOperation(operationName);
        IsBusy = true;
        try
        {
            await WriteConfigurationAsync(stream, options, operation.Token);
            if (reportFileStatus)
                Status = $"Конфигурация и каталог ({Objects.Count} объектов) сохранены в JSON.";
        }
        catch (OperationCanceledException) when (reportFileStatus && operation.IsCancellationRequested)
        {
            Status = "Сохранение конфигурации отменено. Файл может быть неполным.";
        }
        finally { IsBusy = false; }
    }

    internal Task SaveWorkspaceConfigurationAsync(Stream stream) =>
        WriteConfigurationAsync(stream, ParseOptions(), CancellationToken.None);

    private async Task WriteConfigurationAsync(Stream stream, MeterConnectionOptions options, CancellationToken cancellationToken)
    {
        var snapshot = new
        {
            format = SavedConfiguration.Format,
            schemaVersion = SavedConfiguration.Version,
            channel = new
            {
                connection = options.Transport == "Serial"
                    ? (object)new
                    {
                        kind = "Serial",
                        portName = options.Serial!.PortName,
                        baudRate = options.Serial.BaudRate,
                        dataBits = options.Serial.DataBits,
                        parity = options.Serial.Parity.ToString(),
                        stopBits = options.Serial.StopBits.ToString(),
                        handshake = options.Serial.Handshake.ToString(),
                        dtrEnable = options.Serial.DtrEnable,
                        rtsEnable = options.Serial.RtsEnable,
                        connectTimeoutSeconds = options.ConnectTimeoutSeconds
                    }
                    : new
                    {
                        kind = "Tcp",
                        host = options.Host,
                        tcpPort = options.TcpPort,
                        connectTimeoutSeconds = options.ConnectTimeoutSeconds
                    },
                framing = new
                {
                    kind = options.Framing == "HDLC" ? "Hdlc" : "Wrapper",
                    clientAddress = options.ClientAddress,
                    serverLogicalAddress = options.ServerAddress,
                    serverPhysicalAddress = options.ServerPhysicalAddress,
                    extendedAddress = options.ExtendedHdlcAddress,
                    hdlcLinkParameters = options.Framing == "HDLC" ? options.HdlcParameters : null,
                    informationFrameRetryCount = options.Framing == "HDLC" ? (int?)options.HdlcInformationFrameRetryCount : null,
                    acknowledgementTimeoutSeconds = options.Framing == "HDLC" ? (double?)options.HdlcAcknowledgementTimeoutSeconds : null,
                    dmRetryDelaySeconds = options.Framing == "HDLC" ? (double?)options.HdlcDmRetryDelaySeconds : null,
                    retrySteps = options.HdlcRetrySteps,
                    clientPort = options.ClientAddress,
                    serverPort = options.ServerAddress
                }
            },
            association = new
            {
                version = options.AssociationVersion,
                logicalName = options.AssociationObis,
                useSeparateHlsAssociationObis = UseSeparateHlsAssociationObis,
                hlsAssociationObis = HlsAssociationObis,
                authentication = options.HighGmac is null ? options.Authentication.ToString() : "HighGMAC",
                gmacAuthenticationKey = options.HighGmac?.AuthenticationKey,
                gmacBlockCipherKey = options.HighGmac?.BlockCipherKey,
                gmacClientSystemTitle = options.HighGmac?.ClientSystemTitle,
                gmacServerSystemTitle = options.HighGmac?.ServerSystemTitle,
                gmacInitialCounter = options.HighGmac?.InitialCounter,
                useFixedInvokeC1 = options.UseFixedInvokeC1,
                useHighPriority = UseHighPriority,
                ignoreInvokeIdValidation = options.IgnoreInvokeIdValidation,
                password = options.HighGmac is null && options.PasswordFormat == "UTF-8" ? options.Password : null,
                passwordHex = options.HighGmac is null && options.PasswordFormat == "Hex" ? options.Password : null,
                passwordEnvironmentVariable = options.HighGmac is null && options.PasswordFormat == "Environment" ? options.Password : null,
                conformance = options.Conformance.ToString(),
                requestTimeoutSeconds = options.RequestTimeoutSeconds,
                keepAliveEnabled = KeepAliveEnabled,
                keepAliveIntervalSeconds = options.KeepAliveIntervalSeconds,
                useSeparateKeepAliveObis = UseSeparateKeepAliveObis,
                keepAliveObis = KeepAliveObis.Trim(),
                maxReceivePduSize = options.MaxReceivePduSize,
                ignoreIdenticalObjectListEntries = options.IgnoreIdenticalObjectListEntries
            },
            limits = new
            {
                maxMessageBytes = options.Limits.MaxMessageBytes,
                maxDepth = options.Limits.MaxDepth,
                maxCollectionItems = options.Limits.MaxCollectionItems,
                maxBlockCount = options.Limits.MaxBlockCount
            },
            catalog = SavedConfiguration.CaptureCatalog(Objects.Where(obj => !obj.IsCustom), catalogAssociation)
        };
        await JsonSerializer.SerializeAsync(stream, snapshot, SavedConfiguration.JsonOptions, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private static string GetString(JsonElement element, string name, string fallback) =>
        GetNullableString(element, name) ?? fallback;

    private static string? GetNullableString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetString() : null;

    private static int GetInt(JsonElement element, string name, int fallback) =>
        element.TryGetProperty(name, out var value) ? value.GetInt32() : fallback;

    private static int? GetOptionalInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetInt32() : null;

    private static bool GetBool(JsonElement element, string name, bool fallback) =>
        element.TryGetProperty(name, out var value) ? value.GetBoolean() : fallback;

    private static double GetDouble(JsonElement element, string name, double fallback) =>
        element.TryGetProperty(name, out var value) ? value.GetDouble() : fallback;

    partial void OnSelectedObjectChanged(MeterObjectViewModel? value)
    {
        OnPropertyChanged(nameof(HasNoSelectedObject));
        if (previousSelectedObject != null)
            previousSelectedObject.IsSelected = false;
        if (value != null)
            value.IsSelected = true;
        previousSelectedObject = value;
        // A different tab can select another object while the operation still targets the original one.
        ReadSelectedObjectCommand.NotifyCanExecuteChanged();
        UpdateObjectOperationAvailability();
        if (!IsReading && !IsBusy && IsConnected && value != null)
            Status = $"Выбран {value.Obis}.";
    }

    private void UpdateObjectOperationAvailability()
    {
        if (SelectedObject is not { } obj)
        {
            NotifyPendingWritesChanged();
            return;
        }
        bool isIdle = !IsBusy && !IsReading;
        foreach (var attribute in obj.Attributes)
        {
            attribute.IsReadEnabled = isIdle;
            string reason = WriteUnavailableReason(obj, attribute);
            attribute.WriteUnavailableReason = reason.Length == 0 ? null : reason;
            attribute.IsWriteEnabled = isIdle && IsConnected && reason.Length == 0;
        }
        foreach (var method in obj.Methods)
        {
            string reason = MethodInvokeUnavailableReason(obj, method, IsConnected ? connection : null);
            method.InvokeUnavailableReason = reason.Length == 0 ? null : reason;
            method.IsInvokeEnabled = isIdle && reason.Length == 0;
        }
        obj.IsProfileReadEnabled = isIdle;
        NotifyPendingWritesChanged();
    }

    private static string MethodInvokeUnavailableReason(MeterObjectViewModel obj, MethodViewModel method,
        MeterConnection? meter) => meter?.InvokeUnavailableReason(obj.ClassId, obj.LogicalName, method.Index)
        ?? "Подключитесь к счётчику для вызова метода.";

    [RelayCommand]
    private void AddCustomObject()
    {
        if (!CanSelectObjects) return;
        try
        {
            var name = LogicalName.Parse(CustomObis.Trim());
            if (!ushort.TryParse(CustomClassId, out var classId) || classId == 0)
                throw new FormatException("Укажите ID класса от 1 до 65535.");
            if (!byte.TryParse(CustomClassVersion, out var version))
                throw new FormatException("Укажите версию класса от 0 до 255.");
            if (Objects.Any(item => item.LogicalName == name))
                throw new FormatException("Объект с таким OBIS уже есть в каталоге.");
            var definition = CatalogDefinitions.Find(classId, version);
            if (definition is null && (!sbyte.TryParse(CustomAttributeCount, out var parsedCount) || parsedCount < 1))
                throw new FormatException("Укажите количество атрибутов от 1 до 127.");
            var obj = new MeterObjectViewModel(name, classId, version, definition?.Name) { IsCustom = true };
            if (definition is not null)
            {
                foreach (var attribute in definition.Attributes.OrderBy(item => item.Index))
                    obj.Attributes.Add(new(attribute.Index, attribute.Name, attribute.Type?.ToString(), "Не указан ассоциацией", true));
                foreach (var method in definition.Methods.OrderBy(item => item.Index))
                    obj.Methods.Add(new(method.Index, method.Name, method.ParameterType?.ToString(), "Не указан ассоциацией"));
            }
            else
            {
                int count = int.Parse(CustomAttributeCount, CultureInfo.InvariantCulture);
                for (int i = 1; i <= count; i++)
                    obj.Attributes.Add(new((sbyte)i, null, i == 1 ? "OctetString (9)" : null, "Не указан ассоциацией", true));
            }
            if (!obj.Attributes.Any(item => item.Index == CosemObject.LogicalNameAttributeIndex))
                obj.Attributes.Insert(0, new(CosemObject.LogicalNameAttributeIndex, null, "OctetString (9)", "Не указан ассоциацией", true));
            customProfile.AddMissing([obj]);
            obj = customObjects.Single(item => item.LogicalName == name);
            SearchText = "";
            ApplyObjectFilter();
            SelectedObject = obj;
            CustomObjectError = "";
            Status = $"Добавлен пользовательский объект {obj.Obis}.";
        }
        catch (Exception error) when (error is FormatException or ArgumentException or OverflowException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            CustomObjectError = $"Не удалось добавить объект: {error.Message}";
        }
    }

    [RelayCommand]
    private void ExpandAllGroups() => SetGroupExpansion(true);

    [RelayCommand]
    private void CollapseAllGroups() => SetGroupExpansion(false);

    private void SetGroupExpansion(bool expanded)
    {
        defaultGroupExpansion = expanded;
        groupExpansion.Clear();
        foreach (var group in VisibleGroups)
            group.IsExpanded = expanded;
    }

    private void ApplyObjectFilter()
    {
        foreach (var group in VisibleGroups)
            groupExpansion[group.Key] = group.IsExpanded;
        try
        {
            var query = SearchText ?? "";
            Regex? regex = UseRegularExpression && query.Length > 0
                ? new Regex(query, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(100))
                : null;
            bool Matches(MeterObjectViewModel obj)
            {
                if (query.Length == 0) return true;
                string[] fields =
                [
                    obj.Obis,
                    obj.ClassName,
                    obj.ClassId.ToString(CultureInfo.InvariantCulture),
                    $"{obj.ClassId}:{obj.ClassVersion}"
                ];
                return fields.Any(field => regex?.IsMatch(field) ??
                    field.Contains(query, StringComparison.OrdinalIgnoreCase));
            }

            var filtered = Objects.Where(Matches).ToArray();
            var groups = filtered
                .GroupBy(obj => (obj.ClassId, obj.ClassVersion, obj.ClassName))
                .OrderBy(group => group.Key.ClassName, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(group => group.Key.ClassId)
                .ThenBy(group => group.Key.ClassVersion)
                .Select(group => new ObjectGroupViewModel(group.Key.ClassName, group.Key.ClassId,
                    group.Key.ClassVersion, group.OrderBy(obj => obj.LogicalName.Value).ToArray()))
                .ToArray();

            VisibleGroups.Clear();
            foreach (var group in groups)
            {
                group.IsExpanded = groupExpansion.GetValueOrDefault(group.Key, defaultGroupExpansion);
                VisibleGroups.Add(group);
            }
            VisibleObjectCount = filtered.Length;
            SearchError = "";
            if (SelectedObject != null && !filtered.Contains(SelectedObject))
                SelectedObject = null;
        }
        catch (ArgumentException error) when (UseRegularExpression)
        {
            VisibleGroups.Clear();
            VisibleObjectCount = 0;
            SearchError = $"Неверное регулярное выражение: {error.Message}";
        }
        catch (RegexMatchTimeoutException)
        {
            VisibleGroups.Clear();
            VisibleObjectCount = 0;
            SearchError = "Превышено время выполнения регулярного выражения.";
        }
    }

    private bool CanToggleConnection() =>
        Volatile.Read(ref disposed) == 0 && !IsBusy && !IsReading;

    [RelayCommand(CanExecute = nameof(CanToggleConnection))]
    private async Task ToggleConnectionAsync()
    {
        if (!CanToggleConnection()) return;
        if (IsConnected)
            await DisconnectAsync();
        else
            await ConnectAsync();
    }

    private bool CanCancelConnection() => IsConnecting && Volatile.Read(ref disposed) == 0 &&
        connectionCancellation is { IsCancellationRequested: false };

    [RelayCommand(CanExecute = nameof(CanCancelConnection))]
    private void CancelConnection()
    {
        if (!CanCancelConnection()) return;
        CancelOperation();
    }

    [RelayCommand]
    public Task ReconnectAfterUpdateAsync() => ConnectAsync();

    public Task DisconnectForUpdateAsync() => DisconnectAsync();

    internal async Task DisconnectFromWorkspaceAsync(ActiveConnectionViewModel tile)
    {
        if (ActiveConnection != tile) return;
        if (activeOperation is { } operation)
        {
            CancelOperation();
            await operation.Completion.Task;
        }
        if (ActiveConnection != tile) return;
        if (IsConnected) await DisconnectAsync();
        else ActiveConnection = null;
    }

    internal async Task ConnectAsync()
    {
        if (IsConnected || !CanToggleConnection() || IsOperationInProgress) return;
        MeterConnectionOptions attemptedOptions;
        try
        {
            attemptedOptions = ParseOptions();
        }
        catch (Exception error)
        {
            ReportError($"Ошибка подключения: {error.Message}");
            return;
        }
        using var operation = BeginOperation("подключение");
        var cancellationToken = operation.Token;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connecting = finished;
        connectionCancellation = operation.Source;
        IsBusy = true;
        IsConnecting = true;
        Status = "Подключение к счётчику…";
        ++selectionVersion;
        IsConnected = false;
        try
        {
            try
            {
                await CloseConnectionAsync(operation.Token);
            }
            catch (Exception)
            {
                // A faulted receive task can surface during disposal even after
                // the session has closed its transport. Reconnection can continue.
            }
            cancellationToken.ThrowIfCancellationRequested();
            ShowConnectionAttempt(attemptedOptions.Endpoint);
            trace.BeginConnection($"{attemptedOptions.Framing}/{attemptedOptions.Transport}");
            trace.Add($"Подключение к {attemptedOptions.Endpoint}, " +
                      $"{attemptedOptions.Framing}, клиент={attemptedOptions.ClientAddress}, " +
                      $"сервер={attemptedOptions.ServerAddress}, " +
                      $"физический адрес={attemptedOptions.ServerPhysicalAddress?.ToString() ?? "нет"}, " +
                      $"расширенный адрес={attemptedOptions.ExtendedHdlcAddress}, " +
                      $"аутентификация={(attemptedOptions.HighGmac is null ? attemptedOptions.Authentication.ToString() : "HighGMAC")}, " +
                      $"Conformance={attemptedOptions.Conformance}, " +
                      $"Max PDU={attemptedOptions.MaxReceivePduSize}; пароль скрыт");
            string requestPriority = attemptedOptions.FixedInvokeIdAndPriority is byte fixedInvoke
                ? $"0x{fixedInvoke:X2}"
                : attemptedOptions.Priority.ToString();
            trace.Add($"Приоритет запросов: {requestPriority}. " +
                      $"Проверка Invoke ID и приоритета в ответах: {(attemptedOptions.IgnoreInvokeIdValidation ? "выключена" : "включена")}.");
            if (attemptedOptions.Framing == "HDLC")
                trace.Add($"HDLC: повторы I-кадров={attemptedOptions.HdlcInformationFrameRetryCount}, " +
                          $"таймаут подтверждения={attemptedOptions.HdlcAcknowledgementTimeoutSeconds:g} с");
            if (attemptedOptions.Serial is { } serial)
                trace.Add($"Serial: BaudRate={serial.BaudRate}, DataBits={serial.DataBits}, " +
                          $"Parity={serial.Parity}, StopBits={serial.StopBits}, Handshake={serial.Handshake}, " +
                          $"DTR={serial.DtrEnable}, RTS={serial.RtsEnable}");
            var savedAccess = catalogAssociation == SavedCatalogAssociation.FromOptions(attemptedOptions)
                ? SavedConfiguration.CaptureAttributeAccess(Objects, attemptedOptions.AssociationVersion)
                : null;
            connection = await MeterConnection.OpenAsync(attemptedOptions, trace, savedAccess, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            connection.KeepAliveFailed += OnKeepAliveFailed;
            IsConnected = true;
            Status = "Подключено. Нажмите «Считать дерево», чтобы обновить каталог объектов.";
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            try
            {
                // The session may have opened just before the cancellation was observed.
                await CloseConnectionAsync();
            }
            catch (Exception error)
            {
                trace.Add($"Ошибка при закрытии отменённого подключения: {error.GetType().Name}");
            }
            if (shutdown.IsCancellationRequested)
                trace.Add("Подключение отменено при закрытии приложения");
            else
            {
                Status = "Подключение отменено.";
                trace.Add(Status);
            }
        }
        catch (IOException error) when (attemptedOptions?.Framing == "HDLC" &&
                                         MeterConnection.IsHdlcLinkRejected(error))
        {
            trace.Add("Ошибка установления HDLC: счётчик ответил DM");
            var physical = attemptedOptions.ServerPhysicalAddress is { } address
                ? $"/{address}" : " (без физического адреса)";
            var addressLength = attemptedOptions.ServerPhysicalAddress is null ? 1
                : attemptedOptions.ExtendedHdlcAddress ? 4 : 2;
            var addressLengthText = addressLength == 1 ? "1 байт" : $"{addressLength} байта";
            ReportError($"Счётчик отклонил установление HDLC (DM). " +
                     $"Использованы адреса: клиент {attemptedOptions.ClientAddress}, " +
                     $"сервер {attemptedOptions.ServerAddress}{physical}, " +
                     $"адрес сервера {addressLengthText}. " +
                     "Проверьте адресацию и наличие другого активного подключения к счётчику. " +
                     "Пароль и параметры ассоциации на этом этапе ещё не передавались.");
        }
        catch (DlmsAssociationException error) when (attemptedOptions is not null &&
            error.Response.Kind == AcseKind.Aare && error.Response.Result == 1 &&
            error.Response.Diagnostic?.Code == 1)
        {
            trace.Add("Отказ AARE: result=1, diagnostic=1 (NoReasonGiven)");
            ReportError($"Счётчик на {attemptedOptions.Endpoint} отклонил " +
                     "DLMS-ассоциацию (AARE: result=1, diagnostic=1; причина не указана). " +
                     $"Соединение {attemptedOptions.Framing} установлено, отказ получен при согласовании доступа. " +
                     $"Проверьте, что порт ведёт к нужному счётчику, и сверьте адрес клиента " +
                     $"{attemptedOptions.ClientAddress}, аутентификацию {(attemptedOptions.HighGmac is null ? attemptedOptions.Authentication.ToString() : "HighGMAC")}, " +
                     $"Conformance {attemptedOptions.Conformance} и Max PDU {attemptedOptions.MaxReceivePduSize} " +
                     "с настройками этого счётчика.");
        }
        catch (Exception error)
        {
            trace.Add($"Ошибка подключения: {error.GetType().Name}");
            ReportError($"Ошибка подключения: {error.Message}");
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                trace.Add($"Подключение {(IsConnected ? "успешно" : "не выполнено")}");
                if (ActiveConnection is { } tile) tile.ConnectionFailed = !IsConnected;
            }
            else if (!IsConnected && ActiveConnection?.ConnectionFailed != true)
            {
                ActiveConnection = null;
            }
            connectionCancellation = null;
            IsConnecting = false;
            connecting = null;
            IsBusy = false;
            finished.TrySetResult();
        }
    }

    private void ShowConnectionAttempt(string endpoint)
    {
        if (ActiveConnection is { } tile) tile.UpdateIdentity(endpoint);
        else ActiveConnection = new(this, endpoint);
    }

    [RelayCommand]
    private async Task DisconnectAsync()
    {
        if (IsBusy || IsReading) return;
        using var operation = BeginOperation("отключение");
        IsBusy = true;
        IsDisconnecting = true;
        ++selectionVersion;
        IsConnected = false;
        try
        {
            await CloseConnectionAsync(operation.Token);
            Status = $"Отключено. Каталог ({Objects.Count} объектов) доступен для просмотра и сохранения.";
        }
        catch (Exception error)
        {
            ReportError($"Ошибка отключения: {error.Message}");
        }
        finally
        {
            IsDisconnecting = false;
            IsBusy = false;
        }
    }

    private bool CanReadTree() => IsConnected && !IsBusy && !IsReading;

    [RelayCommand(CanExecute = nameof(CanReadTree))]
    private async Task ReadTreeAsync()
    {
        var meter = connection;
        if (meter?.IsActive != true)
        {
            IsConnected = false;
            ReportError("Нет активного соединения. Подключитесь к счётчику повторно.");
            return;
        }
        using var operation = BeginOperation("чтение дерева");
        IsBusy = true;
        Status = "Чтение дерева объектов…";
        try
        {
            var progress = StartTreeReadProgress();
            if (Avalonia.Application.Current is not null && Dispatcher.UIThread.CheckAccess())
                await Dispatcher.Yield(DispatcherPriority.Background);

            await meter.RefreshCatalogAsync(progress, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            ++selectionVersion;
            PopulateObjects(meter);
            string status = $"Дерево обновлено: {Objects.Count} объектов.";
            if (meter.SkippedDuplicateEntries > 0)
                status += $" Пропущено одинаковых записей: {meter.SkippedDuplicateEntries}.";

            var errors = meter.ObjectListErrors;
            if (errors.Count > 0)
            {
                foreach (var (obis, error) in errors)
                    trace.Add($"{obis}. {error.Replace('\n', ' ')}");
                status += $" Ошибки в карточках объектов: {errors.Count}.";
            }
            Status = status;
        }
        catch (Exception) when (operation.IsCancellationRequested)
        {
            await ReportCancellationAsync(meter, "Чтение дерева отменено.");
        }
        catch (Exception error)
        {
            ReportError($"Не удалось считать дерево: {error.Message}");
            if (!meter.IsActive) IsConnected = false;
        }
        finally
        {
            FinishTreeReadProgress();
            IsBusy = false;
        }
    }

    private MeterConnectionOptions ParseOptions()
    {
        int port = 0;
        SerialPortSettings? serial = null;
        if (IsTcp && string.IsNullOrWhiteSpace(Host))
            throw new ArgumentException("Укажите IP или имя хоста.");
        if (IsTcp && !int.TryParse(TcpPort, NumberStyles.None, CultureInfo.InvariantCulture, out port))
            throw new ArgumentException("Укажите числовой TCP-порт.");
        if (IsSerial)
        {
            if (!int.TryParse(SerialBaudRate, NumberStyles.None, CultureInfo.InvariantCulture, out int baudRate) || baudRate <= 0)
                throw new ArgumentException("BaudRate должен быть положительным целым числом.");
            serial = new SerialPortSettings(SerialPortName.Trim(), baudRate, SerialDataBits,
                SerialParity, SerialStopBits, SerialHandshake, SerialDtrEnable, SerialRtsEnable);
        }
        if (!ushort.TryParse(ClientAddress, NumberStyles.None, CultureInfo.InvariantCulture, out ushort client) ||
            !ushort.TryParse(ServerAddress, NumberStyles.None, CultureInfo.InvariantCulture, out ushort server))
            throw new ArgumentException("Адреса клиента и сервера должны быть числами.");
        ushort? physical = null;
        if (IsHdlc && !string.IsNullOrWhiteSpace(ServerPhysicalAddress))
        {
            if (!ushort.TryParse(ServerPhysicalAddress, NumberStyles.None,
                    CultureInfo.InvariantCulture, out ushort parsedPhysical))
                throw new ArgumentException("Физический адрес сервера должен быть числом.");
            physical = parsedPhysical;
        }
        if (!byte.TryParse(AssociationVersion, NumberStyles.None, CultureInfo.InvariantCulture, out byte version))
            throw new ArgumentException("Выберите версию ассоциации.");
        if (UseSeparateHlsAssociationObis)
        {
            try { _ = LogicalName.Parse(HlsAssociationObis.Trim()); }
            catch (Exception error) when (error is FormatException or ArgumentException or OverflowException)
            {
                throw new ArgumentException("Укажите корректный OBIS для авторизации.", error);
            }
        }
        if (KeepAliveEnabled && UseSeparateKeepAliveObis)
        {
            try { _ = LogicalName.Parse(KeepAliveObis.Trim()); }
            catch (Exception error) when (error is FormatException or ArgumentException or OverflowException)
            {
                throw new ArgumentException("Укажите корректный OBIS для KeepAlive.", error);
            }
        }
        if (!Enum.TryParse<ClientAuthentication>(IsHighGmac ? "None" : Authentication, out var auth))
            throw new ArgumentException("Выберите способ аутентификации.");
        if (!double.TryParse(ConnectTimeoutSeconds, NumberStyles.Float,
                CultureInfo.InvariantCulture, out double connectTimeout) ||
            !double.TryParse(IdleTimeoutSeconds, NumberStyles.Float,
                CultureInfo.InvariantCulture, out double idleTimeout))
            throw new ArgumentException("Таймауты должны быть числами в секундах.");
        if (!double.TryParse(KeepAliveIntervalSeconds, NumberStyles.Float,
                CultureInfo.InvariantCulture, out double keepAliveInterval) || !double.IsFinite(keepAliveInterval))
        {
            if (KeepAliveEnabled) throw new ArgumentException("Интервал KeepAlive должен быть числом в секундах.");
            keepAliveInterval = 20;
        }
        if (KeepAliveEnabled && (keepAliveInterval < 1 || keepAliveInterval > 3600))
            throw new ArgumentException("Интервал KeepAlive должен быть от 1 до 3600 секунд.");
        double hdlcAcknowledgementTimeout = MeterConnectionOptions.DefaultHdlcAcknowledgementTimeoutSeconds;
        double hdlcDmRetryDelay = MeterConnectionOptions.DefaultHdlcDmRetryDelaySeconds;
        HdlcLinkParameters? hdlcParameters = null;
        HdlcRetryStep[]? hdlcRetrySteps = null;
        if (IsHdlc)
        {
            if (UseHdlcLinkParameters)
            {
                int ParseInformationSize(string text, string name)
                {
                    if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int size) ||
                        size < 3 || size > HdlcNegotiation.MaximumInformationBytes)
                        throw new ArgumentException($"{name}: укажите целое число от 3 до {HdlcNegotiation.MaximumInformationBytes} байт.");
                    return size;
                }
                hdlcParameters = new HdlcLinkParameters(ParseInformationSize(HdlcMaxTxBytes, "MAX TX"),
                    ParseInformationSize(HdlcMaxRxBytes, "MAX RX"));
            }
            if (!double.TryParse(HdlcAcknowledgementTimeoutSeconds, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out hdlcAcknowledgementTimeout))
                throw new ArgumentException("Укажите таймаут подтверждения HDLC в секундах.");
            MeterConnectionOptions.ValidateHdlcRecovery(HdlcInformationFrameRetryCount,
                hdlcAcknowledgementTimeout, idleTimeout);
            if (!double.TryParse(HdlcDmRetryDelaySeconds, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out hdlcDmRetryDelay))
                throw new ArgumentException("Укажите паузу после DM в секундах.");
            MeterConnectionOptions.ValidateHdlcDmRetryDelay(hdlcDmRetryDelay);
            hdlcRetrySteps = HdlcRetryEditor.Capture();
            HdlcRetrySequence.Validate(hdlcRetrySteps, HdlcInformationFrameRetryCount);
        }
        if (!ushort.TryParse(MaxReceivePduSize, NumberStyles.None,
                CultureInfo.InvariantCulture, out ushort maxPdu))
            throw new ArgumentException("Максимальный PDU должен быть числом от 0 до 65535.");
        var conformance = ConformanceOptions.Aggregate(DlmsConformance.None,
            (flags, option) => option.IsSelected ? flags | option.Flag : flags);
        var options = new MeterConnectionOptions(Host.Trim(), port, Framing, client, server, physical, ExtendedHdlcAddress,
            version,
            AssociationObis.Trim(), auth, Password, PasswordFormat,
            connectTimeout, idleTimeout, keepAliveInterval, maxPdu, conformance,
            IgnoreIdenticalObjectListEntries, limits, Transport, serial)
        {
            HlsAssociationObis = UseSeparateHlsAssociationObis ? HlsAssociationObis.Trim() : null,
            KeepAliveEnabled = KeepAliveEnabled,
            KeepAliveObis = KeepAliveEnabled && UseSeparateKeepAliveObis ? KeepAliveObis.Trim() : null,
            HighGmac = IsHighGmac ? new HighGmacSettings(GmacAuthenticationKey, GmacBlockCipherKey,
                GmacClientSystemTitle, GmacServerSystemTitle, GmacInitialCounter) : null,
            HdlcInformationFrameRetryCount = IsHdlc ? HdlcInformationFrameRetryCount : 0,
            HdlcParameters = hdlcParameters,
            HdlcAcknowledgementTimeoutSeconds = hdlcAcknowledgementTimeout,
            HdlcDmRetryDelaySeconds = hdlcDmRetryDelay,
            HdlcRetrySteps = hdlcRetrySteps,
            UseFixedInvokeC1 = UseFixedInvokeC1,
            Priority = UseHighPriority ? InvokePriority.High : InvokePriority.Normal,
            IgnoreInvokeIdValidation = IgnoreInvokeIdValidation
        };
        _ = options.CreateTransportFactory();
        if (options.HighGmac is { } gmac)
        {
            _ = gmac.CreateProtocol(new EMCL.Protocol.Security.MemoryInvocationCounterStore(gmac.ParseInitialCounter()));
            if ((conformance & DlmsConformance.Action) == 0)
                throw new ArgumentException("Для HighGMAC нужен Action в Conformance.");
        }
        return options;
    }

    private async Task CloseConnectionAsync(CancellationToken cancellationToken = default)
    {
        var oldConnection = connection;
        connection = null;
        if (oldConnection is not null)
        {
            oldConnection.KeepAliveFailed -= OnKeepAliveFailed;
            closingConnectionTask = Task.WhenAll(closingConnectionTask,
                oldConnection.DisposeAsync(cancellationToken).AsTask());
        }

        var pending = closingConnectionTask;
        try
        {
            await pending;
        }
        finally
        {
            if (ReferenceEquals(closingConnectionTask, pending))
                closingConnectionTask = Task.CompletedTask;
        }
    }

    private void OnKeepAliveFailed(MeterConnection meter, Exception error) =>
        Dispatcher.UIThread.Post(() => _ = HandleKeepAliveFailureAsync(meter, error));

    private async Task HandleKeepAliveFailureAsync(MeterConnection meter, Exception error)
    {
        if (connection != meter) return;
        if (meter.IsActive)
        {
            ReportError($"Ошибка KeepAlive: {error.Message}. Проверьте соединение или подключитесь повторно.");
            return;
        }

        IsConnected = false;
        ReportError($"Ошибка KeepAlive: {error.Message}. Соединение потеряно; подключитесь повторно.");
        bool ownsBusy = !IsBusy;
        if (ownsBusy) IsBusy = true;
        try
        {
            await CloseConnectionAsync();
        }
        catch (Exception cleanupError)
        {
            ReportError($"{Status} Ошибка закрытия старой сессии: {cleanupError.Message}");
        }
        finally
        {
            if (ownsBusy) IsBusy = false;
        }
    }

    private void PopulateObjects(MeterConnection meter)
    {
        var imported = meter.Association
            ?? throw new InvalidOperationException("Дерево объектов ещё не считано.");
        var previousObjects = Objects.ToDictionary(obj => (obj.LogicalName, obj.ClassId, obj.ClassVersion));
        var rows = new List<MeterObjectViewModel>();
        foreach (var obj in imported.Catalog.Objects.OrderBy(item => item.LogicalName.Value))
        {
            var descriptor = obj.Descriptor;
            var rights = imported.Access.Rights[obj.LogicalName];
            var row = new MeterObjectViewModel(obj.LogicalName, descriptor.Key.ClassId,
                descriptor.Key.ClassVersion, descriptor.IsKnown ? descriptor.Name : null)
            {
                ObjectListError = meter.ObjectListErrors.GetValueOrDefault(obj.LogicalName)
            };
            previousObjects.TryGetValue((obj.LogicalName, row.ClassId, row.ClassVersion), out var previous);
            var definedAttributes = descriptor.IsKnown
                ? descriptor.Attributes.ToDictionary(item => item.Index)
                : [];
            var reportedAttributes = rights.Attributes.ToDictionary(item => item.Index);
            foreach (var index in definedAttributes.Keys.Union(reportedAttributes.Keys)
                         .Append(CosemObject.LogicalNameAttributeIndex).Distinct().Order())
            {
                definedAttributes.TryGetValue(index, out var definition);
                reportedAttributes.TryGetValue(index, out var access);
                var attribute = new AttributeViewModel(index, definition?.Name, definition?.Type?.ToString(),
                    DlmsDisplay.AttributeAccess(access, imported.Access.AssociationVersion), meter.CanRead(access))
                {
                    RawAccessMode = access?.RawMode
                };
                if (index == CosemObject.LogicalNameAttributeIndex && !attribute.HasDeclaredType)
                    attribute.Type = "OctetString (9)";
                if (!attribute.HasDeclaredType && previous?.Attributes.FirstOrDefault(item =>
                        item.Index == index && !item.HasDeclaredType) is { } previousAttribute &&
                    DlmsTypeText.Parse(previousAttribute.Type) is { } observedType)
                {
                    attribute.Type = DlmsTypeText.Format(observedType);
                    attribute.WriteType = observedType;
                }
                row.Attributes.Add(attribute);
            }
            var definedMethods = descriptor.IsKnown
                ? descriptor.Methods.ToDictionary(item => item.Index)
                : [];
            var reportedMethods = rights.Methods.ToDictionary(item => item.Index);
            foreach (var index in definedMethods.Keys.Union(reportedMethods.Keys).Order())
            {
                definedMethods.TryGetValue(index, out var definition);
                reportedMethods.TryGetValue(index, out var access);
                row.Methods.Add(new(index, definition?.Name, definition?.ParameterType?.ToString(),
                    DlmsDisplay.MethodAccess(access, imported.Access.AssociationVersion)));
            }
            rows.Add(row);
        }
        catalogAssociation = meter.CatalogAssociation;
        SelectedObject = null;
        Objects.Clear();
        foreach (var row in rows) Objects.Add(row);
        RefreshCustomObjects();
    }

    private void ImportLegacyCustomObjects(IEnumerable<MeterObjectViewModel> objects, List<string> warnings)
    {
        var entries = objects.ToArray();
        if (entries.Length == 0) return;
        try { customProfile.AddMissing(entries); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            warnings.Add($"не удалось сохранить пользовательские OBIS: {error.Message}");
        }
    }

    private void OnCustomProfileChanged(object? sender, EventArgs e)
    {
        var existing = customObjects.ToDictionary(item => item.LogicalName);
        var updated = customProfile.GetObjects();
        customObjects.Clear();
        foreach (var item in updated)
            customObjects.Add(existing.GetValueOrDefault(item.LogicalName) ?? item);
        RefreshCustomObjects();
    }

    private void RefreshCustomObjects()
    {
        foreach (var obj in Objects.Where(item => item.IsCustom).ToArray()) Objects.Remove(obj);
        var reportedNames = Objects.Select(obj => obj.LogicalName).ToHashSet();
        foreach (var obj in customObjects)
            if (!reportedNames.Contains(obj.LogicalName)) Objects.Add(obj);
        ApplyObjectFilter();
    }

    private bool CanReadSelectedObject() =>
        !IsBusy && !IsReading && SelectedObject?.Attributes.Count > 0;

    [RelayCommand(CanExecute = nameof(CanReadSelectedObject))]
    private Task ReadSelectedObjectAsync()
    {
        var obj = SelectedObject!;
        var attributes = obj.Attributes
            .OrderBy(attribute => obj.IsProfileGeneric &&
                attribute.Index == ProfileGenericMembers.Attributes.CaptureObjects ? 0 : 1)
            .ThenBy(attribute => attribute.Index)
            .ToArray();
        return ReadAttributesAsync(obj, attributes);
    }

    public Task ReadAttributeAsync(AttributeViewModel attribute)
    {
        var obj = SelectedObject;
        if (obj == null || !obj.Attributes.Contains(attribute) ||
            !CanReadSelectedObject())
            return Task.CompletedTask;
        return ReadAttributesAsync(obj, [attribute]);
    }

    public string WritePendingText
    {
        get
        {
            int count = SelectedObject?.Attributes.Count(attribute => attribute.HasPendingValue) ?? 0;
            return count == 0 ? "Записать изменения" : $"Записать изменения ({count})";
        }
    }

    private bool CanWritePending() => IsConnected && !IsBusy && !IsReading &&
        SelectedObject?.Attributes.Any(attribute => attribute.HasPendingValue && attribute.IsWriteEnabled) == true;

    private void NotifyPendingWritesChanged()
    {
        OnPropertyChanged(nameof(WritePendingText));
        WritePendingCommand.NotifyCanExecuteChanged();
    }

    internal ProtocolLimits ValueLimits => limits;

    internal bool StageAttribute(MeterObjectViewModel obj, AttributeViewModel attribute, DlmsValue? value)
    {
        if (obj != SelectedObject || !obj.Attributes.Contains(attribute) || !attribute.IsWriteEnabled || IsBusy || IsReading)
            return false;
        attribute.PendingValue = value;
        attribute.WriteStatus = "";
        NotifyPendingWritesChanged();
        Status = $"{obj.Obis}, атрибут {attribute.Index}: " +
            (value is null ? "нет изменений к записи." : "подготовлен к записи.");
        return true;
    }

    [RelayCommand(CanExecute = nameof(CanWritePending))]
    private Task WritePendingAsync()
    {
        if (!CanWritePending()) return Task.CompletedTask;
        var obj = SelectedObject!;
        var entries = obj.Attributes.Where(attribute => attribute.PendingValue is not null)
            .Select(attribute => (attribute, attribute.PendingValue!)).ToArray();
        return WriteAttributesAsync(obj, entries, batch: true);
    }

    public Task WriteAttributeAsync(AttributeViewModel attribute)
    {
        var obj = SelectedObject;
        if (obj is null || !obj.Attributes.Contains(attribute) || IsBusy || IsReading) return Task.CompletedTask;
        string reason = WriteUnavailableReason(obj, attribute);
        if (reason.Length != 0)
        {
            attribute.WriteStatus = reason;
            ReportError(reason);
            return Task.CompletedTask;
        }

        DlmsValue value;
        try
        {
            if (attribute.WriteType is not { } type)
                throw new FormatException("Выберите тип записываемого значения.");
            value = DlmsValueEditor.Parse(type, attribute.WriteText, limits, attribute.WriteOctetFormat);
        }
        catch (FormatException error)
        {
            attribute.WriteStatus = error.Message;
            ReportError($"{obj.Obis}, атрибут {attribute.Index}: {error.Message}");
            return Task.CompletedTask;
        }

        return WriteAttributesAsync(obj, [(attribute, value)], batch: false);
    }

    private string WriteUnavailableReason(MeterObjectViewModel obj, AttributeViewModel attribute) =>
        connection?.WriteUnavailableReason(obj.ClassId, obj.LogicalName, attribute.Index)
        ?? "Подключитесь к счётчику для записи.";

    private async Task WriteAttributesAsync(MeterObjectViewModel obj,
        (AttributeViewModel Attribute, DlmsValue Value)[] entries, bool batch)
    {
        var meter = connection;
        if (meter is null || IsBusy || IsReading || obj != SelectedObject) return;
        foreach (var (attribute, _) in entries)
        {
            string reason = WriteUnavailableReason(obj, attribute);
            if (reason.Length == 0) continue;
            attribute.WriteStatus = reason;
            ReportError($"{obj.Obis}, атрибут {attribute.Index}: {reason}");
            return;
        }

        int version = selectionVersion;
        using var operation = BeginOperation(batch ? "запись изменений" : "запись атрибута");
        IsBusy = true;
        int confirmed = 0;
        try
        {
            foreach (var (attribute, value) in entries)
            {
                if (version != selectionVersion || meter != connection) return;
                if (!await WriteAttributeCoreAsync(obj, attribute, value, meter, version, operation))
                    break;
                confirmed++;
                if (operation.IsCancellationRequested || !meter.IsActive || HasStatusError) break;
            }

            if (batch)
            {
                string progress = $"Записано атрибутов: {confirmed} из {entries.Length}.";
                if (HasStatusError) ReportError($"{progress} {Status}");
                else Status = confirmed == entries.Length && !operation.IsCancellationRequested
                    ? progress : $"{progress} {Status}";
            }
        }
        finally
        {
            if (operation.IsCancellationRequested) await CloseCancelledConnectionAsync(meter);
            if (meter == connection && !meter.IsActive) IsConnected = false;
            IsBusy = false;
        }
    }

    private async Task<bool> WriteAttributeCoreAsync(MeterObjectViewModel obj, AttributeViewModel attribute,
        DlmsValue value, MeterConnection meter, int version, UserOperation operation)
    {
        attribute.WriteStatus = "Запись…";
        Status = $"Запись {obj.Obis}: атрибут {attribute.Index}…";
        try
        {
            await meter.WriteAsync(obj.ClassId, obj.LogicalName, attribute.Index, value, operation.Token);
            if (version != selectionVersion || meter != connection) return false;
            attribute.PendingValue = null;
            NotifyPendingWritesChanged();
            attribute.ForgetReadValue();
            attribute.Value = "Запись подтверждена. Фактическое значение не считано.";
            InvalidateProfileAfterWrite(obj, attribute);
            attribute.WriteStatus = "Запись подтверждена счётчиком.";
            if (meter.CanRead(obj.LogicalName, attribute.Index))
            {
                try
                {
                    var actual = await meter.ReadAsync(obj.ClassId, obj.LogicalName,
                        attribute.Index, cancellationToken: operation.Token);
                    if (version != selectionVersion || meter != connection) return false;
                    ApplyReadResult(obj, attribute, actual);
                    attribute.WriteStatus = "Запись подтверждена. Значение перечитано со счётчика.";
                }
                catch (Exception) when (operation.IsCancellationRequested)
                {
                    attribute.WriteStatus = "Запись подтверждена. Перечитывание отменено.";
                    await ReportCancellationAsync(meter, $"{obj.Obis}, атрибут {attribute.Index}: {attribute.WriteStatus}");
                    return true;
                }
                catch (Exception error)
                {
                    attribute.WriteStatus = $"Запись подтверждена, но перечитать значение не удалось: {error.Message}";
                    ReportError($"{obj.Obis}, атрибут {attribute.Index}: {attribute.WriteStatus}");
                    return true;
                }
            }
            Status = $"{obj.Obis}, атрибут {attribute.Index}: {attribute.WriteStatus}";
            return true;
        }
        catch (Exception error)
        {
            if (version != selectionVersion || meter != connection) return false;
            if (error is not (DlmsOperationException or ArgumentException or InvalidOperationException or NotSupportedException or OperationCanceledException))
            {
                attribute.ForgetReadValue();
                attribute.Value = "Исход записи неизвестен. Перечитайте значение со счётчика.";
                InvalidateProfileAfterWrite(obj, attribute);
            }
            attribute.WriteStatus = error switch
            {
                DlmsOperationException remote => $"Счётчик отклонил запись: {remote.Error} (код {(int)remote.Error}). {remote.Message}",
                DlmsWriteUnconfirmedException unconfirmed =>
                    $"Запись не подтверждена: {unconfirmed.InnerException?.Message ?? unconfirmed.Message}. Проверьте значение чтением перед повторной записью.",
                OperationCanceledException => "Запись отменена до отправки запроса.",
                ArgumentException or InvalidOperationException or NotSupportedException => $"Запись не выполнена: {error.Message}",
                _ => $"Запись не подтверждена: {error.Message}. Проверьте значение чтением перед повторной записью."
            };
            if (operation.IsCancellationRequested && error is OperationCanceledException)
                await ReportCancellationAsync(meter, $"{obj.Obis}, атрибут {attribute.Index}: {attribute.WriteStatus}");
            else ReportError($"{obj.Obis}, атрибут {attribute.Index}: {attribute.WriteStatus}");
            return false;
        }
    }

    private static void InvalidateProfileAfterWrite(MeterObjectViewModel obj, AttributeViewModel attribute)
    {
        if (!obj.IsProfileGeneric) return;
        obj.ProfileBuffer = null;
        obj.ProfileTable = null;
        obj.ProfileTableStatus = "После записи считайте профиль повторно.";
        if (attribute.Index != ProfileGenericMembers.Attributes.CaptureObjects) return;
        obj.ProfileCaptureObjects = null;
        obj.ProfileCaptureColumns.Clear();
        obj.SelectedProfileCaptureColumn = null;
    }

    public async Task InvokeMethodAsync(MethodViewModel method)
    {
        var obj = SelectedObject;
        if (obj is null || !obj.Methods.Contains(method) || IsBusy || IsReading) return;
        var meter = IsConnected ? connection : null;
        string target = $"{obj.Obis}, метод {method.Index}";
        string reason = MethodInvokeUnavailableReason(obj, method, meter);
        if (meter is null || reason.Length != 0)
        {
            method.InvokeStatus = reason;
            ReportError($"{target}. {reason}");
            return;
        }

        DlmsValue? parameter;
        try { parameter = method.CreateArgument(limits); }
        catch (FormatException error)
        {
            method.InvokeStatus = error.Message;
            ReportError($"{target}: {error.Message}");
            return;
        }

        using var operation = BeginOperation("вызов метода");
        IsBusy = true;
        method.InvokeStatus = "Вызов…";
        Status = $"Вызов {target}…";
        try
        {
            var result = await meter.InvokeAsync(obj.ClassId, obj.LogicalName, method.Index, parameter, operation.Token);
            InvalidateAfterInvoke(obj);
            method.InvokeStatus = result is null ? "Вызов подтверждён. Счётчик не вернул значение."
                : $"Вызов подтверждён. Возвращённое значение ({result.Type}):\n{DlmsDisplay.Value(result)}";
            Status = $"{target}. Вызов подтверждён счётчиком.";
        }
        catch (DlmsOperationException error)
        {
            string code = $"{error.Error} (код {(int)error.Error})";
            if (error.Response.Result.Error == CosemResultCode.Success)
            {
                InvalidateAfterInvoke(obj);
                method.InvokeStatus = $"Вызов подтверждён. Счётчик вернул ошибку доступа к результату: {code}.";
            }
            else
                method.InvokeStatus = $"Счётчик отклонил вызов: {code}.";
            ReportError($"{target}. {method.InvokeStatus}");
        }
        catch (Exception error)
        {
            // EMCL 0.1.1 faults the association if an attempted ACTION exchange fails.
            if (meter.IsActive && error is (ArgumentException or InvalidOperationException or
                NotSupportedException or OperationCanceledException))
                method.InvokeStatus = $"Вызов не выполнен: {error.Message}";
            else
            {
                InvalidateAfterInvoke(obj);
                method.InvokeStatus = $"Исход вызова не подтверждён: {error.Message}. Проверьте состояние счётчика перед повторным вызовом.";
            }
            if (operation.IsCancellationRequested && meter.IsActive && error is OperationCanceledException)
            {
                method.InvokeStatus = "Вызов отменён до отправки запроса.";
                await ReportCancellationAsync(meter, $"{target}. {method.InvokeStatus}");
            }
            else ReportError($"{target}. {method.InvokeStatus}");
        }
        finally
        {
            if (operation.IsCancellationRequested) await CloseCancelledConnectionAsync(meter);
            if (meter == connection && !meter.IsActive) IsConnected = false;
            IsBusy = false;
        }
    }

    private static void InvalidateAfterInvoke(MeterObjectViewModel obj)
    {
        foreach (var attribute in obj.Attributes)
        {
            if (attribute.Index == CosemObject.LogicalNameAttributeIndex) continue;
            attribute.ForgetReadValue();
            attribute.Value = "Перечитайте значение после вызова метода.";
        }
        if (!obj.IsProfileGeneric) return;
        obj.ProfileBuffer = null;
        obj.ProfileCaptureObjects = null;
        obj.ProfileCaptureColumns.Clear();
        obj.SelectedProfileCaptureColumn = null;
        obj.ProfileTable = null;
        obj.ProfileTableStatus = "После вызова метода считайте профиль повторно.";
    }

    public async Task ReadProfileAsync(MeterObjectViewModel obj)
    {
        if (!obj.IsProfileGeneric || obj != SelectedObject || IsBusy || IsReading) return;
        var meter = connection;
        if (meter?.IsActive != true)
        {
            IsConnected = false;
            ReportError("Нет активного соединения. Подключитесь к счётчику повторно.");
            return;
        }

        int version = selectionVersion;
        using var operation = BeginOperation("чтение профиля");
        var bufferAttribute = obj.Attributes.FirstOrDefault(attribute =>
            attribute.Index == ProfileGenericMembers.Attributes.Buffer);
        var settings = obj.ProfileTable?.CaptureSettings();
        obj.ProfileTable = null;
        obj.ProfileBuffer = null;
        obj.ProfileTableStatus = "Чтение профиля…";
        IsReading = true;
        try
        {
            if (obj.ProfileCaptureObjects is null)
            {
                var captures = obj.Attributes.FirstOrDefault(attribute =>
                    attribute.Index == ProfileGenericMembers.Attributes.CaptureObjects)
                    ?? throw new InvalidOperationException("В каталоге нет атрибута capture_objects.");
                Status = $"{obj.Obis}: чтение capture_objects…";
                if (!await ReadAttributeCoreAsync(obj, captures, meter, version))
                    throw new InvalidOperationException($"Не удалось прочитать capture_objects: {captures.Value}");
            }
            if (version != selectionVersion || meter != connection) return;

            SelectiveAccess? selection = null;
            switch (obj.SelectedProfileReadMode.Mode)
            {
                case ProfileReadMode.First:
                    selection = ProfileSelectiveAccessBuilder.Entries(1, ParsePositiveEntry(obj.ProfileCountText, "Количество записей"));
                    break;
                case ProfileReadMode.Last:
                {
                    uint requested = ParsePositiveEntry(obj.ProfileCountText, "Количество записей");
                    Status = $"{obj.Obis}: чтение entries_in_use…";
                    var entries = await meter.ReadAsync(obj.ClassId, obj.LogicalName,
                        ProfileGenericMembers.Attributes.EntriesInUse, cancellationToken: operation.Token);
                    operation.Token.ThrowIfCancellationRequested();
                    if (version != selectionVersion || meter != connection) return;
                    var entriesAttribute = obj.Attributes.FirstOrDefault(attribute =>
                        attribute.Index == ProfileGenericMembers.Attributes.EntriesInUse);
                    if (entriesAttribute != null) ApplyReadResult(obj, entriesAttribute, entries);
                    uint total = checked((uint)entries.AsUInt64());
                    if (total == 0)
                    {
                        if (bufferAttribute != null)
                            ApplyReadResult(obj, bufferAttribute, DlmsValue.Array());
                        else
                        {
                            obj.ProfileBuffer = DlmsValue.Array();
                            UpdateProfileTable(obj);
                        }
                        obj.ProfileTable?.RestoreSettings(settings);
                        Status = $"{obj.Obis}: профиль пуст.";
                        return;
                    }
                    selection = ProfileSelectiveAccessBuilder.Entries(
                        total > requested ? total - requested + 1 : 1, total);
                    break;
                }
                case ProfileReadMode.Entries:
                    selection = ProfileSelectiveAccessBuilder.Entries(
                        ParsePositiveEntry(obj.ProfileFirstEntryText, "Первая запись"),
                        ParsePositiveEntry(obj.ProfileLastEntryText, "Последняя запись"));
                    break;
                case ProfileReadMode.Dates:
                {
                    var column = obj.SelectedProfileCaptureColumn
                        ?? throw new ArgumentException("Выберите столбец времени из capture_objects.");
                    selection = ProfileSelectiveAccessBuilder.Dates(column.Capture, column.WireType,
                        obj.ProfileFromDate, obj.ProfileToDate, obj.ProfileTimeZone);
                    break;
                }
            }

            Status = $"{obj.Obis}: чтение buffer…";
            if (!await ReadProfileBufferAsync(obj, bufferAttribute, meter, version, settings, selection)) return;
            string summary = $"{obj.Obis}: {obj.ProfileTableStatus}";
            if (obj.ProfileBuffer is not null && obj.ProfileCaptureObjects is not null && obj.ProfileTable is null)
                ReportError(summary);
            else Status = summary;
        }
        catch (Exception) when (operation.IsCancellationRequested)
        {
            obj.ProfileTableStatus = "Чтение профиля отменено.";
            await ReportCancellationAsync(meter, $"{obj.Obis}: {obj.ProfileTableStatus}");
        }
        catch (Exception error)
        {
            if (version == selectionVersion)
            {
                if (bufferAttribute != null)
                {
                    bufferAttribute.ForgetReadValue();
                    bufferAttribute.Value = $"Ошибка: {error.Message}";
                }
                obj.ProfileTableStatus = $"Ошибка чтения: {error.Message}";
                ReportError($"{obj.Obis}: {error.Message}");
            }
        }
        finally
        {
            IsReading = false;
            if (!operation.IsCancellationRequested && meter == connection && !meter.IsActive)
            {
                IsConnected = false;
                ReportError("Соединение потеряно. Подключитесь повторно.");
            }
        }
    }

    private async Task<bool> ReadProfileBufferAsync(MeterObjectViewModel obj, AttributeViewModel? attribute,
        MeterConnection meter, int version, ProfileTableSettings? settings, SelectiveAccess? selection = null)
    {
        obj.ProfileTable = null;
        obj.ProfileBuffer = null;
        obj.ProfileTableStatus = "Чтение профиля…";
        int progressVersion = ++profileReadVersion;
        ProfileReadProgress = default(ProfileBufferProgress);
        var progress = new Progress<ProfileBufferProgress>(value =>
        {
            if (progressVersion == profileReadVersion && version == selectionVersion && meter == connection &&
                !OperationToken.IsCancellationRequested)
                ProfileReadProgress = value;
        });
        try
        {
            var result = await meter.ReadProfileBufferAsync(obj.LogicalName, selection, progress, OperationToken);
            OperationToken.ThrowIfCancellationRequested();
            if (version != selectionVersion || meter != connection) return false;

            var buffer = new DlmsValue(DlmsType.Array, result.Rows);
            if (attribute != null)
            {
                if (result.Type == DlmsType.Array)
                    attribute.RememberReadValue(buffer);
                else
                    attribute.ShowStreamedCompactArray(result.Rows);
                attribute.Value = DlmsDisplay.Collection(result.Type, result.Rows);
                if (!attribute.HasDeclaredType)
                    attribute.Type = $"{result.Type} ({(byte)result.Type})";
            }
            obj.ProfileBuffer = buffer;
            UpdateProfileTable(obj, settings);
            return true;
        }
        catch (Exception) when (OperationToken.IsCancellationRequested)
        {
            obj.ProfileTableStatus = "Чтение профиля отменено.";
            throw;
        }
        catch (Exception error)
        {
            if (version == selectionVersion && meter == connection)
                obj.ProfileTableStatus = $"Ошибка чтения: {error.Message}";
            throw;
        }
        finally
        {
            ++profileReadVersion;
            ProfileReadProgress = null;
        }
    }

    private static uint ParsePositiveEntry(string text, string field)
    {
        if (!uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out uint value) || value == 0)
            throw new ArgumentException($"{field}: укажите целое число от 1 до {uint.MaxValue}.");
        return value;
    }

    private async Task ReadAttributesAsync(MeterObjectViewModel obj, AttributeViewModel[] attributes)
    {
        var meter = connection;
        if (IsReading || IsBusy) return;
        if (meter?.IsActive != true)
        {
            IsConnected = false;
            ReportError("Нет активного соединения. Подключитесь к счётчику повторно.");
            return;
        }
        int version = selectionVersion;
        int readCount = 0;
        using var operation = BeginOperation("чтение атрибутов");
        // A grouped read refreshes capture_objects before buffer and clears the old table.
        var profileSettings = obj.ProfileTable?.CaptureSettings();
        IsReading = true;
        try
        {
            foreach (var attribute in attributes)
            {
                operation.Token.ThrowIfCancellationRequested();
                if (version != selectionVersion || meter != connection || !meter.IsActive) break;
                if (obj.IsProfileGeneric && attribute.Index == ProfileGenericMembers.Attributes.Buffer &&
                    obj.ProfileCaptureObjects == null)
                {
                    var captures = obj.Attributes.FirstOrDefault(item =>
                        item.Index == ProfileGenericMembers.Attributes.CaptureObjects);
                    if (captures != null && captures != attribute)
                    {
                        Status = $"Чтение {obj.Obis}: capture_objects…";
                        await ReadAttributeCoreAsync(obj, captures, meter, version);
                    }
                }
                if (version != selectionVersion || !meter.IsActive) break;
                Status = $"Чтение {obj.Obis}: атрибут {attribute.Index}…";
                if (await ReadAttributeCoreAsync(obj, attribute, meter, version, profileSettings))
                    readCount++;
                else if (obj.IsProfileGeneric && attribute.Index == ProfileGenericMembers.Attributes.CaptureObjects)
                    profileSettings = null;
            }
        }
        catch (Exception) when (operation.IsCancellationRequested)
        {
            await ReportCancellationAsync(meter,
                $"{obj.Obis}: чтение отменено. Считано атрибутов {readCount} из {attributes.Length}.");
        }
        finally
        {
            IsReading = false;
            if (!operation.IsCancellationRequested && meter == connection && !meter.IsActive)
            {
                IsConnected = false;
                ReportError("Соединение потеряно. Подключитесь повторно.");
            }
            else if (!operation.IsCancellationRequested && version == selectionVersion)
            {
                string summary = $"{obj.Obis}: считано атрибутов {readCount} из {attributes.Length}.";
                if (readCount == attributes.Length) Status = summary;
                else ReportError(summary);
            }
        }
    }

    private async Task<bool> ReadAttributeCoreAsync(MeterObjectViewModel obj,
        AttributeViewModel attribute, MeterConnection meter, int version, ProfileTableSettings? profileSettings = null)
    {
        OperationToken.ThrowIfCancellationRequested();
        if (attribute.Index == CosemObject.LogicalNameAttributeIndex)
        {
            attribute.Value = obj.Obis;
            if (!attribute.HasDeclaredType)
                attribute.Type = "OctetString (9)";
            return true;
        }
        if (obj.ClassId == CosemClassIds.AssociationLn &&
            attribute.Index == AssociationLnMembers.Attributes.ObjectList)
        {
            attribute.Value = $"Загружено {Objects.Count} объектов";
            return true;
        }
        try
        {
            if (obj.IsProfileGeneric && attribute.Index == ProfileGenericMembers.Attributes.Buffer)
                return await ReadProfileBufferAsync(obj, attribute, meter, version, profileSettings);

            var result = await meter.ReadAsync(obj.ClassId, obj.LogicalName, attribute.Index,
                cancellationToken: OperationToken);
            OperationToken.ThrowIfCancellationRequested();
            if (version != selectionVersion || meter != connection) return false;
            ApplyReadResult(obj, attribute, result);
            return true;
        }
        catch (Exception) when (OperationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            if (version == selectionVersion && meter == connection)
            {
                attribute.ForgetReadValue();
                attribute.Value = $"Ошибка: {error.Message}";
            }
            return false;
        }
    }

    private void ApplyReadResult(MeterObjectViewModel obj, AttributeViewModel attribute, DlmsValue result)
    {
        attribute.RememberReadValue(result);
        attribute.Value = DlmsDisplay.Value(result);
        if (!attribute.HasDeclaredType)
            attribute.Type = $"{result.Type} ({(byte)result.Type})";
        if (!obj.IsProfileGeneric) return;
        if (attribute.Index == ProfileGenericMembers.Attributes.CaptureObjects)
        {
            obj.ProfileCaptureObjects = result;
            obj.ProfileBuffer = null;
            UpdateProfileCaptureColumns(obj, result);
            UpdateProfileTable(obj);
        }
        else if (attribute.Index == ProfileGenericMembers.Attributes.Buffer)
        {
            obj.ProfileBuffer = result;
            UpdateProfileTable(obj);
        }
    }

    private void UpdateProfileCaptureColumns(MeterObjectViewModel obj, DlmsValue captures)
    {
        obj.ProfileCaptureColumns.Clear();
        obj.SelectedProfileCaptureColumn = null;
        if (captures.Type != DlmsType.Array) return;
        foreach (var item in captures.Items)
        {
            CaptureObject capture;
            try { capture = CaptureObject.Parse(item); }
            catch (Exception error) when (error is FormatException or InvalidOperationException or OverflowException or ArgumentException)
            {
                continue;
            }
            var source = Objects.FirstOrDefault(candidate => candidate.ClassId == capture.ClassId &&
                candidate.LogicalName == capture.LogicalName);
            var attribute = source?.Attributes.FirstOrDefault(candidate => candidate.Index == capture.AttributeIndex);
            var type = attribute?.Type ?? "";
            bool clockTime = capture.ClassId == CosemClassIds.Clock && capture.AttributeIndex == 2;
            DlmsType wireType = type.StartsWith("DateTime", StringComparison.OrdinalIgnoreCase)
                ? DlmsType.DateTime : DlmsType.OctetString;
            if (!clockTime && !type.StartsWith("DateTime", StringComparison.OrdinalIgnoreCase) &&
                !type.StartsWith("OctetString", StringComparison.OrdinalIgnoreCase))
                continue;
            string name = attribute?.Name ?? $"Атрибут {capture.AttributeIndex}";
            var column = new ProfileCaptureColumnViewModel(capture, name, wireType);
            obj.ProfileCaptureColumns.Add(column);
            if (obj.SelectedProfileCaptureColumn is null || clockTime)
                obj.SelectedProfileCaptureColumn = column;
        }
    }

    private void UpdateProfileTable(MeterObjectViewModel obj, ProfileTableSettings? settings = null)
    {
        if (obj.ProfileCaptureObjects == null || obj.ProfileBuffer == null)
        {
            obj.ProfileTable = null;
            obj.ProfileTableStatus = "Нажмите «Считать профиль», чтобы загрузить записи.";
            return;
        }
        try
        {
            var table = ProfileGenericTableBuilder.Build(obj.ProfileCaptureObjects, obj.ProfileBuffer, Objects);
            table.RestoreSettings(settings);
            obj.ProfileTable = table;
            obj.ProfileTableStatus = $"Строк: {table.TotalRowCount}";
        }
        catch (Exception error) when (error is FormatException or InvalidOperationException or OverflowException)
        {
            obj.ProfileTable = null;
            obj.ProfileTableStatus = $"Не удалось построить таблицу: {error.Message}";
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Inspector.Dispose();
        customProfile.Changed -= OnCustomProfileChanged;
        trace.Changed -= OnTraceChanged;
        var pendingOperation = activeOperation?.Completion.Task;
        shutdown.Cancel();
        try
        {
            if (pendingOperation is not null) await pendingOperation;
            if (connecting is { } pending) await pending.Task;
            ++selectionVersion;
            await CloseConnectionAsync();
        }
        finally
        {
            shutdown.Dispose();
        }
    }
}
