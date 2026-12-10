using Eaves.Core.Audio;
using Eaves.Core.Models;
using Eaves.Core.Shortcuts;

namespace Eaves.Core.Settings;

public enum AppThemePreference
{
    Dark,
    Light,
    System
}

public enum WindowBackdropPreference
{
    Acrylic,
    Mica,
    Solid
}

public enum ComputeDevicePreference
{
    Auto,
    Cpu,
    Cuda
}

public enum CopyActionMode
{
    CopyAndClear,
    CopyAndResume,
    AutoCopy
}

public sealed class AppSettings
{
    public const int CurrentSchemaVersion = 3;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public string SelectedModelId { get; set; } = AsrModelCatalog.DefaultModelId;
    public string StreamingLanguage { get; set; } = AsrModelCatalog.DefaultStreamingLanguageCode;
    public string? CustomModelDirectory { get; set; }

    public bool CaptureSystemAudio { get; set; } = true;
    public bool CaptureMicrophone { get; set; } = true;
    public bool EnableVolumeIndependentGain { get; set; } = true;
    public string SystemDeviceId { get; set; } = AudioDeviceInfo.DefaultDeviceId;
    public string MicrophoneDeviceId { get; set; } = AudioDeviceInfo.DefaultDeviceId;

    public bool AlwaysOnTop { get; set; } = true;
    public bool CompactMode { get; set; } = false;
    public bool ShowSourceBadges { get; set; } = true;
    public bool IncludeLabelsWhenCopying { get; set; } = true;
    public bool QuoteUtterancesWhenCopying { get; set; } = true;
    public bool IncludeTimestampsWhenCopying { get; set; } = false;
    public CopyActionMode CopyMode { get; set; } = CopyActionMode.CopyAndClear;
    public bool AutoCopyEnabled { get; set; } = false;
    public int RecentCopyWindowSeconds { get; set; } = 30;

    public bool DistinguishSystemSpeakers { get; set; } = false;
    public float SpeakerSimilarityThreshold { get; set; } = 0.48f;

    public AppThemePreference Theme { get; set; } = AppThemePreference.Dark;
    public WindowBackdropPreference Backdrop { get; set; } = WindowBackdropPreference.Acrylic;
    public double CaptionFontSize { get; set; } = 15.5;
    public double WindowOpacity { get; set; } = 0.96;

    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double WindowWidth { get; set; } = 760;
    public double WindowHeight { get; set; } = 204;

    public int InferenceThreads { get; set; } = 0; // 0 = auto
    public ComputeDevicePreference ComputeDevice { get; set; } = ComputeDevicePreference.Auto;
    public float EndpointTrailingSilenceSeconds { get; set; } = 0.85f;
    public float MicIdleGateSensitivity { get; set; } = 0.55f;
    public bool MinimizeToTrayOnClose { get; set; } = false;

    public List<HotkeyBinding> Hotkeys { get; set; } = [.. HotkeyBinding.CreateDefaults()];

    public void EnsureValid()
    {
        if (SchemaVersion < 2)
        {
            IncludeLabelsWhenCopying = true;
            QuoteUtterancesWhenCopying = true;
        }

        if (SchemaVersion < 3)
        {
            CopyMode = AutoCopyEnabled ? CopyActionMode.AutoCopy : CopyActionMode.CopyAndClear;
            SchemaVersion = CurrentSchemaVersion;
        }

        if (!Enum.IsDefined(CopyMode))
            CopyMode = CopyActionMode.CopyAndClear;
        AutoCopyEnabled = CopyMode == CopyActionMode.AutoCopy;

        CaptionFontSize = Math.Clamp(CaptionFontSize, 11, 28);
        WindowOpacity = Math.Clamp(WindowOpacity, 0.5, 1.0);
        RecentCopyWindowSeconds = Math.Clamp(RecentCopyWindowSeconds, 5, 300);
        EndpointTrailingSilenceSeconds = Math.Clamp(EndpointTrailingSilenceSeconds, 0.35f, 3.0f);
        MicIdleGateSensitivity = Math.Clamp(MicIdleGateSensitivity, 0f, 0.95f);
        SpeakerSimilarityThreshold = Math.Clamp(SpeakerSimilarityThreshold, 0.30f, 0.80f);
        InferenceThreads = Math.Clamp(InferenceThreads, 0, Math.Max(1, Environment.ProcessorCount));
        WindowWidth = Math.Clamp(WindowWidth, 520, 2400);
        WindowHeight = Math.Clamp(WindowHeight, 108, 1200);

        if (string.IsNullOrWhiteSpace(SelectedModelId))
            SelectedModelId = AsrModelCatalog.DefaultModelId;
        StreamingLanguage = AsrModelCatalog.FindLanguageOrDefault(StreamingLanguage).Code;
        if (string.IsNullOrWhiteSpace(SystemDeviceId))
            SystemDeviceId = AudioDeviceInfo.DefaultDeviceId;
        if (string.IsNullOrWhiteSpace(MicrophoneDeviceId))
            MicrophoneDeviceId = AudioDeviceInfo.DefaultDeviceId;

        Hotkeys ??= [];
        var seen = new HashSet<HotkeyAction>();
        var deduped = new List<HotkeyBinding>(Hotkeys.Count);
        foreach (var hk in Hotkeys)
        {
            if (seen.Add(hk.Action))
                deduped.Add(hk);
        }

        foreach (var def in HotkeyBinding.CreateDefaults())
        {
            if (seen.Add(def.Action))
                deduped.Add(def);
        }
        Hotkeys = deduped;
    }
}
