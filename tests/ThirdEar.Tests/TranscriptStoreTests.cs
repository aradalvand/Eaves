using ThirdEar.Core.Audio;
using ThirdEar.Core.Transcript;
using Xunit;

namespace ThirdEar.Tests;

public sealed class TranscriptStoreTests
{
    [Fact]
    public void PartialUpdatesPreserveIdAndPromoteCleanlyOnCommit()
    {
        var store = new TranscriptStore();
        int partialClearedCount = 0;
        int finalizedCount = 0;
        store.PartialCleared += (_, _) => partialClearedCount++;
        store.EntryFinalized += (_, _) => finalizedCount++;

        var t0 = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

        var p1 = store.UpdatePartial(AudioSourceKind.System, "Hello", t0);
        var p2 = store.UpdatePartial(AudioSourceKind.System, "Hello world", t0.AddSeconds(1));
        var final = store.CommitFinal(AudioSourceKind.System, "Hello world.", t0.AddSeconds(2));

        Assert.NotNull(p1);
        Assert.NotNull(p2);
        Assert.NotNull(final);
        Assert.Equal(p1!.Id, p2!.Id);
        Assert.Equal(p1.Id, final!.Id);
        Assert.True(final.IsFinal);
        // Non-empty CommitFinal promotes in-place without firing PartialCleared first (zero UI flicker)
        Assert.Equal(0, partialClearedCount);
        Assert.Equal(1, finalizedCount);

        var snapshot = store.GetSnapshot();
        Assert.Single(snapshot);
        Assert.Equal("Hello world.", snapshot[0].Text);
    }

    [Fact]
    public void CopyModesSupportLastRecentAllAndPerSourceWithFormatting()
    {
        var store = new TranscriptStore();
        var baseTime = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

        store.CommitFinal(AudioSourceKind.System, "Older system sentence", baseTime);
        store.CommitFinal(AudioSourceKind.Microphone, "My question", baseTime.AddSeconds(45));
        store.UpdatePartial(AudioSourceKind.System, "Live answer right now", baseTime.AddSeconds(50));

        // Default CopyAll formats as: System: "..." \n You: "..."
        var (allText, allCount) = store.GetCopyText(TranscriptCopyMode.All);
        Assert.Equal(3, allCount);
        Assert.Equal(
            $"System: \"Older system sentence\"{Environment.NewLine}You: \"My question\"{Environment.NewLine}System: \"Live answer right now\"",
            allText);

        // Copy Last prefers the active live partial when it's newest (plain mode test)
        var (lastText, lastCount) = store.GetCopyText(
            TranscriptCopyMode.LastUtterance,
            new TranscriptCopyOptions(IncludeSourceLabels: false, QuoteUtterances: false));
        Assert.Equal(1, lastCount);
        Assert.Equal("Live answer right now", lastText);

        // Copy Recent (last 30s from baseTime + 55s) includes the 45s & 50s entries, excluding 0s
        var (recentText, recentCount) = store.GetCopyText(
            TranscriptCopyMode.RecentWindow,
            new TranscriptCopyOptions(IncludeSourceLabels: true, QuoteUtterances: true, RecentWindowSeconds: 30),
            now: baseTime.AddSeconds(55));
        Assert.Equal(2, recentCount);
        Assert.Contains("You: \"My question\"", recentText);
        Assert.Contains("System: \"Live answer right now\"", recentText);
        Assert.DoesNotContain("Older system sentence", recentText);

        // Copy Mic Only
        var (micText, micCount) = store.GetCopyText(TranscriptCopyMode.MicOnly);
        Assert.Equal(1, micCount);
        Assert.Equal("You: \"My question\"", micText);

        // Copy System Only
        var (sysText, sysCount) = store.GetCopyText(TranscriptCopyMode.SystemOnly);
        Assert.Equal(2, sysCount);
        Assert.Contains("System: \"Older system sentence\"", sysText);
        Assert.Contains("System: \"Live answer right now\"", sysText);

        // Copy by reverse index (1-based #2 from bottom = "My question")
        var secondFromBottom = store.GetRecentEntryByReverseIndex(1);
        Assert.NotNull(secondFromBottom);
        Assert.Equal("My question", secondFromBottom!.Text);
    }

    [Fact]
    public void EnforcesMaxBufferLimitAndClearsCleanly()
    {
        var store = new TranscriptStore(maxFinalizedEntries: 12);
        for (int i = 0; i < 25; i++)
            store.CommitFinal(AudioSourceKind.System, $"Line {i}");

        var snapshot = store.GetSnapshot();
        Assert.Equal(12, snapshot.Count);
        Assert.Equal("Line 13", snapshot[0].Text);
        Assert.Equal("Line 24", snapshot[^1].Text);

        store.Clear();
        Assert.Empty(store.GetSnapshot());
    }

    [Fact]
    public void IncrementalCopyResumesFromLastCopyIncludingMidSentencePartials()
    {
        var store = new TranscriptStore();
        var t0 = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

        store.CommitFinal(AudioSourceKind.System, "Welcome to the call.", t0);
        store.CommitFinal(AudioSourceKind.Microphone, "Glad to be here.", t0.AddSeconds(2));
        store.UpdatePartial(AudioSourceKind.System, "Let's review the", t0.AddSeconds(4));

        // 1st Copy: captures everything currently in the window
        var (firstText, firstCount, firstCursor) = store.GetCopySinceLastCursor();
        Assert.Equal(3, firstCount);
        Assert.Equal(
            $"System: \"Welcome to the call.\"{Environment.NewLine}You: \"Glad to be here.\"{Environment.NewLine}System: \"Let's review the\"",
            firstText);
        store.CommitCopyCursor(firstCursor);
        Assert.True(store.HasCopyBookmark);

        // Immediate 2nd Copy with nothing new -> empty
        var (emptyText, emptyCount, _) = store.GetCopySinceLastCursor();
        Assert.Equal(0, emptyCount);
        Assert.Equal(string.Empty, emptyText);

        // Live partial finishes with new words, plus a brand-new Mic line arrives
        store.CommitFinal(AudioSourceKind.System, "Let's review the Q4 roadmap.", t0.AddSeconds(6));
        store.CommitFinal(AudioSourceKind.Microphone, "Sounds good.", t0.AddSeconds(8));

        // 2nd Copy resumes mid-sentence ("Q4 roadmap.") + new line ("Sounds good.")
        var (secondText, secondCount, secondCursor) = store.GetCopySinceLastCursor();
        Assert.Equal(2, secondCount);
        Assert.Equal(
            $"System: \"Q4 roadmap.\"{Environment.NewLine}You: \"Sounds good.\"",
            secondText);
        store.CommitCopyCursor(secondCursor);

        // Punctuation-only polish on a partial should not produce a lone "." line
        store.UpdatePartial(AudioSourceKind.Microphone, "Done", t0.AddSeconds(10));
        var (p1Text, p1Count, p1Cursor) = store.GetCopySinceLastCursor();
        Assert.Equal(1, p1Count);
        Assert.Equal("You: \"Done\"", p1Text);
        store.CommitCopyCursor(p1Cursor);

        store.CommitFinal(AudioSourceKind.Microphone, "Done.", t0.AddSeconds(11));
        var (punctOnlyText, punctOnlyCount, _) = store.GetCopySinceLastCursor();
        Assert.Equal(0, punctOnlyCount);
        Assert.Equal(string.Empty, punctOnlyText);

        // ResetCopyCursor rewinds back to the full transcript
        store.ResetCopyCursor();
        Assert.False(store.HasCopyBookmark);
        var (_, allAgainCount, _) = store.GetCopySinceLastCursor();
        Assert.Equal(5, allAgainCount);
    }

    [Fact]
    public void CopyCheckpointStateTracksEndOfLineAndMidLineSplitsAccurately()
    {
        var store = new TranscriptStore();
        var t0 = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

        Assert.False(store.GetCopyCheckpointState().HasCheckpoint);

        var e1 = store.CommitFinal(AudioSourceKind.System, "First sentence.", t0)!;
        var e2 = store.UpdatePartial(AudioSourceKind.Microphone, "Working on the", t0.AddSeconds(2))!;

        var (_, _, c1) = store.GetCopySinceLastCursor();
        store.CommitCopyCursor(c1);

        // Immediately after copy: checkpoint sits cleanly below e2 (not mid-line)
        var s1 = store.GetCopyCheckpointState();
        Assert.True(s1.HasCheckpoint);
        Assert.Equal(e2.Id, s1.EntryId);
        Assert.False(s1.IsMidLine);

        // Live partial e2 grows: checkpoint transitions smoothly to mid-line split!
        store.CommitFinal(AudioSourceKind.Microphone, "Working on the release build.", t0.AddSeconds(4));
        var s2 = store.GetCopyCheckpointState();
        Assert.True(s2.HasCheckpoint);
        Assert.Equal(e2.Id, s2.EntryId);
        Assert.True(s2.IsMidLine);
        Assert.Equal("Working on the", s2.CopiedPrefix);
        Assert.Equal("release build.", s2.UncopiedSuffix);

        // After copying again + new line e3: checkpoint advances cleanly below e3
        var e3 = store.CommitFinal(AudioSourceKind.System, "Looks great.", t0.AddSeconds(6))!;
        var (_, _, c2) = store.GetCopySinceLastCursor();
        store.CommitCopyCursor(c2);
        var s3 = store.GetCopyCheckpointState();
        Assert.Equal(e3.Id, s3.EntryId);
        Assert.False(s3.IsMidLine);

        // Reset clears visual checkpoint
        store.ResetCopyCursor();
        Assert.False(store.GetCopyCheckpointState().HasCheckpoint);
    }
}
