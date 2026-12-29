using System.Diagnostics;
using System.Text.Json;
using EMCLDesktop.ViewModels;

namespace EMCLDesktop.Services;

// Persist only navigation metadata and meter configurations. Packet buffers and traces belong to the running app.
internal sealed record WorkspaceSnapshot(
    WorkspaceTabState[] Tabs, Guid? SelectedId, WorkspaceSnapshot.Meter[] Meters)
{
    internal sealed record Meter(Guid Id, string? TemplateName, byte[] Configuration, bool Reconnect);

    internal static async Task<WorkspaceSnapshot> CaptureAsync(
        ConnectionWorkspaceViewModel workspace, WorkspaceTabs tabs, bool keepTabs, bool updating)
    {
        WorkspaceTabState[] states = keepTabs ? tabs.Tabs.Select(tab => tab.State).ToArray() : [];
        var referenced = states.Select(tab => tab.MeterId).OfType<Guid>().ToHashSet();
        var meters = new List<Meter>();
        foreach (var session in workspace.CaptureSessions())
        {
            if (!session.IsConnected && !referenced.Contains(session.ConnectionId) &&
                !(updating && session == workspace.SelectedSession)) continue;

            try
            {
                using var buffer = new MemoryStream();
                if (updating) await session.SaveUpdateSnapshotAsync(buffer);
                else await session.SaveWorkspaceConfigurationAsync(buffer);
                meters.Add(new(session.ConnectionId, session.ActiveConnection?.TemplateName ?? session.SelectedConfiguration,
                    buffer.ToArray(), session.IsConnected));
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // An invalid draft must not prevent restoring the other tabs.
                Trace.WriteLine($"Workspace configuration skipped: {error.GetType().Name}");
            }
        }
        return new(states, keepTabs ? tabs.SelectedTab?.Id : null, meters.ToArray());
    }

    internal async Task RestoreAsync(ConnectionWorkspaceViewModel workspace, WorkspaceTabs tabs, bool keepTabs, bool reconnect = true)
    {
        if (Tabs is null || Meters is null) throw new InvalidDataException("Снимок рабочей области неполный.");
        int failures = 0;
        var restored = new HashSet<Guid>();
        foreach (var meter in Meters)
        {
            if (meter is null || meter.Id == Guid.Empty || !restored.Add(meter.Id) || (!keepTabs && !meter.Reconnect)) continue;
            var session = workspace.CreateDraft();
            session.ConnectionId = meter.Id;
            try
            {
                using var stream = new MemoryStream(meter.Configuration, writable: false);
                if (!await session.LoadConfigurationAsync(stream))
                {
                    failures++;
                    continue;
                }
                session.SelectedConfiguration = meter.TemplateName;
                session.ConfigurationName = meter.TemplateName ?? "";
                if (!reconnect || !meter.Reconnect) continue;
                await session.ReconnectAfterUpdateAsync();
                if (!session.IsConnected) failures++;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Trace.WriteLine($"Workspace connection failed: {error.GetType().Name}");
                failures++;
            }
        }

        var states = keepTabs
            ? Tabs.Where(tab => tab is not null && tab.Id != Guid.Empty && !string.IsNullOrWhiteSpace(tab.Title) &&
                    tab.Section is >= 0 and <= 6).DistinctBy(tab => tab.Id)
            : [];
        tabs.RestoreTabs(states, keepTabs ? SelectedId : null);
        if (failures != 0)
            workspace.SelectedSession.ReportError($"Не удалось восстановить подключения: {failures}.");
    }

    internal static async Task SaveOnExitAsync(ApplicationSettings settings,
        ConnectionWorkspaceViewModel workspace, WorkspaceTabs tabs)
    {
        string path = settings.WorkspacePath;
        if (!settings.RestoreConnections && !settings.RestoreTabs)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }

        var snapshot = await CaptureAsync(workspace, tabs, settings.RestoreTabs, updating: false);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(temporary, options))
                await JsonSerializer.SerializeAsync(stream, snapshot);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    internal static async Task RestoreOnStartupAsync(ApplicationSettings settings,
        ConnectionWorkspaceViewModel workspace, WorkspaceTabs tabs)
    {
        if ((!settings.RestoreConnections && !settings.RestoreTabs) || !File.Exists(settings.WorkspacePath)) return;
        await using var stream = File.OpenRead(settings.WorkspacePath);
        var snapshot = await JsonSerializer.DeserializeAsync<WorkspaceSnapshot>(stream)
            ?? throw new InvalidDataException("Снимок рабочей области пуст.");
        await snapshot.RestoreAsync(workspace, tabs, settings.RestoreTabs, settings.RestoreConnections);
    }
}
