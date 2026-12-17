using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using EMCL.Client.Association;
using EMCL.Client.Sessions;
using EMCL.Core.Access;
using EMCL.Core.Codecs;
using EMCL.Core.Objects;
using EMCL.Core.Operations;
using EMCL.Core.Values;
using EMCL.Framing;
using EMCL.Framing.Hdlc.Frames;
using EMCL.Objects.Association;
using EMCL.Objects.Definitions;
using EMCL.Protocol.Apdu;
using EMCL.Transport.Streams;
using EMCL.Transport.Channels;

namespace EMCLDesktop.Services;

public sealed record MeterConnectionOptions(
    string Host, int TcpPort, string Framing, ushort ClientAddress, ushort ServerAddress,
    ushort? ServerPhysicalAddress, bool ExtendedHdlcAddress,
    byte AssociationVersion, string AssociationObis,
    ClientAuthentication Authentication, string Password, string PasswordFormat,
    double ConnectTimeoutSeconds, double RequestTimeoutSeconds, double KeepAliveIntervalSeconds,
    ushort MaxReceivePduSize,
    DlmsConformance Conformance, bool IgnoreIdenticalObjectListEntries,
    ProtocolLimits Limits, string Transport = "TCP", SerialPortSettings? Serial = null)
{
    internal const int DefaultHdlcInformationFrameRetryCount = 3;
    internal const double DefaultHdlcAcknowledgementTimeoutSeconds = 1;
    internal const double DefaultHdlcDmRetryDelaySeconds = 5;
    internal const DlmsConformance SelectableConformance = LnAssociationOptions.SupportedConformance
        | DlmsConformance.BlockTransferWithAction | DlmsConformance.GeneralBlockTransfer
        | DlmsConformance.GeneralProtection;

    public HighGmacSettings? HighGmac { get; init; }
    public string? HlsAssociationObis { get; init; }
    public string? KeepAliveObis { get; init; }
    public bool KeepAliveEnabled { get; init; } = true;
    public int HdlcInformationFrameRetryCount { get; init; } = DefaultHdlcInformationFrameRetryCount;
    public double HdlcAcknowledgementTimeoutSeconds { get; init; } = DefaultHdlcAcknowledgementTimeoutSeconds;
    public double HdlcDmRetryDelaySeconds { get; init; } = DefaultHdlcDmRetryDelaySeconds;
    public IReadOnlyList<HdlcRetryStep>? HdlcRetrySteps { get; init; }
    public HdlcLinkParameters? HdlcParameters { get; init; }
    public bool UseFixedInvokeC1 { get; init; }
    public InvokePriority Priority { get; init; } = InvokePriority.Normal;
    public bool IgnoreInvokeIdValidation { get; init; }
    internal byte? FixedInvokeIdAndPriority =>
        UseFixedInvokeC1 && Authentication == ClientAuthentication.High && Priority == InvokePriority.Normal
            ? (byte)0xC1
            : null;

    public ApduFraming CreateFraming(DiagnosticTrace? trace = null)
    {
        if (Framing == "Wrapper") return new ApduFraming.Wrapper(ClientAddress, ServerAddress);
        if (Framing != "HDLC") throw new ArgumentException("Выберите Wrapper или HDLC.");
        ValidateHdlcRecovery(HdlcInformationFrameRetryCount, HdlcAcknowledgementTimeoutSeconds, RequestTimeoutSeconds);
        ValidateHdlcDmRetryDelay(HdlcDmRetryDelaySeconds);
        HdlcRetrySequence.Validate(HdlcRetrySteps, HdlcInformationFrameRetryCount);
        _ = HdlcNegotiation.CreateSnrmInformation(HdlcParameters);

        var clientAddress = HdlcAddress.Client(checked((byte)ClientAddress));
        const int maxStandardAddress = 127;
        const int maxExtendedAddress = 16383;
        if (ServerAddress > maxExtendedAddress || ServerPhysicalAddress > maxExtendedAddress)
            throw new ArgumentException($"Адрес сервера и физический адрес HDLC должны быть не больше {maxExtendedAddress}.");
        if (!ExtendedHdlcAddress &&
            (ServerAddress > maxStandardAddress || ServerPhysicalAddress > maxStandardAddress))
        {
            string address = ServerAddress > maxStandardAddress ? "Адрес сервера" : "Физический адрес HDLC";
            string message = $"{address} превышает {maxStandardAddress}. " +
                             "В разделе «Адресация» включите «Расширенный HDLC-адрес».";
            if (ServerPhysicalAddress is null)
                message += " Укажите физический адрес HDLC.";
            throw new ArgumentException(message);
        }

        var retrySequence = HdlcRetrySteps is { } steps ? new HdlcRetrySequence(steps) : null;
        return new ApduFraming.Hdlc(clientAddress,
            HdlcAddress.Server(ServerAddress, ServerPhysicalAddress, ExtendedHdlcAddress),
            TimeSpan.FromSeconds(RequestTimeoutSeconds), trace is null ? null : trace.LogFrame)
        {
            LinkParameters = HdlcParameters,
            NegotiationObserver = trace is null ? null : trace.LogHdlcNegotiation,
            InformationFrameRetryCount = HdlcInformationFrameRetryCount,
            AcknowledgementTimeout = TimeSpan.FromSeconds(HdlcAcknowledgementTimeoutSeconds),
            RetryPolicy = retrySequence is null ? null : retrySequence.Select,
            LinkObserver = retrySequence is null && trace is null ? null : linkEvent =>
            {
                retrySequence?.Observe(linkEvent);
                trace?.LogHdlcLinkEvent(linkEvent);
            }
        };
    }

    public string Endpoint => Transport == "Serial" ? Serial?.PortName ?? "" : $"{Host}:{TcpPort}";

    internal static void ValidateHdlcRecovery(int retryCount, double acknowledgementTimeout, double idleTimeout)
    {
        if (retryCount < 0)
            throw new ArgumentException("Укажите неотрицательное число повторов HDLC.");
        if (!double.IsFinite(acknowledgementTimeout) || acknowledgementTimeout < 0.001 ||
            acknowledgementTimeout * 1000 > uint.MaxValue - 1)
            throw new ArgumentException("Таймаут подтверждения HDLC должен быть не меньше 0,001 с и поддерживаться .NET.");
        // Leave time for the initial wait, all RR polls and the response to the last poll.
        double minimumIdleTimeout = (retryCount + 2d) * acknowledgementTimeout;
        if (retryCount > 0 && !(minimumIdleTimeout < idleTimeout))
            throw new ArgumentException($"При заданном числе повторов HDLC таймаут «Без обмена» должен быть больше {minimumIdleTimeout:g} с.");
    }

    internal static void ValidateHdlcDmRetryDelay(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0 || seconds * 1000 > uint.MaxValue - 1)
            throw new ArgumentException("Укажите допустимую неотрицательную паузу после DM в секундах.");
    }

    public IByteTransportFactory CreateTransportFactory()
    {
        var timeout = TimeSpan.FromSeconds(ConnectTimeoutSeconds);
        switch (Transport)
        {
            case "TCP":
                if (string.IsNullOrWhiteSpace(Host))
                    throw new ArgumentException("Укажите IP или имя хоста.");
                if (TcpPort is < 1 or > 65535)
                    throw new ArgumentException("TCP-порт должен быть от 1 до 65535.");
                return new TcpByteTransportFactory(Host, TcpPort, timeout);
            case "Serial":
                if (Serial is null || string.IsNullOrWhiteSpace(Serial.PortName))
                    throw new ArgumentException("Укажите имя Serial-порта.");
                Serial.Validate();
                return new SerialByteTransportFactory(Serial, timeout);
            default:
                throw new ArgumentException("Выберите TCP или Serial.");
        }
    }
}

public readonly record struct ObjectListProgress(int Current, int Total);

internal readonly record struct ProfileBufferProgress(int RowsRead, int? TotalRows, int BytesRead, int? TotalBytes);

internal readonly record struct ProfileBufferReadResult(DlmsType Type, ImmutableArray<DlmsValue> Rows);

public sealed class MeterConnection : IAsyncDisposable
{
    // EMCL currently applies RequestTimeout to the entire exchange. The byte transport
    // below enforces the user timeout between actual reads and writes instead.
    private static readonly TimeSpan SessionSafetyDeadline =
        TimeSpan.FromMilliseconds(uint.MaxValue - 1);
    private readonly DlmsClientSession session;
    private readonly ClientAuthentication authentication;
    private readonly MeterConnectionOptions options;
    private readonly ImmutableDictionary<LogicalName, SavedObjectAccess>? savedAccess;
    private readonly SemaphoreSlim operationGate = new(1, 1);
    private readonly CancellationTokenSource keepAliveStop = new();
    private readonly object disposeSync = new();
    private Task? disposeTask;
    private readonly Task keepAliveTask;
    private readonly LogicalName associationName;
    private readonly TimeSpan keepAliveInterval;
    private long lastActivityTimestamp;
    public ImportedAssociation? Association { get; private set; }
    internal SavedCatalogAssociation CatalogAssociation => SavedCatalogAssociation.FromOptions(options);
    public bool IsActive => session.State == ClientSessionState.Associated;
    public int SkippedDuplicateEntries { get; private set; }
    internal ImmutableDictionary<LogicalName, string> ObjectListErrors { get; private set; } =
        ImmutableDictionary<LogicalName, string>.Empty;
    public event Action<MeterConnection, Exception>? KeepAliveFailed;

    internal MeterConnection(DlmsClientSession session, ClientAuthentication authentication,
        LogicalName associationName, TimeSpan keepAliveInterval, MeterConnectionOptions options,
        ImmutableDictionary<LogicalName, SavedObjectAccess>? savedAccess = null)
    {
        this.session = session;
        this.authentication = authentication;
        this.options = options;
        this.savedAccess = savedAccess;
        this.associationName = associationName;
        this.keepAliveInterval = keepAliveInterval;
        lastActivityTimestamp = Stopwatch.GetTimestamp();
        keepAliveTask = options.KeepAliveEnabled ? RunKeepAliveAsync() : Task.CompletedTask;
    }

    internal static bool IsHdlcLinkRejected(IOException error) =>
        error.Message.Contains("HDLC link establishment (DM)", StringComparison.Ordinal);

    public static Task<MeterConnection> OpenAsync(MeterConnectionOptions options,
        DiagnosticTrace? trace = null,
        CancellationToken cancellationToken = default) => OpenAsync(options, trace, null, cancellationToken);

    internal static async Task<MeterConnection> OpenAsync(MeterConnectionOptions options,
        DiagnosticTrace? trace, ImmutableDictionary<LogicalName, SavedObjectAccess>? savedAccess,
        CancellationToken cancellationToken)
    {
        if (options.ClientAddress == 0 || options.ServerAddress == 0)
            throw new ArgumentException("Адреса клиента и сервера должны быть больше нуля.");
        if (options.Framing == "HDLC" && options.ExtendedHdlcAddress &&
            options.ServerPhysicalAddress is null)
            throw new ArgumentException("Для расширенного HDLC-адреса нужен физический адрес сервера.");
        if (options.AssociationVersion is not (1 or 3))
            throw new ArgumentException("Версия ассоциации должна быть 1 или 3.");
        if (!double.IsFinite(options.ConnectTimeoutSeconds) ||
            !double.IsFinite(options.RequestTimeoutSeconds) ||
            options.ConnectTimeoutSeconds <= 0 || options.RequestTimeoutSeconds <= 0 ||
            options.ConnectTimeoutSeconds * 1000 > uint.MaxValue - 1 ||
            options.RequestTimeoutSeconds * 1000 > uint.MaxValue - 1)
            throw new ArgumentException("Таймауты должны быть положительными и поддерживаться .NET.");
        if (options.KeepAliveEnabled && (!double.IsFinite(options.KeepAliveIntervalSeconds) ||
            options.KeepAliveIntervalSeconds < 1 || options.KeepAliveIntervalSeconds > 3600))
            throw new ArgumentException("Интервал KeepAlive должен быть от 1 до 3600 секунд.");
        options.Limits.Validate();
        if ((options.Conformance & DlmsConformance.Get) == 0 ||
            (options.Conformance & ~MeterConnectionOptions.SelectableConformance) != 0)
            throw new ArgumentException("Conformance должен включать Get и только поддерживаемые службы.");
        if ((options.Authentication == ClientAuthentication.High || options.HighGmac is not null) &&
            (options.Conformance & DlmsConformance.Action) == 0)
            throw new ArgumentException("Для High нужен Action в Conformance.");
        if (options.Priority == InvokePriority.High &&
            (options.Conformance & DlmsConformance.PriorityManagement) == 0)
            throw new ArgumentException("Для высокого приоритета запросов включите PriorityManagement в Conformance.");

        var associationName = LogicalName.Parse(options.AssociationObis);
        if (options.KeepAliveEnabled && !string.IsNullOrWhiteSpace(options.KeepAliveObis))
            _ = LogicalName.Parse(options.KeepAliveObis);
        var hlsAssociationName = options.HlsAssociationObis is null
            ? associationName : LogicalName.Parse(options.HlsAssociationObis);
        var security = options.HighGmac?.CreateProtocol(new PersistentInvocationCounterStore(
            PersistentInvocationCounterStore.DefaultDirectory, options.HighGmac.ParseInitialCounter()));
        // Without message protection, GeneralProtection is a wire-level compatibility flag.
        var serviceConformance = security is null
            ? options.Conformance & ~DlmsConformance.GeneralProtection
            : options.Conformance;
        var idleTimeout = TimeSpan.FromSeconds(options.RequestTimeoutSeconds);
        var framing = options.CreateFraming(trace);
        var password = Password(options);
        if (options.Authentication != ClientAuthentication.None && password.IsEmpty)
            throw new ArgumentException("Укажите пароль.");
        if (options.Authentication == ClientAuthentication.High &&
            password.Length != LnAssociationOptions.HighSecretLength)
            throw new ArgumentException("Для High нужен секрет длиной 16 байт.");

        byte? invokeOverride = options.FixedInvokeIdAndPriority;
        var transportFactory = new IdleTimeoutByteTransportFactory(
            options.CreateTransportFactory(), idleTimeout, trace, options.Transport);
        var channelSettings = new ApduChannelSettings(transportFactory, framing, options.Limits);
        IApduChannel channel;
        try
        {
            channel = await ApduChannels.ConnectAsync(channelSettings, cancellationToken);
        }
        catch (IOException error) when (framing is ApduFraming.Hdlc && IsHdlcLinkRejected(error) &&
                                       !cancellationToken.IsCancellationRequested)
        {
            trace?.Add($"Счётчик ответил DM на SNRM. Повтор установки HDLC через {options.HdlcDmRetryDelaySeconds:g} с.");
            await Task.Delay(TimeSpan.FromSeconds(options.HdlcDmRetryDelaySeconds), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            channel = await ApduChannels.ConnectAsync(channelSettings, cancellationToken);
        }
        if (trace is not null)
            channel = new TracingApduChannel(channel, trace);
        DlmsClientSession session;
        try
        {
            session = new DlmsClientSession(channel, new ClientSessionOptions
            {
                Limits = options.Limits,
                RequestTimeout = SessionSafetyDeadline,
                Priority = options.Priority,
                IgnoreInvokeIdValidation = options.IgnoreInvokeIdValidation,
                FixedInvokeIdAndPriority = invokeOverride,
                Association = new LnAssociationOptions
                {
                    Authentication = options.Authentication,
                    Security = security,
                    Password = password,
                    MaxReceivePduSize = options.MaxReceivePduSize,
                    Conformance = serviceConformance,
                    AdvertisedConformance = serviceConformance != options.Conformance ? options.Conformance : null,
                    HlsAssociationLogicalName = hlsAssociationName,
                    HlsInvokeIdAndPriority = invokeOverride
                }
            });
        }
        catch
        {
            await channel.DisposeAsync();
            throw;
        }
        try
        {
            await session.AssociateAsync(cancellationToken);
            return new MeterConnection(session, options.HighGmac is null ? options.Authentication : ClientAuthentication.High,
                associationName, options.KeepAliveEnabled ? TimeSpan.FromSeconds(options.KeepAliveIntervalSeconds) : TimeSpan.Zero,
                options, savedAccess);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    private static ImmutableArray<byte> Password(MeterConnectionOptions options)
    {
        if (options.Authentication == ClientAuthentication.None)
            return [];
        return options.PasswordFormat switch
        {
            "UTF-8" => Encoding.UTF8.GetBytes(options.Password).ToImmutableArray(),
            "Hex" => Convert.FromHexString(options.Password).ToImmutableArray(),
            "Environment" => Encoding.UTF8.GetBytes(
                Environment.GetEnvironmentVariable(options.Password) ??
                throw new ArgumentException("Переменная окружения с паролем не найдена.")).ToImmutableArray(),
            _ => throw new ArgumentException("Выберите формат пароля.")
        };
    }

    public bool CanRead(AttributeAccess? access)
    {
        if (access is null) return false;
        if (options.AssociationVersion == 1)
        {
            var mode = (AttributeAccessModeV1)access.RawMode;
            return mode is AttributeAccessModeV1.ReadOnly or AttributeAccessModeV1.ReadWrite ||
                authentication != ClientAuthentication.None &&
                mode is AttributeAccessModeV1.AuthenticatedReadOnly or AttributeAccessModeV1.AuthenticatedReadWrite;
        }
        var flags = (AccessModeV3)access.RawMode;
        AccessModeV3 protectedFlags = AccessModeV3.AuthenticatedRequest |
            AccessModeV3.EncryptedRequest | AccessModeV3.SignedRequest |
            AccessModeV3.AuthenticatedResponse | AccessModeV3.EncryptedResponse |
            AccessModeV3.SignedResponse;
        if (options.HighGmac is not null)
            protectedFlags = AccessModeV3.SignedRequest | AccessModeV3.SignedResponse;
        return flags.HasFlag(AccessModeV3.Read) && (flags & protectedFlags) == 0;
    }

    public static bool AllowsWrite(AttributeAccess? access, byte associationVersion,
        ClientAuthentication authentication)
    {
        if (access is null) return false;
        if (associationVersion == 1)
        {
            var mode = (AttributeAccessModeV1)access.RawMode;
            return mode is AttributeAccessModeV1.WriteOnly or AttributeAccessModeV1.ReadWrite ||
                authentication != ClientAuthentication.None &&
                mode is AttributeAccessModeV1.AuthenticatedWriteOnly or AttributeAccessModeV1.AuthenticatedReadWrite;
        }
        // Every other v3 bit requires message protection that this client cannot send.
        return associationVersion == 3 &&
            ((AccessModeV3)access.RawMode is AccessModeV3.Write or (AccessModeV3.Write | AccessModeV3.Read));
    }

    private static bool AllowsProtectedV3(byte? mode, AccessModeV3 operation) =>
        mode is byte raw && ((AccessModeV3)raw & operation) != 0 &&
        ((AccessModeV3)raw & (AccessModeV3.SignedRequest | AccessModeV3.SignedResponse)) == 0;

    public string WriteUnavailableReason(ushort classId, LogicalName obis, sbyte index)
    {
        if (!IsActive) return "Подключитесь к счётчику для записи.";
        if ((session.NegotiatedParameters!.Conformance & DlmsConformance.Set) == 0)
            return "SET не согласован со счётчиком. Включите Set в параметрах и подключитесь повторно.";
        if (index == CosemObject.LogicalNameAttributeIndex)
            return "logical_name доступен только для чтения.";
        if (Association is null && (savedAccess is null || savedAccess.IsEmpty))
            return "Считайте дерево текущего соединения, чтобы проверить права записи.";
        if (FindCatalogClass(obis) != classId)
            return "Объект отсутствует в каталоге для текущего соединения.";
        var access = FindAttributeAccess(obis, index);
        return (options.HighGmac is not null && options.AssociationVersion == 3
            ? AllowsProtectedV3(access?.RawMode, AccessModeV3.Write)
            : AllowsWrite(access, options.AssociationVersion, authentication)) ? "" :
            "Ассоциация не разрешает запись либо требует неподдерживаемой защиты сообщений.";
    }

    public bool CanRead(LogicalName obis, sbyte index) =>
        IsActive && (session.NegotiatedParameters!.Conformance & DlmsConformance.Get) != 0 &&
        CanRead(FindAttributeAccess(obis, index));

    private ushort? FindCatalogClass(LogicalName obis) => Association is { } imported
        ? imported.Catalog.Find(obis)?.Descriptor.Key.ClassId
        : savedAccess?.GetValueOrDefault(obis)?.ClassId;

    private AttributeAccess? FindAttributeAccess(LogicalName obis, sbyte index) => Association is { } imported
        ? imported.Access.Rights.GetValueOrDefault(obis)?.Attributes.FirstOrDefault(item => item.Index == index)
        : savedAccess?.GetValueOrDefault(obis)?.Attributes.FirstOrDefault(item => item.Index == index);

    public async Task WriteAsync(ushort classId, LogicalName obis, sbyte index, DlmsValue value,
        CancellationToken cancellationToken = default)
    {
        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string reason = WriteUnavailableReason(classId, obis, index);
            if (reason.Length != 0) throw new InvalidOperationException(reason);
            _ = new EMCL.Protocol.Axdr.AxdrCodec(options.Limits).EncodeBytes(value);
            // One SET exchange, using negotiated blocks when needed. No write or block is retried.
            // DlmsWriteUnconfirmedException means the final outcome must be reconciled by reading.
            await session.SetAsync(classId, obis, index, value, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            Volatile.Write(ref lastActivityTimestamp, Stopwatch.GetTimestamp());
        }
        finally
        {
            operationGate.Release();
        }
    }

    public string InvokeUnavailableReason(ushort classId, LogicalName obis, sbyte index)
    {
        if (!IsActive) return "Подключитесь к счётчику для вызова метода.";
        if ((session.NegotiatedParameters!.Conformance & DlmsConformance.Action) == 0)
            return "ACTION не согласован со счётчиком. Проверьте флаг Action в настройках соединения.";
        if (Association is not { } imported)
            return "Считайте дерево текущего соединения, чтобы проверить права вызова.";
        if (!imported.Catalog.Objects.Any(obj => obj.LogicalName == obis && obj.Descriptor.Key.ClassId == classId) ||
            !imported.Access.Rights.TryGetValue(obis, out var rights))
            return "Объект отсутствует в дереве текущего соединения.";

        var access = rights.Methods.FirstOrDefault(item => item.Index == index);
        bool allowed = (imported.Access.AssociationVersion, access?.RawMode) switch
        {
            (1, (byte)MethodAccessModeV1.Access) or (3, (byte)AccessModeV3.Invoke) => true,
            (1, (byte)MethodAccessModeV1.AuthenticatedAccess) => authentication != ClientAuthentication.None,
            (3, byte mode) when options.HighGmac is not null => AllowsProtectedV3(mode, AccessModeV3.Invoke),
            _ => false
        };
        return allowed ? "" : "Ассоциация не разрешает вызов либо требует неподдерживаемой защиты сообщений.";
    }

    public async Task<DlmsValue?> InvokeAsync(ushort classId, LogicalName obis, sbyte index, DlmsValue? parameter,
        CancellationToken cancellationToken = default)
    {
        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string reason = InvokeUnavailableReason(classId, obis, index);
            if (reason.Length != 0) throw new InvalidOperationException(reason);
            try
            {
                return await session.ActionAsync(classId, obis, index, parameter, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref lastActivityTimestamp, Stopwatch.GetTimestamp());
            }
        }
        finally
        {
            operationGate.Release();
        }
    }

    public async Task<DlmsValue> ReadAsync(ushort classId, LogicalName obis, sbyte index,
        SelectiveAccess? selection = null, CancellationToken cancellationToken = default)
    {
        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var value = await session.GetAsync(classId, obis, index, selection, cancellationToken)
                .ConfigureAwait(false);
            Volatile.Write(ref lastActivityTimestamp, Stopwatch.GetTimestamp());
            return value;
        }
        finally
        {
            operationGate.Release();
        }
    }

    internal async Task<ProfileBufferReadResult> ReadProfileBufferAsync(LogicalName obis, SelectiveAccess? selection,
        IProgress<ProfileBufferProgress> progress, CancellationToken cancellationToken)
    {
        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var stream = await session.OpenProfileBufferAsync(obis, selection, cancellationToken)
                .ConfigureAwait(false);
            var rows = ImmutableArray.CreateBuilder<DlmsValue>();
            int? totalRows = stream.TotalCount;
            int? totalBytes = stream.TotalBytes;
            progress.Report(new(0, totalRows, 0, totalBytes));
            var lastReport = Stopwatch.GetTimestamp();
            await foreach (var row in stream.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(row);
                int count = stream.CurrentCount;
                int bytes = stream.CurrentBytes;
                if (count != 1 && count != totalRows && bytes != totalBytes &&
                    Stopwatch.GetElapsedTime(lastReport) < TimeSpan.FromMilliseconds(50))
                    continue;
                progress.Report(new(count, totalRows, bytes, totalBytes));
                lastReport = Stopwatch.GetTimestamp();
            }

            return new(totalBytes.HasValue ? DlmsType.CompactArray : DlmsType.Array, rows.ToImmutable());
        }
        finally
        {
            Volatile.Write(ref lastActivityTimestamp, Stopwatch.GetTimestamp());
            operationGate.Release();
        }
    }

    public async Task<int> RefreshCatalogAsync(IProgress<ObjectListProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var importer = CatalogDefinitions.CreateImporter(options.Limits);
            await using var entries = await session.OpenObjectListWithDiagnosticsAsync(importer,
                options.AssociationVersion, associationName, cancellationToken).ConfigureAwait(false);
            var (imported, skipped, errors) = await AssociationCatalogReader.ImportAsync(entries,
                options.AssociationVersion, options.IgnoreIdenticalObjectListEntries, options.Limits, progress,
                cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            Association = imported;
            SkippedDuplicateEntries = skipped;
            ObjectListErrors = errors;
            Volatile.Write(ref lastActivityTimestamp, Stopwatch.GetTimestamp());
            return imported.Access.Rights.Count;
        }
        finally
        {
            operationGate.Release();
        }
    }

    private async Task RunKeepAliveAsync()
    {
        var cancellationToken = keepAliveStop.Token;
        try
        {
            while (true)
            {
                await Task.Delay(keepAliveInterval, cancellationToken).ConfigureAwait(false);
                if (!await operationGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
                    continue;
                try
                {
                    if (Stopwatch.GetElapsedTime(Volatile.Read(ref lastActivityTimestamp)) < keepAliveInterval)
                        continue;
                    if (!IsActive)
                    {
                        ReportKeepAliveFailure(new IOException("Сессия счётчика закрыта."));
                        return;
                    }
                    var keepAliveName = string.IsNullOrWhiteSpace(options.KeepAliveObis)
                        ? associationName : LogicalName.Parse(options.KeepAliveObis);
                    var keepAliveClass = keepAliveName == associationName
                        ? CosemClassIds.AssociationLn
                        : FindCatalogClass(keepAliveName)
                          ?? throw new InvalidOperationException($"OBIS KeepAlive {keepAliveName} отсутствует в дереве объектов; невозможно определить класс.");
                    await session.GetAsync(keepAliveClass, keepAliveName,
                        CosemObject.LogicalNameAttributeIndex, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                    Volatile.Write(ref lastActivityTimestamp, Stopwatch.GetTimestamp());
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception error)
                {
                    ReportKeepAliveFailure(error);
                    return;
                }
                finally
                {
                    operationGate.Release();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private void ReportKeepAliveFailure(Exception error)
    {
        try { KeepAliveFailed?.Invoke(this, error); }
        catch { /* A status subscriber must not fault connection cleanup. */ }
    }

    public ValueTask DisposeAsync() => DisposeAsync(CancellationToken.None);

    public ValueTask DisposeAsync(CancellationToken cancellationToken)
    {
        lock (disposeSync)
            return new(disposeTask ??= DisposeCoreAsync(cancellationToken));
    }

    private async Task DisposeCoreAsync(CancellationToken cancellationToken)
    {
        keepAliveStop.Cancel();
        await keepAliveTask.ConfigureAwait(false);
        await operationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (session.State == ClientSessionState.Associated)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                await session.ReleaseAsync(timeout.Token);
            }
        }
        catch (Exception)
        {
            // Closing the local transport is still required when release is not acknowledged.
        }
        finally
        {
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                operationGate.Release();
                operationGate.Dispose();
                keepAliveStop.Dispose();
            }
        }
    }
}
