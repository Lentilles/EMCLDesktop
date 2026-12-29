using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace EMCLDesktop.ViewModels;

public sealed record WorkspaceTabState(Guid Id, string Title, int Section, Guid? MeterId);

public sealed partial class WorkspaceTab : ObservableObject, IDisposable
{
    private LogComparisonViewModel? comparison;
    private PacketInspectorViewModel? inspector;

    internal WorkspaceTab(MainViewModel session, Guid id, string title, int section)
    {
        Session = session;
        Id = id;
        Title = title;
        Section = section;
    }

    public Guid Id { get; }
    [ObservableProperty] public partial string Title { get; internal set; }
    [ObservableProperty] public partial bool IsSelected { get; internal set; }
    public int Section { get; internal set; }
    public WorkspaceTabState State => new(Id, Title, Section, Session.ConnectionId);
    internal MainViewModel Session { get; private set; }
    internal MeterObjectViewModel? SelectedObject { get; set; }
    internal string SearchText { get; set; } = "";
    internal bool UseRegularExpression { get; set; }

    public PacketInspectorViewModel Inspector => inspector ??= new(Session.TraceSource)
    {
        SourceIndex = Session.IsConnected ? 0 : 1
    };

    public LogComparisonViewModel Comparison => comparison ??= new();

    internal void SetSession(MainViewModel session)
    {
        if (Session == session) return;
        Session = session;
        SelectedObject = null;
        SearchText = "";
        UseRegularExpression = false;
        inspector?.ChangeTrace(session.TraceSource);
    }

    internal void UpdateInspector()
    {
        if (IsSelected && Section == 1) Inspector.IsActive = true;
        else if (inspector is not null) inspector.IsActive = false;
    }

    public void Dispose()
    {
        inspector?.Dispose();
        comparison?.Dispose();
    }
}

public sealed class WorkspaceTabs : ObservableObject, IDisposable
{
    private readonly ConnectionWorkspaceViewModel connections;
    private readonly ObservableCollection<WorkspaceTab> tabs = [];
    private MainViewModel? observedSession;
    private bool switching;
    private int nextNumber = 1;

    public WorkspaceTabs(ConnectionWorkspaceViewModel connections)
    {
        this.connections = connections;
        Tabs = new ReadOnlyObservableCollection<WorkspaceTab>(tabs);
        connections.PropertyChanged += ConnectionChanged;
        Add(connections.SelectedSession, 6);
    }

    public IReadOnlyList<WorkspaceTab> Tabs { get; }
    public WorkspaceTab? SelectedTab { get; private set; }

    public void NewTab()
    {
        var current = SelectedTab?.Session;
        if (current?.IsConnected == true) Add(current, 0);
        else Add(connections.CreateDraft(), 6);
    }

    public void NewInspector()
    {
        var current = SelectedTab?.Session;
        Add(current?.IsConnected == true ? current : connections.CreateDraft(), 1);
    }

    private void Add(MainViewModel session, int section)
    {
        var tab = new WorkspaceTab(session, Guid.NewGuid(), $"Сессия {nextNumber++}", section);
        tabs.Add(tab);
        Select(tab);
    }

    public void SelectAdjacent(bool backwards)
    {
        if (SelectedTab is not { } current || tabs.Count < 2) return;
        int index = tabs.IndexOf(current);
        int step = backwards ? -1 : 1;
        Select(tabs[(index + step + tabs.Count) % tabs.Count]);
    }

    public void Select(WorkspaceTab tab)
    {
        if (!tabs.Contains(tab) || SelectedTab == tab) return;
        if (SelectedTab is { } previous)
        {
            previous.IsSelected = false;
            previous.UpdateInspector();
        }
        SelectedTab = tab;
        tab.IsSelected = true;
        ApplySelection();
    }

    public void Rename(WorkspaceTab tab, string title)
    {
        if (tabs.Contains(tab) && !string.IsNullOrWhiteSpace(title)) tab.Title = title.Trim();
    }

    public void Close(WorkspaceTab tab)
    {
        int index = tabs.IndexOf(tab);
        if (index < 0) return;
        tabs.RemoveAt(index);
        if (SelectedTab == tab)
        {
            if (tabs.Count == 0) Add(connections.CreateDraft(), 6);
            else Select(tabs[Math.Min(index, tabs.Count - 1)]);
        }
        tab.Dispose();
        ReleaseIfUnused(tab.Session);
    }

    public void OpenConnection()
    {
        if (SelectedTab?.Session is { ActiveConnection: null, IsConnected: false, SelectedConfiguration: null } draft &&
            SelectedTab.Section == 6 &&
            !tabs.Any(t => t != SelectedTab && t.Session == draft))
            Navigate(3);
        else
            SwitchMeter(connections.CreateDraft(), 3);
    }

    public void OpenMeter(ActiveConnectionViewModel connection)
    {
        if (!connections.ActiveConnections.Contains(connection)) return;
        SwitchMeter(connection.Session, connection.Session.IsConnected ? 0 : 3);
    }

    public void SelectInspectorSource(ActiveConnectionViewModel connection)
    {
        if (!connection.Session.IsConnected || !connections.ActiveConnections.Contains(connection)) return;
        SwitchMeter(connection.Session, 1);
        if (SelectedTab is { } tab) tab.Inspector.SourceIndex = 0;
    }

    public void Navigate(int section)
    {
        if (SelectedTab is not { } tab) return;
        if (section == 0 && !tab.Session.IsConnected && tab.Section != 0) section = 6;
        tab.Section = section;
        tab.Session.SelectedTabIndex = section;
        tab.UpdateInspector();
    }

    private void SwitchMeter(MainViewModel session, int section)
    {
        if (SelectedTab is not { } tab) return;
        var previous = tab.Session;
        tab.SetSession(session);
        tab.Section = section;
        ApplySelection();
        ReleaseIfUnused(previous);
    }

    private void ReleaseIfUnused(MainViewModel session)
    {
        if (!tabs.Any(t => t.Session == session)) connections.ReleaseDraft(session);
    }

    private void ApplySelection()
    {
        var tab = SelectedTab!;
        switching = true;
        try
        {
            if (observedSession is not null) observedSession.PropertyChanged -= SessionChanged;
            var session = tab.Session;
            connections.ActivateSession(session);
            session.UseRegularExpression = tab.UseRegularExpression;
            session.SearchText = tab.SearchText;
            if (tab.SelectedObject is { } obj && !session.Objects.Contains(obj)) tab.SelectedObject = null;
            session.SelectedObject = tab.SelectedObject;
            session.SelectedTabIndex = tab.Section;
            observedSession = session;
            session.PropertyChanged += SessionChanged;
            tab.UpdateInspector();
        }
        finally { switching = false; }
        OnPropertyChanged(nameof(SelectedTab));
    }

    private void ConnectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Opening a template or importing a configuration can select a different connection.
        if (!switching && e.PropertyName == nameof(ConnectionWorkspaceViewModel.SelectedSession))
            SwitchMeter(connections.SelectedSession, connections.SelectedSession.SelectedTabIndex);
    }

    private void SessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (switching || SelectedTab is not { } tab) return;
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.SelectedObject):
                tab.SelectedObject = tab.Session.SelectedObject;
                break;
            case nameof(MainViewModel.SearchText):
                tab.SearchText = tab.Session.SearchText;
                break;
            case nameof(MainViewModel.UseRegularExpression):
                tab.UseRegularExpression = tab.Session.UseRegularExpression;
                break;
            case nameof(MainViewModel.SelectedTabIndex):
                tab.Section = tab.Session.SelectedTabIndex;
                tab.UpdateInspector();
                break;
        }
    }

    public void RestoreTabs(IEnumerable<WorkspaceTabState> states, Guid? selectedId)
    {
        var old = tabs.ToArray();
        tabs.Clear();
        SelectedTab = null;
        foreach (var state in states)
        {
            var session = state.MeterId is { } id ? connections.FindSession(id) : null;
            int section = state.Section is >= 0 and <= 6 ? state.Section : 6;
            if (session is null && section is 0 or 2) section = 6;
            tabs.Add(new(session ?? connections.CreateDraft(), state.Id, state.Title, section));
        }
        nextNumber = tabs.Count + 1;
        if (tabs.Count == 0) Add(connections.CreateDraft(), 6);
        else Select(tabs.FirstOrDefault(t => t.Id == selectedId) ?? tabs[0]);
        foreach (var tab in old)
        {
            tab.Dispose();
            ReleaseIfUnused(tab.Session);
        }
    }

    public void Dispose()
    {
        connections.PropertyChanged -= ConnectionChanged;
        if (observedSession is not null) observedSession.PropertyChanged -= SessionChanged;
        foreach (var tab in tabs) tab.Dispose();
    }
}
