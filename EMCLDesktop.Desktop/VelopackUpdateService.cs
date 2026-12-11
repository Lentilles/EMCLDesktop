using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EMCLDesktop.Services;
using Velopack;

namespace EMCLDesktop.Desktop;

internal sealed class VelopackUpdateService : IDesktopUpdates
{
    private const string Feed = "https://github.com/Lentilles/EMCLDesktop/releases/latest/download";
    private readonly CancellationTokenSource stopping = new();
    private UpdateManager? manager;
    private string status = "Проверка обновлений ещё не выполнялась.";
    private int checking;
    private volatile bool isUnsupported;
    private volatile bool isUpdateReady;

    public string Status => status;
    public bool CanCheckForUpdates => Volatile.Read(ref checking) == 0 && !isUnsupported;
    public bool IsUpdateReady => isUpdateReady;
    public event EventHandler? StatusChanged;

    private void SetStatus(string value)
    {
        status = value;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task CheckAsync()
    {
        if (isUnsupported || Interlocked.CompareExchange(ref checking, 1, 0) != 0) return;

        try
        {
            SetStatus("Проверка обновлений…");
            manager ??= new UpdateManager(Feed);
            if (!manager.IsInstalled)
            {
                isUnsupported = true;
                SetStatus("Проверка обновлений недоступна для этой сборки. Установите сборку Velopack из GitHub Releases.");
                return;
            }

            if (manager.UpdatePendingRestart is not null)
            {
                isUpdateReady = true;
                SetStatus("Обновление загружено. Нажмите «Обновить» в главном окне.");
                return;
            }

            isUpdateReady = false;
            var update = await manager.CheckForUpdatesAsync();
            if (stopping.IsCancellationRequested) return;
            if (update is null)
            {
                SetStatus("Установлена последняя версия.");
                return;
            }

            SetStatus("Загрузка обновления…");
            await manager.DownloadUpdatesAsync(update, cancelToken: stopping.Token);
            if (stopping.IsCancellationRequested) return;
            isUpdateReady = true;
            SetStatus("Обновление загружено. Нажмите «Обновить» в главном окне.");
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception error)
        {
            Trace.WriteLine($"Update check failed: {error}");
            SetStatus("Не удалось проверить или загрузить обновление. Повторите проверку в настройках.");
        }
        finally
        {
            Volatile.Write(ref checking, 0);
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void ApplyAndRestart(string[] restartArgs)
    {
        if (!isUpdateReady || manager?.UpdatePendingRestart is not { } pending)
            throw new InvalidOperationException("Загруженное обновление не найдено.");
        using var current = Process.GetCurrentProcess();
        var processes = Process.GetProcessesByName(current.ProcessName);
        try
        {
            if (processes.Any(process => process.Id != current.Id))
                throw new InvalidOperationException("Закройте другие экземпляры приложения и повторите попытку.");
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
        // Velopack may need to ask for administrator approval to replace the macOS app bundle.
        manager.WaitExitThenApplyUpdates(pending, silent: !OperatingSystem.IsMacOS(), restart: true, restartArgs: restartArgs);
    }
}
