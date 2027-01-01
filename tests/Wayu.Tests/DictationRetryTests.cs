using System.IO;
using System.Net.Http;

namespace Wayu.Tests;

public partial class VoiceTests
{
    [Fact]
    public async Task SpokenRetryAndClipboardUseSeparateCacheEntries()
    {
        using var stop = new CancellationTokenSource();
        using var voice = new CancellationTokenSource();
        var clipboard = new MemoryClipboard();
        using var presses = new DictationPresses(clipboard, stop.Token);
        var requests = new List<string>();
        using var http = new HttpClient(new Fake((_, root, _) =>
        {
            if (root.TryGetProperty("data", out _)) return Task.FromResult(Transcript("甲号出现"));
            requests.Add(root.GetRawText());
            if (requests.Count == 2) voice.Cancel();
            return Task.FromResult(Translated(requests.Count switch { 1 => "ap here", 2 => "甲", _ => "Alpha here" }));
        }));
        var translator = new Translator(new("demo", client: http), _ => { }, _ => { }, stop.Token)
            { Plan = new(new Options { IncomingJapanese = true }, CalloutFixtures.EmptyCalloutPack()) };
        await translator.DictateAsync(Spoken(), presses.Begin());
        await translator.DictateAsync(Spoken(), presses.Begin(voiceOutput: true, voiceOutputToken: voice.Token));
        Assert.Equal("Alpha here", clipboard.Writes.Last());
        await translator.DictateAsync(Spoken(), presses.Begin());
        Assert.Equal("ap here", clipboard.Writes.Last());
        await translator.DictateAsync(Spoken(), presses.Begin(voiceOutput: true));
        Assert.Equal("Alpha here", clipboard.Writes.Last());
        Assert.Equal(3, requests.Count);
        Assert.DoesNotContain("Alpha", requests[0]);
        Assert.All(requests.Skip(1), request => Assert.Contains("Alpha", request));
        Assert.Equal(2, translator.Memory.Outgoing.Count);
    }

    [Theory]
    [InlineData("120", false, null)]
    [InlineData("-80", false, null)]
    [InlineData("50%", false, null)]
    [InlineData("Café", false, null)]
    [InlineData("naïve", false, null)]
    [InlineData("Donʼt peek", false, null)]
    [InlineData("Wait 甲", false, "han_residue")]
    [InlineData("Translation： Wait", false, "label_prefix")]
    [InlineData("／all wait", false, "command")]
    [InlineData("Wait あ", false, "non_english_letter")]
    [InlineData("...", false, "no_words")]
    [InlineData("A\0B", false, "control_char")]
    [InlineData(" ", false, "empty")]
    [InlineData("120", true, null)]
    [InlineData("-80", true, null)]
    [InlineData("let's go", true, "no_japanese")]
    [InlineData("go 120", true, "no_japanese")]
    [InlineData("待って\n説明", true, "control_char")]
    [InlineData("收到", true, "echo_source")]
    public void DictationOutputReasons(string text, bool japan, string? expected)
    {
        Assert.Equal(expected == null, TranslationPlan.ValidateDictation(text, "收到", japan, null, out var reason));
        Assert.Equal(expected, reason);
        Assert.Equal(expected == null, TranslationPlan.ValidDictation(text, "收到", japan));
    }

    [Fact]
    public void DictationInvalidUnicodeIsRejected()
    {
        Assert.False(TranslationPlan.ValidateDictation("\ud800", "收到", false, null, out var reason));
        Assert.Equal("invalid_unicode", reason);
    }

    [Theory]
    [InlineData("invalid", "detail=han_residue")]
    [InlineData("network", "network=Unknown")]
    [InlineData("503", "http=503")]
    [InlineData("io", "reason=network_io")]
    [InlineData("twice", "detail=han_residue")]
    [InlineData("400", null)]
    [InlineData("401", null)]
    [InlineData("429", null)]
    [InlineData("sensitive_echo", null)]
    [InlineData("timeout", null)]
    [InlineData("budget", null)]
    [InlineData("new_press", "reason=network_io")]
    [InlineData("pause", "reason=network_io")]
    public async Task DictationRetryTracksOnlyFinalResult(string mode, string? retryField)
    {
        var folder = Directory.CreateTempSubdirectory("WayuRetry-");
        try
        {
            using var writer = new LogWriter(folder.FullName) { Detailed = true };
            using var stop = new CancellationTokenSource();
            var clipboard = new MemoryClipboard();
            using var presses = new DictationPresses(clipboard, stop.Token);
            int asr = 0, mt = 0;
            using var http = new HttpClient(new Fake(async (request, root, ct) =>
            {
                if (root.TryGetProperty("data", out _))
                {
                    asr++;
                    return Transcript("等一下");
                }
                if (++mt == 2) return Translated(mode == "twice" ? "／unsafe" : "Wait");
                if (mode == "budget") await Task.Delay(20, ct);
                return mode switch
                {
                    "network" => throw new HttpRequestException("private-body"),
                    "io" or "pause" or "new_press" => throw new IOException("private-body"),
                    "timeout" => throw new TaskCanceledException("private-body"),
                    "sensitive_echo" => throw new HubException("private-body", reason: mode),
                    "400" or "401" or "429" or "503" => new HttpResponseMessage((System.Net.HttpStatusCode)int.Parse(mode))
                        { Content = new StringContent("private-body") },
                    _ => Translated("private-body 甲")
                };
            }));
            List<Message> shown = [];
            List<string> errors = [];
            var t = new Translator(new("demo", client: http), shown.Add, errors.Add, stop.Token)
                { Plan = PhraseFixtures.CloudOnlyPlan(), Log = writer.NewSession() };
            bool cancel = mode is "pause" or "new_press";
            if (cancel) t.RetryDelayMs = 30000;
            if (mode == "budget") t.RetryBudgetMs = 1;
            var task = t.DictateAsync(Spoken(), presses.Begin());
            if (cancel)
            {
                using var timeout = new CancellationTokenSource(5000);
                while (!writer.Recent().Any(e => e.Code == "translation.retry")) await Task.Delay(5, timeout.Token);
                if (mode == "pause") stop.Cancel();
                else presses.Begin();
            }
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, asr);
            Assert.Equal(retryField == null || cancel ? 1 : 2, mt);
            var entries = writer.Recent();
            Assert.DoesNotContain(entries, e => e.Code == "log.invalid" || e.ToString().Contains("private-body"));
            if (retryField == null) Assert.DoesNotContain(entries, e => e.Code == "translation.retry");
            else
            {
                var retry = Assert.Single(entries, e => e.Code == "translation.retry");
                Assert.Equal("WARN", retry.Level);
                Assert.True(retry.Matches("request=2") && retry.Matches("attempts=2") && retry.Matches(retryField), retry.Fields);
                Assert.Empty(retry.Content);
            }
            if (cancel)
            {
                Assert.Single(entries, e => e.Code == "message.canceled" && e.Matches($"reason={mode}"));
                Assert.Empty(errors);
                Assert.Empty(clipboard.Writes);
            }
            else if (retryField == null || mode == "twice")
            {
                var failure = Assert.Single(entries, e => e.Code == "message.failed");
                Assert.True(failure.Matches($"request={mt + 1}"));
                if (mode == "twice") Assert.True(failure.Matches("detail=command"));
                Assert.Single(errors);
                Assert.Empty(shown);
                Assert.Empty(clipboard.Writes);
                Assert.Contains("failed=1", t.Summary);
                Assert.Equal(1, t.Diagnostics![Source.Dictation].MtFailed);
            }
            else
            {
                Assert.Empty(errors);
                Assert.Single(shown);
                Assert.Equal("Wait", Assert.Single(clipboard.Writes));
                Assert.Single(entries, e => e.Code == "message.ready" && e.Matches("request=3"));
                Assert.Single(entries, e => e.Code == "translation.start" && e.Matches("request=3") && e.Matches("queueMs=0"));
                Assert.Contains("httpSent=3", t.ModelSummary);
                await t.DictateAsync(Spoken(), presses.Begin());
                Assert.Equal(2, mt);
                Assert.Single(writer.Recent(), e => e.Code == "message.ready" && e.Matches("route=cache") && e.Matches("request=3"));
            }
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("503")]
    [InlineData("network")]
    public async Task IncomingTranslationsNeverRetry(string mode)
    {
        int mt = 0;
        using var http = new HttpClient(new Fake((_, root, _) =>
        {
            if (root.TryGetProperty("data", out _)) return Task.FromResult(Transcript("voice example"));
            mt++;
            return Task.FromResult(mode switch
            {
                "empty" => Translated(""),
                "503" => new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable),
                _ => throw new HttpRequestException("private-body")
            });
        }));
        var t = new Translator(new("demo", client: http), _ => { }, _ => { }, default)
            { Plan = PhraseFixtures.CloudOnlyPlan() };
        await t.ChatAsync(new("Team", "P", "chat example"), 1);
        Assert.Equal(1, mt);
        await t.VoiceAsync(Spoken());
        Assert.Equal(2, mt);
    }
}
