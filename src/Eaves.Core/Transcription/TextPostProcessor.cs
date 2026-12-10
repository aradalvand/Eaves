using System.Text.RegularExpressions;

namespace Eaves.Core.Transcription;

/// <summary>
/// Instantaneous, zero-latency text cleanup &amp; readability formatting for live captions.
/// Strips Whisper/ASR non-speech artifacts ([BLANK_AUDIO], [MUSIC], &lt;|...|&gt;), normalizes
/// whitespace &amp; punctuation spacing, drops punctuation-only noise, and applies smart
/// capitalization for lowercase-only models (e.g., NeMo CTC).
/// </summary>
public static partial class TextPostProcessor
{
    [GeneratedRegex(@"<\|[^|>]+\|>", RegexOptions.CultureInvariant)]
    private static partial Regex SpecialTokenRegex();

    [GeneratedRegex(@"\[(?:blank_audio|silence|music|applause|laughter|noise|inaudible|crosstalk|cough|sigh|beep)\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BracketNoiseRegex();

    [GeneratedRegex(@"\((?:blank_audio|silence|music|applause|laughter|noise|inaudible|crosstalk|cough|sigh|beep)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ParenNoiseRegex();

    [GeneratedRegex(@"\s+([,.;:?!])", RegexOptions.CultureInvariant)]
    private static partial Regex SpaceBeforePunctRegex();

    [GeneratedRegex(@"\s{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"\bi(?=(?:'(?:m|ve|ll|d)\b|\b))", RegexOptions.CultureInvariant)]
    private static partial Regex StandalonePronounIRegex();

    public static string Format(string rawText, bool hasNativePunctuationAndCasing)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return string.Empty;

        string text = rawText;

        // Fast-path: only invoke artifact regexes if marker characters appear
        if (text.Contains('<'))
            text = SpecialTokenRegex().Replace(text, " ");
        if (text.Contains('['))
            text = BracketNoiseRegex().Replace(text, " ");
        if (text.Contains('('))
            text = ParenNoiseRegex().Replace(text, " ");

        string normalized = MultiSpaceRegex().Replace(text.Trim(), " ");
        if (normalized.Length == 0 || !ContainsLetterOrDigit(normalized))
            return string.Empty;

        if (normalized.Contains(' '))
            normalized = SpaceBeforePunctRegex().Replace(normalized, "$1");

        if (hasNativePunctuationAndCasing)
            return normalized;

        // Capitalize standalone "i" / "i'm" / "i've" / "i'll" / "i'd"
        normalized = StandalonePronounIRegex().Replace(normalized, "I");

        // Capitalize first letter of utterance
        char[] chars = normalized.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (char.IsLetter(chars[i]))
            {
                chars[i] = char.ToUpperInvariant(chars[i]);
                break;
            }
        }

        return new string(chars);
    }

    private static readonly HashSet<string> CommonAbbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "mr", "mrs", "ms", "dr", "prof", "sr", "jr", "st", "vs", "etc", "fig", "no", "e.g", "i.e"
    };

    /// <summary>
    /// Returns true when the text ends with a terminal sentence mark (., ?, !, or CJK 。, ？, ！),
    /// ignoring trailing whitespace and closing quotes/brackets (and rejecting ellipses "...").
    /// </summary>
    public static bool EndsWithSentencePunctuation(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        int end = text.Length - 1;
        while (end >= 0 && (char.IsWhiteSpace(text[end]) || text[end] is '"' or '\'' or '”' or '’' or ')' or ']'))
            end--;

        if (end < 0)
            return false;

        char last = text[end];
        if (last is '?' or '!' or '。' or '？' or '！')
            return true;

        if (last == '.')
        {
            // Reject ellipsis (".." / "...") and common abbreviations ("Dr.", "Mr.", "e.g.")
            if (end > 0 && text[end - 1] == '.')
                return false;
            return !IsAbbreviationBeforeDot(text, end);
        }

        return false;
    }

    /// <summary>
    /// Splits <paramref name="text"/> at the last completed sentence boundary (., ?, !, 。, ？, ！)
    /// that is followed by the start of a new sentence, skipping abbreviations, initials, decimals, and ellipses.
    /// </summary>
    public static bool TrySplitAtCompletedSentence(
        string text,
        out int splitEndExclusive,
        out string completed,
        out string remainder)
    {
        splitEndExclusive = 0;
        completed = string.Empty;
        remainder = string.Empty;

        if (string.IsNullOrWhiteSpace(text))
            return false;

        int lastValidSplit = -1;
        bool seenContent = false;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsLetterOrDigit(c))
            {
                seenContent = true;
                continue;
            }

            if (!seenContent)
                continue;

            bool isCjkStop = c is '。' or '？' or '！';
            bool isAsciiStop = c is '.' or '?' or '!';
            if (!isCjkStop && !isAsciiStop)
                continue;

            if (c == '.')
            {
                // Skip ellipses (".." / "...")
                if ((i > 0 && text[i - 1] == '.') || (i + 1 < text.Length && text[i + 1] == '.'))
                    continue;
                // Skip abbreviations ("Dr.", "Mr.", "e.g.") and single-letter initials ("J.", "U.")
                if (IsAbbreviationBeforeDot(text, i))
                    continue;
            }

            // Include any immediately following closing quote/bracket
            int endExcl = i + 1;
            while (endExcl < text.Length && text[endExcl] is '"' or '\'' or '”' or '’' or ')' or ']')
                endExcl++;

            // ASCII stops require whitespace before the next sentence (skips decimals 3.14, URLs, etc.)
            if (isAsciiStop && (endExcl >= text.Length || !char.IsWhiteSpace(text[endExcl])))
                continue;

            // Remainder must contain at least one letter or digit (the start of the next sentence)
            if (ContainsLetterOrDigit(text.AsSpan(endExcl)))
                lastValidSplit = endExcl;
        }

        if (lastValidSplit <= 0)
            return false;

        splitEndExclusive = lastValidSplit;
        completed = text[..lastValidSplit];
        remainder = text[lastValidSplit..];
        return true;
    }

    private static bool IsAbbreviationBeforeDot(string text, int dotIndex)
    {
        int start = dotIndex - 1;
        while (start >= 0 && (char.IsLetter(text[start]) || text[start] == '.'))
            start--;
        start++;

        int len = dotIndex - start;
        if (len <= 0)
            return false;

        // Single-letter initial like "J." or "U." (unless preceded by nothing and it's a real word? Single letters aren't sentence endings)
        if (len == 1 && char.IsLetter(text[start]))
            return true;

        string token = text.Substring(start, len);
        return CommonAbbreviations.Contains(token);
    }

    private static bool ContainsLetterOrDigit(string s) => ContainsLetterOrDigit(s.AsSpan());

    private static bool ContainsLetterOrDigit(ReadOnlySpan<char> s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (char.IsLetterOrDigit(s[i]))
                return true;
        }
        return false;
    }
}
