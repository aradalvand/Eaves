using System.Text.RegularExpressions;

namespace ThirdEar.Core.Transcription;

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

    private static bool ContainsLetterOrDigit(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (char.IsLetterOrDigit(s[i]))
                return true;
        }
        return false;
    }
}
