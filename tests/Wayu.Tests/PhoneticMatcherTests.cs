using System.Diagnostics;
using System.IO;
using Xunit.Abstractions;
using M = Wayu.PhoneticMatcher;
namespace Wayu.Tests;

public class PhoneticMatcherTests(ITestOutputHelper output)
{
    internal static string[] Row(string word, string target = "甲", string aliases = "") => ["测试", target, "", word, aliases, "テスト", ""];
    internal static LanguagePack Pack(params string[] names) => new(PhraseFixtures.Pack().Data with
    {
        Rows = [.. names.Select((s, i) => Row(s, ((char)('甲' + i)).ToString())), Row("Marker", "标")],
        Phrases = null
    });
    static IReadOnlyList<PhoneticHint> Run(LanguagePack p, string text) =>
        p.HongKongPhonetics.Match(p.HongKong.Analyze(text, false), default);

    [Fact]
    public void Spans()
    {
        var row = Row("Velor", "甲", "Velo");
        row[2] = "甲一、甲二";
        var book = new TermBook([row, Row("Velo band", "乙")], false);
        var a = book.Analyze("Ｖｅｌｏｒ   Velo Velor", false);
        Assert.Equal("velor velo velor", a.Normalized);
        Assert.Equal([(0, 5), (6, 4), (11, 5)], a.Spans.Select(s => (s.Start, s.Length)));
        Assert.Equal(("Velor", "甲一"), Assert.Single(a.Hits));
        Assert.Equal("乙", Assert.Single(book.Match("Velo band _velo", false)).Target);
        foreach (bool reverse in new[] { false, true })
        {
            string[][] rows = [Row("Velor"), Row("Velor", "乙"), Row("Velor")];
            Assert.Empty(new TermBook(reverse ? rows.Reverse().ToArray() : rows, false).Match("velor", false));
        }
    }

    [Fact]
    public void Channels()
    {
        var p = Pack("BravoLock", "Kilo/O", "Q marn", "Vexor");
        foreach (string s in new[] { "bravo lock", "bravo-lock", "kilo o", "kilo-o", "kiloo", "qmarn marker" })
        {
            var h = Assert.Single(Run(p, s));
            Assert.Equal((1, 9900, s.StartsWith('b') ? "BravoLock" : s.StartsWith('k') ? "Kilo/O" : "Q marn"), (h.Channel, h.Score, h.Source));
        }
        Assert.Equal("Vexor", Assert.Single(Run(p, "Kilo/O wexor")).Source);
        foreach (string s in new[] { "kil oo", "kilo/o", "qmarn", "bravo, lock", "bravo--lock" }) Assert.Empty(Run(p, s));
        p = Pack("Q zite", "Zpark neld");
        foreach (string s in new[] { "q zide marker", "q zight marker", "marker zparks neld" })
        {
            var h = Assert.Single(Run(p, s));
            Assert.Equal((2, s.StartsWith('q') ? "Q zite" : "Zpark neld"), (h.Channel, h.Source));
        }
        foreach (string s in new[] { "q zide", "q, zide marker", "q zite marker" }) Assert.Empty(Run(p, s));
        Assert.Empty(Run(Pack("Zpark neld", "Neld"), "marker zparks neld"));
        p = Pack("Zplint", "Zmoke", "Zolly", "Zush", "Zlop");
        foreach (var (s, target) in new[] { ("zplinting", "Zplint"), ("zplinted", "Zplint"), ("zmoking", "Zmoke"), ("zollies", "Zolly"), ("zollied", "Zolly"), ("zushes", "Zush"), ("zlopping", "Zlop") })
        {
            var h = Assert.Single(Run(p, s + " marker"));
            Assert.Equal((3, 9600, target), (h.Channel, h.Score, h.Source));
        }
        Assert.Empty(Run(p, "zplinting"));
        p = Pack("Vexor");
        Assert.Equal(new PhoneticHint(0, 5, 0, "Vexor", "甲", 4, 9125, "wexor"), Assert.Single(Run(p, "Wexor  Marker.")));
        Assert.Equal("Vexor", Assert.Single(Run(p, "vexer")).Source);
        foreach (string s in new[] { "wexor", "wexor, marker", "some-marker wexor", "wexor marker-test", "wexor's marker", "wexor_1 marker", "www.wexor.com marker", "Vexor marker wexor" }) Assert.Empty(Run(p, s));
    }

    [Fact]
    public void Ambiguity()
    {
        void Both(string[][] terms, string body, string? expected = null)
        {
            string[][] rows = [.. terms, Row("Marker", "标")];
            foreach (var table in new[] { rows, rows.Reverse().ToArray() })
            {
                var pack = new LanguagePack(PhraseFixtures.Pack().Data with { Rows = table, Phrases = null });
                var hints = Run(pack, body);
                if (expected == null) Assert.Empty(hints);
                else Assert.Equal((expected, "甲"), (Assert.Single(hints).Source, hints[0].Target));
            }
        }
        Both([Row("Zor Afoo"), Row("Zora Foo", "乙")], "zorafoo marker");
        Both([Row("Zort"), Row("Zorte", "乙")], "zorting marker");
        Both([Row("Zorp"), Row("Zorv", "乙")], "zorb marker");
        Both([Row("Zorp", "甲", "Zorv")], "zorb marker", "Zorp");
        Both([Row("Zorp"), Row("marker zorb right"), Row("marker zorb right", "乙")], "marker zorb right");
        Both([Row("Vexor"), Row("Q banana", "乙")], "q wexor marker", "Vexor");
        foreach (bool reverse in new[] { false, true })
            foreach (int gap in new[] { -1, 299, 300 })
            {
                M.Candidate[] c = [new(new(0, "one", "One", "甲"), 9200), new(new(1, "two", "Two", "乙"), 9200 - gap, gap >= 0)];
                var best = M.Winner(reverse ? c.Reverse() : c, [], out bool block);
                Assert.Equal(gap < 300, block);
                Assert.Equal(gap == 300, best.HasValue);
            }
    }

    [Fact]
    public void ConfiguredAliases()
    {
        var data = Pack("QK", "Vexor").Data with
        {
            Vocabularies = [new() { ["QK"] = 5, ["Vexor"] = 4, ["Marker"] = 4 }, new() { ["a"] = 1 }, new() { ["b"] = 1 }],
            PhoneticAliases = new() { ["kiki"] = "QK", ["sub word"] = "Vexor" }
        };
        var pack = new LanguagePack(data);
        var h1 = Assert.Single(Run(pack, "one more kiki."));
        Assert.Equal(("QK", "甲", 1, 9950, "kiki"), (h1.Source, h1.Target, h1.Channel, h1.Score, h1.Alias));
        var vt = new TranslationPlan(resources: pack).PrepareVoiceTerms("one more kiki.", TranslationFormat.System, default);
        Assert.Contains("ASR? kiki -> QK = 甲", vt!.Block);
        var h2 = Assert.Single(Run(pack, "check sub word now"));
        Assert.Equal(("Vexor", ((char)('甲' + 1)).ToString(), 1, 9950, "sub word"), (h2.Source, h2.Target, h2.Channel, h2.Score, h2.Alias));
        // Literal hit on the same row suppresses duplicate configured alias hint.
        Assert.Empty(Run(pack, "QK kiki"));
        // Exact word boundaries only; substrings must never match.
        Assert.Empty(Run(pack, "ekiki kikis"));
        // Alias whose target is excluded from voice vocabulary is ignored.
        var excluded = new LanguagePack(data with { Vocabularies = [new() { ["Vexor"] = 4, ["Marker"] = 4 }, new() { ["a"] = 1 }, new() { ["b"] = 1 }] });
        Assert.Empty(Run(excluded, "one more kiki."));
        // Invalid alias entries are rejected at load time.
        Assert.Throws<InvalidDataException>(() => new LanguagePack(data with { PhoneticAliases = new() { ["a"] = "QK" } }));
        Assert.Throws<InvalidDataException>(() => new LanguagePack(data with { PhoneticAliases = new() { ["bad!"] = "QK" } }));
        Assert.Throws<InvalidDataException>(() => new LanguagePack(data with { PhoneticAliases = new() { ["kiki"] = "" } }));
    }

    [Fact]
    public void Vocabulary()
    {
        var data = Pack("Vexor", "Wexor").Data with { Vocabularies = [new() { ["Vexor"] = 1, ["Marker"] = 1, ["Extra"] = 1 }, new() { ["a"] = 1 }, new() { ["b"] = 1 }] };
        Assert.Empty(Run(new(data), "wexor marker"));
        data = data with { Rows = Pack("Vexor").Data.Rows };
        Assert.Single(Run(new(data), "wexor marker"));
        Assert.Empty(Run(new(data), "extraa marker"));
        data.Vocabularies![0].Remove("Vexor");
        Assert.Empty(Run(new(data), "wexor marker"));
        Assert.Single(Run(new(data with { Vocabularies = null }), "wexor marker"));
    }

    [Fact]
    public void Limits()
    {
        var words = "abcdef".Select(c => "Zoraa" + c).ToArray();
        string body = string.Join(" ", words.Prepend(words[0]).Select(x => x + "s marker"));
        Assert.Equal(words.Take(4), Run(Pack(words), body).Select(h => h.Source));
        foreach (int extra in new[] { 0, 1 })
        {
            var rows = Enumerable.Range(0, 4).Select(i => Row(new string((char)('a' + i), 14) + "a", new string('甲', i == 0 ? 17 : i == 3 ? 18 + extra : 18))).ToArray();
            var p = new LanguagePack(PhraseFixtures.Pack().Data with { Rows = [.. rows, Row("Marker", "标")], Phrases = null, Vocabularies = [rows.Select(x => x[3]).Append("Marker").ToDictionary(x => x, _ => 1), new() { ["a"] = 1 }, new() { ["b"] = 1 }] });
            var hints = Run(p, string.Join(" ", rows.Select(x => x[3] + "s marker")));
            Assert.Equal(4 - extra, hints.Count);
            if (extra == 0) Assert.Equal(384, 137 + hints.Sum(h => 9 + h.Source.Length + h.Target.Length + (h.Alias?.Length + 4 ?? 0)));
        }
        var mixed = Run(Pack("Vexor", "BravoLock"), "wexor marker bravo lock");
        Assert.Equal([4, 1], mixed.Select(x => x.Channel));
        foreach (int gap in new[] { 299, 300 })
            foreach (bool reverse in new[] { false, true })
            {
                var sel = new M.Selection(9);
                List<PhoneticHint> hs = [new(0, 5, 1, "Abcd", "甲", 2, 9500), new(4, 5, 2, "Efgh", "乙", 2, 9500 - gap)];
                if (reverse) hs.Reverse();
                sel.CommitChannel(hs, true);
                Assert.Equal(gap == 299 ? 0 : 1, sel.Selected.Count);
            }
    }

    [Fact]
    public void Budgets()
    {
        foreach (string s in new[] { "", "\t", "\n", "\u200b", "\ud800", "/hey", new string('a', 401) }) Assert.False(M.ValidInput(s));
        var p = Pack("Vexor", "BravoLock");
        foreach (string s in new[] { "中文", "123", new string('a', 400), new string('a', 32), new string('a', 33) }) Assert.Empty(Run(p, s));
        string many = "wexor marker" + string.Concat(Enumerable.Repeat(" x", 126));
        Assert.Single(Run(p, many));
        Assert.Empty(Run(p, many + " x"));
        foreach (int n in new[] { 2000, 2001 })
        {
            var book = new TermBook(Enumerable.Range(0, n - 1).Select(i => Row("item" + i)).Append(Row("Vexor")).ToArray(), false);
            Assert.Equal(n > 2000, book.IncomingOverflow);
            Assert.Equal(n > 2000, M.Compile(book, null) == M.Empty);
            Assert.Single(book.Match("item0", false));
        }
        var analysis = p.HongKong.Analyze("bravo lock marker wexor", false);
        var m = p.HongKongPhonetics;
        var usage = new M.Metrics();
        Assert.Equal(2, m.Match(analysis, default, metrics: usage).Count);
        Assert.Equal(2, m.Match(analysis, default, usage.Visited, usage.Cells).Count);
        Assert.Empty(m.Match(analysis, default, usage.Visited - 1, usage.Cells));
        Assert.Empty(m.Match(analysis, default, usage.Visited, usage.Cells - 1));
        var full = Pack("Zoraaa", "Zoraab", "Zoraac", "Zoraad", "Vexor");
        var text = full.HongKong.Analyze("zoraaas marker zoraabs marker zoraacs marker zoraads marker wexor", false);
        Assert.Empty(full.HongKongPhonetics.Match(text, default, maxEntries: 4));
    }

    [Fact]
    public async Task ConcurrentIndex()
    {
        var pack = Pack("Vexor");
        var all = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => pack.HongKongPhonetics)));
        Assert.All(all, x => Assert.Same(all[0], x));
        Assert.NotSame(all[0], Pack("Vexor").HongKongPhonetics);
    }

    [Fact]
    public void ScoresAndOsa()
    {
        foreach (string pair in "kneel:nIl knight:nIt thing:TIN xray:srI whale:wAlI badge:bAj watch:wAC action:AkXn sphere:sfIR vexor:vIksR vexer:vIksR wexor:wIksR zight:zIt zite:zIt".Split(' '))
        {
            var p = pair.Split(':');
            Assert.Equal(p[1], M.PhonemeForm(p[0]));
        }
        foreach (var (a, b, k, score) in new[] { ("wexor", "vexor", 75, 9125), ("zide", "zite", 85, 8916), ("zight", "zite", 85, 9100), ("zorb", "zorp", 75, 8906), ("zorb", "zorv", 75, 8906), ("plan", "plant", 75, 8975) })
            Assert.Equal(score, M.Score(a, b, M.PhonemeForm(a), M.PhonemeForm(b), k).Score);
        string[] samples = ["a", "ab", "ba", "abc", "bca", "bInt", "bIn", "AIlR", "ng", "r", "T", "X", "C", new string('a', 64)];
        foreach (bool encoded in new[] { true, false })
            foreach (string a in samples)
                foreach (string b in samples)
                {
                    int Cost(string s, int i) => encoded ? M.DelCost(s, i) : 1;
                    int[,] d = new int[a.Length + 1, b.Length + 1];
                    for (int i = 0; i <= a.Length; i++)
                        for (int j = 0; j <= b.Length; j++)
                        {
                            if (i == 0 && j == 0) continue;
                            int best = int.MaxValue;
                            if (i > 0) best = d[i - 1, j] + Cost(a, i - 1);
                            if (j > 0) best = Math.Min(best, d[i, j - 1] + Cost(b, j - 1));
                            if (i > 0 && j > 0) best = Math.Min(best, d[i - 1, j - 1] + (encoded ? M.SubCost(a[i - 1], b[j - 1]) : a[i - 1] == b[j - 1] ? 0 : 1));
                            if (i >= 2 && j >= 2 && a[i - 2] == b[j - 1] && a[i - 1] == b[j - 2]) best = Math.Min(best, d[i - 2, j - 2] + (encoded ? 10 : 1));
                            d[i, j] = best;
                        }
                    Assert.Equal(d[a.Length, b.Length], encoded ? M.PhoneticOsa(a, b) : M.SpellOsa(a, b));
                }
        Assert.Equal(-1, M.SpellOsa("", "a"));
        Assert.Equal(-1, M.PhoneticOsa("a", new string('a', 65)));
        long before = GC.GetAllocatedBytesForCurrentThread();
        int sum = 0;
        for (int i = 0; i < 1000; i++) sum += M.SpellOsa("abc", "bac") + M.PhoneticOsa("ab", "ba");
        long delta = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(11000, sum);
        Assert.Equal(0, delta);
    }

    [Fact]
    public void MeasureVoicePreparation()
    {
        var words = "abcd".Select(c => "Zoraa" + c).ToArray();
        var noise = Enumerable.Range(0, 430).Select(i => $"za{(char)('a' + i / 26)}{(char)('a' + i % 26)}a").ToArray();
        string longWord = "v" + new string('a', 29) + "r";
        foreach (var (label, pack, body, count) in new[]{
            ("empty",Pack("Vexor"),"marker",0),
            ("one",Pack("Vexor"),"Wexor  Marker.",1),
            ("four",Pack(words),string.Join(" ",words.Select(w=>w+"s marker")),4),
            ("long",Pack(longWord),"w"+longWord[1..]+" marker",1),
            ("overflow",Pack(["Vexor",..noise]),string.Join(" ",Enumerable.Repeat("wexor marker",11)),0)})
        {
            var plan = new TranslationPlan(resources: pack);
            var analysis = pack.HongKong.Analyze(body, false);
            long start = Stopwatch.GetTimestamp();
            var matcher = pack.HongKongPhonetics;
            double compile = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            var usage = new M.Metrics();
            Assert.Equal(count, matcher.Match(analysis, default, metrics: usage).Count);
            if (label == "overflow") Assert.True(usage.Visited > M.DefaultMaxEntries);
            const TranslationFormat format = TranslationFormat.Inline;
            var terms = plan.PrepareVoiceTerms(body, format, default)!;
            Assert.Equal(count, terms.Count);
            output.WriteLine($"{label} compile={compile:F1}us visited={usage.Visited} cells={usage.Cells} chars={terms.Block.Length}");
            foreach (bool added in new[] { false, true })
            {
                void RunOnce()
                {
                    if (added) plan.ComposeCore(body, Source.Voice, format, plan.PrepareVoiceTerms(body, format, default));
                    else plan.Compose(body, Source.Voice, format);
                }
                for (int i = 0; i < 100; i++) RunOnce();
                var samples = new long[5000];
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int round = 0; round < 5; round++)
                    for (int i = 0; i < 1000; i++)
                    {
                        long t = Stopwatch.GetTimestamp();
                        RunOnce();
                        samples[round * 1000 + i] = Stopwatch.GetTimestamp() - t;
                    }
                double bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / 5000d;
                Array.Sort(samples);
                double us = 1e6 / Stopwatch.Frequency;
                output.WriteLine($"added={added} bytes={bytes:F1} p50={samples[2499] * us:F2}us p95={samples[4749] * us:F2}us");
            }
        }
    }
}
