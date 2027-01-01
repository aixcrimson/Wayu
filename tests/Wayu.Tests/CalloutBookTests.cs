using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit.Abstractions;

namespace Wayu.Tests;

internal static class CalloutFixtures
{
    internal static string[][] SyntheticRows() =>
    [
        ["合成角色", "甲号", "甲别", "Alpha", "ap", "アルファ", ""],
        ["合成角色", "乙号", "", "Alpha Prime", "", "ベータ", ""],
        ["合成角色", "AB", "", "K/O", "", "K/O", ""]
    ];

    internal static CalloutData SyntheticCallouts(string markTarget = "{actor}标记{val}") => new(
        new Dictionary<string, CalloutSlotData>(StringComparer.Ordinal)
        {
            ["actor"] = new("glossary", Category: "合成角色"),
            ["bare"] = new("int", Min: 10, Max: 200, NumberMode: "digits"),
            ["val"] = new("int", Min: 1, Max: 200, NumberMode: "spoken_en"),
            ["j"] = new("int", Min: 1, Max: 200, NumberMode: "spoken_ja_en"),
            ["z"] = new("int", Min: 1, Max: 200, NumberMode: "spoken_zh")
        },
        [
            ["英译中", "{actor} {bare}", "{actor} {bare}"],
            ["英译中", "{actor} {val} pt、mark {actor} for {val}、{val} pt {actor}、{actor} -{val}", markTarget],
            ["日译中", "{actor}に{j}記録", "{actor}标记{j}"],
            ["中译英", "{actor}标记{z}", "{actor} mark {z}"],
            ["中译日", "{actor}标记{z}", "{actor}に{z}記録"]
        ]);

    internal static LanguagePack Pack(CalloutData? callouts = null, string[][]? phrases = null, string[][]? rows = null)
    {
        var baseData = PhraseFixtures.Pack().Data;
        return new(baseData with
        {
            Rows = rows ?? SyntheticRows(),
            Phrases = phrases,
            Callouts = callouts ?? SyntheticCallouts()
        });
    }

    internal static LanguagePack EmptyCalloutPack(string[][]? rows = null)
    {
        var baseData = PhraseFixtures.Pack().Data;
        return new(baseData with
        {
            Rows = rows ?? SyntheticRows(),
            Phrases = null,
            Callouts = null
        });
    }
}

public class CalloutBookTests(ITestOutputHelper output)
{
    [Fact]
    public void SpokenBindingsRejectConflictingStandardsIndependently()
    {
        var rows = CalloutFixtures.SyntheticRows();
        var pack = CalloutFixtures.Pack(rows: rows);
        Assert.True(pack.Callouts.TryTranslate(false, Source.Dictation, "甲号标记30", null, out var speech, true));
        Assert.Equal("Alpha mark 30", speech);
        Assert.Equal("Alpha", Assert.Single(pack.HongKong.Match("甲号", true, spoken: true)).Target);
        var extra = (string[])rows[0].Clone();
        extra[3] = "Other";
        var conflict = CalloutFixtures.Pack(rows: [.. rows, extra]);
        Assert.True(conflict.Callouts.TryTranslate(false, Source.Dictation, "甲号标记30", null, out var copy));
        Assert.Equal("ap mark 30", copy);
        Assert.False(conflict.Callouts.TryTranslate(false, Source.Dictation, "甲号标记30", null, out _, true));
        Assert.Empty(conflict.HongKong.Match("甲号", true, spoken: true));
        rows[0][3] = "";
        Assert.Empty(new TermBook(rows, false).Match("甲号", true, spoken: true));
    }

    [Fact]
    public void SyntheticCategoriesBindOnlyTheirOwnIntegerTemplates()
    {
        string[][] rows = [
            ["合成材质", "青瓷", "", "ceramic", "", "ア", ""],
            ["合成形状", "圆形", "", "circle", "round", "イ", ""]
        ];
        var data = new CalloutData(new Dictionary<string, CalloutSlotData>
        {
            ["material"] = new("glossary", Category: "合成材质"),
            ["shape"] = new("glossary", Category: "合成形状"),
            ["count"] = new("int", Min: 1, Max: 20, NumberMode: "digits")
        }, [
            ["英译中", "kind {material} {count}", "{material}共{count}"],
            ["英译中", "form {shape} {count}", "{count}个{shape}"]
        ]);
        var book = CalloutFixtures.Pack(data, rows: rows).Callouts;
        Assert.True(book.TryTranslate(false, Source.Chat, "kind ceramic 3", null, out var first));
        Assert.Equal("青瓷共3", first);
        Assert.True(book.TryTranslate(false, Source.Voice, "form round 12", null, out var second));
        Assert.Equal("12个圆形", second);
        foreach (string miss in new[] { "kind circle 3", "form ceramic 3", "form circle 21", "/form circle 2" })
            Assert.False(book.TryTranslate(false, Source.Chat, miss, null, out _));
    }

    [Fact]
    public void SyntheticFixtureMatchesExactIndexAndBindingCounts()
    {
        var pack = CalloutFixtures.Pack();
        var book = pack.Callouts;
        Assert.Equal(5, book.RuleCount);
        Assert.Equal(8, book.PatternCount);
        Assert.Equal([5, 6, 1, 1], book.IndexCounts);
        Assert.Equal([19, 35, 4, 4], book.BindingCounts);
    }

    [Fact]
    public void NumeralTablesHaveExactSizesZeroInternalConflictsAndSeparateZhJa()
    {
        var tables = CalloutNumbers.Current;
        Assert.Equal(3763, tables.En.Count);
        Assert.Equal(1289, tables.Zh.Count);
        Assert.Equal(999, tables.Ja.Count);

        // Verify roundtrip for every value 1..999 in every table.
        for (int n = 1; n <= 999; n++)
        {
            foreach (var lang in new[] { NumberLangs.En, NumberLangs.Zh, NumberLangs.Ja })
            {
                var forms = CalloutNumbers.FormsFor(n, lang);
                Assert.NotEmpty(forms);
                foreach (var form in forms)
                {
                    Assert.True(CalloutNumbers.TryParseWord(form, lang, out int parsed), $"{lang}: {form}");
                    Assert.Equal(n, parsed);
                }
            }
        }

        // Verify all 72 H百U cross-language differences (201..999).
        int diffs = 0;
        char[] digits = ['\0', '一', '二', '三', '四', '五', '六', '七', '八', '九'];
        for (int h = 2; h <= 9; h++)
        for (int u = 1; u <= 9; u++)
        {
            string form = $"{digits[h]}百{digits[u]}";
            Assert.True(CalloutNumbers.TryParseWord(form, NumberLangs.Zh, out int zhVal));
            Assert.True(CalloutNumbers.TryParseWord(form, NumberLangs.Ja, out int jaVal));
            Assert.Equal(h * 100 + u * 10, zhVal);
            Assert.Equal(h * 100 + u, jaVal);
            Assert.NotEqual(zhVal, jaVal);
            diffs++;
        }
        Assert.Equal(72, diffs);
    }

    [Fact]
    public void TokenizerAndNumeralTruthTablesMatchSpecification()
    {
        var book = CalloutFixtures.Pack().Callouts;

        void Hit(bool jp, Source src, string input, string expected)
        {
            Assert.True(book.TryTranslate(jp, src, input, null, out var actual), $"Expected hit: {input}");
            Assert.Equal(expected, actual);
        }

        void Miss(bool jp, Source src, string input)
        {
            Assert.False(book.TryTranslate(jp, src, input, null, out var actual), $"Expected miss: {input} -> {actual}");
        }

        // Digits (1..200)
        Hit(false, Source.Chat, "Alpha 1 pt", "甲别标记1");
        Hit(false, Source.Chat, "Alpha ８０ pt", "甲别标记80");
        Hit(false, Source.Chat, "Alpha 200 pt", "甲别标记200");
        foreach (var bad in new[] { "0", "00", "080", "201", "1.5", "1,200", "1 , 200", "1、20", "0:30", "40/100", "50%", "②", "²", "1 20" })
            Miss(false, Source.Chat, $"Alpha {bad} pt");

        // English spoken (spoken_en)
        Hit(false, Source.Voice, "Alpha one pt", "甲别标记1");
        Hit(false, Source.Voice, "Alpha twenty-five pt", "甲别标记25");
        Hit(false, Source.Voice, "Alpha twenty five pt", "甲别标记25");
        Hit(false, Source.Voice, "Alpha one hundred and five pt", "甲别标记105");
        Hit(false, Source.Voice, "Alpha a hundred pt", "甲别标记100");
        Hit(false, Source.Voice, "Alpha one thirty five pt", "甲别标记135");
        Hit(false, Source.Voice, "Alpha one hundred and ninety-nine pt", "甲别标记199");
        Hit(false, Source.Voice, "Alpha two hundred pt", "甲别标记200");
        foreach (var bad in new[] { "a", "one two", "two twenty", "one-hundred", "one hundred and", "one thousand", "twenty point five", "fourty", "one, twenty", "twenty - five" })
            Miss(false, Source.Voice, $"Alpha {bad} pt");

        // Chinese spoken (spoken_zh) — PreferredTarget picks first non-empty alias "ap"
        Hit(false, Source.Dictation, "甲号标记一", "ap mark 1");
        Hit(false, Source.Dictation, "甲号标记十五", "ap mark 15");
        Hit(false, Source.Dictation, "甲号标记八十", "ap mark 80");
        Hit(false, Source.Dictation, "甲号标记一百零五", "ap mark 105");
        Hit(false, Source.Dictation, "甲号标记一百一", "ap mark 110");
        Hit(false, Source.Dictation, "甲号标记一百二", "ap mark 120");
        Hit(false, Source.Dictation, "甲号标记一百十五", "ap mark 115");
        Hit(false, Source.Dictation, "甲号标记一百一十五", "ap mark 115");
        Hit(false, Source.Dictation, "甲号标记两百", "ap mark 200");
        foreach (var bad in new[] { "两", "两十", "一二", "三四十", "一百零", "一百二三", "百二", "1百2", "三十几", "两千" })
            Miss(false, Source.Dictation, $"甲号标记{bad}");

        // Japanese & Ja+En (spoken_ja_en)
        Hit(true, Source.Voice, "アルファに十記録", "甲别标记10");
        Hit(true, Source.Voice, "アルファに百記録", "甲别标记100");
        Hit(true, Source.Voice, "アルファに百二記録", "甲别标记102");
        Hit(true, Source.Voice, "アルファに百十五記録", "甲别标记115");
        Hit(true, Source.Voice, "アルファに百二十記録", "甲别标记120");
        Hit(true, Source.Voice, "アルファに二百記録", "甲别标记200");
        Hit(true, Source.Voice, "アルファにeighty記録", "甲别标记80");
        foreach (var bad in new[] { "両", "一百二", "一百零五", "百  二十", "百20" })
            Miss(true, Source.Voice, $"アルファに{bad}記録");

        // Pure spoken_ja rejects English numerals
        var pureJa = CalloutFixtures.Pack(new CalloutData(
            new() { ["actor"] = new("glossary", Category: "合成角色"), ["j"] = new("int", Min: 1, Max: 200, NumberMode: "spoken_ja") },
            [["日译中", "{actor}に{j}記録", "{actor}标记{j}"]])).Callouts;
        Assert.True(pureJa.TryTranslate(true, Source.Voice, "アルファに百二記録", null, out var jaRes));
        Assert.Equal("甲别标记102", jaRes);
        Assert.False(pureJa.TryTranslate(true, Source.Voice, "アルファにeighty記録", null, out _));

        // Width folding, halfwidth katakana, pauses, and boundaries
        Hit(true, Source.Voice, "ｱﾙﾌｧ120", "甲别 120");
        Hit(true, Source.Voice, "ｱﾙﾌｧ 80pt", "甲别标记80");
        Hit(false, Source.Chat, "Ａｌｐｈａ，１２０！", "甲别 120");
        Hit(false, Source.Chat, "Alpha−120", "甲别标记120");
        Hit(false, Source.Chat, "Alpha－120", "甲别标记120");
        Hit(false, Source.Chat, "Alpha120pt", "甲别标记120");
        Hit(false, Source.Chat, "Alpha Prime 120pt", "乙号标记120");
        Hit(false, Source.Chat, "120pt Alpha", "甲别标记120");
        Hit(false, Source.Chat, "Alpha, 120!", "甲别 120");
        Hit(false, Source.Chat, "30 pt, Alpha", "甲别标记30");
        Hit(true, Source.Voice, "アルファ、に120記録。", "甲别标记120");

        foreach (var bad in new[]
        {
            "Alpha ② pt", "Alpha ² pt", "Alpha ½ pt", "Alpha—120", "Alpha–120", "Alpha 120?",
            "NotAlpha 120", "AlphaPrime 120", "Alpha, Prime 120", "30, pt Alpha",
            "Alpha one, twenty pt", "Alpha 120ptx", "/all Alpha 120", "K/O 120"
        })
            Miss(false, Source.Chat, bad);

        // Standalone 'a' is NOT reserved as a number word; only 'a hundred' is.
        var entityA = CalloutFixtures.Pack(
            new CalloutData(
                new() { ["actor"] = new("glossary", Category: "合成角色"), ["val"] = new("int", Min: 1, Max: 200, NumberMode: "spoken_en") },
                [["英译中", "{actor} {val} pt", "{actor}标记{val}"]]),
            rows: [["合成角色", "甲号", "", "A", "", "エー", ""]]).Callouts;
        Assert.True(entityA.TryTranslate(false, Source.Chat, "A a hundred pt", null, out var aHit));
        Assert.Equal("甲号标记100", aHit);
        Assert.True(entityA.TryTranslate(false, Source.Chat, "A 50 pt", null, out aHit));
        Assert.Equal("甲号标记50", aHit);
    }

    [Fact]
    public void RejectsMalformedJsonDuplicateKeysOversizeAndAllCompileViolations()
    {
        var baseData = CalloutFixtures.EmptyCalloutPack().Data;
        string baseJson = JsonSerializer.Serialize(baseData);

        // 16 MiB decoded limit
        byte[] oversize = Encoding.UTF8.GetBytes("{\"x\":\"" + new string('a', LanguagePack.MaxDecodedBytes) + "\"}");
        Assert.Throws<InvalidDataException>(() => LanguagePack.ReadData(new MemoryStream(oversize)));

        // 1 MiB Callouts subtree limit (strip serialized "Callouts":null first so duplicate-key check does not trigger earlier)
        string baseNoCallouts = baseJson.Replace(",\"Callouts\":null", "", StringComparison.Ordinal);
        string hugeCallouts = "{\"Slots\":{\"a\":{\"Kind\":\"glossary\",\"Category\":\"合成角色\"}},\"Rules\":[" +
            new string(' ', LanguagePack.MaxCalloutsJsonBytes) + "]}";
        string withHuge = baseNoCallouts[..^1] + ",\"Callouts\":" + hugeCallouts + "}";
        Assert.Throws<InvalidDataException>(() => LanguagePack.ReadData(new MemoryStream(Encoding.UTF8.GetBytes(withHuge))));

        // Duplicate keys, case-variant Callouts, float Min, scientific Max, extra field, comments, trailing comma
        string[] badFragments =
        [
            "\"callouts\":{\"Slots\":{},\"Rules\":[]}",
            "\"Callouts\":{\"Slots\":{},\"Rules\":[],\"Rules\":[]}",
            "\"Callouts\":{\"Slots\":{},\"Rules\":[],\"Extra\":1}",
            "\"Callouts\":{\"Slots\":{\"a\":{\"Kind\":\"glossary\",\"Category\":\"合成角色\",\"Extra\":1}},\"Rules\":[]}",
            "\"Callouts\":{\"Slots\":{\"n\":{\"Kind\":\"int\",\"Min\":1.0,\"Max\":10,\"NumberMode\":\"digits\"}},\"Rules\":[]}",
            "\"Callouts\":{\"Slots\":{\"n\":{\"Kind\":\"int\",\"Min\":1,\"Max\":1e2,\"NumberMode\":\"digits\"}},\"Rules\":[]}",
            "\"Callouts\":{\"Slots\":{\"n\":{\"Kind\":\"int\",\"Min\":01,\"Max\":10,\"NumberMode\":\"digits\"}},\"Rules\":[]}",
            "\"Callouts\":{\"Slots\":{\"n\":{\"Kind\":\"int\",\"Min\":\"1\",\"Max\":10,\"NumberMode\":\"digits\"}},\"Rules\":[]}",
            "\"Callouts\":{\"Slots\":{},\"Rules\":[[1,2,3]]}",
            "\"Callouts\":/*c*/{\"Slots\":{},\"Rules\":[]}",
            "\"Callouts\":{\"Slots\":{},\"Rules\":[],}"
        ];
        foreach (var frag in badFragments)
        {
            string doc = baseNoCallouts[..^1] + "," + frag + "}";
            Assert.ThrowsAny<Exception>(() => LanguagePack.ReadData(new MemoryStream(Encoding.UTF8.GetBytes(doc))));
        }

        // Valid empty representations all yield CalloutBook.Empty
        Assert.Same(CalloutBook.Empty, new LanguagePack(baseData with { Callouts = null }).Callouts);
        Assert.Same(CalloutBook.Empty, new LanguagePack(baseData with { Callouts = new(new(), []) }).Callouts);

        // Compile-time semantic rejections
        void Reject(CalloutData bad, string[][]? rows = null) =>
            Assert.Throws<InvalidDataException>(() => CalloutFixtures.Pack(bad, rows: rows));

        var validSlots = new Dictionary<string, CalloutSlotData>(StringComparer.Ordinal)
        {
            ["actor"] = new("glossary", Category: "合成角色"),
            ["val"] = new("int", Min: 1, Max: 100, NumberMode: "spoken_en")
        };

        // One-sided empty, unused slot, missing category
        Reject(new(validSlots, []));
        Reject(new(new(), [["英译中", "{actor} {val} pt", "{actor}标记{val}"]]));
        Reject(new(new(validSlots) { ["unused"] = new("int", Min: 1, Max: 5, NumberMode: "digits") },
            [["英译中", "{actor} {val} pt", "{actor}标记{val}"]]));
        Reject(new(new() { ["actor"] = new("glossary", Category: "不存在分类"), ["val"] = new("int", Min: 1, Max: 10, NumberMode: "digits") },
            [["英译中", "{actor} {val} pt", "{actor}标记{val}"]]));

        // Mixed slots in same row
        Reject(new(new(validSlots) { ["val2"] = new("int", Min: 1, Max: 50, NumberMode: "digits") },
            [["英译中", "{actor} {val} pt、{actor} {val2} pt", "{actor}标记{val}"]]));

        // Bare report invariants: bare cannot add marker or use spoken mode; non-bare cannot degrade to bare
        Reject(new(new() { ["actor"] = new("glossary", Category: "合成角色"), ["val"] = new("int", Min: 10, Max: 100, NumberMode: "spoken_en") },
            [["英译中", "{actor} {val}", "{actor} {val}"]]));
        Reject(new(new() { ["actor"] = new("glossary", Category: "合成角色"), ["val"] = new("int", Min: 10, Max: 100, NumberMode: "digits") },
            [["英译中", "{actor} {val}", "{actor}标记{val}"]]));
        Reject(new(new() { ["actor"] = new("glossary", Category: "合成角色"), ["val"] = new("int", Min: 10, Max: 100, NumberMode: "digits") },
            [["英译中", "{actor} {val}", "{val} {actor}"]]));
        Reject(new(new() { ["actor"] = new("glossary", Category: "合成角色"), ["val"] = new("int", Min: 10, Max: 100, NumberMode: "digits") },
            [["英译中", "{actor} {val} pt", "{actor} {val}"]]));

        // Glued bad template {actor}mark {val}
        Reject(new(validSlots, [["英译中", "{actor}mark {val}", "{actor}标记{val}"]]));
        // Glued target template
        Reject(new(new() { ["actor"] = new("glossary", Category: "合成角色"), ["z"] = new("int", Min: 1, Max: 10, NumberMode: "spoken_zh") },
            [["中译英", "{actor}标记{z}", "{actor}mark {z}"]]));

        // Overlapping closed intervals [1,80] and [80,120] rejected; [1,80] and [81,120] accepted
        Reject(new(new()
        {
            ["actor"] = new("glossary", Category: "合成角色"),
            ["a"] = new("int", Min: 1, Max: 80, NumberMode: "digits"),
            ["b"] = new("int", Min: 80, Max: 120, NumberMode: "digits")
        }, [
            ["英译中", "{actor} {a} pt", "{actor}低{a}"],
            ["英译中", "{actor} {b} pt", "{actor}高{b}"]
        ]));
        var disjoint = CalloutFixtures.Pack(new(new()
        {
            ["actor"] = new("glossary", Category: "合成角色"),
            ["a"] = new("int", Min: 1, Max: 80, NumberMode: "digits"),
            ["b"] = new("int", Min: 81, Max: 120, NumberMode: "digits")
        }, [
            ["英译中", "{actor} {a} pt", "{actor}低{a}"],
            ["英译中", "{actor} {b} pt", "{actor}高{b}"]
        ]));
        Assert.True(disjoint.Callouts.TryTranslate(false, Source.Chat, "Alpha 80 pt", null, out var low));
        Assert.Equal("甲别低80", low);
        Assert.True(disjoint.Callouts.TryTranslate(false, Source.Chat, "Alpha 81 pt", null, out var high));
        Assert.Equal("甲别高81", high);

        // Cross-language 72-pair Zh/Ja H百U ambiguity ([200,205] spoken_ja + [215,225] spoken_zh -> "二百二" = 202 vs 220)
        Reject(new(new()
        {
            ["actor"] = new("glossary", Category: "合成角色"),
            ["ja"] = new("int", Min: 200, Max: 205, NumberMode: "spoken_ja"),
            ["zh"] = new("int", Min: 215, Max: 225, NumberMode: "spoken_zh")
        }, [
            ["日译中", "{actor}に{ja}記録", "{actor}日{ja}"],
            ["日译中", "{actor}に{zh}記録", "{actor}中{zh}"]
        ]));

        // Cross-category conflict and third-row non-revival
        string[][] conflictRows =
        [
            ["合成角色", "甲号", "", "Alpha", "same", "アルファ", ""],
            ["合成角色", "乙号", "", "Beta", "SAME", "ベータ", ""],
            ["合成角色", "丙号", "", "Gamma", "same", "ガンマ", ""],
            ["其他分类", "丁号", "", "Beta", "", "ベータ", ""]
        ];
        var conflictPack = CalloutFixtures.Pack(new(validSlots, [["英译中", "{actor} {val} pt", "{actor}标记{val}"]]), rows: conflictRows);
        Assert.True(conflictPack.Callouts.TryTranslate(false, Source.Chat, "Alpha 10 pt", null, out _));
        Assert.False(conflictPack.Callouts.TryTranslate(false, Source.Chat, "same 10 pt", null, out _));
        Assert.False(conflictPack.Callouts.TryTranslate(false, Source.Chat, "Beta 10 pt", null, out _));

        // Invalid targets: command, extra digit, no Han incoming, no Kana JP outgoing, prompt echo
        Reject(new(validSlots, [["英译中", "{actor} {val} pt", "/all {actor}标记{val}"]]));
        Reject(new(validSlots, [["英译中", "{actor} {val} pt", "{actor}1标记{val}"]]));
        Reject(new(validSlots, [["英译中", "{actor} {val} pt", "{actor} mark {val}"]]),
            rows: [["合成角色", "Alpha", "", "Alpha", "", "アルファ", ""]]);
        Reject(new(new() { ["actor"] = new("glossary", Category: "合成角色"), ["z"] = new("int", Min: 1, Max: 10, NumberMode: "digits") },
            [["中译日", "{actor}标记{z}", "{actor}标记{z}"]]),
            rows: [["合成角色", "甲号", "", "Alpha", "", "甲号", ""]]);
        Reject(new(new() { ["actor"] = new("glossary", Category: "合成角色"), ["z"] = new("int", Min: 1, Max: 10, NumberMode: "digits") },
            [["中译英", "{actor}标记{z}", PhraseFixtures.Prompt + " {actor} {z}"]]));
    }

    [Fact]
    public async Task EndToEndRoutesPrecedenceDisplayBodyGuardAndCloudByteEquivalence()
    {
        var pack = CalloutFixtures.Pack(phrases: [["英译中", "Alpha 50 pt", "短句优先"]]);
        var dir = Directory.CreateTempSubdirectory("WayuCalloutE2E-");
        try
        {
            using var writer = new LogWriter(dir.FullName) { Detailed = true };
            using var api = new OfflineChatStub();
            var shown = new List<Message>();
            int pendingCount = 0;

            // HK Chat + Voice + Dictation
            var hkTx = new Translator(api.Services, shown.Add, Assert.Fail, default)
            {
                Plan = new(new Options { JapanMode = false }, pack),
                Log = writer.NewSession(),
                ShowPending = _ => pendingCount++
            };
            await hkTx.ChatAsync(new("队伍", "Peer", "Alpha 120 pt") { DisplayBody = "Alpha 120 pt" }, 1);
            await hkTx.ChatAsync(new("队伍", "Peer", "Alpha 50 pt"), 2); // Phrase wins over callout
            Assert.Empty(api.Prompts);
            Assert.Equal(0, pendingCount);
            Assert.Equal("甲别标记120", shown[0].Translation);
            Assert.Equal("短句优先", shown[1].Translation);

            // DisplayBody with circled digit '②' must NOT hit callout and falls back to cloud
            var circled = Assert.Single(ChatParser.Parse(["(队伍) Peer: Alpha ② pt"]));
            Assert.Equal("Alpha 2 pt", circled.Body);
            Assert.Equal("Alpha ② pt", circled.DisplayBody);
            await hkTx.ChatAsync(circled, 3);
            Assert.Single(api.Prompts);

            // JP mode ChatAsync shares JP incoming callout bucket
            var jpShown = new List<Message>();
            var jpTx = new Translator(api.Services, jpShown.Add, Assert.Fail, default)
            {
                Plan = new(new Options { JapanMode = true }, pack)
            };
            await jpTx.ChatAsync(new("队伍", "たろう", "Alpha 120 pt"), 4);
            Assert.Equal("甲别标记120", Assert.Single(jpShown).Translation);

            // Voice & Dictation via stubbed ASR (0 MT calls)
            int mtCalls = 0;
            using var voiceHttp = new HttpClient(new StubHandler((_, root, _) =>
            {
                if (root.TryGetProperty("input", out _) || root.TryGetProperty("data", out _) || root.TryGetProperty("data_len", out _))
                    return Task.FromResult(JsonReply(new { output = new { text = "Alpha 80 pt" }, choices = new[] { new { message = new { content = "Alpha 80 pt" } } } }));
                Interlocked.Increment(ref mtCalls);
                return Task.FromResult(JsonReply(new { choices = new[] { new { message = new { content = "云端" } } } }));
            }));
            var voiceShown = new List<Message>();
            var voiceTx = new Translator(new("test", client: voiceHttp), voiceShown.Add, Assert.Fail, default)
            {
                Plan = new(new Options { JapanMode = false }, pack),
                ShowPending = _ => pendingCount++
            };
            await voiceTx.VoiceAsync(new Clip(100, 100, [1, 2, 3, 4]));
            Assert.Equal(0, mtCalls);
            Assert.Equal(0, pendingCount);
            Assert.Equal("甲别标记80", Assert.Single(voiceShown).Translation);

            // Missing translation config reports missing_key via error callback (does not throw)
            var errors = new List<string>();
            var unconfigured = new Translator(new(""), _ => Assert.Fail(), errors.Add, default)
            {
                Plan = new(new Options { JapanMode = false }, pack)
            };
            await unconfigured.ChatAsync(new("队伍", "Peer", "Alpha 120 pt"), 5);
            Assert.Single(errors);

            // Phrase ValidTarget failure stays locked (never falls through to callout)
            var lockedPack = CalloutFixtures.Pack(
                callouts: new(
                    new() { ["actor"] = new("glossary", Category: "合成角色"), ["z"] = new("int", Min: 1, Max: 100, NumberMode: "digits") },
                    [["中译英", "{actor}标记{z}", "{actor} mark {z}"]]),
                phrases: [["中译英", "甲号标记10", "Alpha mark 10"]]);
            var lockedPlan = new TranslationPlan(new Options { JapanMode = false }, lockedPack);
            Assert.True(lockedPlan.TryTranslateLocal("甲号标记10", Source.Dictation, null, out _, out _, out var kind));
            Assert.Equal(LocalKind.Phrase, kind);

            // Byte-for-byte cloud request equivalence for misses across Inline / System / QwenMt
            var emptyPack = CalloutFixtures.EmptyCalloutPack();
            var withPlan = new TranslationPlan(new Options { JapanMode = false }, pack);
            var withoutPlan = new TranslationPlan(new Options { JapanMode = false }, emptyPack);
            foreach (var miss in new[] { "Alpha hit me 120", "Alpha 120, he is mid", "NotAlpha 120" })
            foreach (var format in new[] { TranslationFormat.Inline, TranslationFormat.System, TranslationFormat.QwenMt })
            {
                var a = withPlan.Compose(miss, Source.Chat, format);
                var b = withoutPlan.Compose(miss, Source.Chat, format);
                Assert.Equal(b.Prompt, a.Prompt);
                Assert.Equal(b.Hits, a.Hits);
            }

            // Detailed logs record kind=callout and kind=phrase cleanly
            var logs = writer.Recent();
            Assert.DoesNotContain(logs, e => e.Code == "log.invalid");
            Assert.Contains(logs, e => e.Code == "translation.local" && e.Matches("kind=callout"));
            Assert.Contains(logs, e => e.Code == "translation.local" && e.Matches("kind=phrase"));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task CapacityLimitsAndOfflinePerformanceBenchmark()
    {
        // 17 slots rejected
        var slots17 = new Dictionary<string, CalloutSlotData>(StringComparer.Ordinal) { ["actor"] = new("glossary", Category: "合成角色") };
        for (int i = 0; i < 16; i++) slots17[$"n{i}"] = new("int", Min: 1, Max: 10, NumberMode: "digits");
        Assert.Throws<InvalidDataException>(() => CalloutFixtures.Pack(new(slots17, [["英译中", "{actor} {n0} pt", "{actor}标记{n0}"]])));

        // 129 rules rejected
        var baseSlots = new Dictionary<string, CalloutSlotData>(StringComparer.Ordinal)
        {
            ["actor"] = new("glossary", Category: "合成角色"),
            ["v"] = new("int", Min: 1, Max: 10, NumberMode: "digits")
        };
        var rules129 = Enumerable.Range(0, 129).Select(i => new[] { "英译中", $"{{actor}} t{i} {{v}}", $"{{actor}}标记{{v}}" }).ToArray();
        Assert.Throws<InvalidDataException>(() => CalloutFixtures.Pack(new(baseSlots, rules129)));

        // 513 patterns rejected
        var variants513 = string.Join("、", Enumerable.Range(0, 513).Select(i => $"{{actor}} p{i} {{v}}"));
        Assert.Throws<InvalidDataException>(() => CalloutFixtures.Pack(new(baseSlots, [["英译中", variants513, "{actor}标记{v}"]])));

        // 257 unique entities rejected (no digits in entity names)
        const string hanPool = "甲乙丙丁戊己庚辛壬癸子丑寅卯辰巳午未";
        string HanTag(int i) => $"{hanPool[i / 18]}{hanPool[i % 18]}";
        var rows257 = Enumerable.Range(0, 257).Select(i => new[] { "合成角色", HanTag(i), "", $"Ent{(char)('a' + i / 26)}{(char)('a' + i % 26)}", "", $"Ent{(char)('a' + i / 26)}{(char)('a' + i % 26)}", "" }).ToArray();
        Assert.Throws<InvalidDataException>(() => CalloutFixtures.Pack(new(baseSlots, [["英译中", "{actor} {v} pt", "{actor}标记{v}"]]), rows: rows257));

        // 8,192 combinations accepted vs 8,193 rejected (32 entities x 128 EnToZh patterns = 32 * 128 * 2 buckets = 8,192)
        var rows32 = Enumerable.Range(0, 32).Select(i => new[] { "合成角色", HanTag(i), "", $"Ent{(char)('a' + i / 26)}{(char)('a' + i % 26)}", "", $"Ent{(char)('a' + i / 26)}{(char)('a' + i % 26)}", "" }).ToArray();
        var rules128 = Enumerable.Range(0, 128).Select(i => new[] { "英译中", $"{{actor}} r{(char)('a' + i / 26)}{(char)('a' + i % 26)} {{v}}", "{actor}标记{v}" }).ToArray();
        var atLimit = CalloutFixtures.Pack(new(baseSlots, rules128), rows: rows32);
        Assert.Equal(4096, atLimit.Callouts.BindingCounts[0]);
        Assert.Equal(4096, atLimit.Callouts.BindingCounts[1]);
        var rulesOver = rules128.Take(127).Append(["英译中", "{actor} rz {v}、{actor} rzz {v}", "{actor}标记{v}"]).ToArray();
        Assert.Throws<InvalidDataException>(() => CalloutFixtures.Pack(new(baseSlots, rulesOver), rows: rows32));

        // Offline timing & allocation measurement (no brittle millisecond hard threshold)
        var sw = Stopwatch.StartNew();
        var pack = CalloutFixtures.Pack();
        long compileMs = sw.ElapsedMilliseconds;
        var book = pack.Callouts;
        long beforeAlloc = GC.GetAllocatedBytesForCurrentThread();
        sw.Restart();
        for (int i = 0; i < 2048; i++)
        {
            Assert.True(book.TryTranslate(false, Source.Chat, "Alpha 120 pt", null, out _));
            Assert.False(book.TryTranslate(false, Source.Chat, "Alpha hit me 120", null, out _));
        }
        long lookupMs = sw.ElapsedMilliseconds;
        long allocBytes = GC.GetAllocatedBytesForCurrentThread() - beforeAlloc;
        output.WriteLine($"CalloutBook compile={compileMs}ms, 4096 lookups={lookupMs}ms, alloc={allocBytes}B");

        // 2,048 callout chats on unlogged Translator: 0 HTTP, 0 jobs/waiters/models
        using var api = new OfflineChatStub();
        int delivered = 0;
        var tx = new Translator(api.Services, _ => delivered++, Assert.Fail, default) { Plan = new(resources: pack) };
        for (int i = 0; i < 2048; i++)
            await tx.ChatAsync(new("队伍", "Peer", "Alpha 120 pt"), i);
        Assert.Equal(2048, delivered);
        Assert.Empty(api.Prompts);
        Assert.Contains("jobsPeak=0 waitersPeak=0", tx.SchedulerSummary);
        Assert.Contains("modelPeak=0", tx.SchedulerSummary);
    }

    sealed class StubHandler(Func<HttpRequestMessage, JsonElement, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
            return await send(request, doc.RootElement.Clone(), ct);
        }
    }

    static HttpResponseMessage JsonReply(object payload) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") };
}
