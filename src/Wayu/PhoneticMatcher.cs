using System.Collections.Frozen;
using System.Text;

namespace Wayu;

internal readonly record struct PhoneticHint(int Start, int Length, int Row, string Source, string Target, int Channel, int Score, string? Alias = null);

internal sealed class PhoneticMatcher
{
    internal const int DefaultMaxEntries = 4096, DefaultMaxDpCells = 262144;
    internal static readonly PhoneticMatcher Empty = new();
    enum KeyShape { Invalid, Word, Phrase, Slash }
    enum SegKind { Barrier, Word, Hyphen }
    readonly record struct Segment(int Start, string Text, SegKind Kind)
    {
        internal int End => Start + Text.Length;
    }
    readonly record struct CompactItem(TermEntry Entry, KeyShape Shape, int Split);
    sealed record CompactGroup(bool Conflicted, bool HasWord, bool HasPhrase, int[] SlashSplits, CompactItem[] Eligible);
    readonly record struct SingleEntry(TermEntry Entry, string Code);
    readonly record struct BigramEntry(TermEntry Entry, string Other, string Code);
    readonly FrozenSet<string> known = FrozenSet<string>.Empty, ambiguous = FrozenSet<string>.Empty;
    readonly FrozenSet<string>? allowedVoice;
    readonly Dictionary<char, string[]>? longAmbiguous;
    readonly FrozenDictionary<string, TermEntry> configuredAliases = FrozenDictionary<string, TermEntry>.Empty;
    readonly FrozenDictionary<string, CompactGroup> compact = FrozenDictionary<string, CompactGroup>.Empty;
    readonly FrozenDictionary<string, SingleEntry> singleExact = FrozenDictionary<string, SingleEntry>.Empty;
    readonly FrozenDictionary<int, SingleEntry[]> singlesByLength = FrozenDictionary<int, SingleEntry[]>.Empty;
    readonly FrozenDictionary<string, BigramEntry[]> leftAnchored = FrozenDictionary<string, BigramEntry[]>.Empty,
        rightAnchored = FrozenDictionary<string, BigramEntry[]>.Empty;

    static bool IsVowel(char c) => c is 'a' or 'e' or 'i' or 'o' or 'u' or 'y';
    static bool HasVowel(string w) => w.AsSpan().IndexOfAny("aeiouy") >= 0;
    static bool Word(ReadOnlySpan<char> s) => s.Length is >= 1 and <= 32 && !s.ContainsAnyExceptInRange('a', 'z');
    static bool Guessable(string s) => s.Length is >= 4 and <= 32 && HasVowel(s);
    internal static bool ValidAliasSource(string key) =>
        key.Length is >= 2 and <= 33 && ParseKeyShape(key, out _) is KeyShape.Word or KeyShape.Phrase;

    static KeyShape ParseKeyShape(string key, out int split)
    {
        split = key.AsSpan().IndexOfAny(' ', '/');
        if (split < 0) return Word(key) ? KeyShape.Word : KeyShape.Invalid;
        if (key.Length > 33 || !Word(key.AsSpan(0, split)) || !Word(key.AsSpan(split + 1))) return KeyShape.Invalid;
        return key[split] == '/' ? KeyShape.Slash : KeyShape.Phrase;
    }

    bool Safe(TermEntry e)
    {
        if (allowedVoice != null && !allowedVoice.Contains(e.Key) || e.Source.ToLowerInvariant() != e.Key ||
            PhraseBook.HasForbiddenText(e.Source) || e.Target.Length is < 1 or > 32 || PhraseBook.HasForbiddenText(e.Target)) return false;
        bool letter = false;
        foreach (var r in e.Target.EnumerateRunes())
        {
            if (Language.Han(r) || r.IsAscii && Rune.IsLetter(r)) letter = true;
            else if (!r.IsAscii || !Rune.IsDigit(r)) return false;
        }
        return letter;
    }

    PhoneticMatcher() { }
    internal static PhoneticMatcher Compile(TermBook book, IReadOnlyCollection<string>? voice,
        IReadOnlyDictionary<string, string>? aliases = null)
    {
        if (book.IncomingOverflow || book.IncomingEntries.Length == 0) return Empty;
        var matcher = new PhoneticMatcher(book, voice, aliases);
        return matcher.configuredAliases.Count == 0 && matcher.compact.Count == 0 && matcher.singleExact.Count == 0 &&
            matcher.leftAnchored.Count == 0 && matcher.rightAnchored.Count == 0 ? Empty : matcher;
    }

    PhoneticMatcher(TermBook book, IReadOnlyCollection<string>? voice, IReadOnlyDictionary<string, string>? aliases)
    {
        known = book.AllIncomingKeys;
        ambiguous = book.AmbiguousIncomingKeys;
        longAmbiguous = book.LongAmbiguousKeys;
        allowedVoice = voice?.Select(TermBook.Normalize).ToFrozenSet(StringComparer.Ordinal);
        var entries = book.IncomingEntries.ToDictionary(e => e.Key, StringComparer.Ordinal);
        if (aliases is { Count: > 0 })
        {
            var aliasMap = new Dictionary<string, TermEntry>(StringComparer.Ordinal);
            foreach (var (rawObs, rawTgt) in aliases.OrderBy(x => TermBook.Normalize(x.Key), StringComparer.Ordinal))
            {
                string obs = TermBook.Normalize(rawObs), tgt = TermBook.Normalize(rawTgt);
                if (!ValidAliasSource(obs) || obs == tgt || known.Contains(obs) ||
                    ambiguous.Contains(tgt) || !entries.TryGetValue(tgt, out var entry) || !Safe(entry))
                    continue;
                aliasMap[obs] = entry;
            }
            configuredAliases = aliasMap.ToFrozenDictionary(StringComparer.Ordinal);
        }
        var groups = new Dictionary<string, List<CompactItem>>(StringComparer.Ordinal);
        var singles = new List<SingleEntry>();
        var left = new List<(string Anchor, BigramEntry Item)>();
        var right = new List<(string Anchor, BigramEntry Item)>();
        foreach (string key in known.Order(StringComparer.Ordinal))
        {
            var shape = ParseKeyShape(key, out int split);
            if (shape == KeyShape.Invalid) continue;
            string ck = split < 0 ? key : key.Remove(split, 1);
            if (!groups.TryGetValue(ck, out var group)) groups.Add(ck, group = []);
            var e = entries.GetValueOrDefault(key, new TermEntry(-1, key, "", ""));
            group.Add(new(e, shape, split));
            if (!Safe(e)) continue;
            if (shape == KeyShape.Word && Guessable(key)) singles.Add(new(e, PhonemeForm(key)));
            if (shape != KeyShape.Phrase || ck.Length < 5) continue;
            string a = key[..split], b = key[(split + 1)..];
            if (Guessable(b)) left.Add((a, new(e, b, PhonemeForm(b))));
            if (Guessable(a)) right.Add((b, new(e, a, PhonemeForm(a))));
        }

        var merged = new Dictionary<string, CompactGroup>(StringComparer.Ordinal);
        foreach (var (ck, items) in groups)
        {
            bool conflict = items.Any(x => ambiguous.Contains(x.Entry.Key) || x.Entry.Row != items[0].Entry.Row);
            bool word = ck.Length >= 7 && items.Any(x => x.Shape == KeyShape.Word);
            bool phrase = ck.Length >= 5 && items.Any(x => x.Shape == KeyShape.Phrase);
            int[] splits = items.Where(x => x.Shape == KeyShape.Slash && Guessable(ck)).Select(x => x.Split).Distinct().Order().ToArray();
            bool Eligible(CompactItem x) => Safe(x.Entry) && (x.Shape switch
            {
                KeyShape.Word => word && Guessable(ck),
                KeyShape.Phrase => phrase && (Guessable(ck[..x.Split]) || Guessable(ck[x.Split..])),
                _ => splits.Length > 0
            });
            CompactItem[] eligible = conflict ? [] : items.Where(Eligible).ToArray();
            if (eligible.Length > 0 || conflict && (word || phrase || splits.Length > 0))
                merged.Add(ck, new(conflict, word, phrase, splits, eligible));
        }
        compact = merged.ToFrozenDictionary(StringComparer.Ordinal);
        singleExact = singles.ToFrozenDictionary(x => x.Entry.Key, StringComparer.Ordinal);
        singlesByLength = singles.GroupBy(x => x.Entry.Key.Length).ToFrozenDictionary(g => g.Key, g => g.ToArray());
        leftAnchored = Freeze(left);
        rightAnchored = Freeze(right);
        static FrozenDictionary<string, BigramEntry[]> Freeze(List<(string Anchor, BigramEntry Item)> list) =>
            list.GroupBy(x => x.Anchor).ToFrozenDictionary(g => g.Key, g => g.Select(x => x.Item).ToArray(), StringComparer.Ordinal);
    }

    internal static string[] InflectStems(string w)
    {
        var stems = new SortedSet<string>(StringComparer.Ordinal);
        void Add(string s) { if (s != w && Guessable(s)) stems.Add(s); }
        bool Ends(string suffix) => w.Length > suffix.Length && w.EndsWith(suffix, StringComparison.Ordinal);
        if (Ends("s") && !Ends("ss")) Add(w[..^1]);
        if (Ends("es"))
        {
            string s = w[..^2];
            if (s[^1] is 's' or 'x' or 'z' or 'o' || s.EndsWith("ch", StringComparison.Ordinal) || s.EndsWith("sh", StringComparison.Ordinal)) Add(s);
        }
        if ((Ends("ies") || Ends("ied")) && !IsVowel(w[^4])) Add(w[..^3] + "y");
        if (Ends("ing") || Ends("ed"))
        {
            string s = w.EndsWith('g') ? w[..^3] : w[..^2];
            Add(s);
            Add(s + "e");
            if (s.Length >= 2 && s[^1] == s[^2] && !IsVowel(s[^1])) Add(s[..^1]);
        }
        return stems.ToArray();
    }

    internal static string PhonemeForm(string w)
    {
        if (!Word(w)) return "";
        var sb = new StringBuilder();
        void Emit(string value)
        {
            foreach (char c in value)
                if (sb.Length == 0 || sb[^1] != c) sb.Append(c);
        }
        int i = 0;
        if (w.Length >= 2)
        {
            var first = w.AsSpan(0, 2) switch { "kn" or "gn" => "n", "wr" => "r", "ps" => "s", "wh" => "w", _ => "" };
            if (first != "") { Emit(first); i = 2; }
            else if (w[0] == 'x') { Emit("s"); i = 1; }
        }
        while (i < w.Length)
        {
            var s = w.AsSpan(i);
            (string Value, int Size) rule = s switch
            {
                ['t' or 's', 'i', 'o', 'n', ..] => ("Xn", 4),
                ['t' or 'c', 'i', 'a' or 'o', ..] => ("X", 2),
                ['i', 'g', 'h', ..] => ("I", 3),
                ['d', 'g', 'e', ..] => ("j", 3),
                ['t', 'c', 'h', ..] => ("C", 3),
                "our" when sb.Length > 0 => ("R", 3),
                ['c', 'h', ..] => ("C", 2),
                ['s', 'h', ..] => ("X", 2),
                ['p', 'h', ..] => ("f", 2),
                ['t', 'h', ..] => ("T", 2),
                ['q', 'u', ..] => ("kw", 2),
                ['c', 'k', ..] => ("k", 2),
                ['g', 'h', ..] => (i == 0 ? "g" : "", 2),
                ['n', 'g', ..] => ("N", 2),
                "ce" => ("s", 2),
                "ge" => ("j", 2),
                ['c', 'e' or 'i' or 'y', ..] => ("s", 1),
                "er" or "or" or "ar" or "ur" or "ir" or "re" when sb.Length > 0 => ("R", 2),
                ['a', 'w' or 'u', ..] or ['o', 'u' or 'w' or 'o', ..] or ['e', 'w', ..] => ("A", 2),
                ['a', 'i' or 'y', ..] or ['e', 'i' or 'y' or 'e' or 'a', ..] or ['i', 'e', ..] => ("I", 2),
                "e" when w.Length >= 4 && !IsVowel(w[^2]) && w[^2] != 'l' => ("", 1),
                ['c' or 'q', ..] => ("k", 1),
                ['x', ..] => ("ks", 1),
                ['e' or 'i' or 'y', ..] => ("I", 1),
                ['a' or 'o' or 'u', ..] => ("A", 1),
                _ => (s[0].ToString(), 1)
            };
            Emit(rule.Value);
            i += rule.Size;
        }
        return sb.ToString();
    }

    internal static int SubCost(char a, char b)
    {
        if (a == b) return 0;
        if (a > b) (a, b) = (b, a);
        return (a, b) switch
        {
            ('A', 'I') => 6,
            ('I', 'R') => 7,
            ('b', 'p') or ('d', 't') or ('g', 'k') or ('f', 'v') or ('s', 'z') or ('C', 'j') or ('X', 'j')
                or ('l', 'r') or ('v', 'w') or ('b', 'v') or ('T', 's' or 't' or 'd' or 'f') or ('X', 's')
                or ('C', 'X') or ('N', 'n') or ('R', 'r') or ('A', 'R') => 5,
            ('f', 'p' or 'h') or ('b', 'w') or ('C', 'k' or 't' or 's') or ('l', 'n') or ('m', 'n') => 9,
            _ => 20
        };
    }

    internal static int DelCost(ReadOnlySpan<char> s, int i) => s[i] switch
    {
        'A' or 'I' => 8,
        'R' when i == s.Length - 1 => 9,
        't' or 'd' or 'k' or 'g' or 'p' or 'b' or 's' or 'z' or 'n' or 'N' or 'l' or 'r' when i == s.Length - 1 => 7,
        'n' or 'l' or 'r' when s[i + 1] is not ('A' or 'I') => 8,
        _ => 20
    };

    internal static int PhoneticOsa(ReadOnlySpan<char> a, ReadOnlySpan<char> b) => Distance(a, b, true);
    internal static int SpellOsa(ReadOnlySpan<char> a, ReadOnlySpan<char> b) => Distance(a, b, false);

    static int Distance(ReadOnlySpan<char> a, ReadOnlySpan<char> b, bool encoded)
    {
        int n = a.Length, m = b.Length;
        if (n is 0 or > 64 || m is 0 or > 64) return -1;
        Span<int> r0 = stackalloc int[m + 1], r1 = stackalloc int[m + 1], r2 = stackalloc int[m + 1];
        r1[0] = 0;
        for (int j = 1; j <= m; j++) r1[j] = r1[j - 1] + (encoded ? DelCost(b, j - 1) : 1);
        for (int i = 1; i <= n; i++)
        {
            int del = encoded ? DelCost(a, i - 1) : 1;
            r2[0] = r1[0] + del;
            for (int j = 1; j <= m; j++)
            {
                int sub = encoded ? SubCost(a[i - 1], b[j - 1]) : a[i - 1] == b[j - 1] ? 0 : 1;
                int best = Math.Min(r1[j - 1] + sub, Math.Min(r1[j] + del, r2[j - 1] + (encoded ? DelCost(b, j - 1) : 1)));
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                    best = Math.Min(best, r0[j - 2] + (encoded ? 10 : 1));
                r2[j] = best;
            }
            var tmp = r0; r0 = r1; r1 = r2; r2 = tmp;
        }
        return r1[m];
    }

    internal static (int Score, bool Qualified) Score(string a, string b, string pa, string pb, int k, bool strict = false)
    {
        long p = 20L * Math.Max(pa.Length, pb.Length), s = Math.Max(a.Length, b.Length);
        long pn = Math.Max(0, p - PhoneticOsa(pa, pb)), sn = s - SpellOsa(a, b);
        int score = (int)(100 * (k * pn * s + (100 - k) * sn * p) / (p * s));
        return (score, pn * 100 >= (k == 85 ? 86 : 88) * p && sn * 100 >= (pa == pb ? 40 : 60) * s &&
            score >= (k == 85 ? 8500 : 8600) && (!strict || b.Length >= 5 && pa == pb && sn * 100 >= 80 * s));
    }

    internal static bool ValidInput(string text) => text.Length is >= 1 and <= 400 &&
        !PhraseBook.HasForbiddenText(text) && !TranslationPlan.ContainsCommand(text);

    static bool TryTokenize(string norm, out List<Segment> segs)
    {
        const string punctuation = ".,!?:;()[]{}\"。、“”‘’'「」『』【】";
        segs = [];
        int count = 0;
        foreach (var part in norm.AsSpan().Split(' '))
        {
            int start = part.Start.Value, end = part.End.Value;
            if (start == end) continue;
            while (start < end && punctuation.Contains(norm[start])) start++;
            while (end > start && punctuation.Contains(norm[end - 1])) end--;
            string s = norm[start..end];
            int dash = s.IndexOf('-');
            var kind = Word(s) ? SegKind.Word :
                dash > 0 && Word(s.AsSpan(0, dash)) && Word(s.AsSpan(dash + 1)) ? SegKind.Hyphen : SegKind.Barrier;
            count += kind == SegKind.Hyphen ? 2 : 1;
            if (count > 128) return false;
            segs.Add(new(start, s, kind));
        }
        return true;
    }

    internal readonly record struct Candidate(TermEntry Entry, int Score, bool Qualified = true);
    internal static Candidate? Winner(IEnumerable<Candidate> items, HashSet<int> literals, out bool block)
    {
        block = false;
        var ranked = items.OrderByDescending(c => c.Score).ThenByDescending(c => c.Qualified)
            .ThenBy(c => c.Entry.Key, StringComparer.Ordinal).ThenBy(c => c.Entry.Source, StringComparer.Ordinal)
            .ThenBy(c => c.Entry.Target, StringComparer.Ordinal).DistinctBy(c => c.Entry.Row).ToArray();
        if (!ranked.Any(c => c.Qualified)) return null;
        var first = ranked[0];
        block = !first.Qualified || literals.Contains(first.Entry.Row) ||
            ranked.Length > 1 && first.Score - ranked[1].Score < 300;
        return block ? null : first;
    }

    internal sealed class Selection(int length)
    {
        readonly bool[] unavailable = new bool[length];
        readonly HashSet<int> rows = [];
        int chars = TranslationPlan.FixedHintChars;
        internal readonly List<PhoneticHint> Selected = [];
        internal void Block(int start, int end) => unavailable.AsSpan(start, end - start).Fill(true);
        internal bool Available(int start, int end) => !unavailable.AsSpan(start, end - start).Contains(true);

        internal void CommitChannel(List<PhoneticHint> winners, bool checkOverlap)
        {
            if (checkOverlap)
                for (int i = 0; i < winners.Count; i++)
                    for (int j = i + 1; j < winners.Count; j++)
                    {
                        var a = winners[i]; var b = winners[j];
                        if (a.Row == b.Row || Math.Abs(a.Score - b.Score) >= 300 || a.Start >= b.Start + b.Length || b.Start >= a.Start + a.Length) continue;
                        Block(a.Start, a.Start + a.Length);
                        Block(b.Start, b.Start + b.Length);
                    }
            foreach (var h in winners.OrderByDescending(x => x.Score).ThenBy(x => x.Start).ThenByDescending(x => x.Length)
                .ThenBy(x => x.Source.ToLowerInvariant(), StringComparer.Ordinal).ThenBy(x => x.Target, StringComparer.Ordinal).ThenBy(x => x.Row))
            {
                if (Selected.Count == 4) break;
                if (!Available(h.Start, h.Start + h.Length)) continue;
                Block(h.Start, h.Start + h.Length);
                int cost = 9 + h.Source.Length + h.Target.Length + (h.Alias is { Length: > 0 } ? h.Alias.Length + 4 : 0);
                if (chars + cost > TranslationPlan.MaxPhoneticBlockChars || !rows.Add(h.Row)) continue;
                chars += cost;
                Selected.Add(h);
            }
        }
    }

    internal sealed class Metrics { internal int Visited, Cells; }

    internal IReadOnlyList<PhoneticHint> Match(TermAnalysis analysis, CancellationToken ct,
        int maxEntries = DefaultMaxEntries, int maxDpCells = DefaultMaxDpCells, Metrics? metrics = null)
    {
        ct.ThrowIfCancellationRequested();
        string norm = analysis.Normalized;
        if (this == Empty || !ValidInput(norm) || !TryTokenize(norm, out var segs) || segs.Count == 0) return [];
        var selection = new Selection(norm.Length);
        var litRows = new HashSet<int>();
        var evidence = new HashSet<int>();
        foreach (var span in analysis.Spans)
        {
            litRows.Add(span.Row);
            int end = span.Start + span.Length;
            selection.Block(span.Start, end);
            // A literal inside a hyphenated pair still protects its span, but cannot support a guess.
            if (segs.Any(seg => seg.Kind == SegKind.Hyphen && span.Start < seg.End && end > seg.Start)) continue;
            string sub = norm[span.Start..end];
            if (ParseKeyShape(sub, out int split) == KeyShape.Invalid || sub.Length - (split < 0 ? 0 : 1) < 3 ||
                allowedVoice != null && !allowedVoice.Contains(sub)) continue;
            // Positive indexes are candidate starts, complemented indexes are ends.
            if (end < norm.Length && norm[end] == ' ') evidence.Add(end + 1);
            if (span.Start > 0 && norm[span.Start - 1] == ' ') evidence.Add(~(span.Start - 1));
        }
        bool Pair(int i) => i + 1 < segs.Count && segs[i].Kind == SegKind.Word && segs[i + 1].Kind == SegKind.Word &&
            segs[i].End + 1 == segs[i + 1].Start && norm[segs[i].End] == ' ';
        for (int i = 0; i < segs.Count; i++)
        {
            var a = segs[i];
            if (a.Kind == SegKind.Word && known.Contains(a.Text)) selection.Block(a.Start, a.End);
            if (Pair(i) && known.Contains(norm[a.Start..segs[i + 1].End])) selection.Block(a.Start, segs[i + 1].End);
        }
        static bool BoundaryChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
        if (longAmbiguous != null)
            for (int i = 0; i < norm.Length; i++)
            {
                if (!longAmbiguous.TryGetValue(norm[i], out var keys) || i > 0 && BoundaryChar(norm[i - 1]) && BoundaryChar(norm[i])) continue;
                foreach (string key in keys)
                {
                    int end = i + key.Length;
                    if (norm.AsSpan(i).StartsWith(key, StringComparison.Ordinal) &&
                        !(end < norm.Length && BoundaryChar(norm[end - 1]) && BoundaryChar(norm[end]))) selection.Block(i, end);
                }
            }

        int visited = 0, cells = 0;
        bool Visit()
        {
            if ((++visited & 31) == 0) ct.ThrowIfCancellationRequested();
            if (metrics != null) metrics.Visited = visited;
            return visited <= maxEntries;
        }
        var options = new List<Candidate>();
        var winners = new List<PhoneticHint>();
        bool Compare(string w, string code, string target, string other, TermEntry entry, int k, bool strict = false)
        {
            if (Math.Abs(w.Length - target.Length) > 2 || code.Length < 3 || other.Length < 3 || Math.Abs(code.Length - other.Length) > 1 ||
                SubCost(code[0], other[0]) > (code[0] is 'A' or 'I' || other[0] is 'A' or 'I' ? 7 : 9)) return true;
            int cost = code.Length * other.Length + w.Length * target.Length;
            if (cells + cost > maxDpCells) return false;
            cells += cost;
            if (metrics != null) metrics.Cells = cells;
            var result = Score(w, target, code, other, k, strict);
            options.Add(new(entry, result.Score, result.Qualified));
            return true;
        }
        bool Anchor(Segment anchor, Segment probe, FrozenDictionary<string, BigramEntry[]> index)
        {
            string w = probe.Text;
            if (!Guessable(w) || !index.TryGetValue(anchor.Text, out var bucket)) return true;
            var stems = InflectStems(w);
            string code = PhonemeForm(w);
            foreach (var e in bucket)
            {
                if (!Visit()) return false;
                if (w == e.Other) continue;
                if (stems.Contains(e.Other)) options.Add(new(e.Entry, 9700));
                else if (!Compare(w, code, e.Other, e.Code, e.Entry, 85)) return false;
            }
            return true;
        }

        if (configuredAliases.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            winners.Clear();
            for (int i = 0; i < segs.Count; i++)
            {
                var a = segs[i];
                if (a.Kind != SegKind.Word) continue;
                for (int size = Pair(i) ? 2 : 1; size >= 1; size--)
                {
                    int start = a.Start, end = segs[i + size - 1].End;
                    if (!selection.Available(start, end)) continue;
                    string key = size == 2 ? norm[start..end] : a.Text;
                    if (!configuredAliases.TryGetValue(key, out var e)) continue;
                    if (!Visit()) return [];
                    if (!litRows.Contains(e.Row))
                        winners.Add(new(start, end - start, e.Row, e.Source, e.Target, 1, 9950, key));
                }
            }
            selection.CommitChannel(winners, false);
        }

        for (int channel = 1; channel <= 4; channel++)
        {
            ct.ThrowIfCancellationRequested();
            winners.Clear();
            var rejected = new List<(int Start, int End)>();
            for (int i = 0; i < segs.Count; i++)
            {
                var a = segs[i];
                if (a.Kind == SegKind.Barrier) continue;
                for (int size = channel == 2 ? 2 : 1; size <= (channel <= 2 && Pair(i) ? 2 : 1); size++)
                {
                    int start = a.Start, end = segs[i + size - 1].End;
                    if (!selection.Available(start, end)) continue;
                    bool support = evidence.Contains(start) || evidence.Contains(~end);
                    bool whole = segs.Count == size;
                    if (!support && !whole) continue;
                    options.Clear();
                    string w = a.Text;
                    if (channel == 1)
                    {
                        int split = size == 2 ? w.Length : w.IndexOf('-');
                        string ck = size == 2 ? w + segs[i + 1].Text : split < 0 ? w : w.Remove(split, 1);
                        if (!compact.TryGetValue(ck, out var group)) continue;
                        bool word = split >= 3 && ck.Length - split >= 3 && group.HasWord;
                        bool phrase = split < 0 && support && group.HasPhrase;
                        bool slash = split < 0 ? group.SlashSplits.Length > 0 : group.SlashSplits.Contains(split);
                        if (!word && !phrase && !slash) continue;
                        if (group.Conflicted) { rejected.Add((start, end)); continue; }
                        foreach (var item in group.Eligible)
                        {
                            if (!Visit()) return [];
                            if (item.Shape switch { KeyShape.Word => word, KeyShape.Phrase => phrase, _ => slash && (split < 0 || split == item.Split) })
                                options.Add(new(item.Entry, 9900));
                        }
                    }
                    else if (channel == 2)
                    {
                        if (!support) continue;
                        var b = segs[i + 1];
                        if (!Anchor(a, b, leftAnchored) || !Anchor(b, a, rightAnchored)) return [];
                    }
                    else if (a.Kind != SegKind.Word) continue;
                    else if (channel == 3)
                    {
                        if (!support || w.Length < 5) continue;
                        foreach (string stem in InflectStems(w))
                            if (singleExact.TryGetValue(stem, out var e))
                            {
                                if (!Visit()) return [];
                                options.Add(new(e.Entry, 9600));
                            }
                    }
                    else
                    {
                        if (!Guessable(w)) continue;
                        string code = PhonemeForm(w);
                        if (!support && (w.Length < 5 || code.Length < 4)) continue;
                        for (int len = Math.Max(4, w.Length - 2); len <= Math.Min(32, w.Length + 2); len++)
                            if (singlesByLength.TryGetValue(len, out var bucket))
                                foreach (var e in bucket)
                                    if (!Visit() || !Compare(w, code, e.Entry.Key, e.Code, e.Entry, 75, !support)) return [];
                    }
                    if (options.Count == 0) continue;
                    var best = Winner(options, litRows, out bool block);
                    if (block) rejected.Add((start, end));
                    else if (best is { } winner)
                    {
                        var e = winner.Entry;
                        winners.Add(new(start, end - start, e.Row, e.Source, e.Target, channel, winner.Score, norm[start..end]));
                    }
                }
            }
            foreach (var span in rejected) selection.Block(span.Start, span.End);
            selection.CommitChannel(winners, channel <= 2);
        }
        return selection.Selected.OrderBy(x => x.Start).ToArray();
    }
}
