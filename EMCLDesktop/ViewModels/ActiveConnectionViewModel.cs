using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace EMCLDesktop.ViewModels;

public sealed partial class ActiveConnectionViewModel : ViewModelBase
{
    internal ActiveConnectionViewModel(MainViewModel session, string endpoint)
    {
        Session = session;
        TemplateName = session.SelectedConfiguration;
        Name = TemplateName ?? endpoint;
        Initials = GetInitials(Name);
        Endpoint = endpoint;
    }

    internal MainViewModel Session { get; }
    internal string? TemplateName { get; }
    public string Name { get; }
    public string Initials { get; }
    private string Endpoint { get; }
    public string Description => TemplateName is null ? $"{Name} · {Session.ConnectionState}"
        : $"{Name} · {Endpoint} · {Session.ConnectionState}";
    public bool IsConnecting => Session.IsConnecting;
    [ObservableProperty] public partial bool IsSelected { get; internal set; }

    internal void RefreshConnectionState()
    {
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(IsConnecting));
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
