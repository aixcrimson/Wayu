using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Wayu.Tests;

public class TokenHubTtsTests
{
    internal sealed class FakeSocket(params TtsWsPart[] frames) : ITtsWebSocket
    {
        readonly Queue<TtsWsPart> queue=new(frames);
        internal int Connects,Closes;
        internal List<string> Sent=[];
        internal Uri? Uri;
        public int? HttpStatus=>101;
        public Task ConnectAsync(Uri uri,string key,CancellationToken ct){
            ct.ThrowIfCancellationRequested();Assert.Equal("fixture-key",key);Connects++;Uri=uri;
            return Task.CompletedTask;
        }
        public ValueTask SendTextAsync(string text,CancellationToken ct){ct.ThrowIfCancellationRequested();Sent.Add(text);return ValueTask.CompletedTask;}
        public ValueTask<TtsWsPart> ReceiveAsync(CancellationToken ct){
            ct.ThrowIfCancellationRequested();return ValueTask.FromResult(queue.Count>0?queue.Dequeue():new TtsWsPart(WebSocketMessageType.Close,[],true));
        }
        public ValueTask CloseAsync(CancellationToken ct){Closes++;return ValueTask.CompletedTask;}
        public void Dispose(){}
    }
    internal static TtsWsPart Text(string s,bool end=true)=>new(WebSocketMessageType.Text,Encoding.UTF8.GetBytes(s),end);
    internal static TtsWsPart Binary(byte[] b,bool end=true)=>new(WebSocketMessageType.Binary,b,end);
    internal const string Handshake="{\"NotificationType\":\"Handshake\",\"TaskId\":\"test\",\"HandshakeResult\":{\"Code\":0,\"Format\":\"pcm\",\"SampleRate\":24000}}";
    internal const string Eof="{\"NotificationType\":\"ProcessEof\",\"TaskId\":\"test\",\"ProcessEofInfo\":{\"Code\":0,\"Characters\":14,\"AudioDurationMs\":200,\"TotalTokens\":280}}";
    static ExternalCloudTtsSynthesizer Synth(FakeSocket socket)=>
        new(new ExternalVoiceEndpoint(ExternalVoiceEndpoint.DefaultProfile("tencent")),"fixture-key",socketFactory:()=>socket);

    [Fact]
    public async Task FragmentedHandshakeAndBinaryUseOneSessionWithExplicitTermination()
    {
        byte[] expected=WaveTtsPayloadTests.Pcm(4800);
        using var ws=new FakeSocket(Text(Handshake[..7],false),Text(Handshake[7..]),Binary(expected[..1],false),Binary(expected[1..711],true),Binary(expected[711..]),Text(Eof[..17],false),Text(Eof[17..]));
        using var synth=Synth(ws);
        List<byte> seen=[];
        var result=await synth.ProduceAsync("Two mid, one B",new("English_Trustworth_Man",100),(b,_)=>{
            Assert.Equal(0,b.Length%2);seen.AddRange(b.ToArray());return ValueTask.CompletedTask;
        },default);
        Assert.Equal(expected,seen.ToArray());Assert.Equal(9600,result.PcmBytes);Assert.Equal(280,result.Usage.Total);
        Assert.Equal(14,result.Usage.Characters);Assert.Equal(1,ws.Connects);Assert.Equal(1,ws.Closes);
        Assert.Equal("tokenhub.tencentmaas.com",ws.Uri!.Host);Assert.Equal("/v1/wand/ws/minimax-speech-2.8-turbo",ws.Uri.AbsolutePath);
        Assert.Contains("voiceId=English_Trustworth_Man",ws.Uri.Query);Assert.Contains("format=pcm",ws.Uri.Query);Assert.Contains("sampleRate=24000",ws.Uri.Query);
        Assert.Contains("language=en",ws.Uri.Query);Assert.DoesNotContain("fixture-key",ws.Uri.AbsoluteUri);Assert.DoesNotContain("speed=",ws.Uri.Query);
        using var data=JsonDocument.Parse(Assert.Single(ws.Sent));Assert.Equal("Two mid, one B",data.RootElement.GetProperty("Text").GetString());
        Assert.True(data.RootElement.GetProperty("Final").GetBoolean());
    }


    [Fact]
    public void AvailableTokenHubStillNeedsExplicitIndependentTtsCredential()
    {
        var o=new Options{Services=ModelAccounts.Defaults(),VoiceOutputBackend="tencent"};
        var vault=new MemoryVault();var store=new ModelStore(o,vault,_=>{});
        var mt=ModelEndpoint.Resolve(Providers.Tencent.Preset(false),false);
        store.Save(mt,"tencent-fixture",false);
        Assert.Equal("tencent",o.VoiceOutputBackend);
        Assert.True(o.HasSupportedVoiceBackend);Assert.Null(store.CreateCloudVoiceSynthesis());
        Assert.True(store.Configured(false));Assert.Null(o.ExternalVoiceSynthesis);
        store.ImportExternalVoiceSynthesis("tencent","翻译");
        var profile=store.CurrentExternalVoiceSynthesis("tencent");var ep=new ExternalVoiceEndpoint(profile);
        Assert.NotEqual(mt.Target(profile.Credential),ep.Target(profile.Credential));
        using var synth=store.CreateCloudVoiceSynthesis();
        Assert.NotNull(synth);Assert.Equal("tencent",synth.ConnectionIdentity.Profile.Provider);
        Assert.Null(o.VoiceSynthesis);
        store.SaveExternalVoiceSynthesis("tencent","",true);
        Assert.Null(store.CreateCloudVoiceSynthesis());Assert.True(store.Configured(false));
    }

    internal sealed class RejectedSocket(int? status):ITtsWebSocket
    {
        internal int Connects,Sends,Reads,Closes;
        public int? HttpStatus=>status;
        public Task ConnectAsync(Uri uri,string key,CancellationToken ct){
            Connects++;throw new WebSocketException(WebSocketError.NotAWebSocket);
        }
        public ValueTask SendTextAsync(string text,CancellationToken ct){Sends++;throw new InvalidOperationException();}
        public ValueTask<TtsWsPart> ReceiveAsync(CancellationToken ct){Reads++;throw new InvalidOperationException();}
        public ValueTask CloseAsync(CancellationToken ct){Closes++;return ValueTask.CompletedTask;}
        public void Dispose(){}
    }

    [Theory]
    [InlineData(401,"invalid_credential")]
    [InlineData(402,"tts_billing_gate")]
    [InlineData(403,"tts_permission_denied")]
    [InlineData(400,"invalid_parameter")]
    [InlineData(404,"model_not_found")]
    [InlineData(429,"rate_limited")]
    [InlineData(503,"http_error")]
    [InlineData(null,"http_error")]
    public async Task FailedHandshakeHasSpecificSafeStatusAndNoRetryOrBusinessText(int? status,string reason)
    {
        using var ws=new RejectedSocket(status);
        using var synth=new ExternalCloudTtsSynthesizer(new ExternalVoiceEndpoint(ExternalVoiceEndpoint.DefaultProfile("tencent")),"fixture-key",socketFactory:()=>ws);
        int output=0;
        var ex=await Assert.ThrowsAsync<HubException>(()=>synth.ProduceAsync("Two mid, one B",new("English_Trustworth_Man",100),(b,_)=>{
            output+=b.Length;return ValueTask.CompletedTask;
        },default));
        Assert.Equal(status,ex.Status);Assert.Equal(reason,ex.Reason);Assert.Null(ex.ProviderCode);
        Assert.Equal(status,synth.LastPayload.Status);Assert.False(synth.LastPayload.Terminal);Assert.Equal(0,synth.LastPayload.DataBytes);
        Assert.Equal(1,ws.Connects);Assert.Equal(0,ws.Sends);Assert.Equal(0,ws.Reads);Assert.Equal(0,ws.Closes);Assert.Equal(0,output);
        Assert.Equal("tts.failed",LogEntry.Create("test",1,"ERROR","tts.failed",$"reason={reason}").Code);
    }

    [Theory]
    [InlineData(402,"401007","tts_billing_required")]
    [InlineData(402,"401008","tts_free_quota_exhausted")]
    [InlineData(402,"403004","tts_account_arrears")]
    [InlineData(401,"401002","invalid_credential")]
    [InlineData(403,"403002","tts_permission_denied")]
    [InlineData(403,"403005","tts_permission_denied")]
    [InlineData(429,"429001","rate_limited")]
    public void DiagnosticBodyOnlyAllowsDocumentedStatusCodePairs(int status,string code,string reason)
    {
        byte[] body=Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new{error=new{code,message="fixture-key https://example.invalid/path player words"}}));
        var ex=ExternalCloudTtsSynthesizer.TokenHubHandshakeFailure(status,body);
        Assert.Equal(status,ex.Status);Assert.Equal(reason,ex.Reason);Assert.Equal(code,ex.ProviderCode);
        Assert.DoesNotContain("fixture-key",ex.Message);Assert.DoesNotContain("https://",ex.Message);
        Assert.DoesNotContain("player words",ex.Message);
        Assert.Equal(ex.Message,ExternalCloudTtsSynthesizer.TokenHubUserFailure(ex));
        Assert.Equal("tts.failed",LogEntry.Create("test",1,"ERROR","tts.failed",$"reason={reason} providerCode={code}").Code);
    }

    [Fact]
    public void UnknownOrMalformedDiagnosticBodyNeverGuessesBillingCause()
    {
        foreach(string body in new[]{"{!","[]","{\"error\":{\"code\":401007}}","{\"error\":{\"code\":\"403002\"}}","{\"error\":{\"code\":\"fixture-key\"}}",
            "{\"error\":{\"code\":\"401007\",\"message\":\""+new string('x',32768)+"\"}}"})
        {
            var ex=ExternalCloudTtsSynthesizer.TokenHubHandshakeFailure(402,Encoding.UTF8.GetBytes(body));
            Assert.Equal("tts_billing_gate",ex.Reason);Assert.Null(ex.ProviderCode);
            Assert.DoesNotContain("fixture-key",ex.Message);Assert.DoesNotContain("后付费未开",ex.Message);
        }
        Assert.Contains("超时",ExternalCloudTtsSynthesizer.TokenHubUserFailure(new OperationCanceledException()));
    }

    [Fact]
    public async Task BillingGateNeverStartsPlaybackOrPttOrCaches()
    {
        using var ws=new RejectedSocket(402);
        using var synth=new ExternalCloudTtsSynthesizer(new ExternalVoiceEndpoint(ExternalVoiceEndpoint.DefaultProfile("tencent")),"fixture-key",socketFactory:()=>ws);
        int plays=0,keys=0;
        var player=new VoiceOutputPlayer((_,_,_,_,_)=>{Interlocked.Increment(ref plays);return Task.CompletedTask;});
        var holder=new PttKeyHolder(inputs=>{Interlocked.Increment(ref keys);return 1;},_=>1,(_,_)=>Task.CompletedTask);
        var cache=new VoiceSynthesisCache();
        var key=new VoiceSynthesisCache.CacheKey("tencent",ExternalVoiceEndpoint.TencentModel,"Two mid, one B","English_Trustworth_Man",100);
        var ex=await Assert.ThrowsAsync<HubException>(()=>StreamingVoicePlayback.PlayAsync(synth,player,new(default,"memory",1,null,0),key,cache,holder,86,null,default));
        Assert.Equal("tts_billing_gate",ex.Reason);
        Assert.Equal(0,plays);Assert.Equal(0,keys);Assert.Equal(1,ws.Connects);Assert.Equal(0,ws.Sends);Assert.False(cache.TryGet(key,out _));
    }

    [Theory]
    [InlineData("bad_handshake")]
    [InlineData("bad_format")]
    [InlineData("bad_rate")]
    [InlineData("audio_before_handshake")]
    [InlineData("missing_terminal")]
    [InlineData("bad_terminal")]
    [InlineData("malformed")]
    [InlineData("task_mismatch")]
    [InlineData("duration_mismatch")]
    [InlineData("odd")]
    [InlineData("empty")]
    [InlineData("mixed")]
    public async Task InvalidWsDoesNotRepeatOrCacheAnyPartialAudio(string mode)
    {
        byte[] pcm=WaveTtsPayloadTests.Pcm(4800);
        TtsWsPart[] parts=mode switch{
            "bad_handshake"=>[Text(Handshake.Replace("\"Code\":0","\"Code\":4001"))],
            "bad_format"=>[Text(Handshake.Replace("\"pcm\"","\"wav\""))],
            "bad_rate"=>[Text(Handshake.Replace("24000","16000"))],
            "audio_before_handshake"=>[Binary(pcm)],
            "missing_terminal"=>[Text(Handshake),Binary(pcm)],
            "bad_terminal"=>[Text(Handshake),Binary(pcm),Text(Eof.Replace("\"Code\":0","\"Code\":5000"))],
            "malformed"=>[Text(Handshake),Binary(pcm),Text("{!")],
            "task_mismatch"=>[Text(Handshake),Binary(pcm),Text(Eof.Replace("test","other"))],
            "duration_mismatch"=>[Text(Handshake),Binary(pcm),Text(Eof.Replace("200","500"))],
            "odd"=>[Text(Handshake),Binary(pcm[..^1]),Text(Eof)],
            "empty"=>[Text(Handshake),Text(Eof)],
            _=>[Text(Handshake),Binary(pcm,false),Text(Eof)]
        };
        using var ws=new FakeSocket(parts);using var synth=Synth(ws);
        var cache=new VoiceSynthesisCache();
        var key=new VoiceSynthesisCache.CacheKey("tencent",ExternalVoiceEndpoint.TencentModel,"Two mid, one B","English_Trustworth_Man",100);
        var player=new VoiceOutputPlayer(async(r,_,_,monitor,ct)=>await StreamingVoiceTests.Consume(r,monitor,ct));
        await Assert.ThrowsAnyAsync<Exception>(()=>StreamingVoicePlayback.PlayAsync(synth,player,new(default,"memory",1,null,0),key,cache,null,0,null,default).WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(1,ws.Connects);Assert.True(ws.Sent.Count<=1);Assert.False(cache.TryGet(key,out _));
    }
}
