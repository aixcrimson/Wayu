using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace Wayu.Tests;

public class SiliconTtsCandidateTests
{
    sealed class SplitStream(byte[] data, bool broken = false) : MemoryStream(data)
    {
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (broken && Position >= 13) throw new IOException("synthetic disconnect");
            return base.ReadAsync(destination[..Math.Min(1, destination.Length)], ct);
        }
    }

    static ExternalCloudTtsSynthesizer NewSynth(HttpClient http) =>
        new(new ExternalVoiceEndpoint(ExternalVoiceEndpoint.DefaultProfile(ExternalVoiceEndpoint.SiliconId)),"test-key",http);

    static HttpResponseMessage Response(byte[] bytes, string type = "application/octet-stream",
        long? length = null, bool chunked = true, bool broken = false)
    {
        var r = new HttpResponseMessage(HttpStatusCode.OK) {
            Version=HttpVersion.Version11, Content=new StreamContent(new SplitStream(bytes, broken)) };
        r.Content.Headers.ContentType = new(type);
        if(length.HasValue) r.Content.Headers.ContentLength=length;
        if(chunked) r.Headers.TransferEncodingChunked=true;
        return r;
    }

    [Theory]
    [InlineData(110)]
    [InlineData(120)]
    public async Task SplitPcmUsesOnlyTrustedEndpointAndOnePost(int speed)
    {
        byte[] expected=WaveTtsPayloadTests.Pcm(32726);
        // A legal signed sample can resemble the two-byte MPEG sync prefix.
        expected[0]=0xff;expected[1]=0xff;
        using var handler = new BailianTtsSynthesizerTests.Handler(request => {
            Assert.Equal(HttpMethod.Post,request.Method);
            Assert.Equal("https://api.siliconflow.cn/v1/audio/speech",request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.Equal("test-key", request.Headers.Authorization.Parameter);
            using var doc=JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var body=doc.RootElement;
            Assert.Equal("FunAudioLLM/CosyVoice2-0.5B",body.GetProperty("model").GetString());
            Assert.Equal("FunAudioLLM/CosyVoice2-0.5B:alex",body.GetProperty("voice").GetString());
            Assert.Equal("pcm",body.GetProperty("response_format").GetString());
            Assert.Equal(24000,body.GetProperty("sample_rate").GetInt32());
            Assert.Equal(speed / 100d,body.GetProperty("speed").GetDouble(),3);
            Assert.True(body.GetProperty("stream").GetBoolean());
            Assert.Equal("Two mid",body.GetProperty("input").GetString());
            return Response(expected);
        });
        using var http=new HttpClient(handler);
        using var synth=NewSynth(http);
        List<byte> seen=[];
        var completion=await synth.ProduceAsync("Two mid",new("alex",speed),(b,ct)=>{
            Assert.Equal(0,b.Length%2); seen.AddRange(b.ToArray()); return ValueTask.CompletedTask;
        },default);
        Assert.Equal(expected,seen.ToArray());
        Assert.Equal(expected.Length,completion.PcmBytes);
        Assert.Equal(1,handler.Calls);
        Assert.Equal(65452,completion.PcmBytes);Assert.Equal(65452,synth.LastPayload.DataBytes);
        Assert.True(synth.LastPayload.Terminal);Assert.Equal("chunked",synth.LastPayload.Framing);
        var full=await synth.SynthesizeAsync("Two mid",new("alex",speed),default);
        Assert.Equal(AudioPostProcess.TrimAndPolish(BailianTtsSynthesizer.Pcm16LeToFloats(expected),24000),full.Samples);
        Assert.Equal(2,handler.Calls);
    }

    [Theory]
    [InlineData("odd")]
    [InlineData("empty")]
    [InlineData("mismatch")]
    [InlineData("close")]
    [InlineData("conflict")]
    [InlineData("json")]
    [InlineData("wav")]
    [InlineData("oversize")]
    [InlineData("disconnect")]
    [InlineData("encoding")]
    public async Task RejectsInvalidOrUnprovenTransfer(string kind)
    {
        byte[] data = Enumerable.Repeat((byte)42,64).ToArray();
        var response=kind switch {
            "odd"=>Response(data[..^1]),
            "empty"=>Response([]),
            "mismatch"=>Response(data,length:66,chunked:false),
            "close"=>Response(data,chunked:false),
            "conflict"=>Response(data,length:64),
            "json"=>Response(data,type:"application/json"),
            "wav"=>Response("RIFF1234WAVE1234"u8.ToArray()),
            "oversize"=>Response(data,length:8*1024*1024+1,chunked:false),
            "disconnect"=>Response(data,broken:true),
            "encoding"=>Response(data),
            _=>throw new InvalidOperationException()
        };
        if(kind=="encoding")response.Content.Headers.ContentEncoding.Add("gzip");
        using var handler=new BailianTtsSynthesizerTests.Handler(_=>response);
        using var http=new HttpClient(handler);
        await Assert.ThrowsAsync<HubException>(()=>NewSynth(http)
            .ProduceAsync("Two mid",new("alex",110),(_,_)=>ValueTask.CompletedTask,default));
        Assert.Equal(1,handler.Calls);
    }

    [Fact]
    public async Task CancelBeforeRequestMakesNoRequest()
    {
        using var handler=new BailianTtsSynthesizerTests.Handler(_=>Response([1,2]));
        using var http=new HttpClient(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>NewSynth(http)
            .ProduceAsync("A",new("anna",85),(_,_)=>ValueTask.CompletedTask,new CancellationToken(true)));
        Assert.Equal(0,handler.Calls);
    }


    [Fact]
    public async Task VerifiedSiliconControlWaveUsesOnlyProviderSpecificPlaceholder()
    {
        var pcm=WaveTtsPayloadTests.Pcm(38009);
        var wav=WaveTtsPayloadTests.Wav(pcm,silicon:true,list:122);
        Assert.Equal(76192,wav.Length);
        Assert.Equal(pcm,await WavePcmPayload.DecodeComplete(wav,WavePayloadContract.SiliconControl,default));
        await Assert.ThrowsAsync<HubException>(()=>WavePcmPayload.DecodeComplete(wav,WavePayloadContract.Finite,default));
        await Assert.ThrowsAsync<HubException>(()=>WavePcmPayload.DecodeComplete(wav,WavePayloadContract.Qwen3,default));
    }

    [Fact]
    public async Task SharedStreamingLifecycleCachesOnlyCompleteSamples()
    {
        byte[] pcm=WaveTtsPayloadTests.Pcm(3100);
        using var handler=new BailianTtsSynthesizerTests.Handler(_=>Response(pcm));
        using var client=new HttpClient(handler);using var synth=NewSynth(client);
        var cache=new VoiceSynthesisCache();
        var key=new VoiceSynthesisCache.CacheKey("silicon",ExternalVoiceEndpoint.SiliconModel,"Two mid","alex",110);
        Assert.False(StreamingVoicePlayback.ValidatedByDefault(key.ModelId));
        var player=new VoiceOutputPlayer(async(r,_,_,m,ct)=>await StreamingVoiceTests.Consume(r,m,ct));
        await StreamingVoicePlayback.PlayAsync(synth,player,new(default,"memory",1,null,0),key,cache,null,0,null,default)
            .WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1,handler.Calls);Assert.True(cache.TryGet(key,out _));
        Assert.True(synth.LastPayload.Terminal);
    }

    [Fact]
    public async Task FailedTransferDoesNotCreateCacheOrRepeatRequest()
    {
        using var handler=new BailianTtsSynthesizerTests.Handler(_=>Response(WaveTtsPayloadTests.Pcm(5000),broken:true));
        using var client=new HttpClient(handler);using var synth=NewSynth(client);
        var cache=new VoiceSynthesisCache();
        var key=new VoiceSynthesisCache.CacheKey("silicon",ExternalVoiceEndpoint.SiliconModel,"Two mid","alex",110);
        var player=new VoiceOutputPlayer(async(r,_,_,m,ct)=>await StreamingVoiceTests.Consume(r,m,ct));
        await Assert.ThrowsAnyAsync<Exception>(()=>StreamingVoicePlayback.PlayAsync(synth,player,new(default,"memory",1,null,0),key,cache,null,0,null,default)
            .WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(1,handler.Calls);Assert.False(cache.TryGet(key,out _));Assert.False(synth.LastPayload.Terminal);
    }

    [Fact]
    public void ExternalEndpointIsolatedFromSpeechTranslationAndBailianWithoutChangingSettings()
    {
        var profile=ExternalVoiceEndpoint.DefaultProfile("silicon");
        var endpoint=new ExternalVoiceEndpoint(profile);
        Guid id=Guid.NewGuid();
        Assert.StartsWith("Wayu/Models/VoiceOutput/",endpoint.Target(id));
        Assert.NotEqual(endpoint.Target(id),ModelEndpoint.Resolve(Providers.Silicon.Preset(true),true).Target(id));
        Assert.NotEqual(endpoint.Target(id),ModelEndpoint.Resolve(Providers.Silicon.Preset(false),false).Target(id));
        Assert.NotEqual(endpoint.Target(id),new BailianTtsEndpoint(BailianTtsEndpoint.DefaultProfile() with{Workspace="test"}).Target(id));
        Assert.Throws<HubException>(()=>new ExternalVoiceEndpoint(profile with{Address="https://example.invalid"}));
        Assert.Throws<HubException>(()=>new ExternalVoiceEndpoint(profile with{Model="another-model"}));
        Assert.Throws<HubException>(()=>new ExternalVoiceEndpoint(profile with{Workspace="unexpected"}));
        var unknown=JsonSerializer.Deserialize<Options>("{\"VoiceOutputBackend\":\"silicon\"}")!;
        Assert.True(unknown.HasSupportedVoiceBackend);
        Assert.Equal("silicon",unknown.VoiceOutputBackend);
        var store=new ModelStore(unknown with{Services=ModelAccounts.Defaults()},new MemoryVault(),_=>{});
        Assert.Null(store.CreateCloudVoiceSynthesis()); // no implicit use of an ASR/MT credential
    }


    [Fact]
    public void ExplicitSameProviderImportAndClearOnlyOwnCredential()
    {
        var o=new Options{Services=ModelAccounts.Defaults(),VoiceOutputBackend="silicon"};
        var vault=new MemoryVault();
        var store=new ModelStore(o,vault,next=>Assert.DoesNotContain("mock-silicon-secret",JsonSerializer.Serialize(next)));
        var source=ModelEndpoint.Resolve(Providers.Silicon.Preset(true),true);
        store.Save(source,"mock-silicon-secret",false);
        Assert.False(store.VoiceSynthesisConfigured());
        Assert.Equal("语音识别",store.FindImportableExternalVoiceSource("silicon"));
        store.ImportExternalVoiceSynthesis("silicon","语音识别");
        Assert.True(store.VoiceSynthesisConfigured());Assert.True(store.Configured(true));
        var saved=o.ExternalVoiceSynthesis!["silicon"];var target=new ExternalVoiceEndpoint(saved).Target(saved.Credential);
        Assert.Equal("mock-silicon-secret",vault.Values[target]);
        Assert.NotEqual(Guid.Empty,saved.Credential);
        Assert.Null(o.VoiceSynthesis);
        o.SetVoiceOutputPreset("anna");
        o.VoiceOutputBackend="bailian";o.SetVoiceOutputPreset("Brian_v3.1");
        o.VoiceOutputBackend="silicon";Assert.Equal("anna",o.ActiveVoiceOutputVoice);Assert.Equal("Brian_v3.1",o.VoiceOutputCloudVoice);
        var round=JsonSerializer.Deserialize<Options>(JsonSerializer.Serialize(o))!;
        Assert.Equal(saved.Credential,round.ExternalVoiceSynthesis!["silicon"].Credential);
        Assert.Equal("anna",round.ActiveVoiceOutputVoice);
        store.SaveExternalVoiceSynthesis("silicon","",true);
        Assert.False(store.VoiceSynthesisConfigured());Assert.DoesNotContain(target,vault.Values.Keys);Assert.True(store.Configured(true));
    }

    [Fact]
    public void CorruptedPerProviderSlotNeverUsesOrClearsAnotherPaidProviderKey()
    {
        var wrong=ExternalVoiceEndpoint.DefaultProfile("tencent") with{Credential=Guid.NewGuid()};
        var target=new ExternalVoiceEndpoint(wrong).Target(wrong.Credential);
        var vault=new MemoryVault();vault.Write(target,"other-provider-fixture");
        var o=new Options{Services=ModelAccounts.Defaults(),VoiceOutputBackend="silicon",
            ExternalVoiceSynthesis=new(){{"silicon",wrong}}};
        var store=new ModelStore(o,vault,_=>{});
        Assert.Throws<HubException>(()=>store.CreateCloudVoiceSynthesis());
        Assert.False(store.VoiceSynthesisConfigured());
        store.SaveExternalVoiceSynthesis("silicon","",true);
        Assert.Equal("other-provider-fixture",vault.Values[target]);
        Assert.Equal("silicon",o.ExternalVoiceSynthesis!["silicon"].Provider);
        Assert.Equal(Guid.Empty,o.ExternalVoiceSynthesis["silicon"].Credential);
    }

    [Fact]
    public void UnknownBackendCannotImplicitlyBecomeBailianOrLocal()
    {
        var o=JsonSerializer.Deserialize<Options>("{\"VoiceOutputBackend\":\"future-provider\"}")!;
        Assert.Equal("future-provider",o.VoiceOutputBackend);
        Assert.Equal("future-provider",JsonSerializer.Deserialize<Options>(JsonSerializer.Serialize(o))!.VoiceOutputBackend);
        Assert.False(o.HasSupportedVoiceBackend);
        var report=VoiceOutputCheck.Evaluate(o,new(TtsModelStatus.Ready,null,null),[],"",true);
        Assert.False(report.Passed);
        Assert.Equal("tts_backend_unsupported",report.LogReason);
        Assert.Equal("bailian",JsonSerializer.Deserialize<Options>("{}")!.VoiceOutputBackend);
    }
}
