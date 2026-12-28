using CommunityToolkit.Mvvm.ComponentModel;
using EMCL.Core.Values;
using EMCLDesktop.Services;

namespace EMCLDesktop.ViewModels;

public abstract partial class DlmsValuePreviewViewModel : ObservableObject
{
    private IReadOnlyList<OctetStringPreview>? octetPreviews;
    private DlmsType? previewType;
    private bool updatingFormat;
    private bool formatSelected;

    partial void OnReadOctetFormatChanged(OctetStringFormat? value)
    {
        if (!updatingFormat) formatSelected = true;
    }

    protected abstract DlmsValue? PreviewValue { get; }
    protected abstract string PreviewText { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayedValue))]
    public partial OctetStringFormat? ReadOctetFormat { get; set; } = OctetStringFormat.Hex;

    public IReadOnlyList<OctetStringPreview> ReadOctetPreviews => octetPreviews ??=
        (PreviewValue?.Type == DlmsType.Date ? OctetStringFormat.DateReadOptions : OctetStringFormat.ReadOptions)
            .Select(format => new OctetStringPreview(format, PreviewValue, hideUnavailable: true)).ToArray();
    public IReadOnlyList<OctetStringPreview> TextPreviews =>
        ReadOctetPreviews.Where(preview => OctetStringFormat.Options.Contains(preview.Format) &&
            preview.Format != OctetStringFormat.Hex)
            .OrderBy(preview => preview.Format.Label == "ASCII" ? 0 : preview.Format.Label == "UTF-8" ? 1 : 2).ToArray();

    private OctetStringFormat? textReadFormat;
    public OctetStringFormat? TextReadFormat
    {
        get => textReadFormat ?? DefaultTextFormat(ApplicationSettings.Default);
        set
        {
            if (SetProperty(ref textReadFormat, value)) OnPropertyChanged(nameof(TextDisplayedValue));
        }
    }

    internal static OctetStringFormat DefaultTextFormat(ApplicationSettings settings) =>
        OctetStringFormat.Options.Single(format => format.Label == settings.TextEncoding);

    public string HexDisplayedValue => PreviewValue is { Type: DlmsType.OctetString } value ? DlmsDisplay.Value(value) : "";
    public string TextDisplayedValue => PreviewValue is { Type: DlmsType.OctetString } value && TextReadFormat is { } format
        ? DlmsDisplay.OctetPreview(value, format, permissiveText: true) ?? DlmsDisplay.UnavailableOctetPreview(format)
        : "";
    public IReadOnlyList<OctetStringPreview> DatePreviews =>
        ReadOctetPreviews.Where(preview => preview.Format == OctetStringFormat.AutoDate ||
            preview.Format == OctetStringFormat.DlmsDate || preview.Format == OctetStringFormat.DlmsTime ||
            preview.Format == OctetStringFormat.DlmsDateTime).ToArray();
    public bool HasParsedDate => PreviewValue is { Type: DlmsType.OctetString } value &&
        OctetStringFormat.DetectDate(value.Bytes.AsSpan()) is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DateDisplayedValue))]
    public partial OctetStringFormat? DateReadFormat { get; set; } = OctetStringFormat.AutoDate;

    public string DateDisplayedValue => PreviewValue is { Type: DlmsType.OctetString } value && DateReadFormat is { } format
        ? DlmsDisplay.OctetPreview(value, format) ?? DlmsDisplay.UnavailableOctetPreview(format)
        : "";

    public string AutoFormatLabel => GetAutoFormatLabel(PreviewValue);

    internal static string GetAutoFormatLabel(DlmsValue? previewValue) => previewValue is { Type: DlmsType.OctetString or DlmsType.Date or DlmsType.Time or DlmsType.DateTime } value &&
        OctetStringFormat.DetectDate(value.Bytes.AsSpan()) is not null
        ? value.Bytes.Length switch
        {
            4 => "Авто (DLMS time)",
            5 => "Авто (DLMS date)",
            12 => "Авто (DLMS date-time)",
            _ => "Авто"
        }
        : "Авто (HEX)";

    public bool HasReadOctets => PreviewValue?.Type == DlmsType.OctetString;
    public bool HasReadFormats => HasReadOctets || PreviewValue?.Type is DlmsType.Date or DlmsType.DateTime or DlmsType.Time;
    public bool HasReadNumber => DlmsDisplay.IsNumeric(PreviewValue?.Type);
    public string NumericHexValue => PreviewValue is { } value && HasReadNumber ? DlmsDisplay.NumericHex(value) : "";

    public string DisplayedValue => PreviewValue switch
    {
        { Type: DlmsType.Date or DlmsType.DateTime or DlmsType.Time } date when ReadOctetFormat is { } format =>
            DlmsDisplay.OctetPreview(date, format) ?? $"{DlmsDisplay.UnavailableOctetPreview(format)}. HEX\n{DlmsDisplay.Value(date)}",
        { Type: DlmsType.OctetString } octets when ReadOctetFormat is { } format && format != OctetStringFormat.Hex =>
            DlmsDisplay.OctetPreview(octets, format) ?? $"{DlmsDisplay.UnavailableOctetPreview(format)}. HEX\n{PreviewText}",
        { } number when DlmsDisplay.IsNumeric(number.Type) => DlmsDisplay.NumericDecimal(number),
        _ => PreviewText
    };

    protected void RefreshOctetPreviews(DlmsValue? value)
    {
        OnPropertyChanged(nameof(AutoFormatLabel));
        OnPropertyChanged(nameof(HasParsedDate));
        OnPropertyChanged(nameof(DateDisplayedValue));
        OnPropertyChanged(nameof(HexDisplayedValue));
        OnPropertyChanged(nameof(TextDisplayedValue));
        if (previewType != value?.Type)
        {
            bool dateOptionsChanged = (previewType == DlmsType.Date) != (value?.Type == DlmsType.Date);
            previewType = value?.Type;
            if (previewType is not null && ReadOctetFormat is not null &&
                ReadOctetFormat != OctetStringFormat.Hex && ReadOctetFormat != OctetStringFormat.AutoDate)
                formatSelected = true;
            updatingFormat = true;
            if (dateOptionsChanged)
            {
                if (octetPreviews is not null)
                    foreach (var preview in octetPreviews) preview.UpdateValue(null);
                octetPreviews = null;
                ReadOctetFormat = previewType == DlmsType.Date ? OctetStringFormat.AutoDate : OctetStringFormat.Hex;
                OnPropertyChanged(nameof(ReadOctetPreviews));
                OnPropertyChanged(nameof(TextPreviews));
                OnPropertyChanged(nameof(DatePreviews));
            }
            updatingFormat = false;
        }
        if (!formatSelected)
        {
            updatingFormat = true;
            if (value is { Type: DlmsType.OctetString } octets)
                ReadOctetFormat = OctetStringFormat.DetectDate(octets.Bytes.AsSpan()) is not null
                    ? OctetStringFormat.AutoDate : OctetStringFormat.Hex;
            else if (value is { Type: DlmsType.DateTime })
                ReadOctetFormat = OctetStringFormat.AutoDate;
            else if (value is { Type: DlmsType.Time })
                ReadOctetFormat = OctetStringFormat.AutoDate;
            updatingFormat = false;
        }
        if (value is { Type: DlmsType.OctetString } dateOctets && DateReadFormat is { } dateFormat &&
            dateFormat != OctetStringFormat.AutoDate && dateFormat.Format(dateOctets.Bytes.AsSpan()) is null)
            DateReadFormat = OctetStringFormat.AutoDate;
        if (octetPreviews is null) return;
        // Update the open dropdown without replacing its items.
        foreach (var preview in octetPreviews) preview.UpdateValue(value);
    }
}

public sealed class OctetStringPreview(OctetStringFormat format, DlmsValue? value, bool hideUnavailable = false) : ObservableObject
{
    private DlmsValue? currentValue = value;

    public OctetStringFormat Format { get; } = format;
    public bool IsAvailable => !hideUnavailable || (Format != OctetStringFormat.Hex && OctetStringFormat.Options.Contains(Format)) || currentValue is not { Type: DlmsType.OctetString or DlmsType.Date or DlmsType.DateTime or DlmsType.Time } octets ||
        DlmsDisplay.OctetPreview(octets, Format) is not null;
    public string Label => Format == OctetStringFormat.AutoDate ? DlmsValuePreviewViewModel.GetAutoFormatLabel(currentValue) : Format.Label;
    public string Text => currentValue is { Type: DlmsType.OctetString or DlmsType.Date or DlmsType.DateTime or DlmsType.Time } octets
        ? DlmsDisplay.OctetPreview(octets, Format) ?? DlmsDisplay.UnavailableOctetPreview(Format)
        : "";

    internal void UpdateValue(DlmsValue? value)
    {
        if (SetProperty(ref currentValue, value, nameof(Text)))
        {
            OnPropertyChanged(nameof(Label));
            OnPropertyChanged(nameof(IsAvailable));
        }
    }

    public override string ToString() => Format.Label;
}
