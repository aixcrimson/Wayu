using System.Text;
using System.Text.RegularExpressions;

namespace Wayu;

internal static partial class TtsTextNormalizer
{
    internal const int MaxChunkChars = 220;
    internal const int MaxChunks = 4;

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"(?<=^|[\s,(])-(\d+(?:\.\d+)?)\b")]
    private static partial Regex NegativeNumberRegex();

    [GeneratedRegex(@"\b([1-9])\s*[vV]\s*([1-9])\b")]
    private static partial Regex VersusRegex();

    [GeneratedRegex(@"(?<=[A-Za-z0-9])\s*/\s*(?=[A-Za-z0-9])")]
    private static partial Regex SlashRegex();

    // 纯大写、纯辅音（不含 A/E/I/O/U/Y）、长度 2–3 的独立缩略词逐字母拼读（如 CT/HP/GG/NT/WP/SMG/DMG）
    [GeneratedRegex(@"\b[BCDFGHJKLMNPQRSTVWXZ]{2,3}\b")]
    private static partial Regex ConsonantAcronymRegex();

    [GeneratedRegex(@"(?<=[.!?;])\s+")]
    private static partial Regex SentenceBreakRegex();

    [GeneratedRegex(@"(?<=,)\s+")]
    private static partial Regex CommaBreakRegex();


    internal static string Normalize(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string text;
        try { text = raw.Replace("…", ". ").Normalize(NormalizationForm.FormKC); }
        catch (ArgumentException) { text = raw; }
        if (TranslationPlan.ContainsCommand(text)) return "";

        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c is '\r' or '\n' or '\t') sb.Append(' ');
            else if (char.IsControl(c)) continue;
            else if (c is '’' or '‘' or 'ʼ') sb.Append('\'');
            else if (c is '“' or '”') sb.Append('"');
            else if (c is '—' or '–') sb.Append(", ");
            else sb.Append(c);
        }
        string cleaned = WhitespaceRegex().Replace(sb.ToString(), " ").Trim();
        if (!cleaned.Any(char.IsAsciiLetterOrDigit) || TranslationPlan.ContainsCommand(cleaned)) return "";
        cleaned = NegativeNumberRegex().Replace(cleaned, "minus $1");
        cleaned = VersusRegex().Replace(cleaned, "$1 v $2");
        cleaned = SlashRegex().Replace(cleaned, " or ");
        cleaned = ConsonantAcronymRegex().Replace(cleaned, m => string.Join(' ', m.Value.ToCharArray()));
        return WhitespaceRegex().Replace(cleaned, " ").Trim();
    }

    internal static string[] SplitChunks(string normalized)
    {
        if (string.IsNullOrWhiteSpace(normalized)) return [];
        var chunks = new List<string>(MaxChunks);
        foreach (var sentence in SentenceBreakRegex().Split(normalized))
        {
            var s = sentence.Trim();
            if (s.Length == 0) continue;
            if (s.Length <= MaxChunkChars) { chunks.Add(s); continue; }
            foreach (var clause in CommaBreakRegex().Split(s))
            {
                var c = clause.Trim();
                if (c.Length == 0) continue;
                if (c.Length <= MaxChunkChars) { chunks.Add(c); continue; }
                SplitByWordBoundary(c, chunks);
            }
        }
        return chunks.Count <= MaxChunks ? chunks.ToArray() : chunks.GetRange(0, MaxChunks).ToArray();
    }

    static void SplitByWordBoundary(string text, List<string> target)
    {
        int start = 0;
        while (start < text.Length && target.Count < MaxChunks)
        {
            int remain = text.Length - start;
            if (remain <= MaxChunkChars) { target.Add(text[start..].Trim()); break; }
            int cut = text.LastIndexOf(' ', start + MaxChunkChars, MaxChunkChars);
            if (cut <= start) cut = start + MaxChunkChars;
            if (char.IsHighSurrogate(text[cut - 1])) cut--;
            string part = text[start..cut].Trim();
            if (part.Length > 0) target.Add(part);
            start = cut;
            while (start < text.Length && text[start] == ' ') start++;
        }
    }

}
