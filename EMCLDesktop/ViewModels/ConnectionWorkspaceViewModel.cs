using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace EMCLDesktop.ViewModels;

public sealed partial class ConnectionWorkspaceViewModel : ViewModelBase, IAsyncDisposable
{
    private readonly List<MainViewModel> sessions = [];
    private readonly ObservableCollection<ActiveConnectionViewModel> activeConnections = [];
    private readonly List<Task> closingSessions = [];
    private readonly Dictionary<string, TemplateRequest> templateRequests = new(StringComparer.OrdinalIgnoreCase);
    private MainViewModel selectedSession;
    private MainViewModel? draft;
    private int templateSelectionVersion;
    private bool addingTemplate;
    private bool disposing;

    public ConnectionWorkspaceViewModel()
    {
        ActiveConnections = new(activeConnections);
        selectedSession = draft = CreateSession();
        selectedSession.SetWorkspaceSelected(true);
        selectedSession.RefreshTemplates();
    }

    public ObservableCollection<string> SavedConfigurations { get; } = [];
    public ReadOnlyObservableCollection<ActiveConnectionViewModel> ActiveConnections { get; }
    public MainViewModel SelectedSession => selectedSession;
    [ObservableProperty] public partial bool IsTemplateSelectionPending { get; private set; }
    public bool CanApplyUpdate => !disposing && !addingTemplate && templateRequests.Count == 0 &&
        sessions.All(session => session.CanEditConfiguration && !session.IsOperationInProgress);

    private static bool CanReuseDraft(MainViewModel session) =>
        session.ActiveConnection is null && session.CanEditConnectionSettings && !session.IsOperationInProgress;

    public MainViewModel OpenNewConnection()
    {
        ObjectDisposedException.ThrowIf(disposing, this);
        InvalidateTemplateSelection();
        var session = CanReuseDraft(selectedSession)
            ? selectedSession
            : draft is { } currentDraft && CanReuseDraft(currentDraft) ? currentDraft : CreateSession();
        draft = session;
        session.ShowConnectionSettings();
        SelectSession(session);
        return session;
    }

    public void SelectConnection(ActiveConnectionViewModel connection)
    {
        if (disposing || !activeConnections.Contains(connection)) return;
        InvalidateTemplateSelection();
        if (connection.IsConnecting || connection.HasConnectionError) connection.Session.ShowConnectionSettings();
        else connection.Session.ShowObjects();
        SelectSession(connection.Session);
    }

    public async Task CloseConnectionAsync(ActiveConnectionViewModel connection)
    {
        if (disposing || !activeConnections.Remove(connection)) return;
        InvalidateTemplateSelection();
        var session = connection.Session;
        session.PropertyChanged -= SessionPropertyChanged;
        sessions.Remove(session);
        if (ReferenceEquals(draft, session)) draft = null;
        if (ReferenceEquals(selectedSession, session))
            SelectSession(draft ?? activeConnections.FirstOrDefault()?.Session ?? (draft = CreateSession()));

        var cleanup = CloseSessionAsync(session);
        closingSessions.Add(cleanup);
        OnPropertyChanged(nameof(CanApplyUpdate));
        await cleanup;
    }

    [RelayCommand]
    private async Task AddTemplateAsync()
    {
        var source = selectedSession;
        if (disposing || addingTemplate || !source.CanEditConfiguration) return;
        InvalidateTemplateSelection();
        int version = templateSelectionVersion;
        if (!source.IsConnected)
        {
            source.BeginTemplate();
            return;
        }

        SetAddingTemplate(true);
        MainViewModel? editor = null;
        try
        {
            using var snapshot = new MemoryStream();
            await source.SaveTemplateSnapshotAsync(snapshot);
            if (disposing || version != templateSelectionVersion) return;

            editor = new MainViewModel(SavedConfigurations);
            snapshot.Position = 0;
            var loaded = await editor.LoadConfigurationAsync(snapshot);
            if (disposing || version != templateSelectionVersion) return;
            if (!loaded)
            {
                source.ReportError($"Не удалось создать шаблон. {editor.Status}");
                return;
            }

            editor.ShowConnectionSettings();
            editor.BeginTemplate();
            TrackSession(editor);
            draft = editor;
            SelectSession(editor);
            editor = null;
        }
        catch (OperationCanceledException)
        {
            if (!disposing) source.Status = "Создание шаблона отменено.";
        }
        catch (Exception error)
        {
            if (!disposing) source.ReportError($"Не удалось создать шаблон: {error.Message}");
        }
        finally
        {
            if (editor is not null) await CloseSessionAsync(editor);
            SetAddingTemplate(false);
        }
    }

    public async Task<bool> OpenTemplateAsync(string name)
    {
        if (disposing) return false;
        int version = ++templateSelectionVersion;
        IsTemplateSelectionPending = true;
        var request = AcquireTemplate(name);
        try
        {
            bool loaded = await request.Loaded;
            if (disposing || version != templateSelectionVersion || !sessions.Contains(request.Session)) return false;
            var session = request.Session;
            if (!loaded)
            {
                selectedSession.ReportError(session.Status);
                return false;
            }

            session.ShowConnectionSettings();
            if (string.Equals(session.SelectedConfiguration, name, StringComparison.OrdinalIgnoreCase))
                session.IsTemplateEditorOpen = true;
            if (!request.Connecting && CanReuseDraft(session)) draft = session;
            SelectSession(session);
            return true;
        }
        finally
        {
            if (version == templateSelectionVersion) IsTemplateSelectionPending = false;
            ReleaseTemplate(name, request);
        }
    }

    internal void InvalidateTemplateSelection()
    {
        ++templateSelectionVersion;
        IsTemplateSelectionPending = false;
    }

    public async Task<string> ConnectTemplatesAsync(IEnumerable<string> names)
    {
        var results = await Task.WhenAll(names.Distinct(StringComparer.OrdinalIgnoreCase).Select(ConnectTemplateAsync));
        var failures = results.Select(result => result.Failure).OfType<string>().ToArray();
        int skipped = results.Count(result => result.Skipped);
        string status = $"Подключено: {results.Length - failures.Length - skipped} из {results.Length}.";
        if (skipped > 0) status += $" Уже подключены или подключаются: {skipped}.";
        return failures.Length == 0 ? status : $"{status}\n{string.Join('\n', failures)}";
    }

    private async Task<(bool Skipped, string? Failure)> ConnectTemplateAsync(string name)
    {
        if (disposing) return (false, $"{name} — подключение отменено.");
        var request = AcquireTemplate(name);
        var session = request.Session;
        bool started = false;
        try
        {
            if (request.Connecting || session.IsConnected || session.IsConnecting) return (true, null);
            started = request.Connecting = true;
            if (!await request.Loaded) return (false, $"{name} — {session.Status}");
            if (disposing || !sessions.Contains(session)) return (false, $"{name} — подключение отменено.");
            if (session.IsConnected || session.IsConnecting) return (true, null);
            if (!session.CanEditConnectionSettings || session.IsOperationInProgress)
                return (false, $"{name} — дождитесь завершения текущей операции.");
            await session.ConnectAsync();
            if (disposing || !sessions.Contains(session)) return (false, $"{name} — подключение отменено.");
            return (false, session.IsConnected ? null : $"{name} — {session.Status}");
        }
        finally
        {
            if (started) request.Connecting = false;
            ReleaseTemplate(name, request);
        }
    }

    private TemplateRequest AcquireTemplate(string name)
    {
        if (!templateRequests.TryGetValue(name, out var request))
        {
            var existing = activeConnections.FirstOrDefault(tile =>
                string.Equals(tile.TemplateName, name, StringComparison.OrdinalIgnoreCase))?.Session ??
                sessions.FirstOrDefault(session => !session.IsDisconnecting &&
                    string.Equals(session.SelectedConfiguration, name, StringComparison.OrdinalIgnoreCase));
            request = new TemplateRequest(existing ?? CreateSession());
            templateRequests.Add(name, request);
            if (existing is null) request.Loaded = request.Session.OpenFromLibraryAsync(name);
            OnPropertyChanged(nameof(CanApplyUpdate));
        }
        request.Users++;
        return request;
    }

    private void ReleaseTemplate(string name, TemplateRequest request)
    {
        if (--request.Users != 0) return;
        templateRequests.Remove(name);
        if (disposing) return;
        RetireInactiveSessions();
        OnPropertyChanged(nameof(CanApplyUpdate));
    }

    private void SetAddingTemplate(bool value)
    {
        addingTemplate = value;
        OnPropertyChanged(nameof(CanApplyUpdate));
    }

    public async Task ImportConfigurationAsync(Stream stream)
    {
        if (disposing) return;
        var session = OpenNewConnection();
        if (await session.LoadConfigurationAsync(stream))
        {
            session.SelectedConfiguration = null;
            session.IsTemplateEditorOpen = false;
        }
    }

    internal MainViewModel[] CaptureSessions() => sessions.ToArray();

    internal MainViewModel AddRestoreSession()
    {
        var session = CreateSession();
        draft = session;
        SelectSession(session);
        return session;
    }

    private MainViewModel CreateSession()
    {
        var session = new MainViewModel(SavedConfigurations);
        TrackSession(session);
        return session;
    }

    private void TrackSession(MainViewModel session)
    {
        session.SetWorkspaceSelected(false);
        sessions.Add(session);
        session.PropertyChanged += SessionPropertyChanged;
    }

    private void SelectSession(MainViewModel session)
    {
        if (ReferenceEquals(selectedSession, session)) return;
        if (draft is null && CanReuseDraft(selectedSession)) draft = selectedSession;
        selectedSession.SetWorkspaceSelected(false);
        selectedSession = session;
        selectedSession.SetWorkspaceSelected(true);
        foreach (var tile in activeConnections)
            tile.IsSelected = ReferenceEquals(tile.Session, session);
        OnPropertyChanged(nameof(SelectedSession));
        RetireInactiveSessions();
    }

    private void SessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not MainViewModel session || disposing) return;
        if (e.PropertyName == nameof(MainViewModel.ActiveConnection))
        {
            if (session.ActiveConnection is { } tile)
            {
                tile.IsSelected = ReferenceEquals(selectedSession, session);
                activeConnections.Add(tile);
                if (ReferenceEquals(draft, session)) draft = null;
            }
            else if (activeConnections.FirstOrDefault(tile => ReferenceEquals(tile.Session, session)) is { } removed)
            {
                activeConnections.Remove(removed);
            }
        }

        if (e.PropertyName == nameof(MainViewModel.ConnectionState))
            session.ActiveConnection?.RefreshConnectionState();

        if (e.PropertyName == nameof(MainViewModel.IsOperationInProgress) && !session.IsOperationInProgress)
            RetireInactiveSessions();
        if (e.PropertyName is nameof(MainViewModel.CanEditConfiguration) or nameof(MainViewModel.IsOperationInProgress))
            OnPropertyChanged(nameof(CanApplyUpdate));
    }

    private void RetireInactiveSessions()
    {
        closingSessions.RemoveAll(task => task.IsCompleted);
        foreach (var session in sessions.Where(session => session != selectedSession && session != draft &&
                     CanReuseDraft(session) && !templateRequests.Values.Any(request => request.Session == session)).ToArray())
        {
            session.PropertyChanged -= SessionPropertyChanged;
            sessions.Remove(session);
            closingSessions.Add(CloseSessionAsync(session));
        }
    }

    private static async Task CloseSessionAsync(MainViewModel session)
    {
        try { await session.DisposeAsync(); }
        catch (Exception error) { Trace.WriteLine($"Connection cleanup failed: {error}"); }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposing) return;
        disposing = true;
        foreach (var session in sessions)
        {
            session.PropertyChanged -= SessionPropertyChanged;
            closingSessions.Add(CloseSessionAsync(session));
        }
        await Task.WhenAll(closingSessions.Concat(templateRequests.Values.Select(request => request.Loaded)).ToArray());
        sessions.Clear();
        activeConnections.Clear();
    }

    private sealed class TemplateRequest(MainViewModel session)
    {
        public MainViewModel Session { get; } = session;
        public Task<bool> Loaded { get; set; } = Task.FromResult(true);
        public int Users { get; set; }
        public bool Connecting { get; set; }
    }
}
