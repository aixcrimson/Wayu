using System.Net.WebSockets;
using System.Text.Json;

namespace Wayu.Tests;

public class DeepSeekTtsTests
{
    static ExternalCloudTtsSynthesizer Synth(TokenHubTtsTests.FakeSocket socket)=>
        new(new ExternalVoiceEndpoint(ExternalVoiceEndpoint.DefaultProfile("deepseek")),"fixture-key",socketFactory:()=>socket);
    const string Finish="{\"event\":\"finish\",\"code\":\"success\",\"message\":\"ok\"}";

    [Fact]
    public async Task SplitPcmAndExplicitFinishUseOneWsNoModelOrRateParameters()
    {
        byte[] expected=WaveTtsPayloadTests.Pcm(4900);
        using var ws=new TokenHubTtsTests.FakeSocket(TokenHubTtsTests.Binary(expected[..13],false),
            TokenHubTtsTests.Binary(expected[13..],true),TokenHubTtsTests.Text(Finish[..9],false),TokenHubTtsTests.Text(Finish[9..]));
        using var synth=Synth(ws);List<byte> seen=[];
        var result=await synth.ProduceAsync("Two mid, one B",new("tide",125),(block,_)=>{
            seen.AddRange(block.ToArray());return ValueTask.CompletedTask;
        },default);
        Assert.Equal(expected,seen.ToArray());Assert.Equal(expected.Length,result.PcmBytes);
        Assert.Equal(1,ws.Connects);Assert.Equal(1,ws.Closes);Assert.Equal(2,ws.Sent.Count);
        Assert.Equal("api.deepseek.com",ws.Uri!.Host);Assert.Equal("/v1/tools/tts",ws.Uri.AbsolutePath);
        Assert.Equal("?voice_id=tide&format=pcm",ws.Uri.Query);
        using var one=JsonDocument.Parse(ws.Sent[0]);using var two=JsonDocument.Parse(ws.Sent[1]);
        Assert.Equal("text",one.RootElement.GetProperty("event").GetString());
        Assert.Equal("Two mid, one B",one.RootElement.GetProperty("text").GetString());
        Assert.False(one.RootElement.TryGetProperty("model",out _));Assert.Equal("finish_text",two.RootElement.GetProperty("event").GetString());
        Assert.True(synth.LastPayload.Terminal);
    }

    [Fact]
    public void DeepSeekCredentialAndNaturalSpeedAreIndependent()
    {
        var o=new Options{Services=ModelAccounts.Defaults(),VoiceOutputBackend="deepseek",VoiceOutputSpeedPercent=130};
        var vault=new MemoryVault();var store=new ModelStore(o,vault,_=>{});
        var mt=ModelEndpoint.Resolve(Providers.DeepSeek.Preset(false),false);store.Save(mt,"deepseek-test-key",false);
        Assert.False(store.VoiceSynthesisConfigured());
        store.ImportExternalVoiceSynthesis("deepseek","翻译");
        Assert.True(store.VoiceSynthesisConfigured());Assert.Equal(ExternalVoiceEndpoint.DeepSeekModel,o.ActiveVoiceOutputModel);
        Assert.Equal(100,VoiceSynthesisCache.KeyFor(o,"Two mid").SpeedPercent);
        var p=o.ExternalVoiceSynthesis!["deepseek"];var target=new ExternalVoiceEndpoint(p).Target(p.Credential);
        Assert.NotEqual(mt.Target(p.Credential),target);Assert.Equal("deepseek-test-key",vault.Values[target]);
        o.SetVoiceOutputPreset("stella");
        o.VoiceOutputBackend="bailian";o.SetVoiceOutputPreset("Andy_v3.1");
        o.VoiceOutputBackend="deepseek";Assert.Equal("stella",o.ActiveVoiceOutputVoice);
        store.SaveExternalVoiceSynthesis("deepseek","",true);
        Assert.True(store.Configured(false));Assert.False(store.VoiceSynthesisConfigured());Assert.DoesNotContain(target,vault.Values.Keys);
    }

    [Theory]
    [InlineData("close")]
    [InlineData("error")]
    [InlineData("odd")]
    [InlineData("empty")]
    [InlineData("bad_json")]
    [InlineData("wrong_event")]
    [InlineData("mixed")]
    public async Task BrokenWsNeverCachesOrRepeats(string mode)
    {
        byte[] pcm=WaveTtsPayloadTests.Pcm(3000);
        TtsWsPart[] parts=mode switch{
            "close"=>[TokenHubTtsTests.Binary(pcm)],
            "error"=>[TokenHubTtsTests.Binary(pcm),TokenHubTtsTests.Text(Finish.Replace("success","invalid_input"))],
            "odd"=>[TokenHubTtsTests.Binary(pcm[..^1]),TokenHubTtsTests.Text(Finish)],
            "empty"=>[TokenHubTtsTests.Text(Finish)],
            "bad_json"=>[TokenHubTtsTests.Binary(pcm),TokenHubTtsTests.Text("{!")],
            "wrong_event"=>[TokenHubTtsTests.Binary(pcm),TokenHubTtsTests.Text(Finish.Replace("finish","other"))],
            _=>[TokenHubTtsTests.Binary(pcm,false),TokenHubTtsTests.Text(Finish)]
        };
        using var ws=new TokenHubTtsTests.FakeSocket(parts);using var synth=Synth(ws);
        var cache=new VoiceSynthesisCache();
        var key=new VoiceSynthesisCache.CacheKey("deepseek",ExternalVoiceEndpoint.DeepSeekModel,"Two mid, one B","tide",100);
        var player=new VoiceOutputPlayer(async(r,_,_,m,ct)=>await StreamingVoiceTests.Consume(r,m,ct));
        await Assert.ThrowsAnyAsync<Exception>(()=>StreamingVoicePlayback.PlayAsync(synth,player,new(default,"memory",1,null,0),key,cache,null,0,null,default)
            .WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(1,ws.Connects);Assert.Equal(2,ws.Sent.Count);Assert.False(cache.TryGet(key,out _));
    }
}
