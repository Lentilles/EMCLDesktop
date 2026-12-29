using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using EMCLDesktop.ViewModels;
using EMCLDesktop.Services;

namespace EMCLDesktop.Views;

public partial class MainWindow : Window
{
    private bool closingAfterCleanup;
    private bool cleanupStarted;
    private bool updateNoticeDismissed;
    private bool updateInProgress;
    private bool restartingForUpdate;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = MainContent.Connections;
        Title = $"EMCL Desktop {ApplicationVersion.Current} — счётчик DLMS/COSEM";
        DesktopUpdates.Current.StatusChanged += OnUpdateStatusChanged;
        Closed += (_, _) => DesktopUpdates.Current.StatusChanged -= OnUpdateStatusChanged;
    }

    private void OnUpdateStatusChanged(object? sender, System.EventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (!cleanupStarted && !updateNoticeDismissed)
                UpdateNotice.IsVisible = DesktopUpdates.Current.IsUpdateReady;
        });

    internal void ShowUpdateNotice()
    {
        if (cleanupStarted) return;
        updateNoticeDismissed = false;
        UpdateNotice.IsVisible = true;
    }

    private void DismissUpdateNoticeClick(object? sender, RoutedEventArgs e)
    {
        updateNoticeDismissed = true;
        UpdateNotice.IsVisible = false;
    }

    private async void ApplyUpdateClick(object? sender, RoutedEventArgs e)
    {
        var workspace = MainContent.Connections;
        if (!workspace.CanApplyUpdate || cleanupStarted || updateInProgress) return;
        updateInProgress = true;
        MainContent.IsEnabled = false;
        try
        {
            await DesktopUpdates.ApplyWorkspaceAsync(DesktopUpdates.Current, workspace, MainContent.Workspaces);
            restartingForUpdate = true;
        }
        catch (OperationCanceledException)
        {
            workspace.SelectedSession.Status = "Обновление отменено.";
            return;
        }
        catch (Exception error)
        {
            workspace.SelectedSession.ReportError($"Не удалось запустить обновление: {error.Message}");
            return;
        }
        finally
        {
            updateInProgress = false;
            MainContent.IsEnabled = true;
        }
        Close();
    }

    internal async Task RestoreOnStartupAsync()
    {
        updateInProgress = true;
        MainContent.IsEnabled = false;
        try
        {
            await WorkspaceSnapshot.RestoreOnStartupAsync(ApplicationSettings.Default, MainContent.Connections, MainContent.Workspaces);
        }
        catch (Exception error)
        {
            MainContent.Connections.SelectedSession.ReportError($"Не удалось восстановить рабочую область: {error.Message}");
        }
        finally
        {
            updateInProgress = false;
            MainContent.IsEnabled = true;
        }
    }

    public async Task RestoreAfterUpdateAsync(string path, string state)
    {
        var workspace = MainContent.Connections;
        var fullPath = Path.GetFullPath(path);
        if (Path.GetDirectoryName(fullPath) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) ||
            !Path.GetFileName(fullPath).StartsWith("emcl-update-", StringComparison.Ordinal) ||
            !Path.GetFileName(fullPath).EndsWith(".json", StringComparison.Ordinal)) return;
        updateInProgress = true;
        MainContent.IsEnabled = false;
        try
        {
            await using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                if (state == DesktopUpdates.WorkspaceRestoreMode)
                    await DesktopUpdates.RestoreWindowAsync(stream, workspace, MainContent.Workspaces);
                else if (await workspace.SelectedSession.LoadConfigurationAsync(stream) && state == "connected")
                    await workspace.SelectedSession.ReconnectAfterUpdateAsync();
            }
        }
        catch (Exception error) { workspace.SelectedSession.ReportError($"Не удалось восстановить состояние после обновления: {error.Message}"); }
        finally
        {
            DesktopUpdates.DeleteSnapshot(fullPath);
            updateInProgress = false;
            MainContent.IsEnabled = true;
        }
    }

    private void NewTabClick(object? sender, EventArgs e) => MainContent.NewTab();

    private void CloseTabClick(object? sender, EventArgs e) => MainContent.CloseSelectedTab();

    public void OpenApplicationSettings() => MainContent.OpenApplicationSettings();

    public void OpenConnectionSettings() => MainContent.OpenConnectionSettings();

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (updateInProgress) { e.Cancel = true; return; }
        if (e.Cancel || closingAfterCleanup) return;

        e.Cancel = true;
        if (cleanupStarted) return;
        cleanupStarted = true;
        MainContent.IsEnabled = false;
        _ = CloseAfterCleanupAsync(MainContent.Connections);
    }

    private async Task CloseAfterCleanupAsync(ConnectionWorkspaceViewModel workspace)
    {
        if (!restartingForUpdate)
        {
            try
            {
                await WorkspaceSnapshot.SaveOnExitAsync(ApplicationSettings.Default, workspace, MainContent.Workspaces);
            }
            catch (Exception error)
            {
                System.Diagnostics.Trace.WriteLine($"Workspace save failed: {error.GetType().Name}");
            }
        }
        try
        {
            MainContent.Workspaces.Dispose();
            await workspace.DisposeAsync();
        }
        catch (System.Exception)
        {
            // Close the window even if the remote meter does not acknowledge release.
        }
        finally
        {
            closingAfterCleanup = true;
            Close();
        }
    }
}
