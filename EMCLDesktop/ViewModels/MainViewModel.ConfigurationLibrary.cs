using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EMCLDesktop.Services;

namespace EMCLDesktop.ViewModels;

public partial class MainViewModel
{
    public ObservableCollection<string> SavedConfigurations { get; }
    [ObservableProperty] public partial string ConfigurationName { get; set; } = "";
    [ObservableProperty] public partial string? SelectedConfiguration { get; set; }
    [ObservableProperty] public partial bool IsTemplateEditorOpen { get; set; }
    [ObservableProperty] public partial bool IsNewTemplate { get; set; }
    public bool CanDeleteTemplate => IsTemplateEditorOpen && !IsNewTemplate && SelectedConfiguration is not null;

    partial void OnIsTemplateEditorOpenChanged(bool value) => OnPropertyChanged(nameof(CanDeleteTemplate));
    partial void OnIsNewTemplateChanged(bool value) => OnPropertyChanged(nameof(CanDeleteTemplate));
    partial void OnSelectedConfigurationChanged(string? value) => OnPropertyChanged(nameof(CanDeleteTemplate));

    private void RefreshSavedConfigurations()
    {
        var names = ConfigurationLibrary.Default.List();
        var currentNames = names.ToHashSet(StringComparer.Ordinal);
        for (int i = SavedConfigurations.Count - 1; i >= 0; i--)
            if (!currentNames.Contains(SavedConfigurations[i])) SavedConfigurations.RemoveAt(i);
        for (int i = 0; i < names.Count; i++)
        {
            int currentIndex = SavedConfigurations.IndexOf(names[i]);
            if (currentIndex < 0) SavedConfigurations.Insert(i, names[i]);
            else if (currentIndex != i) SavedConfigurations.Move(currentIndex, i);
        }
    }

    internal void RefreshTemplates()
    {
        try { RefreshSavedConfigurations(); }
        catch (Exception error) { ReportError($"Не удалось загрузить список конфигураций: {error.Message}"); }
    }

    internal void BeginTemplate()
    {
        if (!CanEditConnectionSettings) return;
        SelectedConfiguration = null;
        ConfigurationName = "";
        IsNewTemplate = true;
        savedTemplateState = null;
        HasUnsavedTemplateChanges = false;
        IsTemplateEditorOpen = true;
        Status = "Новый шаблон использует текущие параметры и дерево. Укажите название и сохраните его.";
    }

    [RelayCommand]
    private async Task SaveToLibraryAsync()
    {
        if (!CanEditConfiguration || (!IsTemplateEditorOpen && SelectedConfiguration is null)) return;
        try
        {
            var name = IsNewTemplate ? ConfigurationName.Trim() : SelectedConfiguration!;
            if (IsNewTemplate && SavedConfigurations.Contains(name, StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException("Шаблон с таким названием уже существует.");
            using var stream = new MemoryStream();
            await SaveConfigurationAsync(stream);
            if (stream.Length == 0) return;
            await ConfigurationLibrary.Default.SaveAsync(name, stream.ToArray());
            SelectedConfiguration = null;
            RefreshSavedConfigurations();
            SelectedConfiguration = name;
            ConfigurationName = name;
            IsNewTemplate = false;
            IsTemplateEditorOpen = true;
            ResetTemplateChanges();
            Status = $"Шаблон «{name}» сохранён.";
        }
        catch (Exception error) { ReportError($"Не удалось сохранить шаблон: {error.Message}"); }
    }

    public async Task<bool> OpenFromLibraryAsync(string name)
    {
        if (!CanEditConfiguration) return false;
        try
        {
            var bytes = await ConfigurationLibrary.Default.ReadAsync(name);
            using var stream = new MemoryStream(bytes, writable: false);
            if (!await LoadConfigurationAsync(stream)) return false;
            SelectedConfiguration = name;
            ConfigurationName = name;
            IsNewTemplate = false;
            IsTemplateEditorOpen = true;
            ResetTemplateChanges();
            return true;
        }
        catch (Exception error) { ReportError($"Не удалось открыть шаблон: {error.Message}"); return false; }
    }

    [RelayCommand]
    private async Task RevertTemplateAsync()
    {
        if (!HasUnsavedTemplateChanges || !CanEditConnectionSettings || SelectedConfiguration is not { } name) return;
        if (await OpenFromLibraryAsync(name)) Status = $"Изменения шаблона «{name}» отменены.";
    }

    internal void DetachDeletedTemplate()
    {
        SelectedConfiguration = null;
        IsTemplateEditorOpen = false;
        IsNewTemplate = false;
        ConfigurationName = "";
        savedTemplateState = null;
        HasUnsavedTemplateChanges = false;
        ActiveConnection?.DetachTemplate();
    }

    public async Task<byte[]> ExportTemplatesAsync(IEnumerable<string> names) =>
        await ConfigurationLibrary.Default.ExportAsync(names);

    public async Task ImportTemplatesAsync(System.Text.Json.JsonElement bundle)
    {
        try
        {
            var (imported, skipped) = await ConfigurationLibrary.Default.ImportAsync(bundle);
            SelectedConfiguration = null;
            IsTemplateEditorOpen = false;
            savedTemplateState = null;
            HasUnsavedTemplateChanges = false;
            RefreshSavedConfigurations();
            Status = $"Импортировано шаблонов: {imported}. Пропущено уже существующих: {skipped}.";
        }
        catch (Exception error)
        {
            try { RefreshSavedConfigurations(); } catch { /* Preserve the original import error. */ }
            ReportError($"Не удалось импортировать шаблоны: {error.Message}");
        }
    }

    [RelayCommand]
    private void DeleteTemplate()
    {
        if (!CanEditConfiguration || !CanDeleteTemplate || SelectedConfiguration is not { } name) return;
        try
        {
            ConfigurationLibrary.Default.Delete(name);
            SelectedConfiguration = null;
            IsTemplateEditorOpen = false;
            savedTemplateState = null;
            HasUnsavedTemplateChanges = false;
            ConfigurationName = "";
            RefreshSavedConfigurations();
            Status = $"Шаблон «{name}» удалён.";
        }
        catch (Exception error) { ReportError($"Не удалось удалить шаблон: {error.Message}"); }
    }
}
