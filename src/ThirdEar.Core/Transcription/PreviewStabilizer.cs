namespace ThirdEar.Core.Transcription;

/// <summary>
/// LocalAgreement-2 live preview stabilizer for rolling offline/bidirectional models (Parakeet, Moonshine, Whisper).
/// Locks word prefixes once two consecutive rolling decodes agree on them, preventing earlier words in a
/// sentence from flickering or "changing their mind" while still appending the live trailing hypothesis smoothly.
/// </summary>
public sealed class PreviewStabilizer
{
    private readonly List<string> _lockedWords = [];
    private string[] _prevWords = [];
    private string _lastOutput = string.Empty;

    public void Reset()
    {
        _lockedWords.Clear();
        _prevWords = [];
        _lastOutput = string.Empty;
    }

    public string Stabilize(string rawPreview)
    {
        if (string.IsNullOrWhiteSpace(rawPreview))
            return _lastOutput;

        string[] currWords = rawPreview.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (currWords.Length == 0)
            return _lastOutput;

        // 1. Find longest agreed word prefix between previous and current decode (LocalAgreement-2)
        int minLen = Math.Min(_prevWords.Length, currWords.Length);
        int commonLen = 0;
        while (commonLen < minLen && WordsEquivalent(_prevWords[commonLen], currWords[commonLen]))
            commonLen++;

        // 2. Extend locked prefix monotonically (never rewriting confirmed earlier words)
        if (commonLen > _lockedWords.Count)
        {
            for (int i = _lockedWords.Count; i < commonLen; i++)
                _lockedWords.Add(currWords[i]);
        }
        else if (_lockedWords.Count > 0 && commonLen >= _lockedWords.Count)
        {
            // Refresh trailing punctuation on the last locked word if the model refined it without changing the word
            int lastIdx = _lockedWords.Count - 1;
            if (lastIdx < currWords.Length && WordsEquivalent(_lockedWords[lastIdx], currWords[lastIdx]))
                _lockedWords[lastIdx] = currWords[lastIdx];
        }

        _prevWords = currWords;

        if (_lockedWords.Count == 0)
        {
            _lastOutput = rawPreview;
            return _lastOutput;
        }

        // 3. Splice locked prefix with the live suffix from currWords without duplicating boundary words
        int suffixStart = FindSuffixStart(_lockedWords, currWords);
        if (suffixStart >= currWords.Length)
        {
            _lastOutput = string.Join(' ', _lockedWords);
            return _lastOutput;
        }

        var merged = new List<string>(_lockedWords.Count + (currWords.Length - suffixStart));
        merged.AddRange(_lockedWords);
        for (int i = suffixStart; i < currWords.Length; i++)
            merged.Add(currWords[i]);

        _lastOutput = string.Join(' ', merged);
        return _lastOutput;
    }

    private static int FindSuffixStart(List<string> locked, string[] curr)
    {
        int lockedCount = locked.Count;
        if (lockedCount == 0)
            return 0;

        string anchor = locked[lockedCount - 1];

        // Exact alignment check first
        if (lockedCount - 1 < curr.Length && WordsEquivalent(anchor, curr[lockedCount - 1]))
            return lockedCount;

        // Allow +/- 2 word drift if the decoder inserted/merged a contraction inside the earlier prefix
        int searchMin = Math.Max(0, lockedCount - 3);
        int searchMax = Math.Min(curr.Length - 1, lockedCount + 1);
        for (int i = searchMax; i >= searchMin; i--)
        {
            if (WordsEquivalent(anchor, curr[i]))
                return i + 1;
        }

        return Math.Min(lockedCount, curr.Length);
    }

    private static bool WordsEquivalent(string a, string b)
    {
        ReadOnlySpan<char> sa = TrimPunctuation(a);
        ReadOnlySpan<char> sb = TrimPunctuation(b);
        return sa.Equals(sb, StringComparison.OrdinalIgnoreCase);
    }

    private static ReadOnlySpan<char> TrimPunctuation(string s)
    {
        ReadOnlySpan<char> span = s.AsSpan();
        int start = 0;
        int end = span.Length - 1;
        while (start <= end && char.IsPunctuation(span[start])) start++;
        while (end >= start && char.IsPunctuation(span[end])) end--;
        return start <= end ? span.Slice(start, end - start + 1) : ReadOnlySpan<char>.Empty;
    }
}
