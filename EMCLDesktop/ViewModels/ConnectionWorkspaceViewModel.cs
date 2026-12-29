using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EMCLDesktop.Services;

namespace EMCLDesktop.ViewModels;

public sealed partial class ConnectionWorkspaceViewModel : ViewModelBase, IAsyncDisposable
{
    private readonly List<MainViewModel> sessions = [];
    private readonly HashSet<MainViewModel> pendingRelease = [];
    private readonly ObservableCollection<ActiveConnectionViewModel> activeConnections = [];
    private readonly List<Task> closingSessions = [];
    private readonly Dictionary<string, TemplateRequest> templateRequests = new(StringComparer.OrdinalIgnoreCase);
    private MainViewModel selectedSession;
    private MainViewModel? draft;
    private int templateSelectionVersion;
    private bool addingTemplate;
    private bool disposing;
    private string[] selectedTemplateNames = [];

    public ConnectionWorkspaceViewModel()
    {
        ActiveConnections = new(activeConnections);
        selectedSession = draft = CreateSession();
        selectedSession.SetWorkspaceSelected(true);
        selectedSession.RefreshTemplates();
    }

    public ObservableCollection<string> SavedConfigurations { get; } = [];
    public ReadOnlyObservableCollection<ActiveConnectionViewModel> ActiveConnections { get; }
    public IReadOnlyList<ActiveConnectionViewModel> ConnectedMeters =>
        activeConnections.Where(tile => tile.Session.IsConnected).ToArray();
    public MainViewModel SelectedSession => selectedSession;
    public MainViewModel? FindSession(Guid id) => sessions.Find(session => session.ConnectionId == id);

    public MainViewModel CreateDraft()
    {
        ObjectDisposedException.ThrowIf(disposing, this);
        return CreateSession();
    }

    public void ActivateSession(MainViewModel session)
    {
        ObjectDisposedException.ThrowIf(disposing, this);
        if (!sessions.Contains(session))
            throw new ArgumentException("Счётчик не принадлежит этой рабочей области.", nameof(session));
        InvalidateTemplateSelection();
        SelectSession(session);
    }

    // Called after the last tab releases its reference. A connected meter remains in the registry.
    public void ReleaseDraft(MainViewModel session)
    {
        if (disposing || !sessions.Contains(session)) return;
        pendingRelease.Add(session);
        if (ReferenceEquals(draft, session)) draft = null;
        RetireReleasedSessions();
    }

    [ObservableProperty] public partial int TemplateChangesVersion { get; private set; }
    public bool HasTemplateChanges(string name) => sessions.Any(session => session.HasUnsavedTemplateChanges &&
        string.Equals(session.SelectedConfiguration, name, StringComparison.OrdinalIgnoreCase));
    public bool CanRevertSelectedTemplates => !IsTemplateBatchActionRunning && sessions.Any(session =>
        session.HasUnsavedTemplateChanges && session.CanEditConnectionSettings &&
        selectedTemplateNames.Contains(session.SelectedConfiguration, StringComparer.OrdinalIgnoreCase));
    public bool CanApplyTemplateActions => !IsTemplateBatchActionRunning &&
        (HasMultipleTemplatesSelected || SelectedSession.CanEditConfiguration);
    [ObservableProperty] public partial bool IsTemplateBatchActionRunning { get; private set; }
    partial void OnIsTemplateBatchActionRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRevertSelectedTemplates));
        OnPropertyChanged(nameof(CanApplyTemplateActions));
    }
    partial void OnHasMultipleTemplatesSelectedChanged(bool value) => OnPropertyChanged(nameof(CanApplyTemplateActions));

    public void SetSelectedTemplates(IEnumerable<string> names)
    {
        selectedTemplateNames = names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        HasMultipleTemplatesSelected = selectedTemplateNames.Length >= 2;
        OnPropertyChanged(nameof(CanRevertSelectedTemplates));
    }

    public async Task<string> ApplyToSelectedTemplatesAsync(IEnumerable<string> names, string action)
    {
        if (disposing || IsTemplateBatchActionRunning) return "Дождитесь завершения текущего действия.";
        var selected = names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        int completed = 0;
        IsTemplateBatchActionRunning = true;
        try
        {
            foreach (var name in selected)
            {
                if (templateRequests.ContainsKey(name)) continue;
                var matching = sessions.Where(session => string.Equals(session.SelectedConfiguration, name, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (action == "delete")
                {
                    if (matching.Any(session => !session.CanEditConfiguration || session.IsOperationInProgress))
                    {
                        continue;
                    }
                    try
                    {
                        if (!SavedConfigurations.Contains(name, StringComparer.OrdinalIgnoreCase)) throw new FileNotFoundException("Шаблон не найден.");
                        ConfigurationLibrary.Default.Delete(name);
                        foreach (var session in matching) session.DetachDeletedTemplate();
                        completed++;
                    }
                    catch (Exception error) { Trace.WriteLine($"Не удалось удалить шаблон «{name}»: {error}"); }
                    continue;
                }
                var changed = matching.Where(session => session.HasUnsavedTemplateChanges).ToArray();
                if (changed.Length == 0) { completed++; continue; }
                if (changed.Length > 1) continue;
                var current = changed[0];
                if (!current.CanEditConfiguration || current.IsOperationInProgress || (action == "revert" && !current.CanEditConnectionSettings))
                {
                    continue;
                }
                if (action == "save") await current.SaveToLibraryCommand.ExecuteAsync(null);
                else await current.RevertTemplateCommand.ExecuteAsync(null);
                if (!current.HasUnsavedTemplateChanges) completed++;
            }
            if (action == "delete") selectedSession.RefreshTemplates();
        }
        finally { IsTemplateBatchActionRunning = false; }
        string verb = action switch { "save" => "Сохранено", "revert" => "Отменены изменения", _ => "Удалено" };
        string result = $"{verb}: {completed}/{selected.Length} счётчиков.";
        selectedSession.Status = result;
        return result;
    }

    public async Task SaveAllTemplatesAsync()
    {
        foreach (var session in sessions.Where(session => (session.HasUnsavedTemplateChanges &&
                     session.SelectedConfiguration is not null) || (session.IsNewTemplate && session.IsTemplateEditorOpen)).ToArray())
            if (session.CanEditConfiguration) await session.SaveToLibraryCommand.ExecuteAsync(null);
    }

    public void RenameTemplate(string oldName, string newName)
    {
        if (disposing || templateRequests.ContainsKey(oldName))
            throw new InvalidOperationException("Дождитесь завершения открытия или подключения шаблона.");
        newName = newName.Trim();
        ConfigurationLibrary.Default.Rename(oldName, newName);
        foreach (var session in sessions.Where(session =>
                     string.Equals(session.SelectedConfiguration, oldName, StringComparison.OrdinalIgnoreCase)))
        {
            session.SelectedConfiguration = newName;
            session.ConfigurationName = newName;
        }
        selectedSession.RefreshTemplates();
        selectedSession.Status = $"Шаблон «{oldName}» переименован в «{newName}».";
    }
    [ObservableProperty] public partial bool IsTemplateSelectionPending { get; private set; }
    [ObservableProperty] public partial bool HasMultipleTemplatesSelected { get; set; }
    public bool CanApplyUpdate => !disposing && !addingTemplate && templateRequests.Count == 0 &&
        sessions.All(session => session.CanEditConfiguration && !session.IsOperationInProgress);

    private static bool CanReuseDraft(MainViewModel session) =>
        session.ActiveConnection is null && session.CanEditConnectionSettings && !session.IsOperationInProgress &&
        !session.HasUnsavedTemplateChanges;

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
        if (disposing || !activeConnections.Contains(connection)) return;
        InvalidateTemplateSelection();
        await connection.Session.DisconnectFromWorkspaceAsync(connection);
        if (connection.HasConnectionError && ReferenceEquals(selectedSession, connection.Session) &&
            draft is { } editor && editor != selectedSession)
            SelectSession(editor);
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
        string status = $"Подключено: {results.Count(result => result)}/{results.Length} счётчиков.";
        selectedSession.Status = status;
        return status;
    }

    private async Task<bool> ConnectTemplateAsync(string name)
    {
        if (disposing) return false;
        var request = AcquireTemplate(name);
        var session = request.Session;
        bool started = false;
        try
        {
            if (request.Connecting || session.IsConnected || session.IsConnecting) return session.IsConnected;
            started = request.Connecting = true;
            if (!await request.Loaded) return false;
            if (disposing || !sessions.Contains(session)) return false;
            if (session.IsConnected || session.IsConnecting) return session.IsConnected;
            if (!session.CanEditConnectionSettings || session.IsOperationInProgress)
                return false;
            await session.ConnectAsync();
            if (disposing || !sessions.Contains(session)) return false;
            return session.IsConnected;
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
            if (existing is null)
            {
                pendingRelease.Add(request.Session);
                request.Loaded = request.Session.OpenFromLibraryAsync(name);
            }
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
        RetireReleasedSessions();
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
        var session = CreateDraft();
        session.ShowConnectionSettings();
        draft = session;
        ActivateSession(session);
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
        pendingRelease.Remove(session);
        if (ReferenceEquals(selectedSession, session)) return;
        if (draft is null && !pendingRelease.Contains(selectedSession) && CanReuseDraft(selectedSession))
            draft = selectedSession;
        selectedSession.SetWorkspaceSelected(false);
        selectedSession = session;
        selectedSession.SetWorkspaceSelected(true);
        foreach (var tile in activeConnections)
            tile.IsSelected = ReferenceEquals(tile.Session, session);
        OnPropertyChanged(nameof(SelectedSession));
        OnPropertyChanged(nameof(CanApplyTemplateActions));
        RetireReleasedSessions();
    }

    private void SessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not MainViewModel session || disposing) return;
        if (e.PropertyName is nameof(MainViewModel.HasUnsavedTemplateChanges) or nameof(MainViewModel.SelectedConfiguration))
            TemplateChangesVersion++;
        if (e.PropertyName is nameof(MainViewModel.HasUnsavedTemplateChanges) or nameof(MainViewModel.SelectedConfiguration)
            or nameof(MainViewModel.CanEditConnectionSettings)) OnPropertyChanged(nameof(CanRevertSelectedTemplates));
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

        if (e.PropertyName is nameof(MainViewModel.ActiveConnection) or nameof(MainViewModel.IsConnected))
            OnPropertyChanged(nameof(ConnectedMeters));

        if (e.PropertyName == nameof(MainViewModel.ConnectionState))
            session.ActiveConnection?.RefreshConnectionState();

        if (pendingRelease.Contains(session) &&
            e.PropertyName is nameof(MainViewModel.IsOperationInProgress) or nameof(MainViewModel.ActiveConnection))
            RetireReleasedSessions();
        if (e.PropertyName is nameof(MainViewModel.CanEditConfiguration) or nameof(MainViewModel.IsOperationInProgress))
        {
            OnPropertyChanged(nameof(CanApplyUpdate));
            OnPropertyChanged(nameof(CanApplyTemplateActions));
        }
    }

    private void RetireReleasedSessions()
    {
        closingSessions.RemoveAll(task => task.IsCompleted);
        foreach (var session in pendingRelease.Where(session => session != selectedSession &&
                     session.ActiveConnection is null && !session.IsConnected && !session.IsOperationInProgress &&
                     session.CanEditConnectionSettings && !templateRequests.Values.Any(request => request.Session == session)).ToArray())
        {
            pendingRelease.Remove(session);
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
        pendingRelease.Clear();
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
