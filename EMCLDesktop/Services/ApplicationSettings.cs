using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;

namespace EMCLDesktop.Services;

public sealed class ApplicationSettings : ObservableObject
{
    public static ApplicationSettings Default { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EMCLDesktop", "settings.json"));

    private readonly string path;
    private string textEncoding = "ASCII";
    private string? error;

    public ApplicationSettings(string path)
    {
        this.path = path;
        try
        {
            if (!File.Exists(path)) return;
            var saved = JsonSerializer.Deserialize<SettingsData>(File.ReadAllText(path));
            if (saved?.TextEncoding is { } encoding && TextEncodings.Contains(encoding)) textEncoding = encoding;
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
        get => textEncoding;
        set
        {
            if (!TextEncodings.Contains(value) || value == textEncoding) return;
            string? temp = null;
            try
            {
                string? directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(new SettingsData(value)));
                File.Move(temp, path, true);
                Error = null;
                SetProperty(ref textEncoding, value);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Error = $"Не удалось сохранить настройки: {exception.Message}";
                OnPropertyChanged(nameof(TextEncoding));
            }
            finally
            {
                if (temp is not null)
                    try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    private sealed record SettingsData(string? TextEncoding);
}
