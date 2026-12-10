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

    [Fact]
    public void SentencePunctuationDetectionHandlesTerminalMarksAndRejectsAbbreviationsAndEllipses()
    {
        Assert.True(TextPostProcessor.EndsWithSentencePunctuation("Let's ship it."));
        Assert.True(TextPostProcessor.EndsWithSentencePunctuation("Are you ready?"));
        Assert.True(TextPostProcessor.EndsWithSentencePunctuation("Great!"));
        Assert.True(TextPostProcessor.EndsWithSentencePunctuation("He said \"done.\""));
        Assert.True(TextPostProcessor.EndsWithSentencePunctuation("完了しました。"));

        Assert.False(TextPostProcessor.EndsWithSentencePunctuation("So what I was thinking is"));
        Assert.False(TextPostProcessor.EndsWithSentencePunctuation("So what I was thinking is,"));
        Assert.False(TextPostProcessor.EndsWithSentencePunctuation("Wait..."));
        Assert.False(TextPostProcessor.EndsWithSentencePunctuation("Talk to Dr."));
        Assert.False(TextPostProcessor.EndsWithSentencePunctuation("Talk to Mr."));
        Assert.False(TextPostProcessor.EndsWithSentencePunctuation("For example e.g."));
    }

    [Fact]
    public void SentenceBoundarySplitterSplitsRetrospectivePeriodsAndIgnoresAbbreviationsOrDecimals()
    {
        Assert.True(TextPostProcessor.TrySplitAtCompletedSentence(
            "the squalid quarter of the brothels. Well, I think",
            out int splitEnd,
            out string completed,
            out string remainder));
        Assert.Equal("the squalid quarter of the brothels.", completed);
        Assert.Equal(" Well, I think", remainder);
        Assert.Equal(completed.Length, splitEnd);

        Assert.True(TextPostProcessor.TrySplitAtCompletedSentence(
            "Are you sure? Yes, I am",
            out _,
            out string qComp,
            out string qRem));
        Assert.Equal("Are you sure?", qComp);
        Assert.Equal(" Yes, I am", qRem);

        Assert.False(TextPostProcessor.TrySplitAtCompletedSentence("Dr. Smith arrived early", out _, out _, out _));
        Assert.False(TextPostProcessor.TrySplitAtCompletedSentence("Version 3.14 is out", out _, out _, out _));
        Assert.False(TextPostProcessor.TrySplitAtCompletedSentence("Wait... what happened", out _, out _, out _));
        Assert.False(TextPostProcessor.TrySplitAtCompletedSentence("No period yet here", out _, out _, out _));
    }

    [Fact]
    public void CopyModeDefaultsToCopyAndClearAndMigratesSchemaV2Cleanly()
    {
        var fresh = new AppSettings();
        Assert.Equal(CopyActionMode.CopyAndClear, fresh.CopyMode);
        Assert.False(fresh.AutoCopyEnabled);

        var v2Manual = new AppSettings { SchemaVersion = 2, AutoCopyEnabled = false, CopyMode = CopyActionMode.CopyAndResume };
        v2Manual.EnsureValid();
        Assert.Equal(AppSettings.CurrentSchemaVersion, v2Manual.SchemaVersion);
        Assert.Equal(CopyActionMode.CopyAndClear, v2Manual.CopyMode);
        Assert.False(v2Manual.AutoCopyEnabled);

        var v2Auto = new AppSettings { SchemaVersion = 2, AutoCopyEnabled = true };
        v2Auto.EnsureValid();
        Assert.Equal(CopyActionMode.AutoCopy, v2Auto.CopyMode);
        Assert.True(v2Auto.AutoCopyEnabled);

        var v3Resume = new AppSettings { SchemaVersion = AppSettings.CurrentSchemaVersion, CopyMode = CopyActionMode.CopyAndResume };
        v3Resume.EnsureValid();
        Assert.Equal(CopyActionMode.CopyAndResume, v3Resume.CopyMode);
        Assert.False(v3Resume.AutoCopyEnabled);
    }
}
