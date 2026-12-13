using System.Text.Json;
using EMCLDesktop.ViewModels;

namespace EMCLDesktop.Services;

// The profile belongs to the application, not to an individual connection or saved tree.
internal sealed class CustomObjectProfile
{
    public static CustomObjectProfile Default { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EMCLDesktop", "custom-obis.json"));

    private readonly string path;
    private SavedCatalog catalog = new([]);
    private readonly Exception? loadError;
    public event EventHandler? Changed;

    public CustomObjectProfile(string path)
    {
        this.path = path;
        try
        {
            if (!File.Exists(path)) return;
            var loaded = JsonSerializer.Deserialize<SavedCatalog>(File.ReadAllText(path), SavedConfiguration.JsonOptions)
                ?? throw new FormatException("Профиль пользовательских OBIS пуст.");
            _ = SavedConfiguration.RestoreCatalog(loaded, forceCustom: true);
            catalog = loaded;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or FormatException or ArgumentException or InvalidOperationException)
        {
            loadError = error;
        }
    }

    public string? LoadError => loadError?.Message;
    public MeterObjectViewModel[] GetObjects() => SavedConfiguration.RestoreCatalog(catalog, forceCustom: true);

    public void AddMissing(IEnumerable<MeterObjectViewModel> objects)
    {
        if (loadError is not null)
            throw new InvalidOperationException($"Профиль пользовательских OBIS не загружен: {loadError.Message}");
        var existing = GetObjects().ToList();
        var names = existing.Select(obj => obj.LogicalName).ToHashSet();
        var additions = objects.Where(obj => names.Add(obj.LogicalName)).ToArray();
        if (additions.Length == 0) return;
        existing.AddRange(additions);
        var updated = SavedConfiguration.CaptureCatalog(existing);
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, options))
                JsonSerializer.Serialize(stream, updated, SavedConfiguration.JsonOptions);
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        catalog = updated;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
