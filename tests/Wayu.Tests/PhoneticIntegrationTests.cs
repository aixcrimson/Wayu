using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using static Wayu.Tests.PhoneticMatcherTests;

namespace Wayu.Tests;

public class PhoneticIntegrationTests
{
    const string Body = "Wexor  Marker.";
    const string Block = "Possible ASR mishearings (optional)\nUse only for similar sounds if context fits. Keep literal terms, numbers and negation.\nASR? wexor -> Vexor = 甲\nEnd ASR hints\n";
    const string VexerBlock = "Possible ASR mishearings (optional)\nUse only for similar sounds if context fits. Keep literal terms, numbers and negation.\nASR? vexer -> Vexor = 甲\nEnd ASR hints\n";
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public void MixedListeningSkipsKanaAndHanButRecognizesFullWidthLatin()
    {
        var pack = Pack("Vexor");
        var plan = new TranslationPlan(new Options { IncomingJapanese = true }, pack);
        Assert.Null(plan.PrepareVoiceTerms("テスト中文", TranslationFormat.System, default));
        Assert.False(pack.IsHongKongPhoneticsCreated);
        var hints = plan.PrepareVoiceTerms("Ｗｅｘｏｒ  Marker.", TranslationFormat.System, default);
        Assert.Equal(Block, hints?.Block);
        Assert.Same(pack.HongKong, plan.OutgoingTerms);
    }

    sealed class Mock : HttpMessageHandler
    {
        internal string Asr = Body;
        internal int Recognitions;
        internal readonly ConcurrentQueue<JsonElement> Requests = new();
        internal Func<CancellationToken, Task>? Hold;
        internal string? Reply;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            if (doc.RootElement.TryGetProperty("data_len", out _))
            {
                Interlocked.Increment(ref Recognitions);
                return new() { Content = JsonContent.Create(new { output = new { text = Asr } }) };
            }
            var root = doc.RootElement.Clone();
            Requests.Enqueue(root);
            if (Hold != null) await Hold(token).WaitAsync(Timeout);
            string content = Reply ?? (root.GetProperty("messages")[0].GetProperty("content").GetString()!.Contains(TranslationPlan.PhoneticHeader) ? "有提示" : "普通");
            return new() { Content = JsonContent.Create(new { choices = new[] { new { message = new { content } } } }) };
        }
    }

    static ModelClient Client(string kind, HttpClient http)
    {
        var p = Providers.DeepSeek.Preset(false);
        var profile = kind switch
        {
            "proxy" => p with { Address = "https://proxy.example.test" },
            "inline" => Providers.Tencent.Preset(false) with { Model = "hy-mt3-lite" },
            "mt" => Providers.Find("bailian", false)!.Preset(false) with { Model = "qwen-mt-flash", Workspace = "llm-test", Address = Providers.BailianBase("llm-test") },
            _ => p
        };
        return new(ModelEndpoint.Resolve(profile, false), "demo", http);
    }

    [Theory]
    [InlineData("system")]
    [InlineData("inline")]
    [InlineData("proxy")]
    [InlineData("mt")]
    public async Task Wire(string kind)
    {
        using var mock = new Mock();
        using var http = new HttpClient(mock);
        var client = Client(kind, http);
        bool split = kind == "system", mt = kind == "mt";
        var format = split ? TranslationFormat.System : mt ? TranslationFormat.QwenMt : TranslationFormat.Inline;
        Assert.Equal(mt ? (TranslationFormat?)null : format, client.IncomingHintFormat);
        var plan = new TranslationPlan(resources: Pack("Vexor"));
        Assert.Equal(161, Block.Length);
        foreach (var (text, literal, soft) in new[] { (Body, true, true), ("vexer", false, true), ("marker", true, false), ("wexor", false, false) })
        {
            var prepared = plan.PrepareVoiceTerms(text, format, default);
            string extra = soft && !mt ? (text == "vexer" ? VexerBlock : Block) : "";
            Assert.Equal(extra, prepared?.Block ?? "");
            string prefix = extra + (literal ? $"Required terminology\n{TranslationPlan.TermGuide}\nMarker -> 标\n" : "") + PhraseFixtures.Prompt;
            int calls = 0;
            await client.TranslateAsync(text, default, plan: plan, voiceTerms: prepared, prepared: (hits, size, structured) =>
            {
                calls++;
                Assert.Equal((literal ? 1 : 0, mt ? PhraseFixtures.Prompt.Length : prefix.Length + text.Length + (split ? 0 : 1), mt), (hits, size, structured));
            });
            Assert.Equal(1, calls);
            Assert.True(mock.Requests.TryDequeue(out var root));
            var messages = root.GetProperty("messages");
            Assert.Equal(split ? 2 : 1, messages.GetArrayLength());
            if (split)
            {
                Assert.Equal("system", messages[0].GetProperty("role").GetString());
                Assert.Equal(prefix, messages[0].GetProperty("content").GetString());
            }
            var user = messages[split ? 1 : 0];
            Assert.Equal("user", user.GetProperty("role").GetString());
            Assert.Equal(split || mt ? text : prefix + "\n" + text, user.GetProperty("content").GetString());
            Assert.Equal(mt, root.TryGetProperty("translation_options", out var opts));
            if (mt)
            {
                Assert.Equal(PhraseFixtures.Prompt, opts.GetProperty("domains").GetString());
                Assert.Equal(literal, opts.TryGetProperty("terms", out var terms));
                if (literal) Assert.Equal("标", Assert.Single(terms.EnumerateArray()).GetProperty("target").GetString());
            }
        }
        foreach (bool jp in new[] { true, false })
            foreach (var source in Enum.GetValues<Source>())
            {
                var direct = new TranslationPlan(new Options { JapanMode = jp }, Pack("Vexor"));
                mock.Reply = source == Source.Dictation ? (jp ? "テスト" : "hello") : "普通";
                await client.TranslateAsync(source == Source.Dictation ? "中文" : Body, default, plan: direct, source: source);
                if (jp) Assert.Null(direct.PrepareVoiceTerms("テスト", format, default));
                Assert.False(direct.Resources.IsHongKongPhoneticsCreated);
            }
        mock.Reply = "hello";
        await client.TranslateAsync("中文", default, toEnglish: true, plan: plan);
        await ConnectionTest.RunAsync(client, default);
        Assert.All(mock.Requests, x => Assert.DoesNotContain(TranslationPlan.PhoneticHeader, x.GetRawText()));
    }

    [Fact]
    public async Task ContractAndEchoes()
    {
        using var mock = new Mock();
        using var http = new HttpClient(mock);
        var plan = new TranslationPlan(resources: Pack("Vexor"));
        var terms = plan.PrepareVoiceTerms(Body, TranslationFormat.System, default);
        var client = Client("system", http);
        Task<string> Send(string text = Body, Source source = Source.Voice, TranslationPlan? other = null, string kind = "system", bool outgoing = false) =>
            (kind == "system" ? client : Client(kind, http)).TranslateAsync(text, default, outgoing, other ?? plan, source, voiceTerms: terms);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Send("different"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Send(source: Source.Chat));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Send(outgoing: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Send(other: new(resources: plan.Resources)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Send(kind: "inline"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Send(kind: "mt"));
        Assert.Empty(mock.Requests);
        foreach (string reply in new[] { "prefix Possible ASR mishearings", "end ASR hints", "Use only for similar sounds if context fits", "ＡＳＲ？ ｗｅｘｏｒ → Ｖｅｘｏｒ ＝ 甲", "ASR? wexor -> Vexor → 甲" })
        {
            mock.Reply = reply;
            Assert.Equal("instruction_echo", (await Assert.ThrowsAsync<HubException>(() => Send())).Reason);
        }
        foreach (string reply in new[] { "甲", "Vexor" })
        {
            mock.Reply = reply;
            Assert.Equal(reply, await Send());
        }
        foreach (string s in new[] { "", "\ud800", "/go", "\tfoo", "／go", new string('a', 401), new string('ﬃ', 200) })
            Assert.Null(plan.PrepareVoiceTerms(s, TranslationFormat.System, default));
    }

    static Task Voice(Translator tx) => tx.VoiceAsync(new(1, 100, new byte[3244])).WaitAsync(Timeout);
    static Task<(string? Text, string Route)> Start(Translator tx, Source source = Source.Voice, string text = Body) =>
        tx.IncomingAsync(text, source, $"msg=1 source={source}", 0, false).WaitAsync(Timeout);
    static void Idle(Translator tx, ModelScheduler scheduler)
    {
        Assert.Contains("jobs=0 waiters=0", tx.SchedulerSummary);
        Assert.Contains("pending=0", tx.Summary);
        Assert.Equal(0, scheduler.Active);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SpeechAndChat(bool voiceFirst)
    {
        using var mock = new Mock();
        using var http = new HttpClient(mock);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var writer = new LogWriter(dir.FullName) { Detailed = true };
            List<Message> messages = [], pending = [];
            var services = new ModelServices("demo", client: http);
            var tx = new Translator(new(Client("system", http), services.Speech), messages.Add, Assert.Fail, default)
            { Plan = new(resources: Pack("Vexor")), ShowPending = pending.Add, Log = writer.NewSession() };
            int preparations = 0;
            tx.BeforeVoiceTerms = () => preparations++;
            if (voiceFirst) await Voice(tx);
            await tx.ChatAsync(new("队伍", "Player", Body), 1);
            if (!voiceFirst) await Voice(tx);
            await Voice(tx);
            Assert.Equal((2, 2, 2, 2), (mock.Recognitions, mock.Requests.Count, preparations, tx.Memory.Incoming.Count));
            Assert.All(messages, m => Assert.Equal(m.Source == Source.Chat ? "普通" : "有提示", m.Translation));
            Assert.Equal(3, messages.Count);
            Assert.True(Assert.Single(pending).PendingTranslation);
            Assert.All(messages.Where(m => m.Source == Source.Voice).Concat(pending), m => Assert.Equal(CaptionText.Format(Body, m.OriginalLanguage), m.Original));
            Assert.All(mock.Requests, x => Assert.Equal(Body, x.GetProperty("messages")[1].GetProperty("content").GetString()));
            Assert.Contains(writer.Recent(), e => e.Code == "asr.ok" && e.Content == LogEntry.FormatContent(original: Body));
            mock.Asr = "another signal";
            await tx.ChatAsync(new("队伍", "Player", mock.Asr.ToUpperInvariant()), 2);
            await Voice(tx);
            Assert.Equal(3, mock.Requests.Count);
            Assert.Equal(1, tx.Diagnostics![Source.Voice].CrossSource);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("local")]
    [InlineData("collision")]
    [InlineData("missing")]
    [InlineData("ignored")]
    [InlineData("direct")]
    [InlineData("mixed")]
    [InlineData("mt")]
    [InlineData("japan")]
    public async Task LazyRoutes(string mode)
    {
        using var mock = new Mock { Asr = mode switch { "ignored" => new string('x', 401), "direct" => "123", "mixed" => "你好世界啊 a", _ => Body } };
        using var http = new HttpClient(mock);
        var service = new ModelServices("fixture1", client: http);
        var pack = Pack("Vexor");
        if (mode is "local" or "collision") pack = new(pack.Data with { Phrases = [["英译中", "wexor marker", mode == "collision" ? "本地fixture1" : "本地"]] });
        if (mode == "missing") service = new(ModelClient.Unconfigured(false), service.Speech);
        if (mode == "mt") service = new(Client("mt", http), service.Speech);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var writer = new LogWriter(dir.FullName);
            List<Message> messages = [], pending = [];
            var tx = new Translator(service, messages.Add, _ => { }, default)
            { Plan = new(new Options { JapanMode = mode == "japan" }, pack), ShowPending = pending.Add, Log = writer.NewSession() };
            await Voice(tx);
            Assert.Equal(1, mock.Recognitions);
            Assert.Equal(mode is "collision" or "japan", pack.IsHongKongPhoneticsCreated);
            if (mode is "mt" or "japan" or "collision")
            {
                Assert.Equal(mode is "collision" or "japan" ? "有提示" : "普通", Assert.Single(messages).Translation);
                Assert.Single(mock.Requests);
            }
            else
            {
                Assert.Empty(mock.Requests);
                Assert.Empty(pending);
                Assert.Equal(0, tx.Memory.Incoming.Count);
                if (mode == "local")
                {
                    Assert.Equal("本地", Assert.Single(messages).Translation);
                    Assert.Contains(writer.Recent(), e => e.Matches("route=local"));
                }
            }
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DistinctGroups(bool queued)
    {
        var gate = Gate();
        using var mock = new Mock { Hold = _ => gate.Task };
        using var http = new HttpClient(mock);
        var tx = new Translator(new("demo", client: http), _ => { }, Assert.Fail, default) { Plan = new(resources: Pack("Vexor")) };
        var scheduler = new ModelScheduler();
        tx.UseMemory(new(), scheduler);
        int held = 0;
        Task<(string? Text, string Route)> owner, follower, chat;
        try
        {
            if (queued) for (; held < 4; held++) Assert.True(scheduler.TryEnter(default));
            owner = Start(tx);
            follower = Start(tx);
            chat = Start(tx, Source.Chat);
            Assert.Contains("jobs=2 waiters=1", tx.SchedulerSummary);
            Assert.Equal(queued ? 0 : 2, mock.Requests.Count);
        }
        finally
        {
            while (held-- > 0) scheduler.Release();
            gate.TrySetResult();
        }
        Assert.Equal(("有提示", "cloud"), await owner);
        Assert.Equal(("有提示", "cache"), await follower);
        Assert.Equal(("普通", "cloud"), await chat);
        Assert.Equal(2, mock.Requests.Count);
        Idle(tx, scheduler);
    }

    [Theory]
    [InlineData("throw")]
    [InlineData("cancel")]
    [InlineData("failure")]
    [InlineData("timeout")]
    [InlineData("echo")]
    public async Task FailedSpeech(string mode)
    {
        using var stop = new CancellationTokenSource();
        using var mock = new Mock();
        using var http = new HttpClient(mock);
        List<Message> pending = [];
        var tx = new Translator(new("demo", client: http), _ => Assert.Fail(), _ => { }, stop.Token) { Plan = new(resources: Pack("Vexor")), ShowPending = pending.Add };
        var scheduler = new ModelScheduler();
        tx.UseMemory(new(), scheduler);
        int calls = 0;
        tx.BeforeVoiceTerms = () =>
        {
            calls++;
            if (mode == "throw") throw new InvalidOperationException();
            if (mode == "cancel") stop.Cancel();
        };
        if (mode == "echo") mock.Reply = "End ASR hints";
        if (mode == "timeout") mock.Hold = _ => throw new TaskCanceledException();
        if (mode == "failure") mock.Hold = _ => throw new HttpRequestException();
        await Voice(tx);
        Assert.Equal(1, calls);
        Assert.Equal(0, tx.Memory.Incoming.Count);
        if (mode is "throw" or "cancel") Assert.Empty(mock.Requests);
        else
        {
            Assert.Single(mock.Requests);
            Assert.True(pending.First().PendingTranslation);
            Assert.True(pending.Last().OriginalOnly);
            Assert.Equal(pending.First().Original, pending.Last().Translation);
        }
        Idle(tx, scheduler);
    }

    [Fact]
    public async Task FollowerLeavesBeforeTransport()
    {
        var gate = Gate();
        using var stop = new CancellationTokenSource();
        using var mock = new Mock { Hold = _ => gate.Task };
        using var http = new HttpClient(mock);
        var services = new ModelServices("demo", client: http);
        var tx = new Translator(services, _ => { }, Assert.Fail, stop.Token) { Plan = new(resources: Pack("Vexor")) };
        var next = new Translator(services, _ => { }, Assert.Fail, default) { Plan = tx.Plan };
        var scheduler = new ModelScheduler();
        var memory = new TranslationMemory();
        tx.UseMemory(memory, scheduler);
        var owner = Start(tx);
        try
        {
            var follower = Start(tx);
            stop.Cancel();
            next.UseMemory(memory, scheduler);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => follower);
            Assert.Contains("jobs=1 waiters=0", tx.SchedulerSummary);
            Assert.Equal(1, scheduler.Active);
        }
        finally { gate.TrySetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => owner);
        Assert.Equal(0, next.Memory.Incoming.Count);
        Assert.Equal(0, tx.Memory.Incoming.Count);
        Idle(tx, scheduler);
    }

    [Fact]
    public void SharedLruAndScope()
    {
        var comparer = new TranslationKeyComparer(StringComparer.OrdinalIgnoreCase);
        Assert.True(comparer.Equals(default, default));
        _ = comparer.GetHashCode(default);
        Assert.False(comparer.Equals(new(Body, Block), new(Body, Block.ToLowerInvariant())));
        var lane = new TranslationMemory.Store().Incoming;
        TranslationMemory.Entry result = new("有提示", 1, 2, Source.Voice);
        lane.Put(Body, result);
        lane.Put(new TranslationKey(Body, Block), result);
        for (int i = 0; i < 199; i++) Assert.Equal(i == 198, lane.Put(i.ToString(), result));
        Assert.Equal(200, lane.Count);
        Assert.Null(lane.Get(Body));
        Assert.Same(result, lane.Get(new TranslationKey(Body.ToLowerInvariant(), Block)));
        using var http = new HttpClient(new Mock());
        var pack = Pack("Vexor");
        var plan = new TranslationPlan(resources: pack);
        var client = Client("system", http);
        foreach (var (other, model) in new[]{
            (new TranslationPlan(resources:new(pack.Data with {Vocabularies=[new(){["Vexor"]=1},new(){["a"]=1},new(){["b"]=1}]})),client),
            (new TranslationPlan(resources:Pack("Vexer")),client),
            (new TranslationPlan(new Options{JapanMode=true},pack),client),
            (plan,Client("inline",http))})
        {
            var memory = new TranslationMemory();
            var first = new TranslationMemory.Store();
            memory.Attach(first, client, plan);
            first.Incoming.Put(new TranslationKey(Body, Block), result);
            var next = new TranslationMemory.Store();
            memory.Attach(next, model, other);
            Assert.Equal(0, next.Incoming.Count);
        }
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Logs(bool detailed)
    {
        var dir = Directory.CreateTempSubdirectory();
        var gate = Gate();
        try
        {
            using var writer = new LogWriter(dir.FullName) { Detailed = detailed };
            using var mock = new Mock { Hold = _ => gate.Task };
            using var http = new HttpClient(mock);
            var services = new ModelServices("demo", client: http);
            var memory = new TranslationMemory();
            var scheduler = new ModelScheduler();
            var tx = new Translator(services, _ => { }, Assert.Fail, default) { Plan = new(resources: Pack("Vexor")), Log = writer.NewSession() };
            tx.UseMemory(memory, scheduler);
            var owner = Start(tx);
            Task<(string? Text, string Route)> follower;
            try { follower = Start(tx); } finally { gate.TrySetResult(); }
            Assert.Equal("cloud", (await owner).Route);
            Assert.Equal("cache", (await follower).Route);
            Assert.Equal("cache", (await Start(tx)).Route);
            mock.Reply = "End ASR hints";
            await Assert.ThrowsAsync<HubException>(() => Start(tx, text: "wexor marker!"));
            Idle(tx, scheduler);
            tx.Diagnostics!.Finish(tx.Log, () => tx.Log.Info("session.complete"));
            var entries = writer.Recent();
            Assert.Equal("session.complete", entries.Last().Code);
            var rows = entries.Where(e => e.Code == "session.source").ToArray();
            Assert.Equal(3, rows.Length);
            var voice = Assert.Single(rows, e => e.Matches("source=Voice"));
            Assert.Contains("mt=2 cached=1 joined=1", voice.Fields);
            Assert.EndsWith("local=0 hitPermille=250 localPermille=0 phonetic=2 callouts=0", voice.Fields);
            Assert.All(rows.Where(e => e != voice), e => Assert.EndsWith("phonetic=0 callouts=0", e.Fields));
            Assert.Equal(2, entries.Count(e => e.Code == "translation.request" && e.Matches("phoneticHits=1")));
            Assert.All(entries, e =>
            {
                Assert.NotEqual("log.invalid", e.Code);
                Assert.DoesNotContain("Vexor", e.Fields + e.Content);
                Assert.DoesNotContain("ASR", e.Fields + e.Content);
            });

            var next = new Translator(services, _ => { }, Assert.Fail, default) { Plan = tx.Plan, Log = writer.NewSession() };
            next.UseMemory(memory, scheduler);
            Assert.Equal(("有提示", "cache"), await Start(next));
            Assert.Equal(1, next.Diagnostics![Source.Voice].CrossSession);
            if (detailed) Assert.Contains(writer.Recent(), e => e.Code == "translation.cache" && e.Matches($"requestSession={tx.Log.Session}"));
            Assert.Equal(2, mock.Requests.Count);
        }
        finally { gate.TrySetResult(); dir.Delete(true); }
    }

    [Fact]
    public void Metadata()
    {
        static LogEntry Field(string pair) => LogEntry.Create("test", 1, "INFO", "translation.request", pair, "private");
        for (int i = 0; i <= 4; i++) Assert.Equal("translation.request", Field($"phoneticHits={i} phonetic=123").Code);
        foreach (var f in new[] { "phoneticHits=5", "phoneticHits=00", "phoneticHits=-1", "phoneticHits=1.0", "phoneticHits=hint", "phonetic=-1", "phonetic=1.2", "phonetic=", "phonetic=hint" })
        {
            var e = Field(f);
            Assert.Equal("log.invalid", e.Code);
            Assert.Empty(e.Content);
        }
    }

}
