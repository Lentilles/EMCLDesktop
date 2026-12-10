using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using EMCLDesktop.Services;
using EMCLDesktop.ViewModels;
using System.Text;
using System.Linq;
using System.IO;
using System.Text.Json;
using System.ComponentModel;

namespace EMCLDesktop.Views;

public partial class MainView : UserControl
{
    public MainView()
    {
        InitializeComponent();
        DataContextChanged += MainViewDataContextChanged;
    }

    private MainViewModel? observedViewModel;
    private bool updatingTemplateSelection;

    private void MainViewDataContextChanged(object? sender, System.EventArgs e)
    {
        if (observedViewModel is not null) observedViewModel.PropertyChanged -= TemplatePropertyChanged;
        observedViewModel = DataContext as MainViewModel;
        if (observedViewModel is not null) observedViewModel.PropertyChanged += TemplatePropertyChanged;
    }

    private void TemplatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.SelectedConfiguration) || observedViewModel is null) return;
        var name = observedViewModel.SelectedConfiguration;
        if (name is not null && TemplatesList.SelectedItems?.Contains(name) == true) return;
        updatingTemplateSelection = true;
        try
        {
            TemplatesList.SelectedItems?.Clear();
            if (name is not null) TemplatesList.SelectedItems?.Add(name);
        }
        finally { updatingTemplateSelection = false; }
    }

    private void NavigateClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: string index } &&
            DataContext is MainViewModel viewModel && int.TryParse(index, out int section))
            viewModel.SelectedTabIndex = section;
    }

    private async void AboutClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control source) return;
        if (TopLevel.GetTopLevel(this) is Window owner && Application.Current is App app)
        {
            await app.ShowAboutAsync(owner);
            return;
        }

        var dialog = new AboutContent();
        dialog.CloseRequested += (_, _) => CloseObjectDialog();
        ShowObjectDialog(dialog, source, 480);
        dialog.FocusClose();
    }

    private void SettingsNavigationClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: string section })
            ConnectionSettings.NavigateTo(section);
    }

    public void OpenConnectionSettings()
    {
        if (DataContext is MainViewModel viewModel)
            viewModel.SelectedTabIndex = 3;
    }

    private async void TemplateSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (updatingTemplateSelection || sender is not ListBox list || DataContext is not MainViewModel viewModel) return;
        var selected = list.SelectedItems?.OfType<string>().ToArray() ?? [];
        if (selected.Length != 1)
        {
            viewModel.IsTemplateEditorOpen = false;
            return;
        }
        var name = selected[0];
        if (name == viewModel.SelectedConfiguration && viewModel.IsTemplateEditorOpen) return;
        if (!await viewModel.OpenFromLibraryAsync(name))
        {
            updatingTemplateSelection = true;
            try
            {
                list.SelectedItems?.Clear();
                if (viewModel.SelectedConfiguration is { } previous && viewModel.SavedConfigurations.Contains(previous))
                    list.SelectedItems?.Add(previous);
            }
            finally { updatingTemplateSelection = false; }
        }
    }

    private async void LoadConfigurationClick(object? sender, RoutedEventArgs e) =>
        await LoadConfigurationAsync();

    public async System.Threading.Tasks.Task LoadConfigurationAsync()
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null || DataContext is not MainViewModel viewModel ||
            viewModel.IsBusy || viewModel.IsReading) return;
        try
        {
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Откройте конфигурацию EMCL Desktop или EMCL.Examples",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("JSON") { Patterns = ["*.json"] }]
            });
            if (files.Count == 0) return;
            await using var input = await files[0].OpenReadAsync();
            using var stream = new MemoryStream();
            await input.CopyToAsync(stream);
            stream.Position = 0;
            using var document = await JsonDocument.ParseAsync(stream);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("format", out var format) &&
                format.ValueKind == JsonValueKind.String && format.GetString() == ConfigurationLibrary.BundleFormat)
                await viewModel.ImportTemplatesAsync(document.RootElement);
            else
            {
                stream.Position = 0;
                await viewModel.LoadConfigurationAsync(stream);
            }
        }
        catch (System.Exception error)
        {
            viewModel.ReportError($"Не удалось открыть конфигурацию: {error.Message}");
        }
    }

    private async void SaveConfigurationClick(object? sender, RoutedEventArgs e) =>
        await SaveConfigurationAsync(saveAll: false);

    private async void SaveAllConfigurationsClick(object? sender, RoutedEventArgs e) =>
        await SaveConfigurationAsync(saveAll: true);

    private async System.Threading.Tasks.Task SaveConfigurationAsync(bool saveAll)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null || DataContext is not MainViewModel viewModel ||
            viewModel.IsBusy || viewModel.IsReading) return;
        try
        {
            var names = saveAll ? viewModel.SavedConfigurations.ToArray() :
                TemplatesList.SelectedItems?.OfType<string>().ToArray() ?? [];
            var json = await viewModel.ExportTemplatesAsync(names);
            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Сохранить шаблоны (пароли и ключи будут записаны в JSON)",
                SuggestedFileName = "emcldesktop-templates.json",
                DefaultExtension = "json",
                FileTypeChoices = [new FilePickerFileType("JSON") { Patterns = ["*.json"] }]
            });
            if (file is null) return;
            await using var stream = await file.OpenWriteAsync();
            if (stream.CanSeek) stream.SetLength(0);
            await stream.WriteAsync(json);
            await stream.FlushAsync();
            viewModel.Status = $"Сохранено шаблонов: {names.Length}.";
        }
        catch (System.Exception error)
        {
            viewModel.ReportError($"Не удалось сохранить конфигурацию: {error.Message}");
        }
    }

    private async void CopyObisClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: MeterObjectViewModel obj } ||
            DataContext is not MainViewModel viewModel ||
            TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        try
        {
            await clipboard.SetTextAsync(obj.Obis);
            viewModel.Status = $"OBIS {obj.Obis} скопирован.";
        }
        catch (System.Exception error)
        {
            viewModel.ReportError($"Не удалось скопировать OBIS: {error.Message}");
        }
    }

    private async void CopyStatusClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel || !viewModel.HasStatusError || string.IsNullOrEmpty(viewModel.Status) ||
            TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;

        var status = viewModel.Status;
        try
        {
            await clipboard.SetTextAsync(status);
        }
        catch (System.Exception error)
        {
            viewModel.ReportError($"Не удалось скопировать сообщение: {error.Message}. {status}");
        }
    }

    private async void CopyTraceClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel ||
            TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        var trace = viewModel.GetTraceSnapshot();
        if (trace.Length == 0) return;
        try
        {
            await clipboard.SetTextAsync(trace);
            viewModel.Status = "Трассировка скопирована.";
        }
        catch (System.Exception error)
        {
            viewModel.ReportError($"Не удалось скопировать трассировку: {error.Message}");
        }
    }

    private async void SaveTraceClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel ||
            TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        var trace = viewModel.GetTraceSnapshot();
        if (trace.Length == 0) return;
        try
        {
            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Сохранить трассировку EMCL Desktop",
                SuggestedFileName = "emcldesktop-trace.txt",
                DefaultExtension = "txt",
                FileTypeChoices = [new FilePickerFileType("Текст") { Patterns = ["*.txt"] }]
            });
            if (file is null) return;
            await using var stream = await file.OpenWriteAsync();
            await viewModel.SaveTraceAsync(stream);
        }
        catch (System.Exception error)
        {
            viewModel.ReportError($"Не удалось сохранить трассировку: {error.Message}");
        }
    }

    private void SelectObjectClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: MeterObjectViewModel obj } &&
            DataContext is MainViewModel viewModel)
            viewModel.SelectedObject = obj;
    }

    private async void ReadAttributeClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: AttributeViewModel attribute } &&
            DataContext is MainViewModel viewModel)
            await viewModel.ReadAttributeAsync(attribute);
    }

    private Control? dialogTrigger;

    private void BrowseAttributeClick(object? sender, RoutedEventArgs e) => OpenAttributeDialog(sender, edit: false);

    private void EditAttributeClick(object? sender, RoutedEventArgs e) => OpenAttributeDialog(sender, edit: true);

    private void OpenAttributeDialog(object? sender, bool edit)
    {
        if (sender is not Control { DataContext: AttributeViewModel attribute } source ||
            DataContext is not MainViewModel { SelectedObject: { } obj } viewModel)
            return;

        var dialog = new AttributeDialog { DataContext = new AttributeDialogViewModel(viewModel, obj, attribute, edit) };
        dialog.CloseRequested += (_, _) => CloseObjectDialog();
        ShowObjectDialog(dialog, source, 680);
        dialog.FocusAction();
    }

    private void OpenMethodClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: MethodViewModel method } source ||
            DataContext is not MainViewModel viewModel) return;

        var dialog = new MethodDialog { DataContext = method };
        dialog.CloseRequested += (_, _) => CloseObjectDialog();
        dialog.InvokeRequested += async (_, _) =>
        {
            CloseObjectDialog();
            await viewModel.InvokeMethodAsync(method);
        };
        ShowObjectDialog(dialog, source, 420);
        dialog.FocusAction();
    }

    private void ShowObjectDialog(Control dialog, Control source, double width)
    {
        dialogTrigger = source;
        ObjectDialog.Width = Math.Min(width, Math.Max(0, Bounds.Width - 32));
        ObjectDialog.MaxHeight = Math.Max(0, Bounds.Height - 32);
        ObjectDialog.Content = dialog;
        Workspace.IsEnabled = false;
        DialogOverlay.IsVisible = true;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (!DialogOverlay.IsVisible || ObjectDialog.Content is not Control dialog) return;
        ObjectDialog.Width = Math.Min(dialog switch { AttributeDialog => 680, AboutContent => 480, _ => 420 },
            Math.Max(0, e.NewSize.Width - 32));
        ObjectDialog.MaxHeight = Math.Max(0, e.NewSize.Height - 32);
    }

    private void DialogKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        CloseObjectDialog();
        e.Handled = true;
    }

    private void CloseObjectDialog()
    {
        DialogOverlay.IsVisible = false;
        ObjectDialog.Content = null;
        Workspace.IsEnabled = true;
        dialogTrigger?.Focus();
        dialogTrigger = null;
    }

    private async void ReadProfileClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: MeterObjectViewModel obj } &&
            DataContext is MainViewModel viewModel)
            await viewModel.ReadProfileAsync(obj);
    }

    private void ProfilePreviousPageClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: ProfileTableViewModel table })
            table.PreviousPage();
    }

    private void ProfileNextPageClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: ProfileTableViewModel table })
            table.NextPage();
    }
}
