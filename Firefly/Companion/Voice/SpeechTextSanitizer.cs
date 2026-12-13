using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Firefly.Companion.Voice;

/// <summary>
/// Removes display-only decoration (kaomoji, emoji, text stickers such as
/// [探头], ASCII emoticons) from a reply segment before it is sent to TTS.
/// The chat bubble keeps the original text; only the spoken copy is cleaned,
/// so a persona can use symbols for tone without the voice reading them.
/// </summary>
internal static partial class SpeechTextSanitizer
{
    // Optional leading ヾ, a short parenthesised group, optional trailing hand/sparkle marks.
    [GeneratedRegex(@"ヾ?[(（](?<body>[^()（）\r\n]{1,24})[)）][ﾉノوo✧*]*")]
    private static partial Regex ParenthesizedGroup();

    // [探头] / [举相机] style stickers: short bracketed text without digits or ASCII words.
    [GeneratedRegex(@"[\[【](?<body>[^\[\]【】\r\n]{1,8})[\]】]")]
    private static partial Regex BracketSticker();

    [GeneratedRegex(@"(?<![\w:])[:;][-']?[DP()](?![\w])|\bz{2,}Z+\b|\bX[Dd]\b")]
    private static partial Regex AsciiEmoticon();

    [GeneratedRegex(@"[A-Za-z0-9]{2,}")]
    private static partial Regex AsciiWord();

    [GeneratedRegex(@"[ \t]{2,}")]
    private static partial Regex RepeatedSpaces();

    private const string KaomojiMarks = "｡･ω◕´`^＾▽≧≦﹏︿•°ᴗ˂˃ﾟ∀￣；;-_~～oO・ε∇Д▔皿≖ᗜ˘ˊˋ艹";

    public static string ForSpeech(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        string result = ParenthesizedGroup().Replace(text, match =>
            IsKaomoji(match.Groups["body"].Value) ? string.Empty : match.Value);
        result = BracketSticker().Replace(result, match =>
            IsSticker(match.Groups["body"].Value) ? string.Empty : match.Value);
        result = AsciiEmoticon().Replace(result, string.Empty);
        result = RemoveSymbols(result);
        result = RepeatedSpaces().Replace(result, " ").Trim();
        // A streamed reply can split a kaomoji across segments ("(￣▽￣;" + ")"):
        // a segment with no letter or digit left has nothing to say, and GPT-SoVITS
        // answers such input with an empty WAV.
        return result.Any(char.IsLetterOrDigit) ? result : string.Empty;
    }

    private static bool IsKaomoji(string body)
    {
        if (body.Any(IsCjkIdeograph) || AsciiWord().IsMatch(body))
            return false;
        return body.Any(c =>
            KaomojiMarks.Contains(c) ||
            CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.OtherSymbol
                or UnicodeCategory.MathSymbol
                or UnicodeCategory.ModifierSymbol
                or UnicodeCategory.NonSpacingMark
                or UnicodeCategory.EnclosingMark ||
            c is >= 'Ͱ' and <= 'Ͽ' ||   // Greek (ω)
            c is >= '฀' and <= '๿' ||   // Thai (๑)
            c is >= '؀' and <= 'ۿ');    // Arabic (و)
    }

    private static bool IsSticker(string body) =>
        body.All(c => IsCjkIdeograph(c) || c is '·' or '・') && body.Any(IsCjkIdeograph);

    private static bool IsCjkIdeograph(char c) =>
        c is >= '一' and <= '鿿' or >= '㐀' and <= '䶿';

    /// <summary>Drops emoji and pictographic symbols but keeps letter-like units such as ℃.</summary>
    private static string RemoveSymbols(string text)
    {
        StringBuilder builder = new(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                int codePoint = char.ConvertToUtf32(c, text[i + 1]);
                i++;
                if (codePoint is >= 0x1F000 and <= 0x1FAFF)
                    continue;       // emoji and pictographs
                builder.Append(c).Append(text[i]);
                continue;
            }
            if (c is '️' or '‍' or '⃣')
                continue;           // variation selector, zero-width joiner, keycap
            if (c is >= '☀' and <= '➿' or '♭' or '⭐' or '⭕')
                continue;           // misc symbols, dingbats (✨ ✌ ❄), ♭, ⭐
            builder.Append(c);
        }
        return builder.ToString();
    }
}
