using System.Text;
using Eaves.Core.Audio;

namespace Eaves.Core.Transcript;

public readonly record struct CopyCheckpointState(
    long? EntryId,
    string? CopiedPrefix,
    string? UncopiedSuffix)
{
    public bool HasCheckpoint => EntryId.HasValue;
    public bool IsMidLine => EntryId.HasValue && !string.IsNullOrEmpty(UncopiedSuffix);
}

public sealed class TranscriptStore
{
    private readonly Lock _lock = new();
    private readonly List<TranscriptEntry> _finalized = [];
    private readonly Dictionary<long, string> _copiedTextByEntryId = [];
    private readonly Dictionary<AudioSourceKind, TranscriptEntry?> _partials = new()
    {
        [AudioSourceKind.System] = null,
        [AudioSourceKind.Microphone] = null
    };

    private long _nextId = 1;
    private readonly int _maxFinalizedEntries;

    public TranscriptStore(int maxFinalizedEntries = 500)
    {
        _maxFinalizedEntries = Math.Max(10, maxFinalizedEntries);
    }

    public event EventHandler<TranscriptEntry>? EntryFinalized;
    public event EventHandler<TranscriptEntry>? EntryUpdated;
    public event EventHandler<TranscriptEntry>? PartialUpdated;
    public event EventHandler<AudioSourceKind>? PartialCleared;
    public event EventHandler? Cleared;

    public TranscriptEntry? UpdatePartial(
        AudioSourceKind source,
        string text,
        DateTimeOffset? timestamp = null,
        int? speakerNumber = null,
        string? speakerLabel = null)
    {
        string cleaned = text.Trim();
        TranscriptEntry? updated = null;
        bool cleared = false;

        lock (_lock)
        {
            if (string.IsNullOrEmpty(cleaned))
            {
                if (_partials[source] is not null)
                {
                    _partials[source] = null;
                    cleared = true;
                }
            }
            else
            {
                var existing = _partials[source];
                int? effectiveNum = speakerNumber ?? existing?.SpeakerNumber;
                string? effectiveLabel = speakerLabel ?? existing?.SpeakerLabel;

                if (existing is not null
                    && existing.Text == cleaned
                    && existing.SpeakerNumber == effectiveNum
                    && existing.SpeakerLabel == effectiveLabel)
                {
                    return existing;
                }

                long id = existing?.Id ?? _nextId++;
                updated = new TranscriptEntry(
                    id,
                    source,
                    timestamp ?? DateTimeOffset.Now,
                    cleaned,
                    IsFinal: false,
                    SpeakerNumber: effectiveNum,
                    SpeakerLabel: effectiveLabel);
                _partials[source] = updated;
            }
        }

        if (cleared)
            PartialCleared?.Invoke(this, source);
        else if (updated is not null)
            PartialUpdated?.Invoke(this, updated);

        return updated;
    }

    public TranscriptEntry? CommitFinal(
        AudioSourceKind source,
        string text,
        DateTimeOffset? timestamp = null,
        int? speakerNumber = null,
        string? speakerLabel = null)
    {
        string cleaned = text.Trim();
        TranscriptEntry? entry = null;
        bool hadPartial = false;

        lock (_lock)
        {
            var existingPartial = _partials[source];
            hadPartial = existingPartial is not null;
            _partials[source] = null;

            if (!string.IsNullOrEmpty(cleaned))
            {
                long id = existingPartial?.Id ?? _nextId++;
                int? effectiveNum = speakerNumber ?? existingPartial?.SpeakerNumber;
                string? effectiveLabel = speakerLabel ?? existingPartial?.SpeakerLabel;

                entry = new TranscriptEntry(
                    id,
                    source,
                    timestamp ?? DateTimeOffset.Now,
                    cleaned,
                    IsFinal: true,
                    SpeakerNumber: effectiveNum,
                    SpeakerLabel: effectiveLabel);
                _finalized.Add(entry);

                if (_finalized.Count > _maxFinalizedEntries)
                {
                    int removeCount = _finalized.Count - _maxFinalizedEntries;
                    for (int i = 0; i < removeCount; i++)
                        _copiedTextByEntryId.Remove(_finalized[i].Id);
                    _finalized.RemoveRange(0, removeCount);
                }
            }
        }

        if (entry is not null)
        {
            EntryFinalized?.Invoke(this, entry);
        }
        else if (hadPartial)
        {
            PartialCleared?.Invoke(this, source);
        }

        return entry;
    }

    public bool UpdateEntrySpeaker(long entryId, int speakerNumber, string speakerLabel)
    {
        TranscriptEntry? updated = null;

        lock (_lock)
        {
            for (int i = _finalized.Count - 1; i >= 0; i--)
            {
                if (_finalized[i].Id == entryId)
                {
                    var existing = _finalized[i];
                    if (existing.SpeakerNumber == speakerNumber && existing.SpeakerLabel == speakerLabel)
                        return false;

                    updated = existing with { SpeakerNumber = speakerNumber, SpeakerLabel = speakerLabel };
                    _finalized[i] = updated;
                    break;
                }
            }

            if (updated is null
                && _partials[AudioSourceKind.System] is { } activePartial
                && activePartial.Id == entryId)
            {
                if (activePartial.SpeakerNumber == speakerNumber && activePartial.SpeakerLabel == speakerLabel)
                    return false;

                updated = activePartial with { SpeakerNumber = speakerNumber, SpeakerLabel = speakerLabel };
                _partials[AudioSourceKind.System] = updated;
            }
        }

        if (updated is not null)
        {
            EntryUpdated?.Invoke(this, updated);
            return true;
        }

        return false;
    }

    public void Clear()
    {
        lock (_lock)
        {
            _finalized.Clear();
            _copiedTextByEntryId.Clear();
            _partials[AudioSourceKind.System] = null;
            _partials[AudioSourceKind.Microphone] = null;
        }

        Cleared?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Resets the incremental copy bookmark back to the start of the transcript so the next
    /// Copy includes everything currently in the window.
    /// </summary>
    public void ResetCopyCursor()
    {
        lock (_lock)
            _copiedTextByEntryId.Clear();
    }

    public bool HasCopyBookmark
    {
        get { lock (_lock) return _copiedTextByEntryId.Count > 0; }
    }

    /// <summary>
    /// Marks every entry currently in the transcript as already copied (used after Copy All so
    /// subsequent Copy clicks resume cleanly from this point).
    /// </summary>
    public void MarkCurrentAsCopied()
    {
        lock (_lock)
        {
            for (int i = 0; i < _finalized.Count; i++)
                _copiedTextByEntryId[_finalized[i].Id] = _finalized[i].Text;

            foreach (var partial in _partials.Values)
            {
                if (partial is not null && !string.IsNullOrWhiteSpace(partial.Text))
                    _copiedTextByEntryId[partial.Id] = partial.Text;
            }
        }
    }

    /// <summary>
    /// Formats only the transcript content added since the previous copy bookmark, including any
    /// newly spoken tail appended to a live partial entry that was partially copied earlier.
    /// When <paramref name="advanceCursor"/> is true, advances the bookmark to the returned snapshot.
    /// </summary>
    public (string Text, int EntryCount, IReadOnlyList<(long Id, string Text)> SnapshotCursor) GetCopySinceLastCursor(
        TranscriptCopyOptions? options = null,
        bool advanceCursor = false)
    {
        options ??= new TranscriptCopyOptions();
        List<TranscriptEntry> all;
        List<TranscriptEntry> selected = [];
        List<(long Id, string Text)> cursorSnapshot;

        lock (_lock)
        {
            all = BuildSnapshotUnsafe(includePartials: true);
            cursorSnapshot = new List<(long Id, string Text)>(all.Count);

            for (int i = 0; i < all.Count; i++)
            {
                var entry = all[i];
                cursorSnapshot.Add((entry.Id, entry.Text));

                if (!_copiedTextByEntryId.TryGetValue(entry.Id, out string? prevCopied))
                {
                    selected.Add(entry);
                }
                else if (!string.Equals(prevCopied, entry.Text, StringComparison.Ordinal))
                {
                    string suffix = ExtractUncopiedSuffix(prevCopied, entry.Text);
                    if (!string.IsNullOrWhiteSpace(suffix))
                        selected.Add(entry with { Text = suffix });
                }
            }

            if (advanceCursor && selected.Count > 0)
            {
                for (int i = 0; i < cursorSnapshot.Count; i++)
                    _copiedTextByEntryId[cursorSnapshot[i].Id] = cursorSnapshot[i].Text;
            }
        }

        if (selected.Count == 0)
            return (string.Empty, 0, cursorSnapshot);

        var sb = new StringBuilder(selected.Count * 64);
        for (int i = 0; i < selected.Count; i++)
        {
            if (i > 0)
                sb.AppendLine();

            AppendFormattedEntry(sb, selected[i], options);
        }

        return (sb.ToString(), selected.Count, cursorSnapshot);
    }

    /// <summary>
    /// Commits a previously captured copy cursor snapshot (called only after clipboard write succeeds
    /// so a transient clipboard failure never advances the user's resume position).
    /// </summary>
    public void CommitCopyCursor(IReadOnlyList<(long Id, string Text)> cursorSnapshot)
    {
        if (cursorSnapshot.Count == 0)
            return;

        lock (_lock)
        {
            for (int i = 0; i < cursorSnapshot.Count; i++)
                _copiedTextByEntryId[cursorSnapshot[i].Id] = cursorSnapshot[i].Text;
        }
    }

    /// <summary>
    /// Returns the exact visual checkpoint location (either cleanly after the last fully-copied line,
    /// or mid-line inside a live entry that grew after being partially copied).
    /// </summary>
    public CopyCheckpointState GetCopyCheckpointState()
    {
        lock (_lock)
        {
            if (_copiedTextByEntryId.Count == 0)
                return default;

            var all = BuildSnapshotUnsafe(includePartials: true);
            for (int i = all.Count - 1; i >= 0; i--)
            {
                var entry = all[i];
                if (!_copiedTextByEntryId.TryGetValue(entry.Id, out string? prevCopied))
                    continue;

                if (string.Equals(prevCopied, entry.Text, StringComparison.Ordinal))
                    return new CopyCheckpointState(entry.Id, entry.Text, null);

                string suffix = ExtractUncopiedSuffix(prevCopied, entry.Text);
                if (string.IsNullOrEmpty(suffix))
                    return new CopyCheckpointState(entry.Id, entry.Text, null);

                int suffixIdx = entry.Text.LastIndexOf(suffix, StringComparison.Ordinal);
                string prefix = suffixIdx > 0 ? entry.Text[..suffixIdx].TrimEnd() : prevCopied.Trim();
                return new CopyCheckpointState(entry.Id, prefix, suffix);
            }

            return default;
        }
    }

    public IReadOnlyList<TranscriptEntry> GetSnapshot(bool includePartials = true)
    {
        lock (_lock)
            return BuildSnapshotUnsafe(includePartials);
    }

    private List<TranscriptEntry> BuildSnapshotUnsafe(bool includePartials)
    {
        var list = new List<TranscriptEntry>(_finalized.Count + 2);
        list.AddRange(_finalized);

        if (includePartials)
        {
            foreach (var partial in _partials.Values)
            {
                if (partial is not null && !string.IsNullOrWhiteSpace(partial.Text))
                    list.Add(partial);
            }

            // Order strictly by monotonic creation Id so copied text always matches the exact
            // top-to-bottom visual order in the caption stream (even across cross-source interleaving).
            list.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        }

        return list;
    }

    public TranscriptEntry? GetRecentEntryByReverseIndex(int reverseIndex)
    {
        if (reverseIndex < 0)
            return null;

        var snapshot = GetSnapshot(includePartials: true);
        int idx = snapshot.Count - 1 - reverseIndex;
        return idx >= 0 && idx < snapshot.Count ? snapshot[idx] : null;
    }

    public (string Text, int EntryCount) GetCopyText(
        TranscriptCopyMode mode,
        TranscriptCopyOptions? options = null,
        DateTimeOffset? now = null)
    {
        options ??= new TranscriptCopyOptions();
        var currentNow = now ?? DateTimeOffset.Now;
        if (mode == TranscriptCopyMode.SinceLastCopy)
        {
            var (incText, incCount, _) = GetCopySinceLastCursor(options, advanceCursor: false);
            return (incText, incCount);
        }

        var all = GetSnapshot(includePartials: true);

        if (all.Count == 0)
            return (string.Empty, 0);

        List<TranscriptEntry> selected = mode switch
        {
            TranscriptCopyMode.LastUtterance => [all[^1]],
            TranscriptCopyMode.RecentWindow => SelectRecentWindow(all, currentNow, options.RecentWindowSeconds),
            TranscriptCopyMode.All => [.. all],
            TranscriptCopyMode.SystemOnly => all.Where(e => e.Source == AudioSourceKind.System).ToList(),
            TranscriptCopyMode.MicOnly => all.Where(e => e.Source == AudioSourceKind.Microphone).ToList(),
            _ => []
        };

        if (selected.Count == 0)
            return (string.Empty, 0);

        var sb = new StringBuilder(selected.Count * 64);
        for (int i = 0; i < selected.Count; i++)
        {
            if (i > 0)
                sb.AppendLine();

            AppendFormattedEntry(sb, selected[i], options);
        }

        return (sb.ToString(), selected.Count);
    }

    public static string FormatEntry(TranscriptEntry entry, TranscriptCopyOptions options)
    {
        var sb = new StringBuilder(entry.Text.Length + 32);
        AppendFormattedEntry(sb, entry, options);
        return sb.ToString();
    }

    private static void AppendFormattedEntry(StringBuilder sb, TranscriptEntry entry, TranscriptCopyOptions options)
    {
        if (options.IncludeTimestamps)
        {
            sb.Append('[');
            sb.Append(entry.Timestamp.ToLocalTime().ToString("HH:mm:ss"));
            sb.Append("] ");
        }

        if (options.IncludeSourceLabels)
        {
            string label = entry.Source == AudioSourceKind.Microphone
                ? options.MicLabel
                : (!string.IsNullOrWhiteSpace(entry.SpeakerLabel) ? entry.SpeakerLabel : options.SystemLabel);
            sb.Append(label);
            sb.Append(": ");
        }

        if (options.QuoteUtterances)
        {
            sb.Append('"');
            sb.Append(entry.Text);
            sb.Append('"');
        }
        else
        {
            sb.Append(entry.Text);
        }
    }

    private static List<TranscriptEntry> SelectRecentWindow(
        IReadOnlyList<TranscriptEntry> all,
        DateTimeOffset now,
        int windowSeconds)
    {
        var cutoff = now - TimeSpan.FromSeconds(Math.Max(1, windowSeconds));
        var recent = all.Where(e => e.Timestamp >= cutoff || !e.IsFinal).ToList();
        // If nothing fell within the window, fall back to the very latest entry so the shortcut still feels helpful.
        if (recent.Count == 0 && all.Count > 0)
            recent.Add(all[^1]);
        return recent;
    }

    private static string ExtractUncopiedSuffix(string previouslyCopied, string currentText)
    {
        if (string.IsNullOrWhiteSpace(currentText))
            return string.Empty;

        if (string.IsNullOrWhiteSpace(previouslyCopied))
            return currentText.Trim();

        // Fast path: exact or case-insensitive prefix match (most common for streaming models like Nemotron)
        if (currentText.StartsWith(previouslyCopied, StringComparison.OrdinalIgnoreCase))
            return CleanSuffix(currentText[previouslyCopied.Length..]);

        // Word-level prefix match (handles trailing punctuation added to the last copied word, e.g. "hello" -> "hello, world")
        string[] prevWords = previouslyCopied.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string[] currWords = currentText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int common = 0;
        int minLen = Math.Min(prevWords.Length, currWords.Length);
        while (common < minLen && WordsMatchIgnoringPunctuation(prevWords[common], currWords[common]))
            common++;

        if (common >= currWords.Length)
            return string.Empty;

        if (common > 0)
            return CleanSuffix(string.Join(' ', currWords.AsSpan(common).ToArray()));

        return currentText.Trim();
    }

    private static string CleanSuffix(string rawSuffix)
    {
        int start = 0;
        while (start < rawSuffix.Length
               && (char.IsWhiteSpace(rawSuffix[start]) || rawSuffix[start] is '.' or ',' or ';' or ':' or '!' or '?'))
        {
            start++;
        }

        if (start >= rawSuffix.Length)
            return string.Empty;

        string cleaned = rawSuffix[start..].Trim();
        for (int i = 0; i < cleaned.Length; i++)
        {
            if (char.IsLetterOrDigit(cleaned[i]))
                return cleaned;
        }

        return string.Empty;
    }

    private static bool WordsMatchIgnoringPunctuation(string a, string b)
    {
        ReadOnlySpan<char> sa = TrimPunct(a);
        ReadOnlySpan<char> sb = TrimPunct(b);
        return sa.Equals(sb, StringComparison.OrdinalIgnoreCase);
    }

    private static ReadOnlySpan<char> TrimPunct(string s)
    {
        ReadOnlySpan<char> span = s.AsSpan();
        int start = 0;
        int end = span.Length - 1;
        while (start <= end && char.IsPunctuation(span[start])) start++;
        while (end >= start && char.IsPunctuation(span[end])) end--;
        return start <= end ? span.Slice(start, end - start + 1) : ReadOnlySpan<char>.Empty;
    }
}
