using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;

namespace EMCLDesktop.Services;

public sealed class ApplicationSettings : ObservableObject
{
    public static ApplicationSettings Default { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EMCLDesktop", "settings.json"));

    private readonly string path;
    private SettingsData data = new("ASCII");
    private string? error;
    internal string WorkspacePath => Path.Combine(Path.GetDirectoryName(path) ?? "", "workspace.json");

    public ApplicationSettings(string path)
    {
        this.path = path;
        try
        {
            if (!File.Exists(path)) return;
            var saved = JsonSerializer.Deserialize<SettingsData>(File.ReadAllText(path));
            if (saved is not null)
                data = saved with { TextEncoding = TextEncodings.Contains(saved.TextEncoding) ? saved.TextEncoding : "ASCII" };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            error = $"Не удалось загрузить настройки: {exception.Message}";
        }
    }

    public IReadOnlyList<string> TextEncodings { get; } = ["ASCII", "UTF-8", "Windows-1251"];
    public string? Error { get => error; private set => SetProperty(ref error, value); }
    public string TextEncoding
    {
        get => data.TextEncoding;
        set
        {
            if (TextEncodings.Contains(value)) Save(data with { TextEncoding = value });
        }
    }

    public bool RestoreTabs
    {
        get => data.RestoreTabs;
        set => Save(data with { RestoreTabs = value });
    }

    public bool RestoreConnections
    {
        get => data.RestoreConnections;
        set => Save(data with { RestoreConnections = value });
    }

    private void Save(SettingsData updated)
    {
        if (updated == data) return;
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(temp, JsonSerializer.Serialize(updated));
            File.Move(temp, path, true);
            data = updated;
            Error = null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Error = $"Не удалось сохранить настройки: {exception.Message}";
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        OnPropertyChanged(nameof(TextEncoding));
        OnPropertyChanged(nameof(RestoreTabs));
        OnPropertyChanged(nameof(RestoreConnections));
    }

    private sealed record SettingsData(string TextEncoding, bool RestoreTabs = false, bool RestoreConnections = false);
}
