using System.Text.Json;

namespace EMCLDesktop.Services;

// Each entry is independently replaceable, so an interrupted save cannot corrupt the library.
internal sealed class ConfigurationLibrary(string directory)
{
    public const string BundleFormat = "EMCLDesktop.ConfigurationLibrary";
    public static ConfigurationLibrary Default { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EMCLDesktop", "configurations"));

    public IReadOnlyList<string> List()
    {
        if (!Directory.Exists(directory)) return [];
        return Directory.EnumerateFiles(directory, "*.json")
            .Select(Path.GetFileNameWithoutExtension).OfType<string>()
            .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private string PathFor(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
            name != name.Trim() || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Contains('/') || name.Contains('\\'))
            throw new ArgumentException("Введите корректное имя конфигурации без символов пути.");
        return Path.Combine(directory, name + ".json");
    }

    public async Task SaveAsync(string name, byte[] json)
    {
        string path = PathFor(name);
        using var document = JsonDocument.Parse(json);
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(temporary, options))
            {
                await stream.WriteAsync(json);
                await stream.FlushAsync();
            }
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public async Task<byte[]> ExportAsync(IEnumerable<string> names)
    {
        var selected = names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (selected.Length == 0) throw new ArgumentException("Выберите хотя бы один шаблон.");
        var entries = new List<object>(selected.Length);
        foreach (var name in selected)
        {
            using var document = JsonDocument.Parse(await ReadAsync(name));
            entries.Add(new { name, configuration = document.RootElement.Clone() });
        }
        return JsonSerializer.SerializeToUtf8Bytes(new { format = BundleFormat, schemaVersion = 1, templates = entries },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true });
    }

    public async Task<(int Imported, int Skipped)> ImportAsync(JsonElement root)
    {
        if (!root.TryGetProperty("schemaVersion", out var version) || version.GetInt32() != 1 ||
            !root.TryGetProperty("templates", out var templates) || templates.ValueKind != JsonValueKind.Array)
            throw new FormatException("Неподдерживаемый формат набора шаблонов.");
        var entries = new List<(string Name, byte[] Json)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in templates.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("name", out var nameElement) ||
                nameElement.ValueKind != JsonValueKind.String || !entry.TryGetProperty("configuration", out var config) ||
                config.ValueKind != JsonValueKind.Object)
                throw new FormatException("Неполное описание шаблона.");
            var name = nameElement.GetString()!;
            _ = PathFor(name);
            if (!seen.Add(name)) throw new FormatException($"Повторяющийся шаблон: {name}.");
            if (!config.TryGetProperty("format", out var format) || format.ValueKind != JsonValueKind.String ||
                format.GetString() is not ("EMCLDesktop" or "EMCLDirector"))
                throw new FormatException($"Неизвестный формат шаблона «{name}».");
            entries.Add((name, System.Text.Encoding.UTF8.GetBytes(config.GetRawText())));
        }
        var existing = new HashSet<string>(List(), StringComparer.OrdinalIgnoreCase);
        int imported = 0, skipped = 0;
        foreach (var (name, json) in entries)
        {
            if (!existing.Add(name)) { skipped++; continue; }
            await SaveAsync(name, json);
            imported++;
        }
        return (imported, skipped);
    }

    public Task<byte[]> ReadAsync(string name) => File.ReadAllBytesAsync(PathFor(name));
    public void Rename(string oldName, string newName)
    {
        string source = PathFor(oldName);
        string destination = PathFor(newName);
        if (oldName == newName) return;
        if (List().Any(name => !string.Equals(name, oldName, StringComparison.Ordinal) &&
            string.Equals(name, newName, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Шаблон с таким названием уже существует.");
        // A temporary name also permits changing only the letter case on case-insensitive file systems.
        if (string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase))
        {
            string temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
            File.Move(source, temporary);
            try { File.Move(temporary, destination); }
            catch { File.Move(temporary, source); throw; }
        }
        else File.Move(source, destination);
    }
    public void Delete(string name) => File.Delete(PathFor(name));
}
