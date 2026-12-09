using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using ThirdEar.Core.Audio;
using ThirdEar.Core.Transcript;
using Windows.UI;

namespace ThirdEar.App.ViewModels;

public sealed partial class TranscriptItemViewModel : ObservableObject
{
    private static readonly Color MicAccentColor = Color.FromArgb(255, 52, 211, 153);      // Emerald
    private static readonly Color MicBgColor = Color.FromArgb(44, 52, 211, 153);

    private static readonly (Color Accent, Color Bg)[] SystemSpeakerColors =
    [
        (Color.FromArgb(255, 56, 189, 248),  Color.FromArgb(44, 56, 189, 248)),  // S1 / SYS: Sky Cyan
        (Color.FromArgb(255, 167, 139, 250), Color.FromArgb(46, 167, 139, 250)), // S2: Soft Violet
        (Color.FromArgb(255, 251, 191, 36),  Color.FromArgb(44, 251, 191, 36)),  // S3: Warm Amber
        (Color.FromArgb(255, 251, 113, 133), Color.FromArgb(46, 251, 113, 133)), // S4: Coral Rose
        (Color.FromArgb(255, 45, 212, 191),  Color.FromArgb(44, 45, 212, 191)),  // S5: Mint Teal
        (Color.FromArgb(255, 251, 146, 60),  Color.FromArgb(46, 251, 146, 60))   // S6: Sunset Orange
    ];

    // Lazily created on the WinUI UI thread (WinUI 3 brushes are thread-affine)
    private static SolidColorBrush? _micAccentBrush;
    private static SolidColorBrush? _micBgBrush;
    private static SolidColorBrush?[]? _sysAccentBrushes;
    private static SolidColorBrush?[]? _sysBgBrushes;

    public TranscriptItemViewModel(TranscriptEntry entry, double captionFontSize = 15.5, bool showSourceBadge = true)
    {
        Id = entry.Id;
        Source = entry.Source;
        Timestamp = entry.Timestamp;
        Text = entry.Text;
        WordCount = CountWords(entry.Text);
        IsFinal = entry.IsFinal;
        SpeakerNumber = entry.SpeakerNumber;
        SpeakerLabel = entry.SpeakerLabel;
        CaptionFontSize = captionFontSize;
        ShowSourceBadge = showSourceBadge;
    }

    public long Id { get; }
    public AudioSourceKind Source { get; }
    public DateTimeOffset Timestamp { get; private set; }
    public int WordCount { get; private set; }

    public string TimeLabel => Timestamp.ToLocalTime().ToString("HH:mm:ss");

    [ObservableProperty]
    public partial string Text { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TextOpacity))]
    [NotifyPropertyChangedFor(nameof(LiveDotVisibility))]
    public partial bool IsFinal { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BadgeText))]
    [NotifyPropertyChangedFor(nameof(BadgeAccentBrush))]
    [NotifyPropertyChangedFor(nameof(BadgeBackgroundBrush))]
    [NotifyPropertyChangedFor(nameof(BadgeToolTip))]
    public partial int? SpeakerNumber { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BadgeToolTip))]
    public partial string? SpeakerLabel { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CopiedIconVisibility))]
    public partial bool RecentlyCopied { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NormalTextVisibility))]
    [NotifyPropertyChangedFor(nameof(InlineCheckpointVisibility))]
    public partial bool HasCopyCheckpoint { get; set; }

    [ObservableProperty]
    public partial string CopiedPrefixText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string UncopiedSuffixText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CaptionLineHeight))]
    public partial double CaptionFontSize { get; set; } = 15.5;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BadgeVisibility))]
    public partial bool ShowSourceBadge { get; set; } = true;

    public double CaptionLineHeight => Math.Round(CaptionFontSize * 1.42, 1);
    public double TextOpacity => IsFinal ? 0.80 : 1.0;
    public Visibility BadgeVisibility => ShowSourceBadge ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NormalTextVisibility => HasCopyCheckpoint ? Visibility.Collapsed : Visibility.Visible;
    public Visibility InlineCheckpointVisibility => HasCopyCheckpoint ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LiveDotVisibility => IsFinal ? Visibility.Collapsed : Visibility.Visible;
    public Visibility CopiedIconVisibility => RecentlyCopied ? Visibility.Visible : Visibility.Collapsed;

    public void SetCopyCheckpoint(string? copiedPrefix, string? uncopiedSuffix)
    {
        CopiedPrefixText = copiedPrefix ?? string.Empty;
        UncopiedSuffixText = uncopiedSuffix ?? string.Empty;
        HasCopyCheckpoint = true;
    }

    public void ClearCopyCheckpoint()
    {
        if (HasCopyCheckpoint) HasCopyCheckpoint = false;
        if (CopiedPrefixText.Length > 0) CopiedPrefixText = string.Empty;
        if (UncopiedSuffixText.Length > 0) UncopiedSuffixText = string.Empty;
    }

    public string BadgeText => Source == AudioSourceKind.Microphone
        ? "YOU"
        : (SpeakerNumber is > 0 ? $"S{SpeakerNumber}" : "SYS");

    public string BadgeToolTip => Source == AudioSourceKind.Microphone
        ? "Microphone (You)"
        : (!string.IsNullOrWhiteSpace(SpeakerLabel) ? $"System Audio · {SpeakerLabel}" : "System Audio");

    public SolidColorBrush BadgeAccentBrush
    {
        get
        {
            if (Source == AudioSourceKind.Microphone)
                return _micAccentBrush ??= new SolidColorBrush(MicAccentColor);

            int idx = GetPaletteIndex();
            _sysAccentBrushes ??= new SolidColorBrush?[SystemSpeakerColors.Length];
            return _sysAccentBrushes[idx] ??= new SolidColorBrush(SystemSpeakerColors[idx].Accent);
        }
    }

    public SolidColorBrush BadgeBackgroundBrush
    {
        get
        {
            if (Source == AudioSourceKind.Microphone)
                return _micBgBrush ??= new SolidColorBrush(MicBgColor);

            int idx = GetPaletteIndex();
            _sysBgBrushes ??= new SolidColorBrush?[SystemSpeakerColors.Length];
            return _sysBgBrushes[idx] ??= new SolidColorBrush(SystemSpeakerColors[idx].Bg);
        }
    }

    public void UpdateFrom(TranscriptEntry entry)
    {
        Timestamp = entry.Timestamp;
        if (!string.Equals(Text, entry.Text, StringComparison.Ordinal))
        {
            WordCount = CountWords(entry.Text);
            Text = entry.Text;
        }
        IsFinal = entry.IsFinal;
        SpeakerNumber = entry.SpeakerNumber;
        SpeakerLabel = entry.SpeakerLabel;
        OnPropertyChanged(nameof(TimeLabel));
    }

    public TranscriptEntry ToEntry() =>
        new(Id, Source, Timestamp, Text, IsFinal, SpeakerNumber, SpeakerLabel);

    private static int CountWords(ReadOnlySpan<char> text)
    {
        int count = 0;
        bool inWord = false;
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                inWord = false;
            }
            else if (!inWord)
            {
                inWord = true;
                count++;
            }
        }
        return count;
    }

    private int GetPaletteIndex() =>
        SpeakerNumber is > 0 ? (SpeakerNumber.Value - 1) % SystemSpeakerColors.Length : 0;
}
