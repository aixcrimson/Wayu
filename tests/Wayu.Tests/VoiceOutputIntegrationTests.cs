using System.Net.Http;

namespace Wayu.Tests;

public partial class VoiceTests
{
    public class VoiceOutputIntegrationTests
    {
        static VoiceDelivery GameDelivery(Options options, IPttKeyHolder holder, VoiceOutputPlayer player) =>
            new(new AudioSelections(new(GameDeviceKind.SarRx), new(GameDeviceKind.SarTx), "mic", "ear",
                EnglishDeliveryTarget.Game, "ear", 60), player, player, () => VoiceBranchState.Unavailable,
                () => VoiceBranchState.Ready, holder, options);

        [Theory]
        [InlineData(false,0,false,"C--")]
        [InlineData(true,0,false,"V--")]
        [InlineData(true,6,false,"CV-")]
        [InlineData(true,'T',false,"C-V")]
        [InlineData(true,6,true,"CV-")]
        [InlineData(true,0,true,"V--")]
        public void DistinctKeysLatchActions(bool voice,int v,bool japan,string expected)
        {
            var config=Options.Decode("""{"DirectSendEnabled":true,"DirectSendKey":6}""") with{DictationEnabled=true,VoiceOutputEnabled=voice,VoiceOutputKey=v,JapanMode=japan};
            var slots=SideButtonListener.Slots(config);Assert.NotNull(slots.Mouse4);
            Assert.Equal(v==6,slots.Mouse5!=null);
            int held=0;var keys=new MicrophoneKeys(config,k=>k==held,slots.Mouse4,voiceSide:slots.Mouse5);
            string actual="";
            foreach(var key in new[]{5,6,(int)'T'}){
                held=0;Assert.Null(keys.Next());held=key;
                actual+=keys.Next()==null?"-":keys.VoiceOutput?"V":"C";
            }
            Assert.Equal(expected,actual);
        }
        [Fact]
        public void CacheUsesEffectivePlaybackSpeedWithoutChangingPreference()
        {
            var o = new Options { VoiceOutputBackend = VoiceTtsBackends.DeepSeek };
            var p = new VoicePlaybackParams(115, 95, 80);
            Assert.Equal(100, VoiceSynthesisCache.KeyFor(o, "test", p).SpeedPercent);
            o.VoiceOutputBackend = VoiceTtsBackends.Local;
            Assert.Equal(115, VoiceSynthesisCache.KeyFor(o, "test", p).SpeedPercent);
            Assert.NotEqual(VoiceSynthesisCache.KeyFor(o, "test", p),
                VoiceSynthesisCache.KeyFor(o, "test", p with { SpeedPercent = 125 }));
        }

        sealed class Speech : ISpeechSynthesizer
        {
            public bool IsCloud => true;
            internal Action<int>? OnSpeed;
            internal bool Fail;
            internal int Calls;
            public void Dispose() { }
            public ValueTask<SynthesizedAudio> SynthesizeAsync(string text, SpeechSynthesisOptions options, CancellationToken token)
            {
                Calls++;
                OnSpeed?.Invoke(options.SpeedPercent);
                if (Fail) throw new InvalidOperationException();
                return new(new SynthesizedAudio([1], 24000));
            }
        }

        [Theory]
        [InlineData(EnglishDeliveryTarget.Both,true,1,1,1)]
        [InlineData(EnglishDeliveryTarget.Both,false,1,1,0)]
        [InlineData(EnglishDeliveryTarget.Game,false,0,0,0)]
        [InlineData(EnglishDeliveryTarget.Earphones,false,1,1,0)]
        public async Task OneReplyOneSynthesisWithIndependentDelivery(EnglishDeliveryTarget destination,bool gameReady,int synths,int locals,int games)
        {
            var clipboard=new MemoryClipboard();
            using var presses=new DictationPresses(clipboard,default);
            var speech=new Speech();
            var config=new Options{DictationEnabled=true,VoiceOutputEnabled=true,TeamVoiceEnabled=true};
            List<Message> messages=[];List<VoiceOutputResult> results=[];
            int localCalls=0,gameCalls=0;
            using var http=new HttpClient(new Fake((_,_,_)=>Task.FromResult(Transcript("甲"))));
            var selection=new AudioSelections(new(GameDeviceKind.SarRx),new(GameDeviceKind.SarTx),"mic","other-ear",destination,"tts-ear",60);
            var local=new VoiceOutputPlayer((r,id,_,_,_)=>{Assert.Equal("tts-ear",id);Assert.Equal(.75f,r.OutputGain);Assert.Null(r.MonitorDeviceId);
                Assert.NotEmpty(messages);Interlocked.Increment(ref localCalls);return Task.CompletedTask;});
            var game=new VoiceOutputPlayer((r,id,_,_,_)=>{Assert.Equal(SarVoicePlayer.Target,id);Assert.Equal(.85f,r.OutputGain);Assert.Null(r.MonitorDeviceId);
                Assert.NotEmpty(messages);Interlocked.Increment(ref gameCalls);return Task.CompletedTask;});
            var session=new LiveSession(config,new("test",client:http),messages.Add,_=>{},Assert.Fail,default,
                PhraseFixtures.Pack(["中译英","甲","alpha."]))
            {
                ReplySynthesizer=speech,VoiceCache=new(),
                Delivery=new(selection,local,game,()=>VoiceBranchState.Ready,
                    ()=>gameReady?VoiceBranchState.Ready:VoiceBranchState.Waiting,null,config),
                ReplyVoiceFinished=(_,r)=>results.Add(r)
            };
            session.Playback = new(115, 85, 75);
            int speed = 0;
            speech.OnSpeed = value => { speed = value; session.Playback = new(120, 50, 40); };
            var req=presses.Begin(voiceOutput:true,voiceOutputToken:session.VoiceOutputToken);
            await session.TranslateReplyAsync(Spoken(),req);
            if (synths > 0) Assert.Equal(115, speed);
            Assert.Equal(synths,speech.Calls);
            Assert.Equal((locals,games),(localCalls,gameCalls));
            Assert.Single(clipboard.Writes);Assert.Single(messages);Assert.Single(results);
            if(destination==EnglishDeliveryTarget.Both&&!gameReady)Assert.Equal(VoiceOutputResult.LocalPlayedGameUnavailable,results[0]);
            if(destination==EnglishDeliveryTarget.Game&&!gameReady)Assert.Equal(VoiceOutputResult.GameWaiting,results[0]);
        }

        [Theory]
        [InlineData("changed")]
        [InlineData("busy")]
        [InlineData("command")]
        [InlineData("cache")]
        [InlineData("legacy")]
        [InlineData("japan")]
        [InlineData("interrupt")]
        [InlineData("disable")]
        [InlineData("before")]
        [InlineData("fail")]
        [InlineData("cloud-fail")]
        [InlineData("original")]
        public async Task ReplyPipeline(string mode)
        {
            var clipboard = new MemoryClipboard { Busy = mode == "busy" ? 5 : 0 };
            using var presses = new DictationPresses(clipboard, default);
            var speech = new Speech();
            var o = Options.Decode("""{"DirectSendEnabled":true,"DirectSendKey":82}""") with { DictationEnabled = true, VoiceOutputEnabled = true, GameVoiceKey='V', JapanMode = mode == "japan" };
            if (mode == "cloud-fail") { speech.Fail = true; o.VoiceOutputBackend = VoiceTtsBackends.Silicon; }
            var pack = PhraseFixtures.Pack(["中译英", "甲", "alpha."], ["中译日", "甲", "テスト。"]);
            List<string> trace = [], warnings = [];
            List<VoiceOutputResult> results = [];
            List<Message> messages = [];
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            LiveSession session = null!;
            using var http = new HttpClient(new Fake((_, root, _) =>
            {
                Assert.True(root.TryGetProperty("data_len", out _));
                if (mode == "before") session.VoiceOutputEnabled = false;
                return Task.FromResult(Transcript(mode switch { "command" => "/ff", "original" => "117", _ => "甲" }));
            }));
            session = new(o, new("test", client: http), messages.Add, _ => { }, Assert.Fail, default, pack)
            {
                ReplySynthesizer = speech, VoiceCache = new(),
                Delivery = GameDelivery(o, new PttKeyHolder(keys => { trace.Add(keys[0].Flags == 0 ? "down" : "up"); return 1; },
                    _ => 1, (_, _) => Task.CompletedTask), new VoiceOutputPlayer((_, id, _, _, ct) =>
                {
                    Assert.Equal(SarVoicePlayer.Target, id);
                    trace.Add("play");
                    started.TrySetResult();
                    if (mode == "fail") throw new InvalidOperationException();
                    return mode is "disable" or "interrupt" ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask;
                })),
                ReplyVoiceFinished = (_, result) => results.Add(result)
            };
            session.Translator.TransientWarning = warnings.Add;
            Task Run()
            {
                var request = presses.Begin(0, true, session.VoiceOutputToken);
                if (mode == "changed") clipboard.Sequence++;
                return session.TranslateReplyAsync(Spoken(), request);
            }
            var task = Run();
            if (mode is "disable" or "interrupt")
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(4));
                if (mode == "disable") session.VoiceOutputEnabled = false;
                else presses.Begin();
                Assert.Equal("up", trace.Last());
            }
            await task.WaitAsync(TimeSpan.FromSeconds(4));
            var message = Assert.Single(messages);
            Assert.Equal(mode is not ("command" or "before"), message.ExpectsVoiceOutput);
            if (mode is "before" or "command")
            {
                Assert.Empty(trace);
                if (mode == "command") Assert.Equal(VoiceOutputResult.SkippedCommand, Assert.Single(results));
                else Assert.Single(clipboard.Writes);
                Assert.Equal(0, speech.Calls);
                return;
            }
            if (mode == "japan")
            {
                Assert.True(message.JapaneseOutput);
                Assert.Equal("テスト", message.Translation);
            }
            if (mode is "changed" or "busy") Assert.Empty(clipboard.Writes);
            else Assert.Single(clipboard.Writes);
            if (mode == "cloud-fail") Assert.Empty(trace);
            else Assert.Equal(["down", "play", "up"], trace);
            if (mode == "cache")
            {
                await Run();
                Assert.Equal(2, results.Count);
                Assert.Equal(3, session.Translator.Stats.Calls);
                Assert.Equal(1, session.Translator.CloudRequests);
            }
            Assert.Equal(1, speech.Calls);
            if (mode == "cloud-fail")
            {
                Assert.Equal($"{VoiceTtsBackends.Name(o.VoiceOutputBackend)}语音合成失败，请检查配置和网络。", Assert.Single(warnings));
                return;
            }
            if (mode == "interrupt") Assert.Empty(results);
            else Assert.Equal(mode switch { "fail" => VoiceOutputResult.Failed, "disable" => VoiceOutputResult.Canceled,
                _ => VoiceOutputResult.GamePlayed }, results.Last());
            Assert.Empty(warnings); // Delivery reports playback failures through ReplyVoiceFinished.
        }
        [Theory]
        [InlineData("legacy")]
        [InlineData("stop")]
        [InlineData("new_press")]
        [InlineData("cache")]
        [InlineData("japan")]
        public async Task StreamReplyPipelineDoesNotChangeTextOrRepeatRequests(string mode)
        {
            using var presses=new DictationPresses(new MemoryClipboard(),default);
            var o=Options.Decode("""{"DirectSendEnabled":true,"DirectSendKey":82}""") with{DictationEnabled=true,VoiceOutputEnabled=true,GameVoiceKey='V',JapanMode=mode=="japan"};
            var pack=PhraseFixtures.Pack(["中译英","甲","alpha."],["中译日","甲","テスト。"]);
            string? lastBody = null;
            var handler=new BailianTtsSynthesizerTests.Handler(req=>{lastBody=req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();return BailianTtsSynthesizerTests.StreamResponse();});
            using var ttsClient=new HttpClient(handler);
            using var synth=new BailianTtsSynthesizer(new(BailianTtsEndpoint.DefaultProfile() with {Workspace="llm-test"}),"mock-key",ttsClient);
            using var asr=new HttpClient(new Fake((_,_,_)=>Task.FromResult(Transcript("甲"))));
            var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var trace=new System.Collections.Concurrent.ConcurrentQueue<string>();
            List<Message> messages=[];List<VoiceOutputResult> results=[];
            var session=new LiveSession(o,new("test",client:asr),messages.Add,_=>{},Assert.Fail,default,pack)
            {
                StreamingVoice=true,ReplySynthesizer=synth,VoiceCache=new(),
                Delivery = GameDelivery(o, new PttKeyHolder(keys=>{trace.Enqueue(keys[0].Flags==0?"down":"up");return 1;},_=>1,(_,_)=>Task.CompletedTask), new VoiceOutputPlayer(async(r,id,g,m,ct)=>{
                    Assert.Equal(SarVoicePlayer.Target, id);
                    if(r.Stream!=null)await StreamingVoiceTests.Consume(r,m,ct,async(reader,token)=>{
                        var a=new float[1000];Assert.True(reader.Read(a)>0);trace.Enqueue("stream");started.TrySetResult();
                        if(mode=="stop"||mode=="new_press")await Task.Delay(Timeout.Infinite,token);
                        while(reader.Read(a)>0){}
                    });
                    else trace.Enqueue("cached");
                })),
                ReplyVoiceFinished=(_,result)=>results.Add(result)
            };
            Task Run()=>session.TranslateReplyAsync(Spoken(),presses.Begin(0,true,session.VoiceOutputToken));
            var work=Run();
            if(mode=="stop"||mode=="new_press"){
                await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
                if(mode=="stop")session.VoiceOutputEnabled=false;else presses.Begin();
            }
            await work.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Single(messages);
            Assert.Equal(1,handler.Calls);
            if (mode == "japan")
            {
                using var doc = System.Text.Json.JsonDocument.Parse(lastBody!);
                var input = doc.RootElement.GetProperty("input");
                Assert.Equal("ja", input.GetProperty("language_hints")[0].GetString());
                Assert.Equal("テスト", input.GetProperty("text").GetString());
            }
            Assert.Equal(["down", "stream", "up"], trace);
            Assert.DoesNotContain("send",trace);
            if(mode=="cache"){await Run().WaitAsync(TimeSpan.FromSeconds(4));Assert.Equal(1,handler.Calls);Assert.Contains("cached",trace);}
            if(mode=="new_press")Assert.Empty(results);
            else Assert.Equal(mode=="stop"?VoiceOutputResult.Canceled:VoiceOutputResult.GamePlayed,results.Last());
        }

    }
}
