using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using EMCLDesktop.ViewModels;

namespace EMCLDesktop.Services;

public interface IDesktopUpdates
{
    string Status { get; }
    bool CanCheckForUpdates { get; }
    bool IsUpdateReady { get; }
    event EventHandler? StatusChanged;
    Task CheckAsync();
    void ApplyAndRestart(string[] restartArgs);
}

public static class DesktopUpdates
{
    internal const string WorkspaceRestoreMode = "workspace";
    public static IDesktopUpdates Current { get; set; } = new UnavailableUpdates();

    public static Task ApplyAsync(IDesktopUpdates updater, MainViewModel viewModel) =>
        ApplyAsync(updater, [viewModel], viewModel.IsConnected ? "connected" : "disconnected", async stream =>
        {
            await viewModel.SaveUpdateSnapshotAsync(stream);
            return true;
        });

    internal static Task ApplyAsync(IDesktopUpdates updater, ConnectionWorkspaceViewModel workspace)
    {
        var selected = workspace.SelectedSession;
        var sessions = workspace.CaptureSessions()
            .Select(session => (Session: session, Reconnect: session.IsConnected))
            .Where(item => item.Reconnect || item.Session == selected).ToArray();
        return ApplyAsync(updater, sessions.Select(item => item.Session).ToArray(), WorkspaceRestoreMode,
            stream => SaveWorkspaceAsync(stream, sessions, selected));
    }

    internal static Task ApplyWorkspaceAsync(IDesktopUpdates updater, ConnectionWorkspaceViewModel workspace, WorkspaceTabs tabs)
    {
        if (!ApplicationSettings.Default.RestoreTabs) return ApplyAsync(updater, workspace);
        return ApplyAsync(updater, workspace.CaptureSessions(), WorkspaceRestoreMode, async stream =>
        {
            var snapshot = await WorkspaceSnapshot.CaptureAsync(workspace, tabs, keepTabs: true, updating: true);
            await JsonSerializer.SerializeAsync(stream, snapshot);
            return true;
        });
    }

    private static async Task ApplyAsync(IDesktopUpdates updater, MainViewModel[] sessions, string restoreMode,
        Func<Stream, Task<bool>> saveSnapshot)
    {
        var connected = sessions.Where(session => session.IsConnected).ToArray();
        string? snapshotPath = await TrySaveSnapshotAsync(saveSnapshot);
        try
        {
            await Task.WhenAll(connected.Select(session => session.DisconnectForUpdateAsync()));
            updater.ApplyAndRestart(snapshotPath is null
                ? []
                : ["--restore-update", snapshotPath, restoreMode]);
        }
        catch
        {
            if (snapshotPath is not null) DeleteSnapshot(snapshotPath);
            await Task.WhenAll(connected.Where(session => !session.IsConnected)
                .Select(session => session.ReconnectAfterUpdateAsync()));
            throw;
        }
    }

    private static async Task<bool> SaveWorkspaceAsync(Stream stream, (MainViewModel Session, bool Reconnect)[] sessions, MainViewModel selected)
    {
        var snapshots = new List<SessionSnapshot>(sessions.Length);
        foreach (var (session, reconnect) in sessions)
        {
            try
            {
                using var buffer = new MemoryStream();
                await session.SaveUpdateSnapshotAsync(buffer);
                snapshots.Add(new(session == selected, reconnect,
                    session.ActiveConnection?.TemplateName ?? session.SelectedConfiguration, buffer.ToArray()));
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Trace.WriteLine($"Connection snapshot skipped: {error.GetType().Name}");
            }
        }

        if (snapshots.Count == 0) return false;
        await JsonSerializer.SerializeAsync(stream, snapshots);
        await stream.FlushAsync();
        return true;
    }

    internal static async Task RestoreWorkspaceAsync(Stream stream, ConnectionWorkspaceViewModel workspace)
    {
        var snapshots = await JsonSerializer.DeserializeAsync<SessionSnapshot[]>(stream)
            ?? throw new InvalidDataException("Снимок подключений пуст.");
        await RestoreLegacyAsync(snapshots, workspace);
    }

    internal static async Task RestoreWindowAsync(Stream stream, ConnectionWorkspaceViewModel workspace, WorkspaceTabs tabs)
    {
        using var document = await JsonDocument.ParseAsync(stream);
        if (document.RootElement.ValueKind == JsonValueKind.Array)
        {
            var snapshots = document.RootElement.Deserialize<SessionSnapshot[]>()
                ?? throw new InvalidDataException("Снимок подключений пуст.");
            await RestoreLegacyAsync(snapshots, workspace);
            var session = workspace.SelectedSession;
            var tab = new WorkspaceTabState(Guid.NewGuid(), session.SelectedConfiguration ?? "Сессия 1",
                session.IsConnected ? 0 : 3, session.ConnectionId);
            tabs.RestoreTabs([tab], tab.Id);
            return;
        }

        var snapshot = document.RootElement.Deserialize<WorkspaceSnapshot>()
            ?? throw new InvalidDataException("Снимок рабочей области пуст.");
        await snapshot.RestoreAsync(workspace, tabs, keepTabs: true);
    }

    private static async Task RestoreLegacyAsync(SessionSnapshot[] snapshots, ConnectionWorkspaceViewModel workspace)
    {
        bool first = true;
        int failures = 0;
        foreach (var snapshot in snapshots.OrderBy(snapshot => snapshot.IsSelected))
        {
            var session = first ? workspace.SelectedSession : workspace.AddRestoreSession();
            first = false;
            using var buffer = new MemoryStream(snapshot.Configuration, writable: false);
            if (!await session.LoadConfigurationAsync(buffer))
            {
                failures++;
                continue;
            }
            session.SelectedConfiguration = snapshot.TemplateName;
            session.ConfigurationName = snapshot.TemplateName ?? "";
            if (!snapshot.Reconnect) continue;
            await session.ReconnectAfterUpdateAsync();
            if (!session.IsConnected) failures++;
        }

        if (failures != 0)
            workspace.SelectedSession.ReportError($"Не удалось восстановить подключения после обновления: {failures}.");
    }

    private sealed record SessionSnapshot(bool IsSelected, bool Reconnect, string? TemplateName, byte[] Configuration);

    private static async Task<string?> TrySaveSnapshotAsync(Func<Stream, Task<bool>> saveSnapshot)
    {
        string? createdPath = null;
        bool saved = false;
        try
        {
            var path = Path.Combine(Path.GetTempPath(), $"emcl-update-{Guid.NewGuid():N}.json");
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            bool hasSnapshot;
            await using (var stream = new FileStream(path, options))
            {
                createdPath = path;
                hasSnapshot = await saveSnapshot(stream);
            }
            saved = hasSnapshot;
            return saved ? path : null;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Trace.WriteLine($"Update snapshot skipped: {error.GetType().Name}");
            return null;
        }
        finally
        {
            if (!saved && createdPath is not null) DeleteSnapshot(createdPath);
        }
    }

    internal static void DeleteSnapshot(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"Update snapshot cleanup failed: {error.GetType().Name}");
        }
    }

    private sealed class UnavailableUpdates : IDesktopUpdates
    {
        public string Status => "Проверка обновлений недоступна на этой платформе.";
        public bool CanCheckForUpdates => false;
        public bool IsUpdateReady => false;
        public event EventHandler? StatusChanged { add { } remove { } }
        public Task CheckAsync() => Task.CompletedTask;
        public void ApplyAndRestart(string[] restartArgs) => throw new InvalidOperationException("Обновление недоступно.");
    }
}
