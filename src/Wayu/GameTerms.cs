using System.Collections.Frozen;
using System.Text;
using System.Text.RegularExpressions;

namespace Wayu;

internal readonly record struct TermSpan(int Start, int Length, int Row, string Source, string Target);
internal readonly record struct TermEntry(int Row, string Key, string Source, string Target);
internal readonly record struct TermAnalysis(string Normalized, IReadOnlyList<TermSpan> Spans,
    IReadOnlyList<(string Source, string Target)> Hits);

// Rows are category, then the standard name and aliases for zh, en, ja.
// Literal matches also protect their original spans from phonetic suggestions.
internal sealed partial class TermBook
{
    static string[] Aliases(string[] row, int column) =>
        row[column + 1].Split('、', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    internal static string StandardTarget(string[] row, int target) => row[target].Trim();

    internal static string PreferredTarget(string[] row, int target) =>
        Aliases(row, target).FirstOrDefault() ?? row[target].Trim();

    internal static IEnumerable<string> Names(string[] row, int column) =>
        Aliases(row, column).Prepend(row[column].Trim()).Where(s => s.Length != 0);

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
    internal static string Normalize(string text) =>
        Spaces().Replace(text.Normalize(NormalizationForm.FormKC).Replace('’', '\'').Trim().ToLowerInvariant(), " ");

    sealed record Entry(int Row, string Key, string Source, string Target, bool Spaced = false);
    readonly Dictionary<char, Entry[]> incoming, outgoing, outgoingSpoken;
    readonly HashSet<string> japanese = new(StringComparer.Ordinal);

    internal TermEntry[] IncomingEntries { get; } = [];
    internal FrozenSet<string> AllIncomingKeys { get; } = FrozenSet<string>.Empty;
    internal FrozenSet<string> AmbiguousIncomingKeys { get; } = FrozenSet<string>.Empty;
    internal Dictionary<char, string[]>? LongAmbiguousKeys { get; }
    internal bool IncomingOverflow { get; }

    internal TermBook(string[][] rows, bool japan)
    {
        incoming = Index(rows, japan ? [5, 3] : [3], 1, out var names);
        outgoingSpoken = Index(rows, [1], japan ? 5 : 3, out _, standardTarget: true);
        outgoing = Index(rows, [1], japan ? 5 : 3, out _);
        if (!japan)
        {
            IncomingOverflow = names.Count > LanguagePack.MaxSpeechWords;
            if (IncomingOverflow) return;
            AllIncomingKeys = names.Keys.ToFrozenSet(StringComparer.Ordinal);
            AmbiguousIncomingKeys = names.Where(x => x.Value == null).Select(x => x.Key).ToFrozenSet(StringComparer.Ordinal);
            var longer = AmbiguousIncomingKeys.Where(k => k.Count(c => c == ' ') >= 2).ToArray();
            if (longer.Length > 0) LongAmbiguousKeys = longer.GroupBy(k => k[0]).ToDictionary(g => g.Key, g => g.ToArray());
            IncomingEntries = names.Values.OfType<Entry>().OrderBy(e => e.Key, StringComparer.Ordinal)
                .Select(e => new TermEntry(e.Row, e.Key, e.Source, e.Target)).ToArray();
        }
        if (!japan) return;
        japanese.UnionWith(rows.SelectMany(row => Names(row, 5)).Select(Normalize));
        japanese.ExceptWith(rows.SelectMany(row => Names(row, 1)).Select(Normalize));
    }

    internal bool JapaneseCall(string text) => japanese.Contains(Normalize(text));

    static Dictionary<char, Entry[]> Index(string[][] rows, int[] columns, int target, out Dictionary<string, Entry?> unique, bool standardTarget = false)
    {
        unique = new Dictionary<string, Entry?>(StringComparer.Ordinal);
        for (int i = 0; i < rows.Length; i++)
        {
            string to = standardTarget ? StandardTarget(rows[i], target) : PreferredTarget(rows[i], target);
            if (to.Length == 0) continue;
            foreach (var col in columns)
            foreach (var name in Names(rows[i], col))
            {
                string key = Normalize(name);
                if (key.Length == 0) continue;
                if (!unique.TryGetValue(key, out var previous))
                    unique.Add(key, new(i, key, name, to));
                else if (previous?.Target != to)
                    unique[key] = null; // Ambiguous across rows, even if a third row agrees.
            }
        }
        if (target != 1) AddDictationSpellings(unique);
        return unique.Values.OfType<Entry>().GroupBy(e => e.Key[0]).ToDictionary(g => g.Key, g => g.ToArray());
    }

    // Chinese ASR may separate a site letter from adjacent Han text.
    // Keep the boundary in the source sent to structured MT.
    static void AddDictationSpellings(Dictionary<string, Entry?> unique)
    {
        foreach (var entry in unique.Values.OfType<Entry>().ToArray())
        {
            string source = entry.Source.Normalize(NormalizationForm.FormKC);
            if (source.Length < 2) continue;
            if (char.IsAsciiLetter(source[0]) && Rune.TryGetRuneAt(source, 1, out var next) && Language.Han(next))
                AddSpelling(1);
            if (char.IsAsciiLetter(source[^1]) && Rune.DecodeLastFromUtf16(source.AsSpan(0, source.Length - 1),
                    out var previous, out _) == System.Buffers.OperationStatus.Done && Language.Han(previous))
                AddSpelling(source.Length - 1);

            void AddSpelling(int offset)
            {
                string spaced = source.Insert(offset, " ");
                string key = Normalize(spaced);
                // Explicit spellings, including conflicting ones, take precedence.
                unique.TryAdd(key, entry with { Key = key, Source = spaced, Spaced = true });
            }
        }
    }

    internal IReadOnlyList<(string Source, string Target)> Match(string raw, bool outgoing, bool allowSpaced = true, bool spoken = false) =>
        Scan(raw, outgoing, false, allowSpaced, spoken).Hits;

    internal TermAnalysis Analyze(string raw, bool outgoing, bool spoken = false) => Scan(raw, outgoing, true, spoken: spoken);

    TermAnalysis Scan(string raw, bool outgoing, bool spans, bool allowSpaced = true, bool spoken = false)
    {
        string text = Normalize(raw);
        var index = outgoing ? (spoken ? outgoingSpoken : this.outgoing) : incoming;
        var candidates = new List<(int Start, Entry Entry)>();
        for (int i = 0; i < text.Length; i++)
        {
            if (!index.TryGetValue(text[i], out var bucket)) continue;
            if (i > 0 && Word(text[i - 1]) && Word(text[i])) continue;
            foreach (var entry in bucket)
            {
                if (entry.Spaced && !allowSpaced) continue;
                if (!text.AsSpan(i).StartsWith(entry.Key, StringComparison.Ordinal)) continue;
                int end = i + entry.Key.Length;
                if (end < text.Length && Word(text[end - 1]) && Word(text[end])) continue;
                candidates.Add((i, entry));
            }
        }

        var taken = new bool[text.Length];
        var accepted = new List<(int Start, Entry Entry)>();
        // An ASR space consumes a character but must not win a length tie.
        foreach (var hit in candidates.OrderByDescending(h => h.Entry.Key.Length - (h.Entry.Spaced ? 1 : 0))
                     .ThenBy(h => h.Entry.Spaced))
        {
            var range = taken.AsSpan(hit.Start, hit.Entry.Key.Length);
            if (range.Contains(true)) continue;
            range.Fill(true);
            accepted.Add(hit);
        }
        var ordered = accepted.OrderBy(h => h.Start).ToArray();
        return new(text, spans ? ordered.Select(h => new TermSpan(h.Start, h.Entry.Key.Length, h.Entry.Row,
            h.Entry.Source, h.Entry.Target)).ToArray() : [], ordered.DistinctBy(h => h.Entry.Row)
            .Select(h => (h.Entry.Source, h.Entry.Target)).ToArray());

        static bool Word(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
    }
}
