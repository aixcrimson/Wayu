using System.Net;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Wayu.Tests;

public partial class VoiceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AudioLanesReleaseDetectorsAfterCaptureOrFailedSetup(bool failSecond)
    {
        var detectors = new List<Marker>();
        int started = 0;
        var session = new LiveSession(new Options
            { TextEnabled = false, TeamVoiceEnabled = true, DictationEnabled = true },
            new ModelServices(""), _ => Assert.Fail(), _ => { }, _ => { }, CancellationToken.None, PhraseFixtures.CloudOnlyPack)
        {
            CreateDetector = _ =>
            {
                if (failSecond && detectors.Count == 1) throw new InvalidOperationException("synthetic");
                var marker = new Marker();
                detectors.Add(marker);
                return marker;
            },
            RunAudio = async (_, token) =>
            {
                var marker = detectors[started++];
                if (started == 2)
                {
                    try { await Task.Delay(Timeout.Infinite, token); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                }
                Assert.Equal(0, marker.Disposals);
            }
        };
        if (failSecond) await Assert.ThrowsAsync<InvalidOperationException>(() => session.RunAsync());
        else await session.RunAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(failSecond ? 0 : 2, started);
        Assert.Equal(failSecond ? 1 : 2, detectors.Count);
        Assert.All(detectors, marker => Assert.Equal(1, marker.Disposals));
    }

    // The stub maps synthetic frame markers to the boundary probability. No recording devices.
    sealed class Marker : IVoiceDetector
    {
        public int Disposals { get; private set; }
        public void Dispose() => Disposals++;
        public int Calls { get; private set; }
        public int Resets { get; private set; }
        public float Probability(ReadOnlySpan<short> frame)
        {
            Assert.Equal(512, frame.Length);
            Calls++;
            return frame[0] == 2100 ? .5f : .49f;
        }
        public void Reset() => Resets++;
    }

    static short[] Sound(int ms, short amplitude = 2100) => Enumerable.Repeat(amplitude, ms * 16).ToArray();

    [Fact]
    public void AudioExistsOnlyInsideGateAndTailSentOnce()
    {
        List<Clip> clips = [];
        var gate = new Utterances(new Marker(), clips.Add);
        for (int i = 0; i < 20; i++) gate.Feed(Sound(120), 200 * i);
        Assert.Empty(clips);
        gate.Gate(true);
        gate.Feed(Sound(92), 4100);
        gate.Gate(true); // overlapping speakers
        gate.Feed(Sound(53), 4153);
        gate.Gate(false);
        gate.Feed(Sound(50, 6000), 4203);
        gate.Gate(false);
        var clip = Assert.Single(clips);
        Assert.Equal(145, clip.DurationMs);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(clip.Wav, 0, 4));
        Assert.Equal(16000, BitConverter.ToInt32(clip.Wav, 24));
        Assert.Equal(clip.Wav.Length - 44, BitConverter.ToInt32(clip.Wav, 40));
        Assert.Equal((short)2100, BitConverter.ToInt16(clip.Wav, clip.Wav.Length - 2));
    }

    [Fact]
    public void NaturalPausesSplitWithoutReleasing()
    {
        List<Clip> clips = [];
        var gate = new Utterances(new Marker(), clips.Add);
        gate.Gate(true);
        gate.Feed(Sound(192), 292);
        gate.Feed(Sound(384, 0), 676);
        Assert.Empty(clips);
        gate.Feed(Sound(32, 0), 708);
        Assert.Single(clips);
        Assert.True(gate.Open);
        gate.Feed(Sound(80), 788);
        gate.Gate(false);
        Assert.Equal(2, clips.Count);
        Assert.Equal(100, clips[0].Start);
        Assert.Equal(292, clips[0].LastSound);
        Assert.Equal(252, clips[0].DurationMs);
        Assert.Equal(new SegmentBoundary(SegmentEnd.Silence, 0, 60, 356), clips[0].Boundary);
        Assert.Equal(80, clips[1].DurationMs);
        Assert.Equal(SegmentEnd.Released, clips[1].Boundary.End);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NewWordCanStartInTheTrimmedTailButCannotCrossAReset(bool reset)
    {
        List<Clip> clips = [];
        var gate = new Utterances(new Marker(), clips.Add);
        gate.Gate(true);
        gate.Feed(Sound(96), 96);
        gate.Feed(Sound(352, 0), 448);
        gate.Feed(Sound(64, 500), 512);
        Assert.Equal(156, Assert.Single(clips).DurationMs);
        if (reset) { gate.Discard(); gate.Gate(true); }
        gate.Feed(Sound(96), 608);
        gate.Gate(false);
        Assert.Equal(2, clips.Count);
        Assert.Equal(reset ? 512 : 448, clips[1].Start);
        Assert.Equal(reset ? 0 : 64, clips[1].Boundary.PreRollMs);
        short[] expected = reset ? Sound(96) : [.. Sound(64, 500), .. Sound(96)];
        Assert.Equal(Clip.EncodeWave(expected), clips[1].Wav);
    }

    sealed class LingeringVoice : IVoiceDetector
    {
        public void Dispose() { }
        public float Probability(ReadOnlySpan<short> frame) => .99f;
        public void Reset() { }
    }

    [Fact]
    public void VoiceScoreAfterLimitCannotSubmitDigitalSilence()
    {
        List<Clip> clips = [];
        var gate = new Utterances(new LingeringVoice(), clips.Add);
        gate.Gate(true);
        gate.Feed(Sound(5984), 5984);
        gate.Feed(Sound(64, 0), 6048);
        gate.CheckPause(6464);
        Assert.Equal(5984, Assert.Single(clips).DurationMs);
    }

    [Fact]
    public void SilenceAndCancellationProduceNothing()
    {
        List<Clip> clips = [];
        var gate = new Utterances(new Marker(), clips.Add);
        gate.Gate(true);
        gate.Feed(Sound(700, 10), 700);
        gate.Feed(Sound(80), 780);
        gate.Discard();
        gate.Gate(false);
        Assert.Empty(clips);
    }

    [Fact]
    public void LegacyVoiceConsentAndScreenCalibrationCannotOpenCable()
    {
        var old = JsonSerializer.Deserialize<Options>("""{"VoiceEnabled":true,"Output":"mix","Self":"test","Cards":{},"ScreenW":1280,"ScreenH":720}""")!;
        Assert.False(old.TeamVoiceEnabled);
        Assert.Empty(old.TeamInput);
        Assert.False(old.NeedsMicrophone);
        Assert.True(old.SizeMatches(1920, 1080));
        var config = old with { TeamInput = "cable", TeamVoiceEnabled = true, TextEnabled = false };
        var json = JsonSerializer.Serialize(config);
        Assert.DoesNotContain("Cards", json);
        Assert.DoesNotContain("\"Self\"", json);
        Assert.Equal(config, JsonSerializer.Deserialize<Options>(json));
        config.Apply(new Region(1, 1, 500, 200), 1280, 720);
        Assert.False(config.SizeMatches(1920, 1080));
        var session = new LiveSession(config, new(""), _ => { }, _ => { }, Assert.Fail, default, PhraseFixtures.CloudOnlyPack);
        Assert.True(session.ReadsVoice);
        Assert.False(session.ReadsChat);
    }

    [Fact]
    public void SavedCableAndTalkKeyDoNotEnablePersonalVoiceOnUpgrade()
    {
        var saved = JsonSerializer.Deserialize<Options>(
            """{"CableVoiceEnabled":true,"SelfVoiceEnabled":true,"PushToTalk":86,"TeamInput":"cable","Microphone":"mic","DictationEnabled":true}""")!;
        Assert.True(saved.TeamVoiceEnabled);
        Assert.True(saved.DictationEnabled);
        Assert.Equal("mic", saved.Microphone);
        Assert.Equal(TalkKey.Mouse4, saved.DictationKey);
        string json = JsonSerializer.Serialize(saved);
        Assert.DoesNotContain("SelfVoiceEnabled", json);
        Assert.DoesNotContain("PushToTalk", json);
        Assert.Equal(saved, JsonSerializer.Deserialize<Options>(json));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyTalkKeyCanBeReusedForExplicitDictation(bool japan)
    {
        var settings = JsonSerializer.Deserialize<Options>(
            """{"SelfVoiceEnabled":true,"PushToTalk":86,"DictationEnabled":true,"DictationKey":86,"Microphone":"mic"}""")!;
        settings.JapanMode = japan;
        bool down = false;
        var keys = new MicrophoneKeys(settings, key => key == 'V' && down);
        Assert.Null(keys.Next());
        down = true;
        Assert.Equal(Source.Dictation, keys.Next());
        down = false;
        Assert.Equal(Permit.Released, keys.Check());
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void LegacySelfVoiceDoesNotAffectCableOrDictation(bool team, bool self, bool dictation)
    {
        var mic = new AudioChoice("mic", "test");
        const string cableId = "cable";
        var legacy = JsonSerializer.Serialize(new { SelfVoiceEnabled = self, PushToTalk = 86 });
        var options = JsonSerializer.Deserialize<Options>(legacy)! with
        {
            TextEnabled = false, TeamVoiceEnabled = team, DictationEnabled = dictation,
            Microphone = mic.Id, TeamInput = cableId
        };
        var live = new LiveSession(options, new(""), _ => Assert.Fail(), _ => { }, Assert.Fail, default, PhraseFixtures.CloudOnlyPack);
        Assert.Equal(team, live.ReadsTeam);
        Assert.Equal(dictation, live.ReadsMicrophone);
        Assert.Equal(team || dictation, live.ReadsVoice);
        Assert.False(live.ReadsChat);
        int down = 0;
        var keys = new MicrophoneKeys(options, key => down == key);
        Assert.Null(keys.Next());
        down = 'V';
        Assert.Null(keys.Next());
        down = 0;
        Assert.Null(keys.Next());
        down = TalkKey.Mouse4;
        Assert.Equal(dictation ? Source.Dictation : (Source?)null, keys.Next());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task VoiceSessionRunsWithoutPixelsWhenOcrIsDisabledOrUnavailable(bool team, bool dictation)
    {
        foreach (var text in new[] { false, true })
        {
            using var stop = new CancellationTokenSource();
            int ocr = 0, warnings = 0, polls = 0;
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var session = new LiveSession(new Options
                { TextEnabled = text, TeamVoiceEnabled = team, DictationEnabled = dictation },
                new ModelServices(""), _ => Assert.Fail(), _ => { }, _ => warnings++, stop.Token, PhraseFixtures.CloudOnlyPack)
            {
                CreateOcr = () => { ocr++; throw new InvalidOperationException(); },
                RunAudio = (_, token) => { polls++; waiting.TrySetResult(); return Task.Delay(Timeout.Infinite, token); },
                OpenCapture = (_, _) => throw new InvalidOperationException("Capture should not be opened"),
                FindScreen = _ => throw new InvalidOperationException("Screen should not be queried")
            };
            var worker = session.RunAsync();
            try { await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3)); }
            finally { stop.Cancel(); }
            try { await worker; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Assert.Equal(text ? 1 : 0, ocr);
            Assert.Equal(ocr, warnings);
            Assert.True(polls > 0);
            Assert.Equal(0, session.Scans);
            Assert.Equal(0, session.Translator.Stats.Calls);
        }
    }

    [Fact]
    public void PreRollIsBoundedAndFalseStartsAreNotSent()
    {
        List<Clip> clips = [];
        var gate = new Utterances(new Marker(), clips.Add);
        gate.Gate(true);
        gate.Feed(Sound(32), 32);
        gate.Feed(Sound(32, 20), 64);
        gate.Feed(Sound(32), 96);
        gate.Gate(false);
        Assert.Empty(clips);
        gate.Gate(true);
        gate.Feed(Sound(512, 9000), 700);
        gate.Feed(Sound(320, 45), 1020);
        gate.Feed(Sound(64), 1084);
        gate.Gate(false);
        var clip = Assert.Single(clips);
        Assert.Equal(700, clip.Start);
        Assert.Equal(384, clip.DurationMs);
        Assert.Equal(320, clip.Boundary.PreRollMs);
        Assert.Equal(1084, clip.LastSound);
        Assert.Equal(45, BitConverter.ToInt16(clip.Wav, 44));
        Assert.Equal(2100, BitConverter.ToInt16(clip.Wav, 44 + 320 * 32));
    }

    [Fact]
    public void LongInputIsBoundedAndPacketGapsSeparateSentences()
    {
        List<Clip> clips = [];
        var gate = new Utterances(new Marker(), clips.Add);
        gate.Gate(true);
        gate.Feed(Sound(6400), 6400);
        gate.Feed(Sound(100), 7200);
        gate.Gate(false);
        Assert.Equal(new[] { 5984, 416, 100 }, clips.Select(c => c.DurationMs));
        Assert.Equal(new[] { SegmentEnd.Limit, SegmentEnd.NoPackets, SegmentEnd.Released },
            clips.Select(c => c.Boundary.End));
        Assert.Equal(7100, clips[^1].Start);
    }

    [Theory]
    [InlineData(128, 68, 0)]
    [InlineData(384, 320, 4)]
    public void LimitSharesThePauseWithoutOverlappingOrRescoring(int pause, int leading, int trimmed)
    {
        List<Clip> clips = [];
        var marker = new Marker();
        var gate = new Utterances(marker, clips.Add);
        gate.Gate(true);
        short[] samples = [.. Sound(5312), .. Sound(pause, 7), .. Sound(5984 - 5312 - pause)];
        gate.Feed(samples, 5984);
        var first = Assert.Single(clips);
        Assert.Equal(5312, first.LastSound);
        Assert.Equal(new SegmentBoundary(SegmentEnd.Limit, 0, 60, trimmed), first.Boundary);
        Assert.Equal(Clip.EncodeWave(samples.AsSpan(0, 5372 * 16)), first.Wav);
        Assert.Equal(0, marker.Resets);
        gate.Gate(false);
        Assert.Equal(2, clips.Count);
        Assert.Equal(5372 + trimmed, clips[1].Start);
        Assert.Equal(5984, clips[1].LastSound);
        Assert.Equal(new SegmentBoundary(SegmentEnd.Released, leading, 0, 0), clips[1].Boundary);
        Assert.Equal(Clip.EncodeWave(samples.AsSpan((5372 + trimmed) * 16)), clips[1].Wav);
        Assert.Equal(187, marker.Calls);
    }

    [Fact]
    public void LimitPrefersTheLatestLongestRecentPauseAndKeepsSubsequentCutsBounded()
    {
        List<Clip> clips = [];
        var gate = new Utterances(new Marker(), clips.Add);
        gate.Gate(true);
        short[] samples = [
            .. Sound(4096), .. Sound(384, 0), .. Sound(512), // Outside the last second.
            .. Sound(160, 0), .. Sound(160), .. Sound(160, 0), .. Sound(128), .. Sound(128, 0),
            .. Sound(12700)
        ];
        for (int i = 1; i < samples.Length; i += 512) samples[i] = (short)i;
        gate.Feed(samples, samples.Length / 16);
        gate.Gate(false);
        Assert.Equal(5312, clips[0].LastSound);
        Assert.Equal(100, clips[1].Boundary.PreRollMs);
        Assert.All(clips, clip => Assert.InRange(clip.DurationMs, 1, 5984));
        var pcm = clips.SelectMany(c => c.Wav.Skip(44)).ToArray();
        Assert.True(MemoryMarshal.AsBytes(samples.AsSpan()).SequenceEqual(pcm));
    }

    [Theory]
    [InlineData(32)]
    [InlineData(17)]
    public void HardLimitKeepsEvenOneFinalVoicedFrame(int remaining)
    {
        List<Clip> clips = [];
        var marker = new Marker();
        var gate = new Utterances(marker, clips.Add);
        gate.Gate(true);
        gate.Feed(Sound(5984 + remaining), 5984 + remaining);
        Assert.Equal(5984, Assert.Single(clips).DurationMs);
        Assert.Equal(0, marker.Resets);
        gate.CheckPause(5984 + remaining + 416);
        Assert.Equal(2, clips.Count);
        Assert.Equal(5984, clips[1].Start);
        Assert.Equal(remaining, clips[1].DurationMs);
        Assert.Equal(188, marker.Calls);
        Assert.Equal(1, marker.Resets);
    }

    [Theory]
    [InlineData("silence")]
    [InlineData("no_packets")]
    [InlineData("discard")]
    public void HardLimitNeverSendsSilenceAndFreshSpeechStillNeedsConfirmation(string end)
    {
        List<Clip> clips = [];
        var gate = new Utterances(new Marker(), clips.Add);
        gate.Gate(true);
        gate.Feed(Sound(5984), 5984);
        Assert.False(gate.HasSpeech);
        if (end == "silence") gate.Feed(Sound(416, 0), 6400);
        else if (end == "no_packets") gate.CheckPause(6400);
        else { gate.Discard(); gate.Gate(true); }
        gate.Feed(Sound(32), 6432);
        gate.Gate(false);
        Assert.Equal(5984, Assert.Single(clips).DurationMs);
    }

    [Fact]
    public void OverlappingInputsDiscardOnCancellationButFlushKeyUpOnlyOnce()
    {
        List<Clip> team = [], own = [];
        var remote = Permit.Capture;
        var key = Permit.Capture;
        var a = new VoiceGate(new Marker(), team.Add, () => remote);
        var b = new VoiceGate(new Marker(), own.Add, () => key);
        var bytes = MemoryMarshal.AsBytes(Sound(91).AsSpan());
        a.Samples(bytes, 0, 0, 0);
        b.Samples(bytes, 0, 0, 0);
        remote = Permit.Invalid;
        key = Permit.Released;
        a.Samples(bytes, 0, 0, 0);
        b.Samples(bytes, 0, 0, 0);
        remote = key = Permit.Capture;
        Assert.False(a.Poll());
        Assert.False(b.Poll());
        Assert.Empty(team);
        Assert.Equal(91, Assert.Single(own).DurationMs);
        Assert.Equal(new VoiceStats(1, 91, 0, 2, 0, 0, 1, Permit.Invalid), a.Stats);
        Assert.Equal(new VoiceStats(1, 91, 0, 3, 1, 0, 0, Permit.Released), b.Stats);
    }

    [Fact]
    public void DiscontinuityDropsOldSpeechAndSilentFlagIgnoresStaleBytes()
    {
        List<Clip> clips = [];
        var gate = new VoiceGate(new Marker(), clips.Add, () => Permit.Capture);
        var bytes = MemoryMarshal.AsBytes(Sound(96).AsSpan());
        gate.Samples(bytes, 0, 0, 0);
        gate.Samples(bytes, AudioClientBufferFlags.DataDiscontinuity | AudioClientBufferFlags.Silent, 0, 0);
        for (int i = 0; i < 4; i++) gate.Samples(bytes, AudioClientBufferFlags.Silent, 0, 0);
        Assert.Empty(clips);
        Assert.Equal("packets=6 receivedMs=576 silentMs=480 voicedFrames=3 segments=0 gaps=1 discarded=1", gate.Stats.Fields);
        gate.Samples(bytes, 0, 0, 0);
        gate.Discard();
        Assert.False(gate.Poll());
        Assert.Empty(clips);
        Assert.Equal(2, gate.Stats.Discarded);
    }

    [Fact]
    public void RealSileroHasIndependentStreamStateAndRejectsSyntheticNoise()
    {
        using var silero = new SileroModel();
        using var a = silero.CreateDetector();
        using var b = silero.CreateDetector();
        var silence = new short[512];
        float first = a.Probability(silence);
        Assert.InRange(first, 0, .49f);
        var noise = new short[16000];
        var random = new Random(1440);
        for (int i = 0; i < noise.Length; i++) noise[i] = (short)random.Next(-4000, 4001);
        var gate = new Utterances(a, _ => Assert.Fail("False trigger"));
        gate.Gate(true);
        gate.Feed(noise, 1000);
        Assert.Equal(first, b.Probability(silence), 5);
        gate.Feed(new short[16000], 2000);
        gate.Gate(false);
        Assert.Equal(first, a.Probability(silence), 5);
        for (int i = 0; i + 512 <= noise.Length; i += 512)
            Assert.Equal(a.Probability(noise.AsSpan(i, 512)), b.Probability(noise.AsSpan(i, 512)), 6);
        a.Dispose();
        a.Dispose();
        Assert.Throws<ObjectDisposedException>(() => a.Probability(silence));
    }

    [Fact]
    public void NoMoreAudioPacketsStillCompletesSentence()
    {
        List<Clip> clips = [];
        var gate = new Utterances(new Marker(), clips.Add);
        gate.Gate(true);
        gate.Feed(Sound(96), 196);
        gate.CheckPause(196 + Utterances.PauseMs - 1);
        Assert.Empty(clips);
        gate.CheckPause(196 + Utterances.PauseMs);
        var clip = Assert.Single(clips);
        Assert.Equal(SegmentEnd.NoPackets, clip.Boundary.End);
        Assert.Equal(96, clip.DurationMs);
        Assert.Equal(196, clip.LastSound);
    }

    [Theory]
    [InlineData(384, false)]
    [InlineData(300, false)]
    [InlineData(320, true)]
    public void SilenceAndMissingPacketsShareOneDeadline(int quiet, bool resumeBeforePoll)
    {
        List<Clip> clips = [];
        var gate = new Utterances(new Marker(), clips.Add);
        gate.Gate(true);
        gate.Feed(Sound(96), 96);
        gate.Feed(Sound(quiet, 0), 96 + quiet);
        gate.CheckPause(96 + 415);
        Assert.Empty(clips);
        if (!resumeBeforePoll) gate.CheckPause(96 + 416);
        gate.Feed(Sound(96), 96 + 416 + 96);
        gate.Gate(false);
        Assert.Equal(2, clips.Count);
        Assert.Equal(new SegmentBoundary(SegmentEnd.NoPackets, 0, 60, quiet - 60), clips[0].Boundary);
        Assert.Equal(156, clips[0].DurationMs);
        Assert.Equal(512, clips[1].Start);
        Assert.Equal(96, clips[1].DurationMs);
    }

    [Fact]
    public void PositivePartialFrameRestartsThePauseDeadlineAndSurvivesPacketRecovery()
    {
        List<Clip> clips = [];
        var gate = new Utterances(new Marker(), clips.Add);
        gate.Gate(true);
        gate.Feed(Sound(96), 96);
        gate.Feed(Sound(320, 0), 416);
        gate.Feed(Sound(16), 432);
        gate.CheckPause(512);
        gate.CheckPause(432 + 415);
        Assert.Empty(clips);
        gate.Feed(Sound(96), 432 + 415 + 96);
        gate.Gate(false);
        var clip = Assert.Single(clips);
        Assert.Equal(528, clip.DurationMs);
        Assert.Equal(432 + 415 + 96, clip.LastSound);
    }

    sealed class Fake(Func<HttpRequestMessage, JsonElement, CancellationToken, Task<HttpResponseMessage>> run) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            using var data = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(token));
            return await run(req, data.RootElement, token);
        }
    }
    static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
    };
    static HttpResponseMessage Translated(string zh) => Json(new { choices = new[] { new { message = new { content = zh } } } });
    static HttpResponseMessage Transcript(string words) => Json(new { output = new { text = words }, status = "completed" });

    [Fact]
    public async Task RequestContainsNoSpeakerOrImageAndCachePreservesBothEvents()
    {
        List<Message> messages = [];
        string sent = "";
        using var http = new HttpClient(new Fake((request, root, _) =>
        {
            sent = request.RequestUri!.ToString() + " " + root.GetProperty("messages")[0].GetProperty("content").GetString();
            return Task.FromResult(Translated("等我轉點"));
        }));
        var translator = new Translator(new ModelServices("demo", client: http), messages.Add, Assert.Fail, default) { Plan = PhraseFixtures.CloudOnlyPlan() };
        var row = Assert.Single(ChatParser.Parse(["(隊伍) 聖祈: wait for me to rotate"]));
        await translator.ChatAsync(row, 123);
        await translator.ChatAsync(row, 200);
        Assert.StartsWith("https://tokenhub.tencentmaas.com/v1/chat/completions", sent);
        Assert.Contains("wait for me to rotate", sent);
        Assert.DoesNotContain("聖祈", sent);
        Assert.DoesNotContain("隊伍", sent);
        Assert.DoesNotContain("image", sent);
        Assert.Equal(1, translator.Stats.Calls);
        Assert.Equal(2, messages.Count);
        Assert.NotEqual(messages[0].Id, messages[1].Id);
        Assert.All(messages, message => Assert.Equal("等我转点", message.Chinese));
    }

    [Fact]
    public async Task ChineseFiltersAreIndependentAndNeverHideATranslatedHalfOrItsOriginal()
    {
        var transcripts = new Queue<string>(["收到", "先别 peek", "A 120", "别 peek", "收到", "收到"]);
        int translations = 0;
        using var http = new HttpClient(new Fake((_, root, _) =>
        {
            if (root.TryGetProperty("data", out _)) return Task.FromResult(Transcript(transcripts.Dequeue()));
            translations++;
            return Task.FromResult(Translated("别探头"));
        }));
        List<Message> messages = [];
        var tx = new Translator(new("test", client: http), messages.Add, Assert.Fail, default) { Plan = PhraseFixtures.CloudOnlyPlan() };
        Task Chat(string body) => tx.ChatAsync(new("队伍", "测试", body), 1);
        foreach (var text in new[] { "收到", "先别 peek" })
        {
            await Chat(text);
            await tx.VoiceAsync(Spoken());
        }
        Assert.Empty(messages);
        Assert.Equal(0, translations);
        Assert.Contains("ignored=4", tx.Summary);
        // Numbers, pure symbols and bare site+number callouts stay visible even with Chinese filters enabled.
        await Chat("?");
        await Chat("120");
        await tx.VoiceAsync(Spoken());
        Assert.Equal(new[] { "?", "120", "A 120" }, messages.Select(m => m.Original));
        Assert.All(messages, m => Assert.True(m.OriginalOnly));
        Assert.Equal(0, translations);
        await Chat("别 peek");
        await tx.VoiceAsync(Spoken());
        Assert.Equal(1, translations); // Shared cache, two real subtitle events.
        Assert.Equal(new[] { Source.Chat, Source.Voice }, messages.Skip(3).Select(m => m.Source));
        Assert.All(messages.Skip(3), m =>
        {
            Assert.Equal("别探头", m.Translation);
            Assert.Equal("别 peek", new Caption(m, true).Secondary);
        });
        tx.Plan.ChatChineseFilter = false;
        await Chat("收到");
        await tx.VoiceAsync(Spoken());
        Assert.Equal(Source.Chat, Assert.Single(messages.Skip(5)).Source);
        tx.Plan.ChatChineseFilter = true;
        tx.Plan.TeamVoiceChineseFilter = false;
        await Chat("收到");
        await tx.VoiceAsync(Spoken());
        Assert.Equal(Source.Voice, Assert.Single(messages.Skip(6)).Source);
        Assert.All(messages.Skip(5), m => Assert.True(m.OriginalOnly));
        Assert.Empty(transcripts);
        Assert.Equal(1, translations);
    }

    [Fact]
    public async Task JapanVoiceFilterIncludesHalfJapaneseAndEnglishAndSkipsOnlyTheOriginal()
    {
        var transcripts = new Queue<string>(["收到", "我来 mid ね", "我来、ね"]);
        using var http = new HttpClient(new Fake((_, root, _) => Task.FromResult(
            root.TryGetProperty("data", out _) ? Transcript(transcripts.Dequeue()) : Translated("我来中路"))));
        List<Message> messages = [];
        var tx = new Translator(new("test", client: http), messages.Add, Assert.Fail, default)
            { Plan = PhraseFixtures.CloudOnlyPlan(new Options { JapanMode = true }) };
        await tx.VoiceAsync(Spoken());
        Assert.Empty(messages);
        await tx.VoiceAsync(Spoken());
        Assert.Equal("我来中路", Assert.Single(messages).Translation);
        tx.Plan.TeamVoiceChineseFilter = false;
        await tx.VoiceAsync(Spoken());
        Assert.True(messages[1].OriginalOnly);
        Assert.Equal(4, tx.Stats.Calls);
    }

    [Fact]
    public async Task TeamVoiceTranslatesAtLeastHalfEnglishAndShowsOtherTranscriptsOnceWhenUnfiltered()
    {
        string[] originals = ["中路两个", "先别走", "了解です", "120", "wait，先别走", "先別 peek"];
        string[] translated = ["別 peek", "別 peek yet", "Two mid!", "Don't rotate"];
        string[] words = [.. originals, .. translated, "", "……", "[BLANK_AUDIO]", "［背景音乐］", "<|nospeech|>"];
        List<Message> messages = [];
        int calls = 0;
        List<string> mtPrompts = [];
        var clips = new List<Clip>();
        var gate = new Utterances(new Marker(), clips.Add);
        gate.Gate(true); gate.Feed(Sound(271), 280); gate.Gate(false);
        var clip = Assert.Single(clips);
        using var http = new HttpClient(new Fake((req, root, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/chat/completions"))
            {
                mtPrompts.Add(root.GetProperty("messages")[0].GetProperty("content").GetString()!);
                return Task.FromResult(Translated($"模拟译文 {mtPrompts.Count}！"));
            }
            Assert.Equal("/v1/tenlai/asrproxy/hy/sentence_recognition", req.RequestUri!.AbsolutePath);
            Assert.Equal("hy-asr-3.0", root.GetProperty("model").GetString());
            Assert.Equal(1, root.GetProperty("source_type").GetInt32());
            Assert.Equal(clip.Wav.Length, root.GetProperty("data_len").GetInt32());
            Assert.Equal(clip.Wav, root.GetProperty("data").GetBytesFromBase64());
            return Task.FromResult(Transcript(words[calls++]));
        }));
        var plan = PhraseFixtures.CloudOnlyPlan(new Options { TeamVoiceChineseFilter = false });
        var t = new Translator(new ModelServices("demo", client: http), messages.Add, Assert.Fail, default) { Plan = plan };
        for (int i = 0; i < words.Length; i++) await t.VoiceAsync(clip);
        Assert.Equal(words.Length, calls);
        Assert.Equal(words.Length + translated.Length, t.Stats.Calls);
        Assert.Equal(translated.Select(text => plan.Compose(text, Source.Voice).Prompt), mtPrompts);
        string[] unchanged = ["中路两个", "先别走", "了解です", "120", "wait，先别走", "先别 peek"];
        Assert.Equal(unchanged.Concat(["模拟译文 1！", "模拟译文 2！", "模拟译文 3！", "模拟译文 4！"]), messages.Select(m => m.Chinese));
        Assert.Equal(unchanged.Concat(["别 peek", "别 peek yet", "Two mid!", "Don't rotate"]), messages.Select(m => m.Original));
        Assert.All(messages, m => Assert.Equal("队友", m.Speaker));
        Assert.All(messages.Take(originals.Length), m =>
        {
            Assert.True(m.OriginalOnly);
            Assert.Equal(m.Original, new Caption(m, true).Primary);
            Assert.Null(new Caption(m, true).Secondary);
            Assert.Equal(m.Original, new Caption(m, false).Primary);
        });
        Assert.All(messages.Skip(originals.Length), m =>
        {
            Assert.False(m.OriginalOnly);
            Assert.Equal(m.Original, new Caption(m, true).Secondary);
        });
        Assert.Equal(271 * words.Length, t.Stats.AudioMs);
    }

    [Fact]
    public async Task FailedRecognitionDoesNotPublishSubtitle()
    {
        var messages = new List<Message>();
        var warnings = new List<string>();
        using var http = new HttpClient(new Fake((req, _, _) =>
        {
            Assert.EndsWith("sentence_recognition", req.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
        }));
        var t = new Translator(new ModelServices("demo", client: http), messages.Add, warnings.Add, default) { Plan = PhraseFixtures.CloudOnlyPlan() };
        await t.VoiceAsync(new(1, 100, new byte[3244]));
        Assert.Empty(messages);
        Assert.Single(warnings);
        Assert.Equal(1, t.Stats.Calls);
    }

    [Fact]
    public async Task LateCloudResponseDoesNotBlockChatAndPauseCancelsDelivery()
    {
        using var stop = new CancellationTokenSource();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new Fake(async (_, _, _) =>
        {
            await release.Task;
            return Translated("迟到的消息");
        }));
        var messages = new List<Message>();
        var t = new Translator(new ModelServices("demo", client: http), messages.Add, Assert.Fail, stop.Token)
            { Plan = PhraseFixtures.CloudOnlyPlan(new Options { ChatChineseFilter = false }) };
        var first = t.ChatAsync(new("TEAM", "A", "please wait another minute"), 0);
        await t.ChatAsync(new("TEAM", "B", "等等"), 2);
        Assert.Equal("等等", Assert.Single(messages).Chinese);
        stop.Cancel(); release.SetResult(); await first;
        Assert.Single(messages);
    }

    [Fact]
    public async Task RateLimitDoesNotBlockLaterMessages()
    {
        int requests = 0;
        using var http = new HttpClient(new Fake((_, _, _) => Task.FromResult(++requests == 1
            ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) : Translated("模拟译文"))));
        List<Message> rows = []; List<string> warnings = [];
        var t = new Translator(new ModelServices("demo", client: http), rows.Add, warnings.Add, default) { Plan = PhraseFixtures.CloudOnlyPlan() };
        await t.ChatAsync(new("TEAM", "A", "come and meet me"), 0);
        await t.ChatAsync(new("TEAM", "A", "go B"), 1);
        Assert.Contains("限流", Assert.Single(warnings));
        Assert.Equal("模拟译文", Assert.Single(rows).Chinese);
        Assert.Equal(2, requests);
    }
}
