using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using EMCL.Client.Association;
using EMCL.Client.Sessions;
using EMCL.Composition;
using EMCL.Core.Codecs;
using EMCL.Core.Objects;
using EMCL.Core.Operations;
using EMCL.Core.Values;
using EMCL.Protocol.Acse;
using EMCL.Protocol.Apdu;
using EMCL.Protocol.Axdr;
using EMCL.Transport.Channels;
using EMCLDesktop.Services;
using EMCLDesktop.ViewModels;
using Xunit;

namespace EMCLDesktop.Tests;

public class CancellationTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task AddTemplate_FromConnectedTemplate_OpensEditableCopyAndKeepsOriginalSession()
    {
        await using var workspace = new ConnectionWorkspaceViewModel();
        var source = workspace.SelectedSession;
        source.Host = "meter.test";
        source.TcpPort = "4059";
        source.SelectedConfiguration = "Исходный счётчик";
        source.ConfigurationName = source.SelectedConfiguration;
        source.IsTemplateEditorOpen = true;
        var (_, channel) = await CreateConnectedViewModelAsync("idle", source);
        var tile = Assert.Single(workspace.ActiveConnections);

        await workspace.AddTemplateCommand.ExecuteAsync(null).WaitAsync(Deadline);

        var editor = workspace.SelectedSession;
        Assert.NotSame(source, editor);
        Assert.True(editor.IsConnectionSettingsTab && editor.IsTemplateEditorOpen && editor.IsNewTemplate);
        Assert.True(editor.CanEditConnectionSettings);
        Assert.False(editor.IsConnected);
        Assert.Null(editor.SelectedConfiguration);
        Assert.Empty(editor.ConfigurationName);
        Assert.Equal(source.Host, editor.Host);
        var originalObject = Assert.Single(source.Objects);
        var copiedObject = Assert.Single(editor.Objects);
        Assert.Equal(originalObject.Obis, copiedObject.Obis);
        Assert.NotSame(originalObject, copiedObject);
        Assert.True(source.IsConnected);
        Assert.False(channel.Disposed);
        Assert.False(source.IsNewTemplate);
        Assert.Equal("Исходный счётчик", source.SelectedConfiguration);
        Assert.Same(tile, Assert.Single(workspace.ActiveConnections));
        Assert.False(tile.IsSelected);

        editor.Host = "new.test";
        Assert.True(await workspace.OpenTemplateAsync("Исходный счётчик"));
        Assert.Same(source, workspace.SelectedSession);
        Assert.Equal("meter.test", source.Host);
        Assert.Same(editor, workspace.OpenNewConnection());
        Assert.Equal("new.test", editor.Host);
    }

    [Fact]
    public async Task AddTemplate_WithoutConnection_UsesCurrentUnconfiguredEditor()
    {
        await using var workspace = new ConnectionWorkspaceViewModel();
        var editor = workspace.SelectedSession;

        await workspace.AddTemplateCommand.ExecuteAsync(null).WaitAsync(Deadline);

        Assert.Same(editor, workspace.SelectedSession);
        Assert.True(editor.IsNewTemplate && editor.IsTemplateEditorOpen && editor.CanEditConnectionSettings);
        Assert.Empty(workspace.ActiveConnections);
    }

    [Fact]
    public async Task SwitchingConnections_KeepsIndependentSessionsAndRunningOperations()
    {
        await using var workspace = new ConnectionWorkspaceViewModel();
        var first = workspace.SelectedSession;
        first.SelectedConfiguration = "Первый счётчик";
        var (_, firstChannel) = await CreateConnectedViewModelAsync("attribute", first);
        var firstTile = Assert.Single(workspace.ActiveConnections);
        var firstObject = Assert.Single(first.Objects);

        using var configuration = new MemoryStream("""
            { "channel": { "connection": { "kind": "Tcp", "host": "second.test", "tcpPort": 4059 } } }
            """u8.ToArray());
        await workspace.ImportConfigurationAsync(configuration);
        var second = workspace.SelectedSession;
        Assert.NotSame(first, second);
        Assert.Equal("second.test", second.Host);
        Assert.False(firstTile.IsSelected);
        Assert.True(first.IsConnected);
        Assert.False(firstChannel.Disposed);

        var (_, secondChannel) = await CreateConnectedViewModelAsync("idle", second);
        var secondTile = workspace.ActiveConnections.Single(tile => tile != firstTile);
        Assert.True(secondTile.IsSelected);

        Assert.True(await workspace.OpenTemplateAsync("Первый счётчик"));
        Assert.Same(first, workspace.SelectedSession);
        Assert.Same(firstObject, Assert.Single(first.Objects));
        Assert.True(firstTile.IsSelected);
        Assert.False(secondTile.IsSelected);
        var reading = StartMeterOperation(first, "attribute");
        await firstChannel.Waiting.Task.WaitAsync(Deadline);

        workspace.SelectConnection(secondTile);
        Assert.Same(second, workspace.SelectedSession);
        Assert.False(workspace.CanApplyUpdate);
        Assert.False(reading.IsCompleted);
        Assert.True(first.IsConnected);

        await second.ToggleConnectionCommand.ExecuteAsync(null).WaitAsync(Deadline);
        Assert.True(secondChannel.Disposed);
        Assert.Same(firstTile, Assert.Single(workspace.ActiveConnections));
        Assert.False(firstChannel.Disposed);
        workspace.SelectConnection(firstTile);
        Assert.True(firstTile.IsSelected);

        await workspace.DisposeAsync().AsTask().WaitAsync(Deadline);
        await reading.WaitAsync(Deadline);
        Assert.True(firstChannel.Disposed);
    }

    [Fact]
    public async Task WorkspaceTabs_SharedMeterKeepsIndependentObjectsAndReadAfterClosingBothTabs()
    {
        await using var workspace = new ConnectionWorkspaceViewModel();
        using var tabs = new WorkspaceTabs(workspace);
        var (meter, channel) = await CreateConnectedViewModelAsync("attribute", workspace.SelectedSession);
        var connection = Assert.Single(workspace.ActiveConnections);
        tabs.OpenMeter(connection);
        var first = tabs.SelectedTab!;
        tabs.Rename(first, "Показания");
        var original = Assert.Single(meter.Objects);
        var other = new MeterObjectViewModel(LogicalName.Parse("1.0.99.2.0.255"), 7, 1, "Profile Generic");
        meter.Objects.Add(other);
        var attribute = original.Attributes.Single(item => item.Index == 4);
        var reading = meter.ReadAttributeAsync(attribute);
        await channel.Waiting.Task.WaitAsync(Deadline);

        tabs.NewTab();
        var second = tabs.SelectedTab!;
        Assert.Equal(0, second.Section);
        Assert.Equal(first.State.MeterId, second.State.MeterId);
        meter.SelectedObject = other;
        tabs.Select(first);
        Assert.Same(original, meter.SelectedObject);
        tabs.Close(first);
        Assert.Same(other, meter.SelectedObject);
        tabs.Close(second);
        Assert.False(channel.Disposed);
        Assert.Same(connection, Assert.Single(workspace.ActiveConnections));
        channel.CompleteRead(DlmsValue.Number(DlmsType.UInt32, 123));
        await reading.WaitAsync(Deadline);
        tabs.OpenMeter(connection);
        Assert.Same(meter, workspace.SelectedSession);
        Assert.Equal(123UL, attribute.LastReadValue!.AsUInt64());
        Assert.Equal(1, channel.Gets);
    }

    [Fact]
    public async Task WorkspaceTabs_InspectorAndComparisonRemainLocalToEachTab()
    {
        await using var workspace = new ConnectionWorkspaceViewModel();
        using var tabs = new WorkspaceTabs(workspace);
        var (meter, _) = await CreateConnectedViewModelAsync("idle", workspace.SelectedSession);
        var connection = Assert.Single(workspace.ActiveConnections);
        tabs.OpenMeter(connection);
        tabs.Navigate(1);
        var first = tabs.SelectedTab!;
        first.Inspector.InputText = "RX: C4 01 C1 00 12 08 FD";
        tabs.NewInspector();
        var second = tabs.SelectedTab!;
        Assert.NotSame(first.Inspector, second.Inspector);
        Assert.Empty(second.Inspector.InputText);
        Assert.False(first.Inspector.IsActive);
        Assert.True(second.Inspector.IsActive);
        tabs.Navigate(5);
        second.Comparison.LeftText = "TX: C0 01 C1";
        tabs.OpenMeter(connection);
        Assert.Same(second, tabs.SelectedTab);
        Assert.Equal(0, second.Section);
        tabs.Navigate(5);
        Assert.Equal("TX: C0 01 C1", second.Comparison.LeftText);
        tabs.Close(second);
        Assert.True(first.Inspector.IsActive);
        Assert.Equal("RX: C4 01 C1 00 12 08 FD", first.Inspector.InputText);
        Assert.True(meter.IsConnected);
    }

    [Fact]
    public async Task ReleasingLastTabDuringRead_KeepsChannelAndOriginalReadTarget()
    {
        await using var workspace = new ConnectionWorkspaceViewModel();
        var (meter, channel) = await CreateConnectedViewModelAsync("attribute", workspace.SelectedSession);
        var original = Assert.Single(meter.Objects);
        var attribute = original.Attributes.Single(item => item.Index == 4);
        var other = new MeterObjectViewModel(LogicalName.Parse("1.0.99.2.0.255"), 7, 1, "Profile Generic");
        meter.Objects.Add(other);
        var reading = meter.ReadAttributeAsync(attribute);
        await channel.Waiting.Task.WaitAsync(Deadline);

        meter.SelectedObject = other;
        workspace.ActivateSession(workspace.CreateDraft());
        workspace.ReleaseDraft(meter);
        Assert.False(channel.Disposed);
        Assert.Same(meter, Assert.Single(workspace.ActiveConnections).Session);
        Assert.Same(meter, workspace.FindSession(meter.ConnectionId));

        channel.CompleteRead(DlmsValue.Number(DlmsType.UInt32, 123));
        await reading.WaitAsync(Deadline);
        workspace.ActivateSession(meter);
        Assert.Same(other, meter.SelectedObject);
        Assert.Equal(123UL, attribute.LastReadValue!.AsUInt64());
        Assert.Equal(1, channel.Gets);
        Assert.True(meter.IsConnected);
    }

    [Fact]
    public async Task DisconnectFromSidebar_KeepsSessionAvailableToTabs()
    {
        await using var workspace = new ConnectionWorkspaceViewModel();
        var (meter, channel) = await CreateConnectedViewModelAsync("idle", workspace.SelectedSession);
        var original = meter.SelectedObject;
        workspace.ActivateSession(workspace.CreateDraft());
        await workspace.CloseConnectionAsync(Assert.Single(workspace.ActiveConnections)).WaitAsync(Deadline);

        Assert.Empty(workspace.ActiveConnections);
        Assert.True(channel.Disposed);
        Assert.False(meter.IsConnected);
        Assert.Same(meter, workspace.FindSession(meter.ConnectionId));
        workspace.ActivateSession(meter);
        Assert.Same(original, meter.SelectedObject);
    }

    [Fact]
    public async Task ImportConfiguration_LeavesPreviousDraftIntact()
    {
        await using var workspace = new ConnectionWorkspaceViewModel();
        var original = workspace.SelectedSession;
        original.Host = "first.test";
        original.SelectedTabIndex = 5;
        using var configuration = new MemoryStream("""
            { "channel": { "connection": { "kind": "Tcp", "host": "second.test", "tcpPort": 4059 } } }
            """u8.ToArray());
        await workspace.ImportConfigurationAsync(configuration);

        Assert.Equal("second.test", workspace.SelectedSession.Host);
        Assert.NotSame(original, workspace.SelectedSession);
        workspace.ActivateSession(original);
        Assert.Equal(5, original.SelectedTabIndex);
        Assert.Equal("first.test", original.Host);
    }

    [Fact]
    public async Task OpenNewConnection_WhileConnecting_UsesIndependentDraft()
    {
        await using var workspace = new ConnectionWorkspaceViewModel();
        var first = workspace.SelectedSession;
        first.Host = "first.test";
        first.IsBusy = true;
        first.IsConnecting = true;

        var second = workspace.OpenNewConnection();
        second.Host = "second.test";

        Assert.NotSame(first, second);
        Assert.Same(second, workspace.SelectedSession);
        Assert.Same(first.SavedConfigurations, second.SavedConfigurations);
        Assert.True(second.CanEditConnectionSettings);
        Assert.True(first.IsConnecting);
        Assert.Equal("first.test", first.Host);
        Assert.False(workspace.CanApplyUpdate);
    }

    [Fact]
    public async Task FailedConnection_StaysInSidebarUntilClosed()
    {
        using var deadline = new CancellationTokenSource(Deadline);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var workspace = new ConnectionWorkspaceViewModel();
        var session = workspace.SelectedSession;
        session.Host = IPAddress.Loopback.ToString();
        session.TcpPort = ((IPEndPoint)listener.LocalEndpoint).Port.ToString();
        session.Framing = "Wrapper";
        session.Authentication = "None";

        var connecting = session.ToggleConnectionCommand.ExecuteAsync(null);
        using (var peer = await listener.AcceptTcpClientAsync(deadline.Token))
        {
            var connectingTile = Assert.Single(workspace.ActiveConnections);
            Assert.True(connectingTile.IsConnecting);
            Assert.False(connectingTile.HasConnectionError);
        }
        await connecting.WaitAsync(deadline.Token);

        var failedTile = Assert.Single(workspace.ActiveConnections);
        Assert.False(session.IsConnected);
        Assert.True(failedTile.HasConnectionError);
        Assert.Contains("Ошибка подключения", failedTile.Description);

        var draft = workspace.OpenNewConnection();
        Assert.NotSame(session, draft);
        Assert.Same(failedTile, Assert.Single(workspace.ActiveConnections));
        workspace.SelectConnection(failedTile);
        Assert.Same(session, workspace.SelectedSession);
        Assert.True(session.IsConnectionSettingsTab);

        session.TcpPort = "invalid";
        await session.ToggleConnectionCommand.ExecuteAsync(null).WaitAsync(deadline.Token);
        Assert.Same(failedTile, Assert.Single(workspace.ActiveConnections));
        Assert.True(failedTile.HasConnectionError);

        await workspace.CloseConnectionAsync(failedTile).WaitAsync(deadline.Token);
        Assert.Empty(workspace.ActiveConnections);
        Assert.Same(draft, workspace.SelectedSession);
    }

    [Fact]
    public async Task ConnectTemplates_CountsConnectedMeterAndSummarizesFailures()
    {
        await using var workspace = new ConnectionWorkspaceViewModel();
        var first = workspace.SelectedSession;
        first.SelectedConfiguration = "Первый счётчик";
        var (_, channel) = await CreateConnectedViewModelAsync("idle", first);

        var status = await workspace.ConnectTemplatesAsync([first.SelectedConfiguration, "ошибка/1", "ошибка/2"])
            .WaitAsync(Deadline);

        Assert.Equal("Подключено: 1/3 счётчиков.", status);
        Assert.Same(first, workspace.SelectedSession);
        Assert.Single(workspace.ActiveConnections);
        Assert.True(first.IsConnected);
        Assert.False(channel.Disposed);
        Assert.True(workspace.CanApplyUpdate);
    }

    [Fact]
    public async Task ConnectTemplates_StartsBothAttemptsBeforeEitherFinishes()
    {
        using var deadline = new CancellationTokenSource(Deadline);
        using var firstListener = new TcpListener(IPAddress.Loopback, 0);
        using var secondListener = new TcpListener(IPAddress.Loopback, 0);
        firstListener.Start();
        secondListener.Start();
        await using var workspace = new ConnectionWorkspaceViewModel();
        var first = workspace.SelectedSession;
        first.IsBusy = true;
        var second = workspace.OpenNewConnection();
        first.IsBusy = false;
        Configure(first, "Первый", firstListener);
        Configure(second, "Второй", secondListener);

        var work = workspace.ConnectTemplatesAsync(["Первый", "Второй"]);
        using var firstPeer = await firstListener.AcceptTcpClientAsync(deadline.Token);
        using var secondPeer = await secondListener.AcceptTcpClientAsync(deadline.Token);

        Assert.False(work.IsCompleted);
        Assert.All(workspace.ActiveConnections, tile => Assert.True(tile.IsConnecting));
        var firstTile = workspace.ActiveConnections.Single(tile => tile.Name == "Первый");
        workspace.SelectConnection(firstTile);
        Assert.Same(first, workspace.SelectedSession);
        Assert.True(first.IsConnectionSettingsTab);
        var firstFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.IsOperationInProgress) && !first.IsOperationInProgress)
                firstFinished.TrySetResult();
        };
        first.CancelConnectionCommand.Execute(null);
        await firstFinished.Task.WaitAsync(deadline.Token);
        Assert.Equal("Подключение отменено.", first.Status);
        Assert.True(second.IsConnecting);
        second.CancelConnectionCommand.Execute(null);
        var status = await work.WaitAsync(deadline.Token);

        Assert.Equal("Подключение отменено.", second.Status);
        Assert.Equal("Подключено: 0/2 счётчиков.", status);
        Assert.Empty(workspace.ActiveConnections);

        static void Configure(MainViewModel session, string name, TcpListener listener)
        {
            session.SelectedConfiguration = name;
            session.Host = IPAddress.Loopback.ToString();
            session.TcpPort = ((IPEndPoint)listener.LocalEndpoint).Port.ToString();
            session.Framing = "Wrapper";
            session.Authentication = "None";
        }
    }

    [Fact]
    public async Task ClosingWorkspace_ClosesAllActiveSessionsAndDiscardsTiles()
    {
        await using var workspace = new ConnectionWorkspaceViewModel();
        var (_, first) = await CreateConnectedViewModelAsync("idle", workspace.SelectedSession);
        var (_, second) = await CreateConnectedViewModelAsync("idle", workspace.OpenNewConnection());
        Assert.Equal(2, workspace.ActiveConnections.Count);

        await workspace.DisposeAsync().AsTask().WaitAsync(Deadline);

        Assert.True(first.Disposed && second.Disposed);
        Assert.Empty(workspace.ActiveConnections);
    }

    [Fact]
    public async Task ApplyingUpdate_SnapshotsEachSessionAndRemembersWhichOneWasSelected()
    {
        await using var workspace = new ConnectionWorkspaceViewModel();
        var first = workspace.SelectedSession;
        first.Host = "first.test";
        first.TcpPort = "4059";
        var (_, firstChannel) = await CreateConnectedViewModelAsync("idle", first);
        var second = workspace.OpenNewConnection();
        second.Host = "second.test";
        second.TcpPort = "4059";
        var (_, secondChannel) = await CreateConnectedViewModelAsync("idle", second);
        workspace.SelectConnection(workspace.ActiveConnections[0]);

        var updater = new DesktopUpdateTests.TestUpdater();
        var apply = typeof(DesktopUpdates).GetMethod(nameof(DesktopUpdates.ApplyAsync),
            BindingFlags.Static | BindingFlags.NonPublic, [typeof(IDesktopUpdates), typeof(ConnectionWorkspaceViewModel)])!;
        await ((Task)apply.Invoke(null, [updater, workspace])!).WaitAsync(Deadline);
        Assert.True(firstChannel.Disposed && secondChannel.Disposed);
        Assert.Empty(workspace.ActiveConnections);

        var args = Assert.IsType<string[]>(updater.RestartArgs);
        var path = args[1];
        try
        {
            Assert.Equal("workspace", args[2]);
            var snapshots = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsArray();
            Assert.Equal(2, snapshots.Count);
            Assert.True(snapshots[0]!["IsSelected"]!.GetValue<bool>());
            Assert.False(snapshots[1]!["IsSelected"]!.GetValue<bool>());
            foreach (var snapshot in snapshots)
            {
                Assert.True(snapshot!["Reconnect"]!.GetValue<bool>());
                snapshot["Reconnect"] = false;
            }
            using var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(snapshots));
            await using var restored = new ConnectionWorkspaceViewModel();
            var restore = typeof(DesktopUpdates).GetMethod("RestoreWorkspaceAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
            await ((Task)restore.Invoke(null, [stream, restored])!).WaitAsync(Deadline);
            Assert.Equal(first.Host, restored.SelectedSession.Host);
            Assert.Equal(first.Objects.Single().Obis, restored.SelectedSession.Objects.Single().Obis);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("attribute")]
    [InlineData("attributes")]
    [InlineData("tree")]
    [InlineData("write")]
    [InlineData("readback")]
    [InlineData("invoke")]
    [InlineData("disconnect")]
    public async Task CancelOperationCommand_PendingMeterOperation_DisablesCancellationAndReleasesSession(string mode)
    {
        // Arrange
        var (vm, channel) = await CreateConnectedViewModelAsync(mode);
        await using var viewModel = vm;
        var work = StartMeterOperation(vm, mode);
        await channel.Waiting.Task.WaitAsync(Deadline);

        // Act
        bool wasInProgress = vm.IsOperationInProgress;
        bool wasCancelable = vm.CancelOperationCommand.CanExecute(null);
        vm.CancelOperationCommand.Execute(null);
        bool remainsCancelable = vm.CancelOperationCommand.CanExecute(null);
        await work.WaitAsync(Deadline);

        // Assert
        Assert.True(wasInProgress);
        Assert.True(wasCancelable);
        Assert.False(remainsCancelable);
        Assert.True(!vm.IsBusy && !vm.IsReading && !vm.IsOperationInProgress && !vm.IsTreeReadInProgress &&
            !vm.IsProfileReadInProgress && vm.CanEditConfiguration && vm.CanSelectObjects,
            $"{mode}: progress or UI locks remained after cancellation");
        Assert.True(!vm.IsConnected && channel.Disposed, $"{mode}: an interrupted exchange was reused or its transport leaked");
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("attribute")]
    [InlineData("attributes")]
    [InlineData("tree")]
    public async Task CancelOperationCommand_PendingRead_ReportsCancellationAndStopsRequests(string mode)
    {
        // Arrange
        var (vm, channel) = await CreateConnectedViewModelAsync(mode);
        await using var viewModel = vm;
        var work = StartMeterOperation(vm, mode);
        await channel.Waiting.Task.WaitAsync(Deadline);

        // Act
        vm.CancelOperationCommand.Execute(null);
        await work.WaitAsync(Deadline);

        // Assert
        Assert.True(!vm.HasStatusError && vm.Status.Contains("отменено") && !vm.Status.Contains("потеряно"),
            $"{mode}: user cancellation was reported as a connection error");
        Assert.True(channel.Gets == 1 && channel.NextBlocks <= 1, $"{mode}: read requests continued after cancellation");
    }

    [Fact]
    public async Task CancelOperationCommand_PartialProfile_DoesNotPublishIncompleteTable()
    {
        // Arrange
        const string mode = "profile";
        var (vm, channel) = await CreateConnectedViewModelAsync(mode);
        await using var viewModel = vm;
        var work = StartMeterOperation(vm, mode);
        await channel.Waiting.Task.WaitAsync(Deadline);
        var obj = vm.Objects.Single();

        // Act
        vm.CancelOperationCommand.Execute(null);
        await work.WaitAsync(Deadline);

        // Assert
        Assert.Null(obj.ProfileTable);
        Assert.Contains("отменено", obj.ProfileTableStatus);
    }

    [Fact]
    public async Task CancelOperationCommand_GroupedRead_PreservesCompletedAndUnreadAttributes()
    {
        // Arrange
        const string mode = "attributes";
        var (vm, channel) = await CreateConnectedViewModelAsync(mode);
        await using var viewModel = vm;
        var work = StartMeterOperation(vm, mode);
        await channel.Waiting.Task.WaitAsync(Deadline);
        var obj = vm.Objects.Single();
        var later = obj.Attributes.Single(item => item.Index == 4);

        // Act
        vm.CancelOperationCommand.Execute(null);
        await work.WaitAsync(Deadline);

        // Assert
        Assert.True(obj.Attributes.Single(item => item.Index == 1).Value == obj.Obis, "Canceling grouped reads discarded completed attributes or read later attributes");
        Assert.Equal("Не считано", later.Value);
        Assert.Contains("1 из 3", vm.Status);
    }

    [Fact]
    public async Task CancelOperationCommand_PendingCatalogRead_PreservesPreviousObjects()
    {
        // Arrange
        const string mode = "tree";
        var (vm, channel) = await CreateConnectedViewModelAsync(mode);
        await using var viewModel = vm;
        var work = StartMeterOperation(vm, mode);
        await channel.Waiting.Task.WaitAsync(Deadline);
        var obj = vm.Objects.Single();

        // Act
        vm.CancelOperationCommand.Execute(null);
        await work.WaitAsync(Deadline);

        // Assert
        Assert.True(vm.Objects.Single() == obj, "Canceled tree reading discarded the previous catalog");
    }

    [Fact]
    public async Task CancelOperationCommand_SetAwaitingReply_ReportsUnconfirmedWriteWithoutRetry()
    {
        // Arrange
        const string mode = "write";
        var (vm, channel) = await CreateConnectedViewModelAsync(mode);
        await using var viewModel = vm;
        var work = StartMeterOperation(vm, mode);
        await channel.Waiting.Task.WaitAsync(Deadline);
        var attribute = vm.Objects.Single().Attributes.Single(item => item.Index == 2);

        // Act
        vm.CancelOperationCommand.Execute(null);
        await work.WaitAsync(Deadline);

        // Assert
        Assert.True(vm.HasStatusError, "Canceling a sent SET retried the write or claimed it was not applied");
        Assert.Contains("не подтверждена", attribute.WriteStatus);
        Assert.Equal(1, channel.Writes);
        Assert.Equal(0, channel.Gets);
    }

    [Fact]
    public async Task CancelOperationCommand_ReadbackAfterConfirmedSet_PreservesWriteConfirmation()
    {
        // Arrange
        const string mode = "readback";
        var (vm, channel) = await CreateConnectedViewModelAsync(mode);
        await using var viewModel = vm;
        var work = StartMeterOperation(vm, mode);
        await channel.Waiting.Task.WaitAsync(Deadline);
        var attribute = vm.Objects.Single().Attributes.Single(item => item.Index == 2);

        // Act
        vm.CancelOperationCommand.Execute(null);
        await work.WaitAsync(Deadline);

        // Assert
        Assert.False(vm.HasStatusError, "Canceling read-back hid an already confirmed SET or retried it");
        Assert.Equal("Запись подтверждена. Перечитывание отменено.", attribute.WriteStatus);
        Assert.Equal(1, channel.Writes);
    }

    [Fact]
    public async Task CancelOperationCommand_ActionAwaitingReply_ReportsUnconfirmedInvocationWithoutRetry()
    {
        // Arrange
        const string mode = "invoke";
        var (vm, channel) = await CreateConnectedViewModelAsync(mode);
        await using var viewModel = vm;
        var work = StartMeterOperation(vm, mode);
        await channel.Waiting.Task.WaitAsync(Deadline);
        var method = vm.Objects.Single().Methods.Single();

        // Act
        vm.CancelOperationCommand.Execute(null);
        await work.WaitAsync(Deadline);

        // Assert
        Assert.True(vm.HasStatusError, "Canceling an attempted ACTION claimed it was not executed or retried it");
        Assert.Contains("не подтверждён", method.InvokeStatus);
        Assert.Equal(1, channel.Actions);
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("attribute")]
    [InlineData("attributes")]
    [InlineData("tree")]
    [InlineData("write")]
    [InlineData("readback")]
    [InlineData("invoke")]
    [InlineData("disconnect")]
    public async Task SaveConfigurationAsync_AfterMeterOperationCancellation_StartsNormally(string mode)
    {
        // Arrange
        var (vm, channel) = await CreateConnectedViewModelAsync(mode);
        await using var viewModel = vm;
        var work = StartMeterOperation(vm, mode);
        await channel.Waiting.Task.WaitAsync(Deadline);
        vm.CancelOperationCommand.Execute(null);
        await work.WaitAsync(Deadline);

        // Act
        await using var nextSave = new MemoryStream();
        await vm.SaveConfigurationAsync(nextSave);

        // Assert
        Assert.True(nextSave.Length > 0 && !vm.HasStatusError && !vm.IsOperationInProgress,
            $"{mode}: canceling one operation canceled later operations as well");
    }

    [Theory]
    [InlineData("load")]
    [InlineData("save")]
    [InlineData("trace")]
    public async Task CancelOperationCommand_BlockedFileOperation_ReleasesBusyStateWithoutError(string mode)
    {
        // Arrange
        await using var vm = CreateViewModel();
        await using var blocked = new WaitingStream();
        var work = StartFileOperation(vm, blocked, mode);
        await blocked.Waiting.Task.WaitAsync(Deadline);

        // Act
        bool wasCancelable = vm.CancelOperationCommand.CanExecute(null);
        vm.CancelOperationCommand.Execute(null);
        await work.WaitAsync(Deadline);

        // Assert
        Assert.True(wasCancelable);
        Assert.True(!vm.IsBusy && !vm.IsOperationInProgress && !vm.HasStatusError && vm.Status.Contains("отменен"),
            $"{mode}: file cancellation left an error or a busy state");
    }

    [Theory]
    [InlineData("load")]
    [InlineData("save")]
    [InlineData("trace")]
    public async Task LoadConfigurationAsync_AfterFileOperationCancellation_LoadsNormally(string mode)
    {
        // Arrange
        await using var vm = CreateViewModel();
        await using var source = new MemoryStream();
        await vm.SaveConfigurationAsync(source);
        source.Position = 0;
        await using var blocked = new WaitingStream();
        var work = StartFileOperation(vm, blocked, mode);
        await blocked.Waiting.Task.WaitAsync(Deadline);
        vm.CancelOperationCommand.Execute(null);
        await work.WaitAsync(Deadline);

        // Act
        await vm.LoadConfigurationAsync(source);

        // Assert
        Assert.True(!vm.HasStatusError && vm.Host == "127.0.0.1", $"{mode}: configuration could not be loaded after cancellation");
    }

    [Fact]
    public async Task AnalyzeTextCancelCommand_PendingAnalysis_StopsAndKeepsPreviousPacket()
    {
        // Arrange
        using var inspector = new PacketInspectorViewModel(new DiagnosticTrace()) { SourceIndex = 1, InputText = "RX: C4 01 C1 00 12 08 FD" };
        await inspector.AnalyzeTextCommand.ExecuteAsync(null);
        var prior = inspector.Packets.Single();
        inspector.InputText = string.Concat(Enumerable.Repeat("unrelated line\n", 200000));
        var analyzing = inspector.AnalyzeTextCommand.ExecuteAsync(null);

        // Act
        inspector.AnalyzeTextCancelCommand.Execute(null);
        await analyzing.WaitAsync(Deadline);

        // Assert
        Assert.False(inspector.IsAnalyzing, "Canceling log analysis discarded the previous result or left analysis running");
        Assert.Contains("отменён", inspector.AnalysisStatus);
        Assert.True(inspector.Packets.Single() == prior, "Canceling log analysis discarded the previous result or left analysis running");
    }

    [Fact]
    public async Task AnalyzeTextCommand_AfterCanceledAnalysis_CanAnalyzeAgain()
    {
        // Arrange
        using var inspector = new PacketInspectorViewModel(new DiagnosticTrace()) { SourceIndex = 1, InputText = "RX: C4 01 C1 00 12 08 FD" };
        inspector.InputText = string.Concat(Enumerable.Repeat("unrelated line\n", 200000));
        var analyzing = inspector.AnalyzeTextCommand.ExecuteAsync(null);
        inspector.AnalyzeTextCancelCommand.Execute(null);
        await analyzing.WaitAsync(Deadline);
        inspector.InputText = "RX: C4 01 C1 00 12 08 FD";

        // Act
        await inspector.AnalyzeTextCommand.ExecuteAsync(null);

        // Assert
        Assert.False(inspector.IsAnalyzing, "Log analysis could not restart after cancellation");
        Assert.DoesNotContain("отменён", inspector.AnalysisStatus);
    }

    private static async Task<(MainViewModel ViewModel, WaitingMeterChannel Channel)> CreateConnectedViewModelAsync(string mode,
        MainViewModel? workspaceSession = null)
    {
        var channel = new WaitingMeterChannel(mode);
        var session = new DlmsClientSession(channel, new ClientSessionOptions
        {
            RequestTimeout = TimeSpan.FromSeconds(30),
            Association = new LnAssociationOptions { Authentication = ClientAuthentication.None }
        });
        await session.AssociateAsync();
        var options = new MeterConnectionOptions("test", 1, "Wrapper", 16, 1, null, false, 1,
            "0.0.40.0.0.255", ClientAuthentication.None, "", "UTF-8", 1, 30, 3600, 1024,
            LnAssociationOptions.SupportedConformance, false, new ProtocolLimits());
        var meter = new MeterConnection(session, ClientAuthentication.None, LogicalName.Parse(options.AssociationObis),
            TimeSpan.FromHours(1), options);
        var imported = new EmclBuilder().CreateImporter().Import(DlmsValue.Array(DlmsValue.Structure(
            DlmsValue.Number(DlmsType.UInt16, 7), DlmsValue.Number(DlmsType.UInt8, 1),
            DlmsValue.Octets([1, 0, 99, 1, 0, 255]), DlmsValue.Structure(DlmsValue.Array(
                DlmsValue.Structure(DlmsValue.Number(DlmsType.Int8, 2), DlmsValue.Number(DlmsType.Enum, 3), DlmsValue.Null)),
                DlmsValue.Array(DlmsValue.Structure(DlmsValue.Number(DlmsType.Int8, 1), DlmsValue.Number(DlmsType.Enum, 1)))))),
            "test", "test", 1);
        typeof(MeterConnection).GetProperty(nameof(MeterConnection.Association))!.SetValue(meter, imported);
        var vm = workspaceSession ?? CreateViewModel();
        typeof(MainViewModel).GetField("connection", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, meter);
        if (workspaceSession is not null)
        {
            var tile = (ActiveConnectionViewModel)Activator.CreateInstance(typeof(ActiveConnectionViewModel),
                BindingFlags.Instance | BindingFlags.NonPublic, null, [vm, options.Endpoint], null)!;
            typeof(MainViewModel).GetProperty(nameof(MainViewModel.ActiveConnection))!.SetValue(vm, tile);
        }
        vm.IsConnected = true;
        var obj = new MeterObjectViewModel(LogicalName.Parse("1.0.99.1.0.255"), 7, 1, "Profile Generic")
            { ProfileCaptureObjects = DlmsValue.Array() };
        var attribute = new AttributeViewModel(2, "buffer", null, "", true)
            { WriteType = DlmsType.UInt16, WriteText = "77", Value = "Previously read" };
        var later = new AttributeViewModel(4, "capture_period", "UInt32", "", true);
        obj.Attributes.Add(new AttributeViewModel(1, "logical_name", "OctetString", "", true));
        obj.Attributes.Add(attribute);
        obj.Attributes.Add(later);
        obj.Methods.Add(new MethodViewModel(1, "reset", null, ""));
        vm.Objects.Add(obj);
        vm.SelectedObject = obj;
        return (vm, channel);
    }

    private static MainViewModel CreateViewModel() =>
        new() { Host = "127.0.0.1", TcpPort = "4059", Framing = "Wrapper" };

    private static Task StartMeterOperation(MainViewModel vm, string mode)
    {
        var obj = vm.Objects.Single();
        return mode switch
        {
            "profile" => vm.ReadProfileAsync(obj),
            "attribute" => vm.ReadAttributeAsync(obj.Attributes.Single(item => item.Index == 4)),
            "attributes" => vm.ReadSelectedObjectCommand.ExecuteAsync(null),
            "tree" => vm.ReadTreeCommand.ExecuteAsync(null),
            "write" or "readback" => vm.WriteAttributeAsync(obj.Attributes.Single(item => item.Index == 2)),
            "invoke" => vm.InvokeMethodAsync(obj.Methods.Single()),
            "disconnect" => vm.DisconnectCommand.ExecuteAsync(null),
            _ => throw new Exception(mode)
        };
    }

    private static Task StartFileOperation(MainViewModel vm, Stream stream, string mode) => mode switch
    {
        "load" => vm.LoadConfigurationAsync(stream),
        "save" => vm.SaveConfigurationAsync(stream),
        "trace" => vm.SaveTraceAsync(stream),
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    private sealed class WaitingMeterChannel(string mode) : IApduChannel
    {
        private readonly ApduCodec codec = new();
        private readonly Channel<ReadOnlyMemory<byte>> responses = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        private byte pendingReadId;
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Gets { get; private set; }
        public int Writes { get; private set; }
        public int Actions { get; private set; }
        public int NextBlocks { get; private set; }
        public bool Disposed { get; private set; }
        public void CompleteRead(DlmsValue value) =>
            responses.Writer.TryWrite(codec.EncodeBytes(new LnResponse(CosemOperationKind.Read, pendingReadId,
                OperationResult.Ok(value))));

        public ValueTask SendAsync(ReadOnlyMemory<byte> apdu, CancellationToken cancellationToken = default)
        {
            DlmsApdu? reply = null;
            var request = codec.Decode(new ReadOnlySequence<byte>(apdu)).Value;
            switch (request)
            {
                case AcseApdu { Kind: AcseKind.Aarq }:
                    reply = AcseApdu.Aare(codec.EncodeBytes(new InitiateResponse(null, DlmsNegotiation.Version6,
                        (uint)(LnAssociationOptions.SupportedConformance & ~DlmsConformance.PriorityManagement), 1024)));
                    break;
                case AcseApdu { Kind: AcseKind.Rlrq }:
                    if (mode == "disconnect") Waiting.TrySetResult();
                    else reply = AcseApdu.Release(response: true);
                    break;
                case LnRequest ln when ln.Operation.Kind == CosemOperationKind.Read:
                    Gets++;
                    pendingReadId = ln.InvokeIdAndPriority;
                    if (mode is "profile" or "attributes")
                    {
                        var bytes = new AxdrCodec().EncodeBytes(DlmsValue.Array(Enumerable.Range(0, 2000)
                            .Select(i => DlmsValue.Structure(DlmsValue.Number(DlmsType.UInt16, i))).ToArray()));
                        reply = new GetBlockResponse(ln.InvokeIdAndPriority, false, 1, [.. bytes.AsSpan(0, 9)]);
                    }
                    else if (mode == "tree") reply = new GetBlockResponse(ln.InvokeIdAndPriority, false, 1, [1, 1]);
                    else Waiting.TrySetResult();
                    break;
                case GetNextRequest:
                    NextBlocks++;
                    Waiting.TrySetResult();
                    break;
                case LnRequest ln when ln.Operation.Kind == CosemOperationKind.Write:
                    Writes++;
                    if (mode == "readback") reply = new LnResponse(ln.Operation.Kind, ln.InvokeIdAndPriority, OperationResult.Ok());
                    else Waiting.TrySetResult();
                    break;
                case LnRequest ln when ln.Operation.Kind == CosemOperationKind.Invoke:
                    Actions++;
                    Waiting.TrySetResult();
                    break;
                default: throw new Exception($"Unexpected cancellation-test request: {request}");
            }
            if (reply is not null) responses.Writer.TryWrite(codec.EncodeBytes(reply));
            return ValueTask.CompletedTask;
        }
        public async ValueTask<ReadOnlyMemory<byte>?> ReceiveAsync(CancellationToken cancellationToken = default) =>
            await responses.Reader.ReadAsync(cancellationToken);
        public ValueTask DisposeAsync() { Disposed = true; responses.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }

    private sealed class WaitingStream : MemoryStream
    {
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Waiting.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Waiting.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }
}
