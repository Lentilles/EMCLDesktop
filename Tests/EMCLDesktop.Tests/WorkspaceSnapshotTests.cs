using System.Text.Json;
using EMCLDesktop.Services;
using EMCLDesktop.ViewModels;
using Xunit;

namespace EMCLDesktop.Tests;

public class WorkspaceSnapshotTests
{
    [Fact]
    public async Task Capture_StoresEachConnectionOnceAndExcludesLogs()
    {
        await using var workspace = new ConnectionWorkspaceViewModel();
        using var tabs = new WorkspaceTabs(workspace);
        var first = workspace.SelectedSession;
        first.Host = "first.test";
        first.TcpPort = "4059";
        first.IsConnected = true;
        first.TraceSource.Add("trace-marker");
        tabs.SelectedTab!.Inspector.InputText = "log-marker";
        tabs.NewTab();
        tabs.Rename(tabs.SelectedTab!, "Показания");
        var background = workspace.CreateDraft();
        background.Host = "second.test";
        background.TcpPort = "4059";
        background.IsConnected = true;

        var snapshot = await WorkspaceSnapshot.CaptureAsync(workspace, tabs, keepTabs: true, updating: false);
        Assert.Equal(2, snapshot.Meters.Length);
        Assert.All(snapshot.Meters, meter => Assert.True(meter.Reconnect));
        Assert.Equal(2, snapshot.Tabs.Length);
        Assert.All(snapshot.Tabs, tab => Assert.Equal(first.ConnectionId, tab.MeterId));
        Assert.Equal(tabs.SelectedTab.Id, snapshot.SelectedId);
        string json = JsonSerializer.Serialize(snapshot);
        Assert.DoesNotContain("trace-marker", json);
        Assert.DoesNotContain("log-marker", json);
        Assert.DoesNotContain("trace-marker", System.Text.Encoding.UTF8.GetString(snapshot.Meters[0].Configuration));
    }

    [Fact]
    public async Task Restore_RetainsTabOrderAndSharedConnectionWhenAnotherConfigurationIsInvalid()
    {
        await using var workspace = new ConnectionWorkspaceViewModel();
        using var tabs = new WorkspaceTabs(workspace);
        var first = workspace.SelectedSession;
        first.Host = "first.test";
        first.TcpPort = "4059";
        first.IsConnected = true;
        tabs.NewTab();
        first.IsConnected = false;
        tabs.Navigate(1);
        tabs.Rename(tabs.SelectedTab!, "Журнал");
        tabs.SelectedTab!.Inspector.InputText = "text";
        var snapshot = await WorkspaceSnapshot.CaptureAsync(workspace, tabs, keepTabs: true, updating: false);
        var invalid = new WorkspaceSnapshot.Meter(Guid.NewGuid(), null, [], true);
        snapshot = snapshot with { Meters = [invalid, .. snapshot.Meters] };

        await using var restored = new ConnectionWorkspaceViewModel();
        using var restoredTabs = new WorkspaceTabs(restored);
        await snapshot.RestoreAsync(restored, restoredTabs, keepTabs: true);

        Assert.Equal(snapshot.Tabs, restoredTabs.Tabs.Select(tab => tab.State));
        Assert.Equal("Журнал", restoredTabs.SelectedTab!.Title);
        Assert.Empty(restoredTabs.SelectedTab.Inspector.InputText);
        Assert.Equal("first.test", restored.SelectedSession.Host);
        Assert.Same(restoredTabs.Tabs[0].Session, restoredTabs.Tabs[1].Session);
    }

    [Fact]
    public async Task ConnectionsOnly_OmitsTabsAndDisconnectedDrafts()
    {
        await using var workspace = new ConnectionWorkspaceViewModel();
        using var tabs = new WorkspaceTabs(workspace);
        var meter = workspace.CreateDraft();
        meter.Host = "first.test";
        meter.TcpPort = "4059";
        meter.IsConnected = true;
        var snapshot = await WorkspaceSnapshot.CaptureAsync(workspace, tabs, keepTabs: false, updating: false);
        Assert.Empty(snapshot.Tabs);
        Assert.Null(snapshot.SelectedId);
        Assert.Equal(meter.ConnectionId, Assert.Single(snapshot.Meters).Id);
    }

    [Fact]
    public async Task TabsOnly_RestoresTabsWithoutReconnecting()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"emcl-workspace-{Guid.NewGuid():N}");
        try
        {
            var settings = new ApplicationSettings(Path.Combine(directory, "settings.json")) { RestoreTabs = true };
            await using var workspace = new ConnectionWorkspaceViewModel();
            using var tabs = new WorkspaceTabs(workspace);
            workspace.SelectedSession.Host = "first.test";
            workspace.SelectedSession.TcpPort = "4059";
            workspace.SelectedSession.IsConnected = true;
            tabs.Rename(tabs.SelectedTab!, "Показания");
            await WorkspaceSnapshot.SaveOnExitAsync(settings, workspace, tabs);

            await using var restored = new ConnectionWorkspaceViewModel();
            using var restoredTabs = new WorkspaceTabs(restored);
            await WorkspaceSnapshot.RestoreOnStartupAsync(settings, restored, restoredTabs);
            Assert.Equal("Показания", restoredTabs.SelectedTab!.Title);
            Assert.Equal("first.test", restored.SelectedSession.Host);
            Assert.False(restored.SelectedSession.IsConnected);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task RestoreWindow_AcceptsLegacyUpdateFormat()
    {
        await using var original = new MainViewModel { Host = "legacy.test", TcpPort = "4059" };
        using var configuration = new MemoryStream();
        await original.SaveConfigurationAsync(configuration);
        var snapshot = new[]
        {
            new { IsSelected = true, Reconnect = false, TemplateName = "Склад", Configuration = configuration.ToArray() }
        };
        using var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(snapshot));
        await using var workspace = new ConnectionWorkspaceViewModel();
        using var tabs = new WorkspaceTabs(workspace);
        await DesktopUpdates.RestoreWindowAsync(stream, workspace, tabs);
        Assert.Equal("legacy.test", workspace.SelectedSession.Host);
        Assert.Equal("Склад", Assert.Single(tabs.Tabs).Title);
    }

    [Fact]
    public async Task SaveAndRestore_HandlesEmptyDraftAndDisabledStartup()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"emcl-workspace-{Guid.NewGuid():N}");
        try
        {
            var settings = new ApplicationSettings(Path.Combine(directory, "settings.json")) { RestoreTabs = true };
            await using var workspace = new ConnectionWorkspaceViewModel();
            using var tabs = new WorkspaceTabs(workspace);
            tabs.Rename(tabs.SelectedTab!, "Логи");
            tabs.Navigate(5);
            await WorkspaceSnapshot.SaveOnExitAsync(settings, workspace, tabs);

            await using var restored = new ConnectionWorkspaceViewModel();
            using var restoredTabs = new WorkspaceTabs(restored);
            await WorkspaceSnapshot.RestoreOnStartupAsync(settings, restored, restoredTabs);
            Assert.Equal("Логи", restoredTabs.SelectedTab!.Title);
            Assert.Equal(5, restoredTabs.SelectedTab.Section);

            settings.RestoreTabs = false;
            await WorkspaceSnapshot.SaveOnExitAsync(settings, restored, restoredTabs);
            Assert.False(File.Exists(settings.WorkspacePath));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
