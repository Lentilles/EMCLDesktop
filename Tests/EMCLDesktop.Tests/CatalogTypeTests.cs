using System.Buffers;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using EMCL.Client.Association;
using EMCL.Client.Sessions;
using EMCL.Composition;
using EMCL.Core.Codecs;
using EMCL.Core.Objects;
using EMCL.Core.Operations;
using EMCL.Core.Values;
using EMCL.Objects.Association;
using EMCL.Protocol.Acse;
using EMCL.Protocol.Apdu;
using EMCL.Protocol.Axdr;
using EMCL.Transport.Channels;
using EMCLDesktop.Services;
using EMCLDesktop.ViewModels;
using Xunit;

namespace EMCLDesktop.Tests;

public class CatalogTypeTests
{
    private const string DateObis = "0.0.0.1.2.255";

        private const string SavedDateCatalog = """
            {"objects":[{"obis":"0.0.0.1.2.255","classId":1,"classVersion":0,"className":"Data",
              "attributes":[
                {"index":1,"name":"logical_name","type":"OctetString","hasDeclaredType":true,
                 "access":"ReadOnly (код 1)","canRead":true,"value":"0.0.0.1.2.255"},
                {"index":2,"name":"value","type":"Date (26)","hasDeclaredType":false,
                 "access":"ReadOnly (код 1)","canRead":true,"value":"07EA0A1E05"}],"methods":[]}]}
            """;
        private const string LegacyCatalog = """
            {"objects":[
              {"obis":"0.0.10.0.0.255","classId":9,"classVersion":0,"className":"Неизвестный класс",
               "attributes":[{"index":2,"name":"Неизвестный атрибут","type":"Тип не указан","hasDeclaredType":false,
                              "access":"ReadOnly (код 1)","canRead":true,"value":"Previously read"}],
               "methods":[{"index":1,"name":"Неизвестный метод","parameterType":"Тип параметра не указан","access":"Access"}]},
              {"obis":"0.0.10.0.1.255","classId":9,"classVersion":0,
               "attributes":[{"index":2,"type":"CompactArray (19)","hasDeclaredType":false}],"methods":[]}
            ]}
            """;

    [Fact]
    public async Task LoadConfigurationAsync_CatalogWithObservedDate_RestoresConcreteType()
    {
        // Arrange
        await using var vm = CreateViewModel();

        // Act
        await LoadCatalogAsync(vm, SavedDateCatalog);

        // Assert
        var savedDate = Attribute(vm, "0.0.0.1.2.255", 2);
        Assert.Equal("Date (26)", savedDate.Type);
        Assert.Equal(DlmsType.Date, savedDate.WriteType);
        Assert.False(savedDate.HasDeclaredType, "The user's saved Date type was not restored as a concrete type");
    }

    [Fact]
    public async Task PopulateObjects_CatalogWithKnownDate_PreservesTypeAndUsesCurrentAccess()
    {
        // Arrange
        await using var vm = CreateViewModel();
        var channel = new NoRequestsChannel();
        await using var meter = CreateMeter(new DlmsClientSession(channel, new ClientSessionOptions()));
        await LoadCatalogAsync(vm, SavedDateCatalog);

        // Act
        Import(vm, meter, Entry(1, 0, "0.0.0.1.2.255", 2), Entry(8, 0, "0.0.1.0.0.255", 3),
            Entry(7, 1, "1.0.99.1.0.255", 2, 4));

        // Assert
        var date = Attribute(vm, "0.0.0.1.2.255", 2);
        Assert.Equal("Date (26)", date.Type);
        Assert.Equal(DlmsType.Date, date.WriteType);
        Assert.False(date.HasDeclaredType, "Reading the tree discarded the known Date type from the saved catalog");
        Assert.Equal("Не считано", date.Value);
        Assert.Null(date.LastReadValue);
        Assert.Contains("ReadOnly", date.Access);
        Assert.True(date.CanRead, "Keeping a known type restored stale values or replaced the current access rights");
        Assert.Equal("Int16", Attribute(vm, "0.0.1.0.0.255", 3).Type);
        Assert.Equal(DlmsType.Int16, Attribute(vm, "0.0.1.0.0.255", 3).WriteType);
        Assert.Equal("UInt32", Attribute(vm, "1.0.99.1.0.255", 4).Type);
        Assert.Equal(0, channel.Requests);
    }

    [Fact]
    public async Task PopulateObjects_NewlyObservedType_ReplacesCachedTypeOnRefresh()
    {
        // Arrange
        await using var vm = CreateViewModel();
        var channel = new NoRequestsChannel();
        await using var meter = CreateMeter(new DlmsClientSession(channel, new ClientSessionOptions()));
        await LoadCatalogAsync(vm, SavedDateCatalog);
        Import(vm, meter, Entry(1, 0, DateObis, 2));
        var date = Attribute(vm, DateObis, 2);
        var applyRead = typeof(MainViewModel).GetMethod("ApplyReadResult", BindingFlags.Instance | BindingFlags.NonPublic)!;
        applyRead.Invoke(vm, [Object(vm, "0.0.0.1.2.255"), date, DlmsValue.Number(DlmsType.UInt16, 7)]);

        // Act
        Import(vm, meter, Entry(1, 0, "0.0.0.1.2.255", 2));

        // Assert
        Assert.Equal("UInt16 (18)", Attribute(vm, "0.0.0.1.2.255", 2).Type);
    }

    [Theory]
    [MemberData(nameof(DlmsTypes))]
    public async Task PopulateObjects_KnownDlmsType_PreservesTypeOnRefresh(DlmsType type)
    {
        // Arrange
        await using var vm = CreateViewModel();
        var channel = new NoRequestsChannel();
        await using var meter = CreateMeter(new DlmsClientSession(channel, new ClientSessionOptions()));
        Import(vm, meter, Entry(1, 0, DateObis, 2));
        Attribute(vm, DateObis, 2).Type = $"{type} ({(byte)type})";

        // Act
        Import(vm, meter, Entry(1, 0, "0.0.0.1.2.255", 2));

        // Assert
        var refreshed = Attribute(vm, "0.0.0.1.2.255", 2);
        Assert.True(refreshed.Type == $"{type} ({(byte)type})" && refreshed.WriteType == type && !refreshed.HasDeclaredType,
            $"A tree refresh discarded a learned {type} type");
    }

    [Theory]
    [InlineData("Тип не указан")]
    [InlineData("Array / CompactArray")]
    [InlineData("Date (9)")]
    [InlineData("26")]
    [InlineData("Undefined")]
    [InlineData("UInt8 (999)")]
    public async Task PopulateObjects_UnknownTypeDescription_DoesNotInferConcreteType(string invalid)
    {
        // Arrange
        await using var vm = CreateViewModel();
        var channel = new NoRequestsChannel();
        await using var meter = CreateMeter(new DlmsClientSession(channel, new ClientSessionOptions()));
        Import(vm, meter, Entry(1, 0, DateObis, 2));
        Attribute(vm, DateObis, 2).Type = invalid;

        // Act
        Import(vm, meter, Entry(1, 0, "0.0.0.1.2.255", 2));

        // Assert
        Assert.Equal("Тип не указан", Attribute(vm, "0.0.0.1.2.255", 2).Type);
        Assert.Null(Attribute(vm, "0.0.0.1.2.255", 2).WriteType);
    }

    [Theory]
    [InlineData(1, 0, 2, 3, 0, DateObis, 2)]
    [InlineData(3, 0, 2, 3, 1, DateObis, 2)]
    [InlineData(3, 1, 2, 3, 1, DateObis, 3)]
    [InlineData(3, 1, 3, 3, 1, "0.0.0.1.3.255", 3)]
    public async Task PopulateObjects_ChangedAttributeIdentity_DoesNotReuseCachedType(ushort oldClassId, byte oldVersion, sbyte oldIndex, ushort classId, byte version, string obis, sbyte index)
    {
        // Arrange
        await using var vm = CreateViewModel();
        var channel = new NoRequestsChannel();
        await using var meter = CreateMeter(new DlmsClientSession(channel, new ClientSessionOptions()));
        Import(vm, meter, Entry(oldClassId, oldVersion, DateObis, oldIndex));
        Attribute(vm, DateObis, oldIndex).Type = "Date (26)";

        // Act
        Import(vm, meter, Entry(classId, version, obis, index));

        // Assert
        Assert.Null(Attribute(vm, obis, index).WriteType);
        Assert.Equal(0, channel.Requests);
    }

    [Fact]
    public async Task PopulateObjects_LiveCatalog_ResolvesDefinitionsWithoutAdditionalGets()
    {
        // Arrange
        await using var vm = CreateViewModel();
        var entries = new[]
        {
            (Id: (ushort)9, Version: (byte)0, Name: "Script Table", Attribute: "scripts", Type: "Array"),
            (Id: (ushort)11, Version: (byte)0, Name: "Special Days Table", Attribute: "entries", Type: "Array"),
            (Id: (ushort)18, Version: (byte)0, Name: "Image Transfer", Attribute: "image_block_size", Type: "UInt32"),
            (Id: (ushort)19, Version: (byte)1, Name: "IEC Local Port Setup", Attribute: "default_mode", Type: "Enum"),
            (Id: (ushort)70, Version: (byte)0, Name: "Disconnect Control", Attribute: "output_state", Type: "Boolean"),
            (Id: (ushort)40, Version: (byte)3, Name: "Push Setup", Attribute: "push_object_list", Type: "Array")
        };
        var list = entries.Select((entry, index) => Entry(entry.Id, entry.Version, Obis(index), 2)).ToList();
        list.Add(Entry(20, 1, Obis(entries.Length), 2));
        list.Add(Entry(4, 0, "1.0.1.6.0.255", 5));
        var meterChannel = new ObjectListChannel(DlmsValue.Array(list.ToArray()));
        var liveSession = new DlmsClientSession(meterChannel, new ClientSessionOptions());
        await liveSession.AssociateAsync();
        await using var liveMeter = CreateMeter(liveSession);
        await liveMeter.RefreshCatalogAsync();

        // Act
        PopulateObjects(vm, liveMeter);

        // Assert
        for (int index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            var attribute = Attribute(vm, Obis(index), 2);
            Assert.True(Object(vm, Obis(index)).ClassName == entry.Name && attribute.Name == entry.Attribute &&
                attribute.Type == entry.Type && attribute.CanRead,
                $"The live catalog did not resolve {entry.Id} v{entry.Version} with its reported access");
        }
        Assert.Equal("execute", Object(vm, Obis(0)).Methods.Single().Name);
        Assert.Equal("Неизвестный класс", Object(vm, Obis(entries.Length)).ClassName);
        Assert.Equal("OctetString", Attribute(vm, "1.0.1.6.0.255", 5).Type);
        Assert.Equal(1, meterChannel.Gets);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadTreeAsync_MalformedAccess_KeepsObjectsAndShowsDiagnostics(bool useBlocks)
    {
        // Arrange
        await using var vm = CreateViewModel();
        var attributes = AttributeAccessList(2);
        var methodIndex = DlmsValue.Number(DlmsType.Int8, 1);
        var methodMode = DlmsValue.Number(DlmsType.Enum, 1);
        var methods = DlmsValue.Array(DlmsValue.Structure(methodIndex, methodMode));
        var malformedMethods = DlmsValue.Array(DlmsValue.Structure(methodIndex, methodMode, DlmsValue.Null));
        var validRights = DlmsValue.Structure(attributes, methods);
        var invalidRightsEntry = Register(0, DlmsValue.Structure());
        var channel = new ObjectListChannel(
            DlmsValue.Array(invalidRightsEntry, invalidRightsEntry,
                Register(1, DlmsValue.Structure(attributes, malformedMethods)),
                Register(2, DlmsValue.Structure(DlmsValue.Null, methods)), Register(3, validRights)), useBlocks);
        var session = new DlmsClientSession(channel, new ClientSessionOptions());
        await session.AssociateAsync();
        await using var meter = CreateMeter(session, ignoreDuplicates: true);
        typeof(MainViewModel).GetField("connection", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, meter);
        vm.IsConnected = true;

        // Act and verify the available objects and their permissions.
        await vm.ReadTreeCommand.ExecuteAsync(null);
        Assert.Equal(4, vm.Objects.Count);
        var affected = Object(vm, Obis(0));
        Assert.Equal("Register", affected.ClassName);
        Assert.Contains("access_rights", affected.ObjectListError);
        Assert.Contains("получено: 0", affected.ObjectListError);
        Assert.False(Attribute(vm, Obis(0), 2).CanRead);
        Assert.Contains("method_access, запись 1", Object(vm, Obis(1)).ObjectListError);
        Assert.True(Attribute(vm, Obis(1), 2).CanRead);
        Assert.NotEmpty(meter.InvokeUnavailableReason(3, LogicalName.Parse(Obis(1)), 1));
        Assert.Contains("attribute_access", Object(vm, Obis(2)).ObjectListError);
        Assert.Empty(meter.InvokeUnavailableReason(3, LogicalName.Parse(Obis(2)), 1));
        Assert.Null(Object(vm, Obis(3)).ObjectListError);
        Assert.True(Attribute(vm, Obis(3), 2).CanRead);
        Assert.True(meter.IsActive);
        Assert.Equal(1, channel.Gets);
        Assert.Equal(useBlocks ? 1 : 0, channel.NextBlocks);
        Assert.Equal(1, meter.SkippedDuplicateEntries);
        Assert.Contains("Ошибки в карточках объектов: 3", vm.Status);
        vm.SelectedTabIndex = 2;
        Assert.Contains($"{affected.Obis}. {affected.ObjectListError}", vm.TraceText);

        vm.SelectedObject = affected;
        await vm.ReadAttributeAsync(Attribute(vm, Obis(0), 2));
        Assert.Equal(42L, Attribute(vm, Obis(0), 2).LastReadValue!.AsInt64());

        await using var saved = new MemoryStream();
        await vm.SaveConfigurationAsync(saved);
        saved.Position = 0;
        await using var restored = CreateViewModel();
        Assert.True(await restored.LoadConfigurationAsync(saved));
        Assert.Equal(affected.ObjectListError, Object(restored, affected.Obis).ObjectListError);

        channel.ObjectList = DlmsValue.Array(Register(0, validRights));
        await vm.ReadTreeCommand.ExecuteAsync(null);
        Assert.Null(Object(vm, affected.Obis).ObjectListError);
        Assert.True(Attribute(vm, affected.Obis, 2).CanRead);

        static DlmsValue Register(int index, DlmsValue rights) => Entry(3, 0, Obis(index), rights);
    }

    [Theory]
    [InlineData(false, false, 2u)]
    [InlineData(true, false, 2u)]
    [InlineData(false, true, 2u)]
    [InlineData(false, false, 3u)]
    public async Task ReadTreeAsync_WaitingForLastBlock_ReportsProgressAndKeepsPreviousTree(
        bool splitHeader, bool cancel, uint lastBlockNumber)
    {
        await using var vm = CreateViewModel();
        var first = Entry(3, 0, Obis(0), 2);
        var malformedRights = Entry(3, 0, Obis(1), DlmsValue.Structure());
        var last = Entry(3, 0, Obis(2), 2);
        var axdr = new AxdrCodec();
        int firstBlockLength = splitHeader ? 1 : axdr.EncodeBytes(DlmsValue.Array(first, malformedRights)).Length;
        var channel = new ObjectListChannel(DlmsValue.Array(first, malformedRights, first, last),
            useBlocks: true, firstBlockLength: firstBlockLength, holdLastBlock: true, lastBlockNumber: lastBlockNumber);
        var session = new DlmsClientSession(channel, new ClientSessionOptions());
        await session.AssociateAsync();
        await using var meter = CreateMeter(session, ignoreDuplicates: true);
        Import(vm, meter, Entry(3, 0, Obis(9), 2));
        var previousAssociation = meter.Association;
        var previousObject = Assert.Single(vm.Objects);
        typeof(MainViewModel).GetField("connection", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, meter);
        vm.IsConnected = true;

        var messages = new ConcurrentQueue<string>();
        var loadedTwo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName != nameof(vm.TreeReadProgressText))
                return;
            messages.Enqueue(vm.TreeReadProgressText);
            if (vm.TreeReadProgressText == "Загружено 2 из 4 объектов")
                loadedTwo.TrySetResult();
        };
        var timeout = TimeSpan.FromSeconds(5);
        var read = vm.ReadTreeCommand.ExecuteAsync(null);
        try
        {
            await channel.LastBlockRequested.Task.WaitAsync(timeout);
            if (splitHeader)
            {
                Assert.True(vm.IsTreeReadIndeterminate);
                Assert.Null(vm.TreeReadTotal);
            }
            else
            {
                await loadedTwo.Task.WaitAsync(timeout);
                Assert.Contains("Загружено 0 из 4 объектов", messages);
                Assert.False(vm.IsTreeReadIndeterminate);
                Assert.Equal(2, vm.TreeReadCurrent);
                Assert.Equal(4, vm.TreeReadTotal);
            }

            Assert.False(read.IsCompleted);
            Assert.Same(previousAssociation, meter.Association);
            Assert.Same(previousObject, Assert.Single(vm.Objects));

            if (cancel)
                vm.CancelOperationCommand.Execute(null);
            else
                channel.AllowLastBlock.TrySetResult();

            await read.WaitAsync(timeout);
            Assert.False(vm.IsTreeReadInProgress);
            Assert.Equal(1, channel.Gets);
            Assert.Equal(1, channel.NextBlocks);
            if (cancel || lastBlockNumber != 2)
            {
                Assert.Same(previousAssociation, meter.Association);
                Assert.Same(previousObject, Assert.Single(vm.Objects));
                if (cancel)
                    Assert.Contains("Чтение дерева отменено", vm.Status);
                else
                {
                    Assert.True(vm.HasStatusError);
                    Assert.Contains("block", vm.Status, StringComparison.OrdinalIgnoreCase);
                }
            }
            else
            {
                Assert.Equal(3, vm.Objects.Count);
                Assert.Equal(1, meter.SkippedDuplicateEntries);
                Assert.Contains("access_rights", Object(vm, Obis(1)).ObjectListError);
                Assert.True(meter.IsActive);
            }
        }
        finally
        {
            channel.AllowLastBlock.TrySetResult();
            await read.WaitAsync(timeout);
        }
    }

    [Theory]
    [InlineData(true, "Duplicate logical name")]
    [InlineData(false, "Inconsistent versions of class")]
    public async Task RefreshCatalogAsync_WithConflictingObjects_PreservesPreviousCatalog(bool duplicateObis, string message)
    {
        // Arrange
        var first = Entry(3, 0, Obis(0), 2);
        var conflicting = duplicateObis ? Entry(3, 0, Obis(0), 3) : Entry(3, 1, Obis(1), 2);
        var channel = new ObjectListChannel(DlmsValue.Array(first));
        var session = new DlmsClientSession(channel, new ClientSessionOptions());
        await session.AssociateAsync();
        await using var meter = CreateMeter(session, ignoreDuplicates: true);
        await meter.RefreshCatalogAsync();
        var previous = meter.Association;
        channel.ObjectList = DlmsValue.Array(first, conflicting);

        // Act
        var error = await Assert.ThrowsAsync<AssociationImportException>(() => meter.RefreshCatalogAsync());

        // Assert
        Assert.Contains(message, error.Message);
        Assert.Same(previous, meter.Association);
        Assert.True(meter.IsActive);
    }

    [Fact]
    public async Task LoadConfigurationAsync_LegacyCatalog_RecoversMetadataAndPreservesObservedTypes()
    {
        // Arrange
        await using var vm = CreateViewModel();

        // Act
        await LoadCatalogAsync(vm, LegacyCatalog);

        // Assert
        var savedScript = Object(vm, Obis(0));
        var savedScripts = Attribute(vm, Obis(0), 2);
        Assert.Equal("Script Table", savedScript.ClassName);
        Assert.Equal("scripts", savedScripts.Name);
        Assert.True(savedScripts.HasDeclaredType, "Loading an old catalog failed to recover missing metadata or changed saved values and permissions");
        Assert.Equal(DlmsType.Array, savedScripts.WriteType);
        Assert.True(savedScripts.CanRead, "Loading an old catalog failed to recover missing metadata or changed saved values and permissions");
        Assert.Equal("ReadOnly (код 1)", savedScripts.Access);
        Assert.Equal("Previously read", savedScripts.Value);
        Assert.Equal("execute", savedScript.Methods.Single().Name);
        Assert.Equal(DlmsType.UInt16, savedScript.Methods.Single().ArgumentType);
        var observed = Attribute(vm, Obis(1), 2);
        Assert.Equal("Script Table", Object(vm, Obis(1)).ClassName);
        Assert.Equal("scripts", observed.Name);
        Assert.False(observed.HasDeclaredType, "Loading an old catalog replaced an observed DLMS type");
        Assert.Equal(DlmsType.CompactArray, observed.WriteType);
    }

    public static IEnumerable<object[]> DlmsTypes =>
        Enum.GetValues<DlmsType>().Select(type => new object[] { type });

    private static MainViewModel CreateViewModel() =>
        new() { Host = "127.0.0.1", TcpPort = "4059", Framing = "Wrapper" };

    private static MeterConnection CreateMeter(DlmsClientSession session, bool ignoreDuplicates = false)
    {
        var options = new MeterConnectionOptions("test", 1, "Wrapper", 16, 1, null, false, 1,
            "0.0.40.0.0.255", ClientAuthentication.None, "", "UTF-8", 1, 1, 3600, 1024,
            LnAssociationOptions.SupportedConformance, ignoreDuplicates, new ProtocolLimits());
        return (MeterConnection)Activator.CreateInstance(typeof(MeterConnection),
            BindingFlags.Instance | BindingFlags.NonPublic, null,
            [session, ClientAuthentication.None, LogicalName.Parse(options.AssociationObis), TimeSpan.FromHours(1), options], null)!;
    }

    private static async Task LoadCatalogAsync(MainViewModel vm, string catalog)
    {
        await using var settings = new MemoryStream();
        await vm.SaveConfigurationAsync(settings);
        var json = JsonNode.Parse(settings.ToArray())!;
        json["catalog"] = JsonNode.Parse(catalog);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json.ToJsonString()));
        await vm.LoadConfigurationAsync(stream);
    }

    private static DlmsValue Entry(ushort classId, byte version, string obis, params sbyte[] indices) =>
        Entry(classId, version, obis, DlmsValue.Structure(AttributeAccessList(indices), DlmsValue.Array()));

    private static DlmsValue Entry(ushort classId, byte version, string obis, DlmsValue rights) => DlmsValue.Structure(
        DlmsValue.Number(DlmsType.UInt16, classId), DlmsValue.Number(DlmsType.UInt8, version),
        DlmsValue.Octets(LogicalName.Parse(obis).ToBytes()), rights);

    private static DlmsValue AttributeAccessList(params sbyte[] indices) =>
        DlmsValue.Array(indices.Select(index => DlmsValue.Structure(
            DlmsValue.Number(DlmsType.Int8, index), DlmsValue.Number(DlmsType.Enum, 1), DlmsValue.Null)).ToArray());

    private static void Import(MainViewModel vm, MeterConnection meter, params DlmsValue[] entries)
    {
        var imported = new EmclBuilder().CreateImporter().Import(DlmsValue.Array(entries), "test", "test", 1);
        typeof(MeterConnection).GetProperty(nameof(MeterConnection.Association))!.SetValue(meter, imported);
        PopulateObjects(vm, meter);
    }

    private static void PopulateObjects(MainViewModel vm, MeterConnection meter) =>
        typeof(MainViewModel).GetMethod("PopulateObjects", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, [meter]);

    private static MeterObjectViewModel Object(MainViewModel vm, string obis) =>
        vm.Objects.Single(obj => obj.Obis == obis);

    private static AttributeViewModel Attribute(MainViewModel vm, string obis, sbyte index) =>
        Object(vm, obis).Attributes.Single(attr => attr.Index == index);

    private static string Obis(int index) => $"0.0.10.0.{index}.255";

    private sealed class NoRequestsChannel : IApduChannel
    {
        public int Requests { get; private set; }
        public ValueTask SendAsync(ReadOnlyMemory<byte> apdu, CancellationToken cancellationToken = default)
        {
            Requests++;
            throw new Exception("Populating tree types must not send requests");
        }
        public ValueTask<ReadOnlyMemory<byte>?> ReceiveAsync(CancellationToken cancellationToken = default) =>
            new((ReadOnlyMemory<byte>?)null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ObjectListChannel(DlmsValue list, bool useBlocks = false,
        int firstBlockLength = 9, bool holdLastBlock = false, uint lastBlockNumber = 2) : IApduChannel
    {
        private readonly ApduCodec codec = new();
        private readonly Channel<ReadOnlyMemory<byte>> responses = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        private byte[] remainingBlock = [];
        public DlmsValue ObjectList { get; set; } = list;
        public int Gets { get; private set; }
        public int NextBlocks { get; private set; }
        public TaskCompletionSource LastBlockRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowLastBlock { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask SendAsync(ReadOnlyMemory<byte> apdu, CancellationToken cancellationToken = default)
        {
            var request = codec.Decode(new ReadOnlySequence<byte>(apdu)).Value;
            DlmsApdu reply;
            switch (request)
            {
                case AcseApdu { Kind: AcseKind.Aarq }:
                    reply = AcseApdu.Aare(codec.EncodeBytes(new InitiateResponse(null, DlmsNegotiation.Version6,
                        (uint)(LnAssociationOptions.SupportedConformance & ~DlmsConformance.PriorityManagement), 1024)));
                    break;
                case LnRequest ln when ln.Operation.Kind == CosemOperationKind.Read &&
                    ln.Operation.ClassId == CosemClassIds.AssociationLn:
                    Gets++;
                    if (!useBlocks)
                    {
                        reply = new LnResponse(ln.Operation.Kind, ln.InvokeIdAndPriority, OperationResult.Ok(ObjectList));
                        break;
                    }
                    var bytes = new AxdrCodec().EncodeBytes(ObjectList);
                    remainingBlock = bytes[firstBlockLength..];
                    reply = new GetBlockResponse(ln.InvokeIdAndPriority, false, 1, [.. bytes.AsSpan(0, firstBlockLength)]);
                    break;
                case GetNextRequest next when next.BlockNumber == 1:
                    NextBlocks++;
                    LastBlockRequested.TrySetResult();
                    if (holdLastBlock)
                        await AllowLastBlock.Task.WaitAsync(cancellationToken);
                    reply = new GetBlockResponse(next.InvokeIdAndPriority, true, lastBlockNumber, [.. remainingBlock]);
                    break;
                case LnRequest ln when ln.Operation.Kind == CosemOperationKind.Read:
                    reply = new LnResponse(ln.Operation.Kind, ln.InvokeIdAndPriority,
                        OperationResult.Ok(DlmsValue.Number(DlmsType.UInt16, 42)));
                    break;
                case AcseApdu { Kind: AcseKind.Rlrq }:
                    reply = AcseApdu.Release(response: true);
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected catalog-test request: {request}");
            }
            await responses.Writer.WriteAsync(codec.EncodeBytes(reply), cancellationToken);
        }

        public async ValueTask<ReadOnlyMemory<byte>?> ReceiveAsync(CancellationToken cancellationToken = default) =>
            await responses.Reader.ReadAsync(cancellationToken);

        public ValueTask DisposeAsync()
        {
            responses.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
