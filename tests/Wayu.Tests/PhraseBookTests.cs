using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using Xunit.Abstractions;

namespace Wayu.Tests;

internal static class PhraseFixtures
{
    internal static readonly LanguagePack CloudOnlyPack = new(LanguagePack.Default.Data with { Phrases = null, Callouts = null });
    internal static TranslationPlan CloudOnlyPlan(Options? options = null) => new(options, CloudOnlyPack);

    internal const string Prompt = "Return only the concise translated message in the requested language.";
    internal static LanguagePack Pack(params string[][] rows) => new(new(1, 2, 3,
        ["Transcribe the first conversation.", "Transcribe the second conversation.", "Transcribe the player's reply."],
        [Prompt, Prompt, Prompt, Prompt], [["测试", "甲A", "", "alpha", "", "星空", ""]], Phrases: rows));
}

public class PhraseBookTests(ITestOutputHelper output)
{
    static LanguagePack Sample() => PhraseFixtures.Pack(
        ["英译中", "alpha、alpha call", "甲"], ["英译中", "alpha?", "甲？"], ["日译中", "アルファ", "甲"],
        ["中译英", "乙", "bravo"], ["中译日", "乙", "テスト"]
    );

    [Fact]
    public void UnsafeExpansionRetainsValidatedPhraseInsteadOfFallingThrough()
    {
        var rows = CalloutFixtures.SyntheticRows();
        rows[0][5] = "/unsafe";
        rows[0][6] = "ap";
        var pack = new LanguagePack(PhraseFixtures.Pack().Data with
        {
            Rows = rows,
            Phrases = [["中译日", "甲号", "ap"]]
        });
        var plan = new TranslationPlan(new Options { JapanMode = true }, pack);
        Assert.True(plan.TryTranslateLocal("甲号", Source.Dictation, null, out var target, out _, out var kind, true));
        Assert.Equal("ap", target);
        Assert.Equal(LocalKind.Phrase, kind);
    }

    [Fact]
    public void SpokenPhrasesRequireAlignedWholeWordsAndKeepPriority()
    {
        string[][] phrases = [
            ["中译英", "确认", "ap"], ["中译英", "甲号出现", "see ap"],
            ["中译英", "乙号出现", "see ap"], ["中译英", "甲号左边", "cap ap_x ap2"],
            ["中译英", "甲号标记30", "ap here"], ["中译日", "甲号出现", "apが来た"]
        ];
        var rows = CalloutFixtures.SyntheticRows();
        rows[0][6] = "ap";
        var pack = CalloutFixtures.Pack(phrases: phrases, rows: rows);
        string Read(string body, bool spoken = true, bool japan = false)
        {
            var plan = new TranslationPlan(new Options { JapanMode = japan }, pack);
            Assert.True(plan.TryTranslateLocal(body, Source.Dictation, null, out var text, out _, out var kind, spoken));
            Assert.Equal(LocalKind.Phrase, kind);
            return text;
        }
        Assert.Equal("Alpha", Read("确认"));
        Assert.Equal("see Alpha", Read("甲号出现"));
        Assert.Equal("see ap", Read("乙号出现"));
        Assert.Equal("cap ap_x ap2", Read("甲号左边"));
        Assert.Equal("ap here", Read("甲号标记30", false));
        Assert.Equal("Alpha here", Read("甲号标记30"));
        Assert.Equal("アルファが来た", Read("甲号出现", japan: true));
        rows[1][3] = "AP";
        pack = CalloutFixtures.Pack(phrases: phrases, rows: rows);
        Assert.Equal("ap", Read("确认"));
    }

    [Fact]
    public void WholeKeysAreIdempotentAndRejectInvalidVariants()
    {
        var book = Sample().Phrases;
        void Keys(string expected, params string?[] inputs)
        {
            foreach (var input in inputs)
            {
                string key = PhraseBook.NormalizeKey(input);
                Assert.Equal(expected, key);
                Assert.Equal(key, PhraseBook.NormalizeKey(key));
                if (key != "") continue;
                Assert.False(book.TryGet(false, Source.Chat, input!, out _));
                // The ideographic comma is the column's delimiter, never a single variant.
                if (input == "甲、乙")
                {
                    var aliases = PhraseFixtures.Pack(["英译中", input, "丙"]);
                    Assert.Equal(2, aliases.Phrases.VariantCount);
                    Assert.False(aliases.Phrases.TryGet(false, Source.Chat, input, out _));
                }
                else Assert.Throws<InvalidDataException>(() => PhraseFixtures.Pack(["英译中", input!, "甲"]));
            }
        }
        Keys("alpha call", "Alpha  Call.", "ＡＬＰＨＡ　Ｃａｌｌ…", "alpha call ! ", "alpha call,", "alpha call，");
        Keys("a'b", "A’B", "A‘B", "AʼB");
        Keys("alpha?", "Alpha?", "Alpha ？？", "Alpha!?", "Alpha?!.", "Alpha ? ! ?", "Alpha⁉");
        Keys("alpha? beta", "Alpha? beta!");
        Keys("no,alpha", "no，alpha.");
        Keys("don't alpha", "don't alpha");
        var joined = PhraseFixtures.Pack(["英译中", "alphabeta", "乙"]);
        foreach (string raw in new[] { "alpha beta", "alpha/beta", "alpha-beta", "alpha,beta" })
        {
            Keys(raw, raw);
            Assert.False(joined.Phrases.TryGet(false, Source.Chat, raw, out _));
        }
        Keys("1 hp", "1 hp!");
        Keys("1hp", "1hp!");
        Keys("1.5 hp", "1.5 HP");
        Keys("甲a", "甲 A。", "甲Ａ！");
        Keys("甲a?", "甲 A ？");
        Keys("aアルファ", "A アルファ！");
        Keys("アルファ", "ｱﾙﾌｧ〜");
        Keys("アー2", "アー 2");
        Keys("不 甲a", "不 甲 A");
        Keys("𠮷x", "𠮷 X");
        Keys("甲 乙", "甲 乙");
        Keys("a 120", "A 120");
        Keys("[silence]", "[SILENCE]");
        Keys("", null, "   ", "???", "１２３", "  ／alpha", "alpha\n/beta", "al\u200Bpha", "甲、乙", "甲､乙", "\uD800",
            new string('x', 201), "a\u2028b", "a\u2029b", "a\tb", "a\U000E0001b");
        Keys(new string('x', 200), new string('x', 200));
    }

    [Fact]
    public void DirectedIndexesNeverInferReverseOrPartialMatches()
    {
        var b = Sample().Phrases;
        Assert.Equal((3, 4, 1, 1), (b.HongKongIncomingCount, b.JapanIncomingCount, b.HongKongOutgoingCount, b.JapanOutgoingCount));
        foreach (bool jp in new[] { false, true })
        {
            Assert.True(b.TryGet(jp, Source.Voice, "ALPHA!!", out var text));
            Assert.Equal("甲", text);
            Assert.True(b.TryGet(jp, Source.Dictation, "乙", out text));
            Assert.Equal(jp ? "テスト" : "bravo", text);
            Assert.False(b.TryGet(jp, Source.Dictation, "甲", out _));
            Assert.False(b.TryGet(jp, Source.Voice, "bravo", out _));
            Assert.True(b.TryGet(jp, Source.Chat, "alpha", out _));
            Assert.Equal(jp, b.TryGet(jp, Source.Chat, "アルファ", out _));
            Assert.Equal(jp, b.TryGet(jp, Source.Voice, "アルファ", out _));
        }
        Assert.True(b.TryGet(false, Source.Chat, "alpha?!!?", out var question));
        Assert.Equal("甲？", question);
        foreach (var input in new[] { "prefix alpha", "alpha suffix", "no alpha", "alpha 1", "alpha, call", "alpha call??" })
            Assert.False(b.TryGet(false, Source.Chat, input, out _));
    }

    [Fact]
    public void RejectWholePackOnAnyInvalidRow()
    {
        string[][] invalid = [null!, [], ["英译中", "alpha"], ["英译中", "alpha", "甲", ""], ["英译中", "alpha", null!],
            ["中译中", "alpha", "甲"], ["英译中", "alpha", " 甲"], ["英译中", "alpha", "甲 "], ["英译中", "alpha", ""],
            ["英译中", "alpha", "a"], ["英译中", "alpha", "甲ア"], ["英译中", "alpha", "／甲"], ["英译中", "alpha", "甲？"],
            ["英译中", "alpha?", "甲"], ["中译英", "甲", "甲"], ["中译日", "甲", "甲"], ["中译英", "甲", "／alpha"],
            ["中译英", "甲", PhraseFixtures.Prompt], ["英译中", "alpha", "Suggested terms 甲"], ["中译日", "甲", "翻訳: テスト"],
            ["英译中", "alpha", new string('甲', 201)], ["英译中", "alpha", "甲\ud800"], ["英译中", "alpha", "甲\u200b"],
            ["英译中", "alpha", "甲\n乙"], ["英译中", "alpha", "甲\u2028乙"], ["英译中", "alpha", "甲\u2029乙"]];
        foreach (var row in invalid)
            Assert.Throws<InvalidDataException>(() => PhraseFixtures.Pack(["英译中", "first", "丙"], row));
        foreach (var bad in new[] { "", "、x", "x、、y", "x、", "x、 y", "x 、y", " x", "x ", "／x", "x、Ｘ!", new string('x', 200) + ".",
            string.Join("、", Enumerable.Range(0, 1100).Select(i => "a" + i)) })
            Assert.Throws<InvalidDataException>(() => PhraseFixtures.Pack(["英译中", bad, "甲"]));
        foreach (string direction in new[] { "英译中", "日译中" })
            Assert.Throws<InvalidDataException>(() => PhraseFixtures.Pack(["英译中", "x", "甲"], [direction, "Ｘ!", "乙"]));
        Assert.Equal(1, PhraseFixtures.Pack(["英译中", new string('x', 200), new string('甲', 200)]).Phrases.VariantCount);
        string atLimit = string.Join("、", Enumerable.Range(0, 511).Select(i => $"a{i:D6}").Append("b0000000"));
        Assert.Equal(PhraseBook.MaxCellLength, atLimit.Length);
        Assert.Equal(512, PhraseFixtures.Pack(["英译中", atLimit, "甲"]).Phrases.VariantCount);
        Assert.Throws<InvalidDataException>(() => PhraseFixtures.Pack(["英译中", atLimit + "x", "甲"]));
    }

    [Fact]
    public void LegacyJsonAndEmptyListsCompileToEmpty()
    {
        var data = Sample().Data with { Phrases = null };
        string legacy = JsonSerializer.Serialize(data, new JsonSerializerOptions
            { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
        Assert.DoesNotContain("Phrases", legacy);
        foreach (var json in new[] { legacy, JsonSerializer.Serialize(data), JsonSerializer.Serialize(data with { Phrases = [] }) })
            Assert.Same(PhraseBook.Empty, new LanguagePack(JsonSerializer.Deserialize<LanguageData>(json)!).Phrases);
    }

    [Fact]
    public void MeasureCompilationAndLookupAtCapacity()
    {
        string[][] many = Enumerable.Range(0, 5001).Select(i => new[] { "英译中", "alpha" + i, "甲" }).ToArray();
        Assert.Throws<InvalidDataException>(() => PhraseFixtures.Pack(many));
        var sample = Sample();
        void Measure(string label, int count, Action run)
        {
            long bytes = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
            for (int n = 0; n < count; n++) run();
            var elapsed = Stopwatch.GetElapsedTime(start);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
            output.WriteLine($"{label} x{count}: {elapsed.TotalMilliseconds:F3} ms, {allocated} B");
        }
        foreach (string[][] rows in new[] { Array.Empty<string[]>(), sample.Data.Phrases!, many[..5000] })
        {
            PhraseBook book = null!;
            void Compile() => book = PhraseBook.Compile(rows, sample.Japan, sample.Data.Prompts);
            Measure($"first {rows.Length}", 1, Compile);
            Measure($"repeat {rows.Length}", 5, Compile);
            Assert.Equal(rows.Length == 5000 ? 5000 : rows.Length == 0 ? 0 : 6, book.VariantCount);
            string query = rows.Length == 5000 ? "alpha4999" : "alpha";
            Assert.Equal(rows.Length > 0, book.TryGet(false, Source.Chat, query, out _));
            Measure("probe", 2048, () => book.TryGet(false, Source.Chat, query, out _));
            Measure("miss", 2048, () => book.TryGet(false, Source.Chat, "unknown", out _));
        }
    }
}

public partial class VoiceTests
{
    [Fact]
    public async Task LocalChatNeverTouchesAdmissionHttpOrRecency()
    {
        using var api = new OfflineChatStub();
        List<Message> shown = [], pending = [];
        List<string> errors = [];
        var tx = new Translator(api.Services, shown.Add, errors.Add, default)
        {
            Plan = new(resources: PhraseFixtures.Pack(["英译中", "alpha", "甲。"])),
            ShowPending = pending.Add
        };
        var lane = tx.Memory.Incoming;
        lane.Put("alpha", new("旧", 1, 1, Source.Chat));
        for (int i = 1; i < 200; i++) lane.Put($"cached{i}", new("旧", i, 1, Source.Chat));
        for (int i = 0; i < 2048; i++)
            await tx.ChatAsync(new("队伍", "P", "alpha") { DisplayBody = "display" }, i);
        Assert.Equal(2048, shown.Count);
        Assert.All(shown, m => Assert.Equal(("display", "甲"), (m.Original, m.Translation)));
        Assert.True(lane.Put("new", new("新", 201, 1, Source.Chat)));
        Assert.Null(lane.Get("alpha"));
        Assert.Empty(errors);
        Assert.Empty(pending);
        Assert.Empty(api.Prompts);
        Assert.Equal(0, tx.Stats.Calls);
        Assert.Contains("asr=0 mt=0 ready=2048", tx.Summary);
        Assert.EndsWith("local=2048", tx.Summary);
        foreach (var field in new[] { "jobsPeak=0", "waitersPeak=0", "modelPeak=0" })
            Assert.Contains(field, tx.SchedulerSummary.Split(' '));
    }

    [Fact]
    public async Task LocalCandidatesStillRespectScanningClassificationAndFilters()
    {
        using var api = new OfflineChatStub();
        var pack = PhraseFixtures.Pack(["英译中", "alpha", "甲"], ["英译中", "beta", "乙"],
            ["英译中", "甲 beta", "半"], ["英译中", "中文", "不可达"], ["英译中", "A 120", "不可达"],
            ["英译中", "[SILENCE]", "不可达"], ["中译英", "alpha", "unreachable"]);
        List<Message> shown = [];
        List<string> errors = [];
        var live = new LiveSession(new(), api.Services, shown.Add, _ => { }, errors.Add, default, pack);
        var tx = live.Translator;
        var tracker = new ChatTracker();
        ChatLine[] rows = [new("队伍", "P", "alpha"), new("队伍", "Q", "beta")];
        live.AcceptScan(tracker, 2, rows, 1);
        live.AcceptScan(tracker, 2, rows, 2);
        foreach (string excluded in new[] { "群组", "广播", "系统", "" })
            await tx.ChatAsync(new(excluded, "P", "alpha"), 3);
        await tx.ChatAsync(new("队伍", "", "alpha"), 4);
        await tx.ChatAsync(new("队伍", "P", "中文"), 5);
        Assert.Equal("乙", Assert.Single(shown).Translation);
        tx.Plan.ChatChineseFilter = false;
        await tx.ChatAsync(new("队伍", "P", "中文"), 6);
        await tx.ChatAsync(new("队伍", "P", "A 120"), 7);
        await tx.ChatAsync(new("队伍", "P", "甲 beta"), 8);
        Assert.Equal(["乙", "中文", "A 120", "半"], shown.Select(m => m.Translation));
        Assert.Equal([false, true, true, false], shown.Select(m => m.OriginalOnly));
        var jp = new LiveSession(new() { JapanMode = true, TextEnabled = true }, api.Services, shown.Add, _ => { }, errors.Add, default, pack);
        Assert.True(jp.ReadsChat);
        await jp.Translator.ChatAsync(rows[0], 9);
        Assert.Equal(5, shown.Count);
        Assert.Equal("甲", shown[^1].Translation);
        Assert.Empty(api.Prompts);
        var inputs = new Queue<string>(["[SILENCE]", "中文", "中文", "alpha"]);
        using var http = new HttpClient(new Fake((request, data, token) =>
        {
            Assert.True(data.TryGetProperty("data_len", out _));
            return Task.FromResult(Transcript(inputs.Dequeue()));
        }));
        var voice = new Translator(new("demo", client: http), shown.Add, errors.Add, default) { Plan = new(resources: pack) };
        await voice.VoiceAsync(Spoken());
        await voice.VoiceAsync(Spoken());
        Assert.Equal(5, shown.Count);
        voice.Plan.TeamVoiceChineseFilter = false;
        await voice.VoiceAsync(Spoken());
        var clip = new MemoryClipboard();
        using var presses = new DictationPresses(clip, default);
        await voice.DictateAsync(Spoken(), presses.Begin());
        Assert.Equal("alpha", Assert.Single(clip.Writes));
        Assert.Equal(["中文", "alpha"], shown.Skip(5).Select(m => m.Translation));
        Assert.All(shown.Skip(5), m => Assert.True(m.OriginalOnly));
        Assert.Equal(4, voice.Stats.Calls);
        Assert.EndsWith("local=0", voice.Summary);
        Assert.Empty(inputs);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task MissingTranslationConfigurationCannotUseLocalCandidatesEvenAfterAsr()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var writer = new LogWriter(dir.FullName);
            int calls = 0;
            using var http = new HttpClient(new Fake((request, root, token) =>
            {
                calls++;
                Assert.True(root.TryGetProperty("data_len", out _));
                return Task.FromResult(Transcript("alpha"));
            }));
            List<string> errors = [];
            List<Message> shown = [];
            var services = new ModelServices(new ModelServices("", client: http).Translation, new ModelServices("demo", client: http).Speech);
            var tx = new Translator(services, shown.Add, errors.Add, default)
                { Log = writer.NewSession(), Plan = new(resources: PhraseFixtures.Pack(["英译中","alpha","甲"])) };
            await tx.ChatAsync(new("队伍", "P", "alpha"), 1);
            await tx.VoiceAsync(Spoken());
            Assert.Equal(1, calls);
            Assert.Equal(2, errors.Count);
            Assert.Empty(shown);
            Assert.Equal(2, writer.Recent().Count(e => e.Code == "message.failed" && e.Matches("stage=missing_key")));
            Assert.EndsWith("local=0", tx.Summary);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task UnsafeLocalOutputFallsBackToNormalTranslation()
    {
        const string key = "mock-credential";
        int calls = 0;
        using var http = new HttpClient(new Fake((request, data, token) =>
        {
            calls++;
            Assert.True(data.TryGetProperty("messages", out _));
            return Task.FromResult(Translated("云端"));
        }));
        var model = new ModelServices(key, client: http);
        Assert.False(model.Translation.IsLocalOutputAllowed("甲", key, null));
        Assert.False(model.Translation.IsLocalOutputAllowed("甲", "Suggested terms: a", null));
        foreach (bool echo in new[] { false, true })
        {
            var pack = PhraseFixtures.Pack(["英译中", "alpha", echo ? "甲模拟指令" : "甲" + key]);
            // Simulate a changed instruction after compilation to exercise the second guard.
            if (echo) pack.Data.Prompts[0] = "模拟指令";
            List<string> errors = [];
            List<Message> shown = [];
            var tx = new Translator(model, shown.Add, errors.Add, default) { Plan = new(resources: pack) };
            await tx.ChatAsync(new("队伍", "P", "alpha"), 1);
            Assert.Equal("云端", Assert.Single(shown).Translation);
            Assert.Equal(1, tx.Stats.Calls);
            Assert.EndsWith("local=0", tx.Summary);
            Assert.Empty(errors);
        }
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task MissesPreserveRequestsAndRevalidateJapaneseAgainstActualTranscript()
    {
        async Task<string[]> Run(bool local)
        {
            var pack = local ? PhraseFixtures.Pack(["英译中", "alpha", "乙"], ["中译日", "甲A", "星空"]) : PhraseFixtures.Pack();
            List<string> bodies = [], errors = [];
            List<Message> shown = [];
            using var http = new HttpClient(new Fake((request, data, token) =>
            {
                bodies.Add(data.GetRawText());
                if (data.TryGetProperty("data_len", out _)) return Task.FromResult(Transcript("甲 A"));
                Assert.True(data.TryGetProperty("messages", out _));
                return Task.FromResult(Translated(bodies.Count <= 2 ? "云端" : "テスト"));
            }));
            var tx = new Translator(new("demo", client: http), shown.Add, errors.Add, default) { Plan = new(resources: pack) };
            await tx.ChatAsync(new("队伍", "P", "prefix alpha"), 1);
            await tx.ChatAsync(new("队伍", "P", "alpha??"), 2);
            var jp = new TranslationPlan(new Options { JapanMode = true }, pack);
            if (local)
            {
                Assert.True(jp.TryTranslateLocal("甲A", Source.Dictation, out _, out _));
                Assert.True(pack.Phrases.TryGet(true, Source.Dictation, "甲 A", out _));
                Assert.False(jp.TryTranslateLocal("甲 A", Source.Dictation, out _, out _));
            }
            var reply = new Translator(new("demo", client: http), shown.Add, errors.Add, default) { Plan = jp };
            var clip = new MemoryClipboard();
            using var presses = new DictationPresses(clip, default);
            await reply.DictateAsync(Spoken(), presses.Begin());
            Assert.Equal("テスト", Assert.Single(clip.Writes));
            Assert.Equal(["云端", "云端", "テスト"], shown.Select(m => m.Translation));
            Assert.Empty(errors);
            Assert.Equal(4, bodies.Count);
            return bodies.ToArray();
        }
        Assert.Equal(await Run(false), await Run(true));
    }
}
