using System.Collections.Specialized;
using System.ComponentModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using EMCLDesktop.Services;

namespace EMCLDesktop.ViewModels;

public partial class MainViewModel
{
    private static readonly string[] TemplateSettingNames =
    [
        nameof(Transport), nameof(SerialPortName), nameof(SerialBaudRate), nameof(SerialDataBits),
        nameof(SerialParity), nameof(SerialStopBits), nameof(SerialHandshake), nameof(SerialDtrEnable),
        nameof(SerialRtsEnable), nameof(Host), nameof(TcpPort), nameof(Framing), nameof(ClientAddress),
        nameof(ServerAddress), nameof(ServerPhysicalAddress), nameof(ExtendedHdlcAddress),
        nameof(UseHdlcLinkParameters), nameof(HdlcMaxTxBytes), nameof(HdlcMaxRxBytes),
        nameof(HdlcInformationFrameRetryCount), nameof(HdlcAcknowledgementTimeoutSeconds),
        nameof(HdlcDmRetryDelaySeconds), nameof(AssociationVersion), nameof(AssociationObis),
        nameof(UseSeparateHlsAssociationObis), nameof(HlsAssociationObis), nameof(Authentication),
        nameof(GmacAuthenticationKey), nameof(GmacBlockCipherKey), nameof(GmacClientSystemTitle),
        nameof(GmacServerSystemTitle), nameof(GmacInitialCounter), nameof(Password), nameof(PasswordFormat),
        nameof(UseFixedInvokeC1), nameof(UseHighPriority), nameof(IgnoreInvokeIdValidation),
        nameof(ConnectTimeoutSeconds), nameof(IdleTimeoutSeconds), nameof(KeepAliveEnabled), nameof(KeepAliveIntervalSeconds),
        nameof(UseSeparateKeepAliveObis), nameof(KeepAliveObis), nameof(MaxReceivePduSize),
        nameof(IgnoreIdenticalObjectListEntries)
    ];
    private static readonly HashSet<string> TemplateSettingSet = new(TemplateSettingNames);
    private string? savedTemplateState;
    private bool templateChildrenNeedRebind;
    private readonly List<Action> templateChangeUnsubscribe = [];
    [ObservableProperty] public partial bool HasUnsavedTemplateChanges { get; private set; }

    private void InitializeTemplateTracking()
    {
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is { } name && TemplateSettingSet.Contains(name)) UpdateTemplateChanges();
            else if (e.PropertyName is nameof(IsBusy) or nameof(IsReading) && !IsBusy && !IsReading)
            {
                if (templateChildrenNeedRebind) RebindTemplateChildren();
                UpdateTemplateChanges();
            }
        };
        foreach (var option in ConformanceOptions) option.PropertyChanged += TemplateNestedChanged;
        HdlcRetryEditor.PropertyChanged += TemplateNestedChanged;
        ((INotifyCollectionChanged)HdlcRetryEditor.Steps).CollectionChanged += TemplateCollectionChanged;
        Objects.CollectionChanged += TemplateCollectionChanged;
        RebindTemplateChildren();
    }

    private void TemplateNestedChanged(object? sender, PropertyChangedEventArgs e) => UpdateTemplateChanges();
    private void TemplateCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (IsBusy || IsReading) { templateChildrenNeedRebind = true; return; }
        RebindTemplateChildren();
        UpdateTemplateChanges();
    }

    private void RebindTemplateChildren()
    {
        templateChildrenNeedRebind = false;
        foreach (var unsubscribe in templateChangeUnsubscribe) unsubscribe();
        templateChangeUnsubscribe.Clear();
        void Watch(INotifyPropertyChanged item)
        {
            item.PropertyChanged += TemplateNestedChanged;
            templateChangeUnsubscribe.Add(() => item.PropertyChanged -= TemplateNestedChanged);
        }
        void WatchCollection(INotifyCollectionChanged items)
        {
            items.CollectionChanged += TemplateCollectionChanged;
            templateChangeUnsubscribe.Add(() => items.CollectionChanged -= TemplateCollectionChanged);
        }
        foreach (var step in HdlcRetryEditor.Steps) Watch(step);
        foreach (var obj in Objects.Where(obj => !obj.IsCustom))
        {
            WatchCollection(obj.Attributes);
            WatchCollection(obj.Methods);
            foreach (var attribute in obj.Attributes) Watch(attribute);
            foreach (var method in obj.Methods) Watch(method);
        }
    }

    private string CaptureTemplateState() => JsonSerializer.Serialize(new
    {
        Settings = TemplateSettingNames.Select(name => GetType().GetProperty(name)!.GetValue(this)).ToArray(),
        Conformance = ConformanceOptions.Select(option => option.IsSelected).ToArray(),
        Retry = HdlcRetryEditor.Capture(),
        Catalog = SavedConfiguration.CaptureCatalog(Objects.Where(obj => !obj.IsCustom), catalogAssociation)
    });

    internal void ResetTemplateChanges()
    {
        savedTemplateState = CaptureTemplateState();
        HasUnsavedTemplateChanges = false;
    }

    private void UpdateTemplateChanges()
    {
        if (savedTemplateState is not null && !IsBusy && !IsReading)
            HasUnsavedTemplateChanges = savedTemplateState != CaptureTemplateState();
    }
}
