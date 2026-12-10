using Eaves.Core.Shortcuts;
using Eaves.Core.Settings;
using Eaves.Core.Transcription;
using Xunit;

namespace Eaves.Tests;

public sealed class TextAndSettingsTests
{
    [Theory]
    [InlineData("hello world", false, "Hello world")]
    [InlineData("i think i'm ready and i'll go", false, "I think I'm ready and I'll go")]
    [InlineData("  extra   spaces   here  ", false, "Extra spaces here")]
    [InlineData("Ask not what your country can do for you.", true, "Ask not what your country can do for you.")]
    [InlineData("   ", false, "")]
    [InlineData("[BLANK_AUDIO]", true, "")]
    [InlineData("Hello [MUSIC] world (inaudible) <|endoftext|>", true, "Hello world")]
    [InlineData("Wait , really ?", true, "Wait, really?")]
    [InlineData("...", true, "")]
    public void TextPostProcessorFormatsCorrectly(string input, bool nativePunct, string expected)
    {
        Assert.Equal(expected, TextPostProcessor.Format(input, nativePunct));
    }

    [Fact]
    public void DefaultHotkeysCoverEveryActionWithUniqueGestures()
    {
        var defaults = HotkeyBinding.CreateDefaults();
        var allActions = Enum.GetValues<HotkeyAction>();

        Assert.Equal(allActions.Length, defaults.Count);
        Assert.Equal(allActions.Length, defaults.Select(d => d.Action).Distinct().Count());
        Assert.Equal(allActions.Length, defaults.Select(d => d.DisplayGesture).Distinct().Count());

        var copyLast = defaults.Single(d => d.Action == HotkeyAction.CopyLastUtterance);
        Assert.Equal("Ctrl+Alt+C", copyLast.DisplayGesture);
    }

    [Fact]
    public void SettingsStoreRoundTripsAndClampsInvalidValues()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"eaves-test-{Guid.NewGuid():N}", "settings.json");
        try
        {
            var store = new SettingsStore(tempPath);
            var settings = new AppSettings
            {
                CaptionFontSize = 999,
                WindowOpacity = 0.05,
                EndpointTrailingSilenceSeconds = 0.01f,
                IncludeLabelsWhenCopying = true,
                SelectedModelId = "kroko-zipformer-en",
                StreamingLanguage = "ja",
                ComputeDevice = ComputeDevicePreference.Cuda
            };
            settings.Hotkeys.RemoveAt(0); // Verify EnsureValid restores missing actions

            store.Save(settings);
            var loaded = store.Load();

            Assert.Equal(28, loaded.CaptionFontSize);
            Assert.Equal(0.5, loaded.WindowOpacity);
            Assert.Equal(0.35f, loaded.EndpointTrailingSilenceSeconds);
            Assert.True(loaded.IncludeLabelsWhenCopying);
            Assert.Equal("kroko-zipformer-en", loaded.SelectedModelId);
            Assert.Equal("ja-JP", loaded.StreamingLanguage);
            Assert.Equal(ComputeDevicePreference.Cuda, loaded.ComputeDevice);
            Assert.Equal(Enum.GetValues<HotkeyAction>().Length, loaded.Hotkeys.Count);
        }
        finally
        {
            string? dir = Path.GetDirectoryName(tempPath);
            if (dir is not null && Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SettingsStoreMigratesLegacyV1SettingsToQuotedLabeledCopy()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), $"eaves-v1-test-{Guid.NewGuid():N}", "settings.json");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(tempPath)!);
            File.WriteAllText(tempPath, """
            {
              "SelectedModelId": "nemo-fastconformer-80ms-int8",
              "IncludeLabelsWhenCopying": false
            }
            """);

            var store = new SettingsStore(tempPath);
            var loaded = store.Load();

            Assert.Equal(AppSettings.CurrentSchemaVersion, loaded.SchemaVersion);
            Assert.True(loaded.IncludeLabelsWhenCopying);
            Assert.True(loaded.QuoteUtterancesWhenCopying);
        }
        finally
        {
            string? dir = Path.GetDirectoryName(tempPath);
            if (dir is not null && Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SettingsEnsureValidDeduplicatesHotkeysAndRestoresInvalidModelAndThreads()
    {
        var s = new AppSettings
        {
            SelectedModelId = "   ",
            InferenceThreads = 9999
        };
        s.Hotkeys.Add(new HotkeyBinding(HotkeyAction.CopyAllTranscript, HotkeyModifiers.Control, 0x41, true));

        s.EnsureValid();

        Assert.False(string.IsNullOrWhiteSpace(s.SelectedModelId));
        Assert.InRange(s.InferenceThreads, 0, Math.Max(1, Environment.ProcessorCount));
        Assert.Equal(Enum.GetValues<HotkeyAction>().Length, s.Hotkeys.Count);
        Assert.Equal(s.Hotkeys.Count, s.Hotkeys.Select(h => h.Action).Distinct().Count());
    }

    [Fact]
    public void PreviewStabilizerLocksAgreedPrefixAndPreventsMidSentenceFlipFlop()
    {
        var stab = new PreviewStabilizer();

        Assert.Equal("I think we", stab.Stabilize("I think we"));
        // Second decode agrees on "I think we" -> locks prefix, appends new words
        Assert.Equal("I think we should ship", stab.Stabilize("I think we should ship"));
        // Third decode briefly mis-guesses an earlier word ("eye") while continuing the sentence:
        // locked prefix "I think we" must stay rock-steady!
        Assert.Equal("I think we should ship it today.", stab.Stabilize("Eye think we should ship it today."));

        stab.Reset();
        Assert.Equal("Next sentence", stab.Stabilize("Next sentence"));
    }
}
