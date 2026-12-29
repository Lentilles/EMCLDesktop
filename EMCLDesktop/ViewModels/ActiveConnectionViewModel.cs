using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace EMCLDesktop.ViewModels;

public sealed partial class ActiveConnectionViewModel : ViewModelBase
{
    private string endpoint;

    internal ActiveConnectionViewModel(MainViewModel session, string endpoint)
    {
        Session = session;
        TemplateName = session.SelectedConfiguration;
        this.endpoint = endpoint;
    }

    public MainViewModel Session { get; }
    public string Endpoint => endpoint;
    internal string? TemplateName { get; private set; }
    internal bool ConnectionFailed { get; set; }
    public string Name => TemplateName ?? endpoint;
    public string Subtitle => TemplateName is null ? Session.ConnectionState : endpoint;
    public string Initials => GetInitials(Name);
    public string Description
    {
        get
        {
            string state = HasConnectionError ? "Ошибка подключения" : Session.ConnectionState;
            return TemplateName is null ? $"{Name} · {state}" : $"{Name} · {endpoint} · {state}";
        }
    }

    public bool IsConnecting => Session.IsConnecting;
    public bool HasConnectionError => ConnectionFailed && !IsConnecting;
    [ObservableProperty] public partial bool IsSelected { get; internal set; }

    internal void UpdateIdentity(string endpoint)
    {
        TemplateName = Session.SelectedConfiguration;
        this.endpoint = endpoint;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Endpoint));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(Initials));
        OnPropertyChanged(nameof(Description));
    }

    internal void RefreshConnectionState()
    {
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(IsConnecting));
        OnPropertyChanged(nameof(HasConnectionError));
    }

    internal void RenameTemplate(string name)
    {
        TemplateName = name;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(Initials));
        OnPropertyChanged(nameof(Description));
    }

    internal void DetachTemplate()
    {
        TemplateName = null;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(Initials));
        OnPropertyChanged(nameof(Description));
    }

    private static string GetInitials(string name)
    {
        var words = name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return "";

        if (words.Length > 1)
            return (StringInfo.GetNextTextElement(words[0]) + StringInfo.GetNextTextElement(words[1])).ToUpperInvariant();

        var word = new StringInfo(words[0]);
        return word.SubstringByTextElements(0, Math.Min(2, word.LengthInTextElements)).ToUpperInvariant();
    }
}
