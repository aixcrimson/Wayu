using System.Collections.Frozen;
using System.Globalization;

namespace Wayu;

internal enum CalloutNumberMode : byte { Digits, SpokenEn, SpokenZh, SpokenJa, SpokenJaEn }

[Flags]
internal enum NumberLangs : byte { None = 0, En = 1, Zh = 2, Ja = 4 }

// Finite per-language spoken numeral tables for 1..999.
// Zh and Ja are kept strictly separate because 72 H百U forms (201..999) collide with different values.
internal static class CalloutNumbers
{
    static readonly string[] EnUnits = ["", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine"];
    static readonly string[] EnTeens = ["ten", "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen"];
    static readonly string[] EnTens = ["", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety"];
    static readonly char[] CjkDigits = ['\0', '一', '二', '三', '四', '五', '六', '七', '八', '九'];

    internal static readonly FrozenSet<string> EnNumberWords =
        EnUnits[1..].Concat(EnTeens).Concat(EnTens[2..]).Append("hundred").ToFrozenSet(StringComparer.Ordinal);

    internal static bool IsCjkReservedChar(char c) =>
        c is '零' or '〇' or '一' or '二' or '两' or '兩' or '両' or '三' or '四' or '五' or '六' or '七' or '八' or '九'
            or '十' or '百' or '千' or '万' or '萬' or '亿' or '億';

    internal sealed record Tables(
        FrozenDictionary<string, int> En,
        FrozenDictionary<string, int> Zh,
        FrozenDictionary<string, int> Ja,
        Dictionary<(int Value, NumberLangs Lang), string[]> ByValue);

    // Built once on first non-empty CalloutBook compilation/lookup; zero cost when empty.
    static readonly Lazy<Tables> Data = new(BuildTables);

    internal static Tables Current => Data.Value;

    static Tables BuildTables()
    {
        var en = new Dictionary<string, int>(4096, StringComparer.Ordinal);
        var zh = new Dictionary<string, int>(1536, StringComparer.Ordinal);
        var ja = new Dictionary<string, int>(1024, StringComparer.Ordinal);
        var byVal = new Dictionary<(int, NumberLangs), List<string>>(3000);

        void Add(Dictionary<string, int> target, string text, int value, NumberLangs lang)
        {
            if (target.TryGetValue(text, out int existing))
            {
                if (existing != value) throw new InvalidOperationException($"Conflicting numeral in {lang}: {text}");
            }
            else target.Add(text, value);

            var key = (value, lang);
            if (!byVal.TryGetValue(key, out var list)) byVal[key] = list = [];
            if (!list.Contains(text, StringComparer.Ordinal)) list.Add(text);
        }

        static IEnumerable<string> EnSub99(int n)
        {
            if (n < 10) { yield return EnUnits[n]; yield break; }
            if (n < 20) { yield return EnTeens[n - 10]; yield break; }
            int t = n / 10, u = n % 10;
            if (u == 0) { yield return EnTens[t]; yield break; }
            yield return EnTens[t] + " " + EnUnits[u];
            yield return EnTens[t] + "-" + EnUnits[u];
        }

        static string CjkSub99(int n)
        {
            if (n < 10) return CjkDigits[n].ToString();
            int t = n / 10, u = n % 10;
            if (t == 1) return u == 0 ? "十" : "十" + CjkDigits[u];
            return u == 0 ? CjkDigits[t] + "十" : $"{CjkDigits[t]}十{CjkDigits[u]}";
        }

        for (int n = 1; n <= 999; n++)
        {
            int h = n / 100, rem = n % 100;
            // English 1..999 (3,763 forms)
            if (h == 0)
            {
                foreach (var w in EnSub99(rem)) Add(en, w, n, NumberLangs.En);
            }
            else
            {
                string[] heads = h == 1 ? ["one hundred", "a hundred"] : [EnUnits[h] + " hundred"];
                foreach (var head in heads)
                {
                    if (rem == 0) Add(en, head, n, NumberLangs.En);
                    else
                    {
                        foreach (var tail in EnSub99(rem))
                        {
                            Add(en, head + " " + tail, n, NumberLangs.En);
                            Add(en, head + " and " + tail, n, NumberLangs.En);
                        }
                    }
                }
                // Colloquial English shorthand: "one" + space + 10..99 (never "one two").
                if (h == 1 && rem >= 10)
                    foreach (var tail in EnSub99(rem)) Add(en, "one " + tail, n, NumberLangs.En);
            }

            // Chinese 1..999 (1,289 forms; colloquial "一百二"=120, "二百二"=220; never omit leading digit before 百)
            if (h == 0)
            {
                Add(zh, CjkSub99(rem), n, NumberLangs.Zh);
            }
            else
            {
                string[] heads = h == 2 ? ["二百", "两百"] : [CjkDigits[h] + "百"];
                foreach (var head in heads)
                {
                    if (rem == 0) Add(zh, head, n, NumberLangs.Zh);
                    else if (rem < 10) Add(zh, head + "零" + CjkDigits[rem], n, NumberLangs.Zh);
                    else if (rem < 20)
                    {
                        string u = rem == 10 ? "" : CjkDigits[rem % 10].ToString();
                        Add(zh, head + "一十" + u, n, NumberLangs.Zh);
                        Add(zh, head + "十" + u, n, NumberLangs.Zh);
                        if (rem == 10) Add(zh, head + "一", n, NumberLangs.Zh); // 一百一 = 110
                    }
                    else
                    {
                        Add(zh, head + CjkSub99(rem), n, NumberLangs.Zh);
                        if (rem % 10 == 0) Add(zh, head + CjkDigits[rem / 10], n, NumberLangs.Zh); // 一百二 = 120
                    }
                }
            }

            // Japanese 1..999 (999 forms; "百" for 100..199, no "零", "百二"=102, "二百二"=202, "百二十"=120)
            if (h == 0)
            {
                Add(ja, CjkSub99(rem), n, NumberLangs.Ja);
            }
            else
            {
                string head = h == 1 ? "百" : CjkDigits[h] + "百";
                Add(ja, rem == 0 ? head : head + CjkSub99(rem), n, NumberLangs.Ja);
            }
        }

        return new(
            en.ToFrozenDictionary(StringComparer.Ordinal),
            zh.ToFrozenDictionary(StringComparer.Ordinal),
            ja.ToFrozenDictionary(StringComparer.Ordinal),
            byVal.ToDictionary(kv => kv.Key, kv => kv.Value.OrderBy(s => s, StringComparer.Ordinal).ToArray()));
    }

    internal static bool TryParseMode(string? label, out CalloutNumberMode mode)
    {
        switch (label)
        {
            case "digits": mode = CalloutNumberMode.Digits; return true;
            case "spoken_en": mode = CalloutNumberMode.SpokenEn; return true;
            case "spoken_zh": mode = CalloutNumberMode.SpokenZh; return true;
            case "spoken_ja": mode = CalloutNumberMode.SpokenJa; return true;
            case "spoken_ja_en": mode = CalloutNumberMode.SpokenJaEn; return true;
            default: mode = default; return false;
        }
    }

    internal static NumberLangs AllowedLangs(CalloutNumberMode mode) => mode switch
    {
        CalloutNumberMode.SpokenEn => NumberLangs.En,
        CalloutNumberMode.SpokenZh => NumberLangs.Zh,
        CalloutNumberMode.SpokenJa => NumberLangs.Ja,
        CalloutNumberMode.SpokenJaEn => NumberLangs.Ja | NumberLangs.En,
        _ => NumberLangs.None
    };

    internal static bool TryParseDigits(ReadOnlySpan<char> raw, out int value)
    {
        value = 0;
        if (raw.Length is 0 or > 3 || raw[0] is < '1' or > '9') return false;
        for (int i = 1; i < raw.Length; i++)
            if (!char.IsAsciiDigit(raw[i])) return false;
        value = int.Parse(raw, NumberStyles.None, CultureInfo.InvariantCulture);
        return true;
    }

    internal static bool TryParseWord(ReadOnlySpan<char> raw, NumberLangs lang, out int value)
    {
        value = 0;
        if (raw.IsEmpty) return false;
        var t = Data.Value;
        var map = lang switch
        {
            NumberLangs.En => t.En,
            NumberLangs.Zh => t.Zh,
            NumberLangs.Ja => t.Ja,
            _ => null
        };
        return map != null && map.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(raw, out value);
    }

    // Used at compile time to verify maximum normalized input length (<= 200) deterministically.
    internal static (int Value, string Text, bool IsEnglish) LongestAllowed(int min, int max, CalloutNumberMode mode)
    {
        int bestVal = max;
        string best = max.ToString(CultureInfo.InvariantCulture);
        bool bestEn = false;
        var allowed = AllowedLangs(mode);
        if (allowed == NumberLangs.None) return (bestVal, best, false);
        var byVal = Data.Value.ByValue;
        foreach (NumberLangs lang in new[] { NumberLangs.En, NumberLangs.Zh, NumberLangs.Ja })
        {
            if ((allowed & lang) == 0) continue;
            for (int v = min; v <= max; v++)
            {
                if (!byVal.TryGetValue((v, lang), out var forms)) continue;
                foreach (var form in forms)
                {
                    if (form.Length > best.Length ||
                        (form.Length == best.Length && string.CompareOrdinal(form, best) < 0))
                    {
                        best = form; bestVal = v; bestEn = lang == NumberLangs.En;
                    }
                }
            }
        }
        return (bestVal, best, bestEn);
    }

    // Used by offline audit (ResourcePreviewTests) only.
    internal static IReadOnlyList<string> FormsFor(int value, NumberLangs lang) =>
        Data.Value.ByValue.TryGetValue((value, lang), out var list) ? list : [];
}
