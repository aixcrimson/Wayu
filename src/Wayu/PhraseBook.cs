using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Text;

namespace Wayu;

internal enum PhraseDirection : byte { EnToZh, JaToZh, ZhToEn, ZhToJa }

// Exact whole-utterance local translation for reviewed high-frequency callouts.
// Never rewrites substrings, never enters ASR hotwords or LLM suggested terms.
internal sealed class PhraseBook
{
    internal const int MaxCellLength = 4096;
    internal const int MaxTextLength = 200;
    internal const int MaxVariants = 5000;

    internal static readonly PhraseBook Empty = new(
        0, 0,
        FrozenDictionary<string, string>.Empty,
        FrozenDictionary<string, string>.Empty,
        FrozenDictionary<string, string>.Empty,
        FrozenDictionary<string, string>.Empty);

    readonly FrozenDictionary<string, string> hkOutgoingSpoken, jpOutgoingSpoken;
    readonly FrozenDictionary<string, string> hkIncoming, jpIncoming, hkOutgoing, jpOutgoing;

    internal int RowCount { get; }
    internal int VariantCount { get; }
    internal int HongKongIncomingCount => hkIncoming.Count;
    internal int JapanIncomingCount => jpIncoming.Count;
    internal int HongKongOutgoingCount => hkOutgoing.Count;
    internal int JapanOutgoingCount => jpOutgoing.Count;

    PhraseBook(int rows, int variants,
        FrozenDictionary<string, string> hkIn, FrozenDictionary<string, string> jpIn,
        FrozenDictionary<string, string> hkOut, FrozenDictionary<string, string> jpOut,
        FrozenDictionary<string, string>? hkSpeech = null, FrozenDictionary<string, string>? jpSpeech = null)
    {
        RowCount = rows;
        VariantCount = variants;
        hkIncoming = hkIn;
        jpIncoming = jpIn;
        hkOutgoing = hkOut;
        jpOutgoing = jpOut;
        hkOutgoingSpoken = hkSpeech ?? hkOut;
        jpOutgoingSpoken = jpSpeech ?? jpOut;
    }

    internal static bool TryParseDirection(string? label, out PhraseDirection direction)
    {
        switch (label)
        {
            case "英译中": direction = PhraseDirection.EnToZh; return true;
            case "日译中": direction = PhraseDirection.JaToZh; return true;
            case "中译英": direction = PhraseDirection.ZhToEn; return true;
            case "中译日": direction = PhraseDirection.ZhToJa; return true;
            default: direction = default; return false;
        }
    }

    internal static bool HasForbiddenText(string text)
    {
        for (int i = 0; i < text.Length;)
        {
            if (!Rune.TryGetRuneAt(text, i, out var rune)) return true;
            var cat = Rune.GetUnicodeCategory(rune);
            if (cat is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return true;
            i += rune.Utf16SequenceLength;
        }
        return false;
    }

    static bool IsCjk(Rune r) =>
        Language.Han(r) || (r.Value <= 0xFFFF && (Language.Kana((char)r.Value) || r.Value == 'ー'));

    static bool IsAsciiAlnum(Rune r) => r.IsAscii && Rune.IsLetterOrDigit(r);

    static bool IsTrailingChar(char c) => c is '.' or '。' or '!' or '~' or '\u301C' or '?' or ',' or ' ';

    internal static string NormalizeKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || HasForbiddenText(raw)) return "";
        string kc;
        try { kc = raw.Normalize(NormalizationForm.FormKC); }
        catch (ArgumentException) { return ""; }

        if (HasForbiddenText(kc) || TranslationPlan.ContainsCommand(kc) || kc.Contains('、'))
            return "";

        // Step 2: fold allowed whitespace, unify apostrophes, lowercase ASCII A..Z only.
        var folded = new StringBuilder(kc.Length);
        bool space = false;
        for (int i = 0; i < kc.Length;)
        {
            if (!Rune.TryGetRuneAt(kc, i, out var rune)) return "";
            int start = i;
            i += rune.Utf16SequenceLength;
            if (Rune.IsWhiteSpace(rune))
            {
                space = folded.Length > 0;
                continue;
            }
            if (space) { folded.Append(' '); space = false; }
            if (rune.Value is 0x2018 or 0x2019 or 0x02BC) folded.Append('\'');
            else if (rune.Value is >= 'A' and <= 'Z') folded.Append((char)(rune.Value + 32));
            else folded.Append(kc.AsSpan(start, rune.Utf16SequenceLength));
        }

        // Step 3: single right-to-left strip of trailing stops/spaces, preserving '?' intent.
        int end = folded.Length;
        bool question = false;
        while (end > 0 && IsTrailingChar(folded[end - 1]))
        {
            if (folded[end - 1] == '?') question = true;
            end--;
        }
        folded.Length = end;
        if (question) folded.Append('?');
        if (folded.Length == 0 || folded[0] == '/') return "";

        // Step 4: single pass removing spaces only between CJK and ASCII alnum (zero prefix copying).
        string mid = folded.ToString();
        // The folded string is independent, so reuse the builder for compaction.
        var compact = folded.Clear();
        Rune prev = default;
        bool hasPrev = false, pendingSpace = false, hasLetter = false;
        for (int i = 0; i < mid.Length;)
        {
            if (!Rune.TryGetRuneAt(mid, i, out var rune)) return "";
            int start = i;
            i += rune.Utf16SequenceLength;
            if (rune.Value == ' ')
            {
                pendingSpace = hasPrev;
                continue;
            }
            if (pendingSpace)
            {
                bool drop = (IsCjk(prev) && IsAsciiAlnum(rune)) || (IsAsciiAlnum(prev) && IsCjk(rune));
                if (!drop) compact.Append(' ');
                pendingSpace = false;
            }
            compact.Append(mid.AsSpan(start, rune.Utf16SequenceLength));
            if (Rune.IsLetter(rune)) hasLetter = true;
            prev = rune;
            hasPrev = true;
        }

        if (!hasLetter || compact.Length is 0 or > MaxTextLength || compact[0] == '/') return "";
        string result = compact.Length == mid.Length ? mid : compact.ToString();
        return result.IsNormalized(NormalizationForm.FormKC) ? result : "";
    }

    internal static CaptionLanguage TargetLanguage(bool outgoing, bool japan) =>
        !outgoing ? CaptionLanguage.Chinese : japan ? CaptionLanguage.Japanese : CaptionLanguage.Neutral;

    internal static bool ValidTarget(bool outgoing, bool japan, string original, string target,
        out string formatted, TermBook japanTerms, bool spoken = false)
    {
        formatted = "";
        if (string.IsNullOrWhiteSpace(target) || target.Length > MaxTextLength || HasForbiddenText(target))
            return false;
        formatted = CaptionText.Format(target, TargetLanguage(outgoing, japan));
        if (string.IsNullOrWhiteSpace(formatted) || formatted.Length > MaxTextLength || HasForbiddenText(formatted))
            return false;

        string rawKc, fmtKc;
        try
        {
            rawKc = target.Normalize(NormalizationForm.FormKC);
            fmtKc = formatted.Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException) { return false; }

        if (TranslationPlan.ContainsCommand(rawKc) || TranslationPlan.ContainsCommand(fmtKc))
            return false;

        if (!outgoing)
        {
            static bool HasHan(string s)
            {
                foreach (var r in s.EnumerateRunes())
                    if (Language.Han(r)) return true;
                return false;
            }
            return HasHan(target) && HasHan(formatted) &&
                !CaptionText.HasKana(target) && !CaptionText.HasKana(formatted);
        }

        var hits = japan ? japanTerms.Match(original, outgoing: true, allowSpaced: false, spoken: spoken) : null;
        return TranslationPlan.ValidDictation(target, original, japan, hits) &&
            TranslationPlan.ValidDictation(formatted, original, japan, hits);
    }

    sealed class SpokenNames
    {
        sealed record Name(string Standard, HashSet<int> Rows);
        readonly Dictionary<string, Name?> names = new(StringComparer.Ordinal);
        readonly TermBook sources;

        internal SpokenNames(string[][] rows, bool japan, TermBook terms)
        {
            sources = terms;
            int column = japan ? 5 : 3;
            for (int i = 0; i < rows.Length; i++)
            {
                string standard = TermBook.StandardTarget(rows[i], column);
                foreach (string name in TermBook.Names(rows[i], column))
                {
                    string key = TermBook.Normalize(name);
                    if (!names.TryGetValue(key, out var prior))
                        names[key] = standard.Length == 0 ? null : new(standard, [i]);
                    else if (prior?.Standard == standard) prior.Rows.Add(i);
                    else names[key] = null;
                }
            }
        }

        internal string Expand(string source, string target)
        {
            if (names.GetValueOrDefault(TermBook.Normalize(target)) is { } exact) return exact.Standard;
            var rows = sources.Analyze(source, true, spoken: true).Spans.Select(s => s.Row).ToHashSet();
            if (rows.Count == 0) return target;
            static bool Word(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
            var result = new StringBuilder();
            for (int i = 0; i < target.Length;)
            {
                int start = i;
                if (!char.IsLowSurrogate(target[i]) && !char.IsWhiteSpace(target[i]) &&
                    (i == 0 || !Word(target[i - 1]) || !Word(target[i])))
                {
                    for (int end = target.Length; end > i; end--)
                    {
                        if (char.IsHighSurrogate(target[end - 1]) || char.IsWhiteSpace(target[end - 1]) ||
                            end < target.Length && Word(target[end - 1]) && Word(target[end])) continue;
                        if (names.GetValueOrDefault(TermBook.Normalize(target[i..end])) is not { } match ||
                            !match.Rows.Overlaps(rows)) continue;
                        result.Append(match.Standard);
                        i = end;
                        break;
                    }
                }
                if (i == start) result.Append(target[i++]);
            }
            return result.ToString();
        }
    }

    internal static PhraseBook Compile(string[][]? rows, TermBook japanTerms, string[] prompts, string[][]? glossaryRows = null, TermBook? englishTerms = null)
    {
        if (rows is not { Length: > 0 }) return Empty;
        if (prompts is not { Length: 4 }) throw new InvalidDataException();

        var hkNames = new SpokenNames(glossaryRows ?? [], false, englishTerms ?? new(glossaryRows ?? [], false));
        var jpNames = new SpokenNames(glossaryRows ?? [], true, japanTerms);
        var hkSpeech = new Dictionary<string, string>();
        var jpSpeech = new Dictionary<string, string>();
        var hkIn = new Dictionary<string, string>(StringComparer.Ordinal);
        var jpIn = new Dictionary<string, string>(StringComparer.Ordinal);
        var hkOut = new Dictionary<string, string>(StringComparer.Ordinal);
        var jpOut = new Dictionary<string, string>(StringComparer.Ordinal);
        int totalVariants = 0;

        foreach (var row in rows)
        {
            if (row is not { Length: 3 }) throw new InvalidDataException();
            for (int c = 0; c < 3; c++)
            {
                string cell = row[c];
                if (string.IsNullOrEmpty(cell) || cell.Trim().Length != cell.Length || HasForbiddenText(cell))
                    throw new InvalidDataException();
            }
            if (!TryParseDirection(row[0], out var dir)) throw new InvalidDataException();
            string sourcesCell = row[1], target = row[2];
            if (sourcesCell.Length > MaxCellLength || target.Length > MaxTextLength)
                throw new InvalidDataException();

            string[] sources = sourcesCell.Split('、');
            if (sources.Length == 0) throw new InvalidDataException();
            totalVariants += sources.Length;
            if (totalVariants > MaxVariants) throw new InvalidDataException();

            bool outgoing = dir is PhraseDirection.ZhToEn or PhraseDirection.ZhToJa;
            bool japan = dir is PhraseDirection.JaToZh or PhraseDirection.ZhToJa;
            foreach (string src in sources)
            {
                if (src.Length is 0 or > MaxTextLength || src.Trim().Length != src.Length)
                    throw new InvalidDataException();
                string key = NormalizeKey(src);
                if (key.Length is 0 or > MaxTextLength) throw new InvalidDataException();

                if (!ValidTarget(outgoing, japan, src, target, out string formatted, japanTerms))
                    throw new InvalidDataException();
                if (key.EndsWith('?') != formatted.Normalize(NormalizationForm.FormKC).EndsWith('?'))
                    throw new InvalidDataException();

                // Check prompt echo against the pack's own prompts (EnToZh serves both HK and JP).
                if (dir == PhraseDirection.EnToZh)
                {
                    if (ModelClient.EchoesPrompt(target, prompts[0]) || ModelClient.EchoesPrompt(formatted, prompts[0]) ||
                        ModelClient.EchoesPrompt(target, prompts[1]) || ModelClient.EchoesPrompt(formatted, prompts[1]))
                        throw new InvalidDataException();
                    if (!hkIn.TryAdd(key, target) || !jpIn.TryAdd(key, target))
                        throw new InvalidDataException();
                }
                else
                {
                    int promptIndex = dir switch
                    {
                        PhraseDirection.JaToZh => 1,
                        PhraseDirection.ZhToEn => 2,
                        _ => 3
                    };
                    if (ModelClient.EchoesPrompt(target, prompts[promptIndex]) ||
                        ModelClient.EchoesPrompt(formatted, prompts[promptIndex]))
                        throw new InvalidDataException();
                    var bucket = dir switch
                    {
                        PhraseDirection.JaToZh => jpIn,
                        PhraseDirection.ZhToEn => hkOut,
                        _ => jpOut
                    };
                    if (!bucket.TryAdd(key, target)) throw new InvalidDataException();
                    if (outgoing)
                    {
                        string speech = (japan ? jpNames : hkNames).Expand(src, target);
                        if (speech != target && (!ValidTarget(true, japan, src, speech, out var fmt, japanTerms, spoken: true) ||
                            key.EndsWith('?') != fmt.Normalize(NormalizationForm.FormKC).EndsWith('?') ||
                            ModelClient.EchoesPrompt(speech, prompts[promptIndex]) || ModelClient.EchoesPrompt(fmt, prompts[promptIndex])))
                            speech = target;
                        (japan ? jpSpeech : hkSpeech).Add(key, speech);
                    }
                }
            }
        }

        static FrozenDictionary<string, string> Freeze(Dictionary<string, string> map) =>
            map.Count == 0 ? FrozenDictionary<string, string>.Empty : map.ToFrozenDictionary(StringComparer.Ordinal);

        return new(rows.Length, totalVariants, Freeze(hkIn), Freeze(jpIn), Freeze(hkOut), Freeze(jpOut), Freeze(hkSpeech), Freeze(jpSpeech));
    }

    internal bool TryGet(bool japan, Source source, string body, [NotNullWhen(true)] out string? target, bool spoken = false)
    {
        var table = (japan, source) switch
        {
            (false, Source.Chat or Source.Voice) => hkIncoming,
            (true, Source.Chat or Source.Voice) => jpIncoming,
            (false, Source.Dictation) => spoken ? hkOutgoingSpoken : hkOutgoing,
            (true, Source.Dictation) => spoken ? jpOutgoingSpoken : jpOutgoing,
            _ => null
        };
        if (table is not { Count: > 0 }) { target = null; return false; }
        string key = NormalizeKey(body);
        if (key.Length == 0) { target = null; return false; }
        return table.TryGetValue(key, out target);
    }
}
