using System.Collections.Immutable;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using EMCL.Core.Codecs;
using EMCL.Core.Objects;
using EMCL.Core.Values;
using EMCL.Objects.ProfileGeneric;
using EMCLDesktop.Services;

namespace EMCLDesktop.ViewModels;

public sealed partial class MeterObjectViewModel(LogicalName logicalName, ushort classId, byte classVersion,
    string? className) : ObservableObject
{
    internal const string UnknownClassName = "Неизвестный класс";

    private static readonly IReadOnlyList<ProfileReadModeOption> readModes =
    [
        new(ProfileReadMode.All, "Весь буфер"),
        new(ProfileReadMode.First, "Первые N записей"),
        new(ProfileReadMode.Last, "Последние N записей"),
        new(ProfileReadMode.Entries, "По номерам записей"),
        new(ProfileReadMode.Dates, "По датам")
    ];

    public LogicalName LogicalName { get; } = logicalName;
    public string Obis => LogicalName.ToString();
    public ushort ClassId { get; } = classId;
    public byte ClassVersion { get; } = classVersion;
    public string ClassName { get; } = className ?? UnknownClassName;
    public bool IsCustom { get; init; }
    public string? ObjectListError { get; init; }
    public bool HasObjectListError => !string.IsNullOrWhiteSpace(ObjectListError);
    public string Title => $"{Obis}  ·  {ClassName}";
    public bool IsProfileGeneric => ClassId == CosemClassIds.ProfileGeneric;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProfileRecords), nameof(ShowObjectMembers))]
    public partial int ProfileModeIndex { get; set; }
    public bool ShowProfileRecords => IsProfileGeneric && ProfileModeIndex == 0;
    public bool ShowObjectMembers => !ShowProfileRecords;
    public IReadOnlyList<ProfileReadModeOption> ProfileReadModes => readModes;
    public ObservableCollection<ProfileCaptureColumnViewModel> ProfileCaptureColumns { get; } = [];
    [ObservableProperty] public partial bool IsSelected { get; set; }
    [ObservableProperty] public partial bool IsProfileReadEnabled { get; set; } = true;
    [ObservableProperty] public partial ProfileReadModeOption SelectedProfileReadMode { get; set; } = readModes[0];
    [ObservableProperty] public partial string ProfileCountText { get; set; } = "10";
    [ObservableProperty] public partial string ProfileFirstEntryText { get; set; } = "1";
    [ObservableProperty] public partial string ProfileLastEntryText { get; set; } = "10";
    [ObservableProperty] public partial DateTimeOffset? ProfileFromDate { get; set; } = DateTimeOffset.Now.AddDays(-7);
    [ObservableProperty] public partial DateTimeOffset? ProfileToDate { get; set; } = DateTimeOffset.Now;
    [ObservableProperty] public partial string ProfileTimeZone { get; set; } = DateTimeOffset.Now.ToString("zzz");
    [ObservableProperty] public partial ProfileCaptureColumnViewModel? SelectedProfileCaptureColumn { get; set; }
    [ObservableProperty] public partial ProfileTableViewModel? ProfileTable { get; set; }
    [ObservableProperty] public partial string ProfileTableStatus { get; set; } =
        "Нажмите «Считать профиль», чтобы увидеть записи.";
    public bool HasProfileTable => ProfileTable is not null;
    public bool IsProfileCountMode => SelectedProfileReadMode.Mode is ProfileReadMode.First or ProfileReadMode.Last;
    public bool IsProfileEntryRangeMode => SelectedProfileReadMode.Mode == ProfileReadMode.Entries;
    public bool IsProfileDateRangeMode => SelectedProfileReadMode.Mode == ProfileReadMode.Dates;
    public DlmsValue? ProfileBuffer { get; set; }
    public DlmsValue? ProfileCaptureObjects { get; set; }
    public ObservableCollection<AttributeViewModel> Attributes { get; } = [];
    public ObservableCollection<MethodViewModel> Methods { get; } = [];

    partial void OnProfileTableChanged(ProfileTableViewModel? value) =>
        OnPropertyChanged(nameof(HasProfileTable));

    partial void OnSelectedProfileReadModeChanged(ProfileReadModeOption value)
    {
        OnPropertyChanged(nameof(IsProfileCountMode));
        OnPropertyChanged(nameof(IsProfileEntryRangeMode));
        OnPropertyChanged(nameof(IsProfileDateRangeMode));
    }
}

public enum ProfileReadMode { All, First, Last, Entries, Dates }

public sealed record ProfileReadModeOption(ProfileReadMode Mode, string Title)
{
    public override string ToString() => Title;
}

public sealed record ProfileCaptureColumnViewModel(CaptureObject Capture, string Name, DlmsType WireType)
{
    public string Title => $"{Capture.LogicalName} · {Name}" +
        (Capture.DataIndex == 0 ? "" : $" · элемент {Capture.DataIndex}");
}

public sealed partial class AttributeViewModel(sbyte index, string? name, string? type,
    string access, bool canRead) : DlmsValuePreviewViewModel
{
    internal const string UnknownName = "Неизвестный атрибут";
    internal const string UnspecifiedType = "Тип не указан";

    private bool hasOpenedWriteEditor;
    private IReadOnlyList<OctetStringPreview>? writeOctetPreviews;

    public sbyte Index { get; } = index;
    public string Name { get; } = name ?? UnknownName;
    public bool HasDeclaredType { get; } = type is not null;
    [ObservableProperty] public partial string Type { get; set; } = type ?? UnspecifiedType;
    public string Access { get; } = access;
    internal byte? RawAccessMode { get; init; }
    public bool CanRead { get; } = canRead;
    [ObservableProperty] public partial bool IsReadEnabled { get; set; } = true;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayedValue), nameof(ValueSummary))]
    public partial string Value { get; set; } = "Не считано";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WriteHint))]
    public partial OctetStringFormat WriteOctetFormat { get; private set; } = OctetStringFormat.Hex;
    public IReadOnlyList<OctetStringFormat> WriteOctetFormats => OctetStringFormat.Options;
    public IReadOnlyList<OctetStringPreview> WriteOctetPreviews
    {
        get
        {
            if (writeOctetPreviews is null)
            {
                writeOctetPreviews = WriteOctetFormats.Select(format => new OctetStringPreview(format, null)).ToArray();
                RefreshWriteOctetPreviews();
            }
            return writeOctetPreviews;
        }
    }
    public IReadOnlyList<DlmsType> WriteTypes => DlmsValueEditor.Types;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WriteHint), nameof(IsWritingOctets))]
    public partial DlmsType? WriteType { get; set; } = DlmsTypeText.Parse(type);
    [ObservableProperty] public partial string WriteText { get; set; } = "";
    [ObservableProperty] public partial string WriteStatus { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanToggleWriteEditor))]
    public partial bool IsWriteEnabled { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanToggleWriteEditor), nameof(WriteEditorAction))]
    public partial bool IsWriteEditorOpen { get; set; }
    [ObservableProperty] public partial string? WriteUnavailableReason { get; set; } = "Подключитесь к счётчику для записи.";
    [ObservableProperty] public partial bool CanUseReadValue { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReadOctets), nameof(HasReadFormats), nameof(HasReadNumber), nameof(DisplayedValue), nameof(NumericHexValue), nameof(HasScalarDetails), nameof(HasPlainSummary), nameof(ValueSummary), nameof(HasInlineInteger), nameof(InlineIntegerHex))]
    public partial DlmsValue? LastReadValue { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReadValueTree), nameof(ShowReadValueTree), nameof(HasValueBrowser), nameof(HasScalarDetails), nameof(HasPlainSummary), nameof(ValueSummary))]
    public partial IReadOnlyList<DlmsValueNodeViewModel> ReadValueNodes { get; private set; } = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowReadValueTree))]
    public partial bool UseTextValueView { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingValue), nameof(HasValueBrowser), nameof(HasScalarDetails),
        nameof(HasPlainSummary), nameof(ValueSummary), nameof(HasInlineInteger), nameof(InlineIntegerHex))]
    public partial DlmsValue? PendingValue { get; internal set; }
    public bool HasPendingValue => PendingValue is not null;
    public bool HasValueBrowser => PendingValue is { } pending
        ? !DlmsDisplay.CollectionItems(pending).IsDefault : HasReadValueTree;
    private DlmsValue? SummaryValue => PendingValue ?? LastReadValue;
    public bool HasInlineInteger => DlmsDisplay.IsInteger(SummaryValue?.Type);
    public string InlineIntegerHex => SummaryValue is { } value && DlmsDisplay.IsInteger(value.Type)
        ? DlmsDisplay.NumericHex(value) : "";
    public bool HasScalarDetails => !HasValueBrowser && !HasInlineInteger &&
        SummaryValue is { Type: not (DlmsType.Enum or DlmsType.Boolean) };
    public bool HasPlainSummary => !HasValueBrowser && !HasScalarDetails && !HasInlineInteger;

    public string ValueSummary => PendingValue switch
    {
        { } pending when DlmsDisplay.IsNumeric(pending.Type) => DlmsDisplay.NumericDecimal(pending),
        { } pending => CollectionSummary(pending) ?? DlmsDisplay.Value(pending),
        _ => ReadValueNodes.FirstOrDefault()?.CompactSummary ?? DisplayedValue
    };

    private static string? CollectionSummary(DlmsValue value) =>
        DlmsDisplay.CollectionItems(value) is { IsDefault: false } items ? $"{value.Type} [{items.Length}]" : null;

    public bool HasReadValueTree => ReadValueNodes.Count != 0;
    public bool ShowReadValueTree => HasReadValueTree && !UseTextValueView;
    public bool IsWritingOctets => WriteType == DlmsType.OctetString;
    protected override DlmsValue? PreviewValue => LastReadValue;
    protected override string PreviewText => Value;
    public bool CanToggleWriteEditor => IsWriteEditorOpen || IsWriteEnabled;
    public string WriteEditorAction => IsWriteEditorOpen ? "Свернуть" : "Изменить";
    public string WriteHint => WriteType switch
    {
        DlmsType.OctetString when WriteOctetFormat != OctetStringFormat.Hex =>
            $"Текст в кодировке {WriteOctetFormat}. Пробелы сохраняются.",
        { } selected => DlmsValueEditor.Hint(selected),
        _ => "Выберите тип. Для неизвестного типа сначала считайте значение или укажите тип вручную."
    };

    partial void OnWriteTypeChanged(DlmsType? value) => WriteStatus = "";
    partial void OnWriteTextChanged(string value)
    {
        WriteStatus = "";
        RefreshWriteOctetPreviews();
    }
    partial void OnWriteOctetFormatChanged(OctetStringFormat value) => RefreshWriteOctetPreviews();
    partial void OnLastReadValueChanged(DlmsValue? value) => RefreshOctetPreviews(value);

    private void RefreshWriteOctetPreviews()
    {
        if (writeOctetPreviews is null) return;
        DlmsValue? value;
        try { value = DlmsValue.Octets(WriteOctetFormat.Parse(WriteText)); }
        catch (FormatException) { value = null; }
        foreach (var preview in writeOctetPreviews) preview.UpdateValue(value);
    }

    public void ToggleWriteEditor()
    {
        if (!CanToggleWriteEditor) return;
        if (!hasOpenedWriteEditor)
        {
            WriteOctetFormat = ReadOctetFormat is { CanParse: true } format ? format : OctetStringFormat.Hex;
            UseReadValue();
            hasOpenedWriteEditor = true;
        }
        IsWriteEditorOpen = !IsWriteEditorOpen;
    }

    public void RememberReadValue(DlmsValue value)
    {
        LastReadValue = value;
        var items = DlmsDisplay.CollectionItems(value);
        ReadValueNodes = items.IsDefault ? [] : [DlmsValueNodeViewModel.Collection(value.Type, items)];
        CanUseReadValue = true;
        if (WriteType is null) WriteType = value.Type;
    }

    public void ForgetReadValue()
    {
        LastReadValue = null;
        ReadValueNodes = [];
        CanUseReadValue = false;
    }

    internal void ShowStreamedCompactArray(ImmutableArray<DlmsValue> rows)
    {
        ForgetReadValue(); // The stream does not expose the compact array type description.
        ReadValueNodes = [DlmsValueNodeViewModel.Collection(DlmsType.CompactArray, rows)];
    }

    public void UseReadValue()
    {
        if (LastReadValue is not { } value) return;
        try
        {
            string? text = value.Type == DlmsType.OctetString
                ? WriteOctetFormat.Format(value.Bytes.AsSpan()) : DlmsValueEditor.Format(value);
            if (text is null)
            {
                WriteOctetFormat = OctetStringFormat.Hex;
                text = DlmsValueEditor.Format(value);
            }
            WriteType = value.Type;
            WriteText = text;
        }
        catch (Exception error)
        {
            WriteStatus = $"Не удалось подготовить значение: {error.Message}";
        }
    }

    public bool TryChangeWriteOctetFormat(OctetStringFormat format)
    {
        if (format == WriteOctetFormat) return true;
        if (!format.CanParse) return false;
        try
        {
            var bytes = WriteOctetFormat.Parse(WriteText);
            string text = format.Format(bytes)
                ?? throw new FormatException($"Байты черновика не представимы в {format}.");
            WriteOctetFormat = format;
            WriteText = text;
            WriteStatus = "";
            return true;
        }
        catch (FormatException error)
        {
            WriteStatus = $"Формат черновика сохранён. {error.Message}";
            return false;
        }
    }
}

public sealed partial class ObjectGroupViewModel(string className, ushort classId, byte classVersion,
    IReadOnlyList<MeterObjectViewModel> objects) : ObservableObject
{
    public string ClassName { get; } = className;
    public string Subtitle { get; } = $"Класс {classId} · версия {classVersion} · объектов: {objects.Count}";
    public IReadOnlyList<MeterObjectViewModel> Objects { get; } = objects;
    public int Count => Objects.Count;
    internal (ushort ClassId, byte ClassVersion) Key { get; } = (classId, classVersion);
    [ObservableProperty] public partial bool IsExpanded { get; set; } = true;
}

public sealed partial class MethodViewModel : ObservableObject
{
    internal const string UnknownName = "Неизвестный метод";
    internal const string UnspecifiedParameterType = "Тип параметра не указан";

    public MethodViewModel(sbyte index, string? name, string? parameterType, string access)
    {
        Index = index;
        Name = name ?? UnknownName;
        ParameterType = parameterType ?? UnspecifiedParameterType;
        Access = access;
        if (Enum.TryParse<DlmsType>(parameterType, out var type) && Enum.IsDefined(type))
        {
            ArgumentType = type;
            IncludeParameter = true;
        }
    }

    public sbyte Index { get; }
    public string Name { get; }
    public string ParameterType { get; }
    public string Access { get; }
    public IReadOnlyList<DlmsType> ParameterTypes => DlmsValueEditor.Types;
    [ObservableProperty] public partial bool IncludeParameter { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ParameterHint), nameof(ShowParameterValue))]
    public partial DlmsType? ArgumentType { get; set; }
    [ObservableProperty] public partial string ParameterText { get; set; } = "";
    [ObservableProperty] public partial bool IsInvokeEnabled { get; set; }
    [ObservableProperty] public partial string? InvokeUnavailableReason { get; set; }
    [ObservableProperty] public partial string InvokeStatus { get; set; } = "";

    public bool ShowParameterValue => ArgumentType is not null and not DlmsType.Null;
    public string ParameterHint => ArgumentType switch
    {
        DlmsType.Null => "Будет передан null.",
        { } type => DlmsValueEditor.Hint(type),
        _ => "Выберите тип параметра."
    };

    internal DlmsValue? CreateArgument(ProtocolLimits limits) => IncludeParameter
        ? ArgumentType switch
        {
            DlmsType.Null => DlmsValue.Null,
            { } type => DlmsValueEditor.Parse(type, ParameterText, limits),
            _ => throw new FormatException("Выберите тип параметра.")
        }
        : null;
}
