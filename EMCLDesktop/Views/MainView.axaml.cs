using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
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
        Workspaces = new(Connections);
        InitializeComponent();
        TabStrip.RenameRequested += RenameTab;
        ConnectionSettings.CurrentSectionChanged += SelectConnectionSettingsSection;
        Workspaces.PropertyChanged += WorkspacesPropertyChanged;
        ShowSelectedSession();
    }

    public ConnectionWorkspaceViewModel Connections { get; } = new();
    public WorkspaceTabs Workspaces { get; }
    private MainViewModel? observedViewModel;
    private bool updatingTemplateSelection;
    private int templateSelectionChangeVersion;
    private int batchConnectionVersion;

    private bool CanUseShortcuts => IsEffectivelyEnabled && !DialogOverlay.IsVisible && DataContext is MainViewModel;

    internal void NewTab()
    {
        if (CanUseShortcuts) Workspaces.NewTab();
    }

    internal void CloseSelectedTab()
    {
        if (CanUseShortcuts && Workspaces.SelectedTab is { } tab) Workspaces.Close(tab);
    }

    internal void OpenApplicationSettings()
    {
        if (CanUseShortcuts) Workspaces.Navigate(4);
    }

    private async void ShortcutKeyDown(object? sender, KeyEventArgs e)
    {
        if (!CanUseShortcuts) return;
        var shortcut = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        // macOS reserves Cmd+Tab for switching apps, so also accept Ctrl+Tab there.
        if (e.Key == Key.Tab && (e.KeyModifiers & ~KeyModifiers.Shift) is KeyModifiers.Control or KeyModifiers.Meta)
        {
            e.Handled = true;
            Workspaces.SelectAdjacent(e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            return;
        }

        if (e.KeyModifiers == shortcut)
        {
            switch (e.Key)
            {
                case Key.T:
                    e.Handled = true;
                    NewTab();
                    break;
                case Key.W:
                    e.Handled = true;
                    CloseSelectedTab();
                    break;
                case Key.OemComma when OperatingSystem.IsMacOS():
                    e.Handled = true;
                    OpenApplicationSettings();
                    break;
                case Key.S:
                    e.Handled = true;
                    await SaveSelectedTemplatesAsync();
                    break;
            }
        }
        else if (e.Key == Key.S && e.KeyModifiers == (shortcut | KeyModifiers.Shift))
        {
            e.Handled = true;
            await Connections.SaveAllTemplatesAsync();
        }
    }

    private void WorkspacesPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkspaceTabs.SelectedTab)) ShowSelectedSession();
    }

    private void ShowSelectedSession()
    {
        if (DialogOverlay.IsVisible) CloseObjectDialog();
        templateSelectionChangeVersion++;
        if (observedViewModel is not null) observedViewModel.PropertyChanged -= TemplatePropertyChanged;
        observedViewModel = Connections.SelectedSession;
        observedViewModel.PropertyChanged += TemplatePropertyChanged;
        updatingTemplateSelection = true;
        try
        {
            TemplatesList.SelectedItems?.Clear();
            DataContext = observedViewModel;
        }
        finally { updatingTemplateSelection = false; }
        SyncTemplateSelection();
    }

    private void TemplatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedConfiguration)) SyncTemplateSelection();
    }

    private void SyncTemplateSelection()
    {
        var selected = TemplatesList.SelectedItems;
        if (selected is null || selected.Count > 1) return;
        var name = observedViewModel?.SelectedConfiguration;
        if (name is not null && selected.Contains(name)) return;
        updatingTemplateSelection = true;
        try
        {
            selected.Clear();
            if (name is not null && Connections.SavedConfigurations.Contains(name)) selected.Add(name);
        }
        finally { updatingTemplateSelection = false; }
    }

    private void NavigateClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: string index } && int.TryParse(index, out int section))
            Workspaces.Navigate(section);
    }

    private void NewConnectionClick(object? sender, RoutedEventArgs e) => Workspaces.OpenConnection();

    private void NewInspectorClick(object? sender, RoutedEventArgs e) => Workspaces.NewInspector();

    private void InspectorSourceChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { SelectedItem: ActiveConnectionViewModel connection } &&
            connection.Session != Connections.SelectedSession && !updatingTemplateSelection)
            Workspaces.SelectInspectorSource(connection);
    }

    private void ChooseMeterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { SelectedItem: ActiveConnectionViewModel connection } list) return;
        list.SelectedItem = null;
        Workspaces.OpenMeter(connection);
    }

    private void RenameTab(Control source, WorkspaceTab tab)
    {
        var input = new TextBox { Text = tab.Title, PlaceholderText = "Название вкладки" };
        var save = new Button { Content = "Сохранить", Classes = { "primary" } };
        var cancel = new Button { Content = "Отмена", Classes = { "secondary" } };
        var actions = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, Children = { cancel, save }
        };
        var dialog = new StackPanel
        {
            Spacing = 12, Children = { new TextBlock { Text = "Название вкладки", Classes = { "section-title" } }, input, actions }
        };
        void Save()
        {
            if (string.IsNullOrWhiteSpace(input.Text)) return;
            Workspaces.Rename(tab, input.Text);
            CloseObjectDialog();
        }
        save.Click += (_, _) => Save();
        cancel.Click += (_, _) => CloseObjectDialog();
        input.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter) return;
            Save();
            args.Handled = true;
        };
        ShowObjectDialog(dialog, source, 420);
        input.Focus();
        input.SelectAll();
    }

    private void SelectConnectionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: ActiveConnectionViewModel connection })
            Workspaces.OpenMeter(connection);
    }

    private async void CloseConnectionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: ActiveConnectionViewModel connection })
            await Connections.CloseConnectionAsync(connection);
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

    private void SelectConnectionSettingsSection(string section)
    {
        ConnectionNavigationButton.Classes.Set("selected", section == "Connection");
        AddressNavigationButton.Classes.Set("selected", section == "Address");
        AssociationNavigationButton.Classes.Set("selected", section == "Association");
        HighGmacNavigationButton.Classes.Set("selected", section == "HighGMAC");
        ExchangeNavigationButton.Classes.Set("selected", section == "Exchange");
        AdvancedNavigationButton.Classes.Set("selected", section == "Advanced");
    }

    private void ApplicationSettingsNavigationClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { Tag: string section }) return;
        var target = section switch
        {
            "General" => GeneralSettingsSection,
            "Updates" => UpdateSettingsSection,
            "PacketInspector" => PacketInspectorSettingsSection,
            _ => null
        };
        if (target?.TranslatePoint(new Point(), ApplicationSettingsScroll) is not { } position) return;
        ApplicationSettingsScroll.Offset = new Vector(0, ApplicationSettingsScroll.Offset.Y + position.Y);
        SelectApplicationSettingsSection(section);
    }

    private void ApplicationSettingsScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (e.Source != ApplicationSettingsScroll || ApplicationSettingsScroll.Viewport.Height <= 0) return;
        var scroll = ApplicationSettingsScroll;
        var maxOffset = System.Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
        string section = "General";
        if (maxOffset > 0 && scroll.Offset.Y >= maxOffset - 1)
            section = "Updates";
        else if (PacketInspectorSettingsSection.TranslatePoint(new Point(), scroll) is { } inspector && inspector.Y <= 1)
            section = "PacketInspector";
        SelectApplicationSettingsSection(section);
    }

    private void SelectApplicationSettingsSection(string section)
    {
        GeneralSettingsButton.Classes.Set("selected", section == "General");
        PacketInspectorSettingsButton.Classes.Set("selected", section == "PacketInspector");
        UpdateSettingsButton.Classes.Set("selected", section == "Updates");
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (e.RootVisual is InputElement root)
            root.AddHandler(KeyDownEvent, ShortcutKeyDown, RoutingStrategies.Tunnel);
        DesktopUpdates.Current.StatusChanged += OnUpdateStatusChanged;
        RefreshUpdateSettings();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DesktopUpdates.Current.StatusChanged -= OnUpdateStatusChanged;
        if (e.RootVisual is InputElement root)
            root.RemoveHandler(KeyDownEvent, ShortcutKeyDown);
        base.OnDetachedFromVisualTree(e);
    }

    private void OnUpdateStatusChanged(object? sender, System.EventArgs e) =>
        Dispatcher.UIThread.Post(RefreshUpdateSettings);

    private void RefreshUpdateSettings()
    {
        var updates = DesktopUpdates.Current;
        UpdateStatusText.Text = updates.Status;
        CheckForUpdatesButton.IsEnabled = updates.CanCheckForUpdates;
    }

    private async void CheckForUpdatesClick(object? sender, RoutedEventArgs e)
    {
        var updates = DesktopUpdates.Current;
        await updates.CheckAsync();
        if (updates.IsUpdateReady && TopLevel.GetTopLevel(this) is MainWindow window)
            window.ShowUpdateNotice();
    }

    public void OpenConnectionSettings() => Workspaces.Navigate(3);

    private void TemplateSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not ListBox list || e.Source != list) return;
        int version = ++templateSelectionChangeVersion;
        var selected = list.SelectedItems?.OfType<string>().ToArray() ?? [];
        Connections.SetSelectedTemplates(selected);
        if (updatingTemplateSelection || DataContext is not MainViewModel viewModel) return;
        Connections.InvalidateTemplateSelection();
        if (selected.Length == 0)
        {
            viewModel.IsTemplateEditorOpen = false;
            return;
        }
        if (selected.Length > 1 && selected.Contains(viewModel.SelectedConfiguration))
        {
            viewModel.IsTemplateEditorOpen = true;
            return;
        }
        var name = selected.Length == 1 ? selected[0] : e.AddedItems.OfType<string>().LastOrDefault() ?? selected[^1];
        if (name == viewModel.SelectedConfiguration && viewModel.IsTemplateEditorOpen) return;
        // SelectionChanged can be raised while ListBox is still updating its selection.
        // Opening a template may switch sessions and synchronise the same selection.
        Dispatcher.UIThread.Post(async () =>
        {
            if (version != templateSelectionChangeVersion ||
                !ReferenceEquals(DataContext, viewModel)) return;
            await Connections.OpenTemplateAsync(name);
        });
    }

    private async void SaveTemplatesClick(object? sender, RoutedEventArgs e) => await SaveSelectedTemplatesAsync();

    private async System.Threading.Tasks.Task SaveSelectedTemplatesAsync()
    {
        var names = TemplatesList.SelectedItems?.OfType<string>().ToArray() ?? [];
        if (names.Length < 2)
        {
            if (DataContext is MainViewModel session) await session.SaveToLibraryCommand.ExecuteAsync(null);
            return;
        }
        BatchConnectionStatus.Text = await Connections.ApplyToSelectedTemplatesAsync(names, "save");
    }

    private async void DeleteTemplatesClick(object? sender, RoutedEventArgs e)
    {
        var names = TemplatesList.SelectedItems?.OfType<string>().ToArray() ?? [];
        if (names.Length < 2)
        {
            if (DataContext is MainViewModel session) session.DeleteTemplateCommand.Execute(null);
            return;
        }
        updatingTemplateSelection = true;
        try { BatchConnectionStatus.Text = await Connections.ApplyToSelectedTemplatesAsync(names, "delete"); }
        finally { updatingTemplateSelection = false; }
    }

    private async void RevertTemplatesClick(object? sender, RoutedEventArgs e)
    {
        var names = TemplatesList.SelectedItems?.OfType<string>().ToArray() ?? [];
        if (names.Length < 2)
        {
            if (DataContext is MainViewModel session) await session.RevertTemplateCommand.ExecuteAsync(null);
            return;
        }
        BatchConnectionStatus.Text = await Connections.ApplyToSelectedTemplatesAsync(names, "revert");
    }

    private async void ConnectSelectedTemplatesClick(object? sender, RoutedEventArgs e)
    {
        var names = TemplatesList.SelectedItems?.OfType<string>().ToArray() ?? [];
        if (names.Length < 2) return;
        int version = ++batchConnectionVersion;
        BatchConnectionStatus.Text = $"Подключение выбранных счётчиков ({names.Length})…";
        ConnectMultipleTemplatesButton.IsEnabled = false;
        try
        {
            var status = await Connections.ConnectTemplatesAsync(names);
            if (version == batchConnectionVersion) BatchConnectionStatus.Text = status;
        }
        finally { ConnectMultipleTemplatesButton.IsEnabled = true; }
    }

    private void RenameTemplateClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: string oldName } || DataContext is not MainViewModel) return;
        var input = new TextBox { Text = oldName, PlaceholderText = "Название шаблона" };
        var error = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap, IsVisible = false };
        var save = new Button { Content = "Сохранить", Classes = { "primary" } };
        var cancel = new Button { Content = "Отмена", Classes = { "secondary" } };
        var actions = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, Children = { cancel, save } };
        var dialog = new StackPanel { Spacing = 12, Children =
        {
            new TextBlock { Text = "Переименовать шаблон", Classes = { "section-title" } }, input, error, actions
        } };
        cancel.Click += (_, _) => CloseObjectDialog();
        save.Click += (_, _) =>
        {
            var selection = TemplatesList.SelectedItems?.OfType<string>().ToArray() ?? [];
            updatingTemplateSelection = true;
            try
            {
                Connections.RenameTemplate(oldName, input.Text ?? "");
                TemplatesList.SelectedItems?.Clear();
                foreach (var name in selection)
                {
                    var selected = name == oldName ? (input.Text ?? "").Trim() : name;
                    if (Connections.SavedConfigurations.Contains(selected)) TemplatesList.SelectedItems?.Add(selected);
                }
                CloseObjectDialog();
            }
            catch (System.Exception exception)
            {
                error.Text = exception.Message;
                error.IsVisible = true;
            }
            finally { updatingTemplateSelection = false; }
        };
        input.KeyDown += (_, args) => { if (args.Key == Key.Enter) { save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); args.Handled = true; } };
        ShowObjectDialog(dialog, TemplatesList, 420);
        input.Focus();
        input.SelectAll();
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
                await Connections.ImportConfigurationAsync(stream);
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

    private void OpenCustomObjectClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control source || DataContext is not MainViewModel viewModel) return;
        viewModel.CustomObjectError = "";
        var dialog = new CustomObjectDialog { DataContext = viewModel };
        dialog.CloseRequested += (_, _) => CloseObjectDialog();
        dialog.AddRequested += (_, _) =>
        {
            int previousCount = viewModel.Objects.Count;
            viewModel.AddCustomObjectCommand.Execute(null);
            if (viewModel.Objects.Count > previousCount) CloseObjectDialog();
        };
        ShowObjectDialog(dialog, source, 420);
        dialog.FocusObis();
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
}

public sealed class ProfileSortButton : Button
{
    private bool append;

    protected override Type StyleKeyOverride => typeof(Button);

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        append = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        base.OnPointerPressed(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space)
            append = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        base.OnKeyDown(e);
    }

    protected override void OnClick()
    {
        base.OnClick();
        if (DataContext is ProfileColumnViewModel column)
            column.SortRequested?.Invoke(append);
        append = false;
    }
}
