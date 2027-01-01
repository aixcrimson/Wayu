using System.Net.Http;

namespace Wayu.Tests;

public partial class VoiceTests
{
    [Theory]
    [InlineData("等我","Wait for me",false)]
    [InlineData("117。","117",true)]
    [InlineData("Go B","Go B",true)]
    public async Task OldAutoSendSettingsOnlyCopyAndDisplay(string input,string output,bool originalOnly)
    {
        var clipboard=new MemoryClipboard();using var presses=new DictationPresses(clipboard,default);
        using var http=new HttpClient(new Fake((_,root,_)=>Task.FromResult(root.TryGetProperty("data",out _)?Transcript(input):Translated("Wait for me."))));
        List<Message> messages=[];
        var o=Options.Decode("""{"DictationEnabled":true,"DirectSendEnabled":true,"DirectSendKey":5,"TextEnabled":false}""");
        var session=new LiveSession(o,new("test",client:http),messages.Add,_=>{},Assert.Fail,default,PhraseFixtures.CloudOnlyPack);
        await session.TranslateReplyAsync(Spoken(),presses.Begin());
        Assert.Equal(output,Assert.Single(clipboard.Writes));var message=Assert.Single(messages);
        Assert.Equal(output,message.Translation);Assert.Equal(originalOnly,message.OriginalOnly);Assert.Equal(CopyResult.Copied,message.Copy);
        Assert.Null(typeof(Wayu.LiveSession).GetProperty("ReplySender",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic));
        Assert.Null(typeof(Wayu.LiveSession).Assembly.GetType("Wayu.DirectSender"));
    }

    sealed class RejectingClipboard : IReplyClipboard
    {
        public uint Sequence => 1;
        public CopyResult TryWrite(string text, uint expected, Action checkCurrent) => CopyResult.Failed;
    }

    [Theory]
    [InlineData("copy")]
    [InlineData("retry")]
    [InlineData("busy")]
    [InlineData("failed")]
    [InlineData("changed")]
    [InlineData("japan")]
    [InlineData("pause")]
    [InlineData("new")]
    public async Task LocalReplyRetainsOriginalClipboardContract(string mode)
    {
        using var stop = new CancellationTokenSource();
        var clip = new MemoryClipboard { Busy = mode == "retry" ? 4 : mode == "busy" ? 5 : 0 };
        using var presses = new DictationPresses(mode == "failed" ? new RejectingClipboard() : clip, stop.Token);
        int asr = 0;
        using var http = new HttpClient(new Fake((request, root, token) =>
        {
            asr++;
            Assert.True(root.TryGetProperty("data_len", out _));
            if (mode == "new") presses.Begin();
            if (mode == "pause") stop.Cancel();
            return Task.FromResult(Transcript("甲"));
        }));
        bool japan = mode == "japan";
        string output = japan ? "テスト" : "alpha";
        var config = Options.Decode("""{"DirectSendEnabled":true,"DirectSendKey":82}""") with { DictationEnabled = true, JapanMode = japan };
        List<string> trace = [], errors = [];
        List<Message> shown = [];
        var pack = PhraseFixtures.Pack(["中译英", "甲", "alpha."], ["中译日", "甲", "テスト。"]);
        LiveSession live = null!;
        live = new LiveSession(config, new("demo", client: http), message =>
        {
            shown.Add(message);
            trace.Add($"display {clip.Writes.Count}");
        }, _ => { }, errors.Add, stop.Token, pack);
        var lane = live.Translator.Memory.Outgoing;
        lane.Put("甲", new("stale", 1, 1, Source.Dictation));
        for (int i = 1; i < 200; i++) lane.Put($"older {i}", new("stale", i, 1, Source.Dictation));
        var request = presses.Begin(1);
        if (mode == "changed") clip.Sequence++;
        await live.TranslateReplyAsync(Spoken(), request).WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(1, asr);
        Assert.Empty(errors);
        Assert.Equal(1, live.Translator.Stats.Calls);
        Assert.True(lane.Put("added", new("new", 201, 1, Source.Dictation)));
        Assert.Null(lane.Get("甲"));
        if (mode is "pause" or "new")
        {
            Assert.Empty(trace);
            Assert.Empty(clip.Writes);
            Assert.Empty(shown);
            Assert.EndsWith("local=0", live.Translator.Summary);
            return;
        }
        var message = Assert.Single(shown);
        Assert.EndsWith("local=1", live.Translator.Summary);
        Assert.Equal((output, japan, false), (message.Translation, message.JapaneseOutput, message.OriginalOnly));
        var expected = mode switch
        {
            "changed" => CopyResult.Changed, "busy" => CopyResult.Busy, "failed" => CopyResult.Failed, _ => CopyResult.Copied
        };
        Assert.Equal(expected, message.Copy);
        Assert.Equal(mode is "busy" or "retry" ? 5 : 1, request.CopyAttempts);
        if (expected == CopyResult.Copied) Assert.Equal(output, Assert.Single(clip.Writes));
        else Assert.Empty(clip.Writes);
        Assert.Equal(new[]{expected==CopyResult.Copied?"display 1":"display 0"},trace);
    }

    [Theory]
    [InlineData(false, "ap mark 120")]
    [InlineData(true, "アルファに120記録")]
    public async Task CalloutDictationStillCopiesAndHonorsJapan(bool japan, string expected)
    {
        var clip = new MemoryClipboard();
        using var presses = new DictationPresses(clip, default);
        int asr = 0, mt = 0;
        using var http = new HttpClient(new Fake((_, root, _) =>
        {
            if (root.TryGetProperty("data", out _) || root.TryGetProperty("data_len", out _))
            {
                Interlocked.Increment(ref asr);
                return Task.FromResult(Transcript("甲号标记一百二"));
            }
            Interlocked.Increment(ref mt);
            return Task.FromResult(Translated("unused"));
        }));
        List<string> trace = [];
        List<Message> shown = [];
        LiveSession live = null!;
        var options = Options.Decode("""{"DirectSendEnabled":true,"DirectSendKey":82}""") with { JapanMode = japan, TextEnabled = false, DictationEnabled = true };
        live = new(options, new("test", client: http), m => { shown.Add(m); trace.Add($"display {clip.Writes.Count}"); },
            _ => { }, Assert.Fail, default, CalloutFixtures.Pack());
        var req = presses.Begin(1);
        await live.TranslateReplyAsync(Spoken(), req);
        Assert.Equal((1, 0), (asr, mt));
        Assert.Equal(expected, Assert.Single(clip.Writes));
        Assert.Equal(expected, Assert.Single(shown).Translation);
        Assert.EndsWith("local=1", live.Translator.Summary);
        Assert.Equal(new[]{"display 1"},trace);
    }
}
