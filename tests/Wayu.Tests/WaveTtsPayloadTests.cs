using System.Buffers.Binary;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Wayu.Tests;

public class WaveTtsPayloadTests
{
    internal static byte[] Pcm(int count)
    {
        var bytes=new byte[count*2];
        for(int i=0;i<count;i++)BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(2*i), (short)(3000+(i%191)*23));
        return bytes;
    }

    internal static byte[] Wav(byte[] pcm,bool qwen=false,bool silicon=false,int list=0,int rate=24000,int channels=1,int bits=16,int format=1)
    {
        using var stream=new MemoryStream();using var w=new BinaryWriter(stream);
        var dataOffset=44+(list>0?8+list+(list&1):0);
        uint declared=qwen?0x7FFFFF9Bu:silicon?0xFFFFFF00u:(uint)pcm.Length;
        uint riff=checked(declared+(uint)dataOffset-8);
        w.Write("RIFF"u8);w.Write(riff);w.Write("WAVEfmt "u8);w.Write(16);
        w.Write((short)format);w.Write((short)channels);w.Write(rate);w.Write(rate*channels*bits/8);
        w.Write((short)(channels*bits/8));w.Write((short)bits);
        if(list>0){w.Write("LIST"u8);w.Write(list);w.Write(new byte[list+(list&1)]);}
        w.Write("data"u8);w.Write(declared);w.Write(pcm);
        return stream.ToArray();
    }

    static string Chunk(byte[] data)=>"data: "+JsonSerializer.Serialize(new{output=new{finish_reason="null",audio=new{data=Convert.ToBase64String(data)}}})+"\r\n\r\n";
    const string Usage="data: {\"output\":{\"finish_reason\":\"null\",\"audio\":{\"data\":\"\"}},\"usage\":{\"characters\":14}}\r\n\r\n";
    const string Stop="data: {\"output\":{\"finish_reason\":\"stop\",\"audio\":{\"data\":\"\",\"url\":\"https://bucket.aliyuncs.com/once.wav\"}},\"usage\":{\"characters\":14}}\r\n\r\n";
    static string Events(byte[] wav, int[] cuts, bool stop=true)
    {
        var strings=new StringBuilder();int pos=0;
        foreach(int n in cuts){strings.Append(Chunk(wav.AsSpan(pos,n).ToArray()));pos+=n;}
        if(pos<wav.Length)strings.Append(Chunk(wav[pos..]));
        if(stop)strings.Append(Usage).Append(Stop);
        return strings.ToString();
    }
    sealed class Fragmented(byte[] bytes):MemoryStream(bytes)
    {
        public override bool CanSeek=>false;
        public override ValueTask<int> ReadAsync(Memory<byte> b,CancellationToken ct=default)=>base.ReadAsync(b[..Math.Min(1,b.Length)],ct);
    }
    static HttpResponseMessage Response(string s)
    {
        var r=new HttpResponseMessage{Content=new StreamContent(new Fragmented(Encoding.UTF8.GetBytes(s)))};
        r.Headers.TransferEncodingChunked=true;r.Content.Headers.ContentType=new("text/event-stream");return r;
    }
    static BailianTtsSynthesizer Qwen(HttpClient c)=>new(new(BailianTtsEndpoint.DefaultProfile() with {Workspace="test",Model=VoiceTtsCatalog.BailianQwen3Tts}),"test-key",c);
    static async Task<(byte[] data, StreamCompletion completion)> Collect(BailianTtsSynthesizer synth)
    {
        List<byte> items=[];var result=await synth.ProduceAsync("Two mid, one B",new("Aiden",100),(b,_)=>{
            Assert.Equal(0,b.Length%2);items.AddRange(b.ToArray());return ValueTask.CompletedTask;
        },default);
        return(items.ToArray(),result);
    }

    [Fact]
    public async Task ExactRealShapeUsesSinglePostAndSharedWavDecoder()
    {
        byte[] original=Pcm(38400),wav=Wav(original,qwen:true);
        Assert.Equal(76844,wav.Length);
        string s=Events(wav,[15404,15360,15360,15360,15360]);
        using var handler=new BailianTtsSynthesizerTests.Handler(req=>{Assert.Equal(HttpMethod.Post,req.Method);return Response(s);});
        using var client=new HttpClient(handler);using var synth=Qwen(client);
        var (data,completion)=await Collect(synth);
        Assert.Equal(original,data);Assert.Equal(76800,completion.PcmBytes);Assert.Equal(14,completion.Usage.Characters);
        Assert.Equal(1,handler.Calls);Assert.True(synth.SupportsStreaming);
        Assert.False(StreamingVoicePlayback.ValidatedByDefault(VoiceTtsCatalog.BailianQwen3Tts));
        var full=await synth.SynthesizeAsync("Two mid, one B",new("Aiden",100),default);
        Assert.Equal(AudioPostProcess.TrimAndPolish(BailianTtsSynthesizer.Pcm16LeToFloats(original),24000),full.Samples);
        Assert.Equal(14,synth.LastUsage.Characters);Assert.Equal(2,handler.Calls);
    }

    [Fact]
    public async Task FragmentedHeaderAndNormalWavWithOddAncillaryChunk()
    {
        byte[] original=Pcm(1400);
        var wav=Wav(original,list:13);
        string s=Events(wav, Enumerable.Repeat(1,70).Concat(new[]{31,113}).ToArray());
        using var client=new HttpClient(new BailianTtsSynthesizerTests.Handler(_=>Response(s)));
        using var synth=Qwen(client);
        var (actual,_)=await Collect(synth);
        Assert.Equal(original,actual);
    }

    [Theory]
    [InlineData("unknown placeholder")]
    [InlineData("wrong placeholder pair")]
    [InlineData("format")]
    [InlineData("rate")]
    [InlineData("channels")]
    [InlineData("bits")]
    [InlineData("odd data")]
    [InlineData("truncated finite")]
    [InlineData("extra finite")]
    [InlineData("header only")]
    [InlineData("missing stop")]
    [InlineData("bare done")]
    [InlineData("raw pcm")]
    [InlineData("repeated wav")]
    [InlineData("trailing audio after stop")]
    public async Task WholeAndProgressiveRejectInvalidEnvelope(string failure)
    {
        byte[] pcm=Pcm(1400),wav=failure switch{
            "format"=>Wav(pcm,format:3),"rate"=>Wav(pcm,rate:16000),
            "channels"=>Wav(pcm,channels:2),"bits"=>Wav(pcm,bits:8),
            "odd data"=>Wav(pcm[..^1],qwen:true),"truncated finite"=>Wav(pcm)[..^2],
            "extra finite"=>Wav(pcm).Concat(new byte[2]).ToArray(),
            "header only"=>Wav(pcm,qwen:true)[..44],
            "unknown placeholder"=>Wav(pcm,silicon:true),
            "raw pcm"=>pcm,
            _=>Wav(pcm,qwen:true)
        };
        if(failure=="wrong placeholder pair")BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4,4),0x7FFFFFC0);
        string body=Events(wav,[],stop:failure is not ("missing stop" or "bare done" or "repeated wav"));
        if(failure=="bare done")body+="data: [DONE]\r\n\r\n";
        if(failure=="repeated wav")body+=Chunk(wav)+Stop;
        if(failure=="trailing audio after stop")body+=Chunk(pcm);
        using var handler=new BailianTtsSynthesizerTests.Handler(req=>{Assert.Equal(HttpMethod.Post,req.Method);return Response(body);});
        using var client=new HttpClient(handler);using var synth=Qwen(client);
        await Assert.ThrowsAsync<HubException>(()=>Collect(synth));
        await Assert.ThrowsAsync<HubException>(()=>synth.SynthesizeAsync("Two mid",new("Aiden",100),default).AsTask());
        Assert.Equal(2,handler.Calls);
    }


    sealed class GatedSse(byte[] first,byte[] last,Task gate):Stream
    {
        int position;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken ct=default)
        {
            if(position<first.Length){int n=Math.Min(buffer.Length,first.Length-position);first.AsMemory(position,n).CopyTo(buffer);position+=n;return n;}
            await gate.WaitAsync(ct);int offset=position-first.Length;int take=Math.Min(buffer.Length,last.Length-offset);
            last.AsMemory(offset,take).CopyTo(buffer);position+=take;return take;
        }
        public override Task<int> ReadAsync(byte[] b,int o,int n,CancellationToken c)=>ReadAsync(b.AsMemory(o,n),c).AsTask();
        public override int Read(byte[] b,int o,int n)=>ReadAsync(b.AsMemory(o,n)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead=>true;public override bool CanSeek=>false;public override bool CanWrite=>false;
        public override long Length=>throw new NotSupportedException();public override long Position{get=>position;set=>throw new NotSupportedException();}
        public override void Flush()=>throw new NotSupportedException();public override long Seek(long p,SeekOrigin s)=>throw new NotSupportedException();
        public override void SetLength(long v)=>throw new NotSupportedException();public override void Write(byte[] b,int o,int n)=>throw new NotSupportedException();
    }

    [Fact]
    public async Task ActualQwenDecoderStartsMemoryPlaybackBeforeSuccessfulStop()
    {
        byte[] wav=Wav(Pcm(7000),qwen:true);
        var gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first=Encoding.UTF8.GetBytes(Chunk(wav[..8044]));
        var final=Encoding.UTF8.GetBytes(Chunk(wav[8044..])+Stop);
        using var handler=new BailianTtsSynthesizerTests.Handler(_=>{
            var r=new HttpResponseMessage{Content=new StreamContent(new GatedSse(first,final,gate.Task))};
            r.Headers.TransferEncodingChunked=true;r.Content.Headers.ContentType=new("text/event-stream");return r;
        });
        using var client=new HttpClient(handler);using var synth=Qwen(client);
        var cache=new VoiceSynthesisCache();var key=new VoiceSynthesisCache.CacheKey("bailian",VoiceTtsCatalog.BailianQwen3Tts,"Two mid, one B","Aiden",100);
        bool early=false;
        var player=new VoiceOutputPlayer(async(r,_,_,m,ct)=>await StreamingVoiceTests.Consume(r,m,ct,async(reader,token)=>{
            float[] b=new float[1000];int n=reader.Read(b);early=n>0&&b.Any(x=>x>.01f)&&!r.Stream!.CompleteSuccessfully;
            Assert.False(cache.TryGet(key,out _));gate.TrySetResult();
            while(!r.Stream!.CompleteSuccessfully)await Task.Delay(1,token);
            while(reader.Read(b)>0){}
        }));
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await StreamingVoicePlayback.PlayAsync(synth,player,new(default,"memory",1,null,0),key,cache,null,0,null,timeout.Token);
        Assert.True(early);Assert.True(cache.TryGet(key,out _));Assert.Equal(1,handler.Calls);
    }

    [Fact]
    public async Task Qwen3JsonWithoutSuccessfulTerminalDoesNotFetchUrl()
    {
        using var handler=new BailianTtsSynthesizerTests.Handler(req=>{
            Assert.Equal(HttpMethod.Post,req.Method);
            return new(){Content=new StringContent("{\"output\":{\"audio\":{\"url\":\"https://bucket.aliyuncs.com/audio.wav\"}}}",Encoding.UTF8,"application/json")};
        });
        using var client=new HttpClient(handler);using var synth=Qwen(client);
        await Assert.ThrowsAsync<HubException>(()=>Collect(synth));
        Assert.Equal(1,handler.Calls);
    }

    [Fact]
    public async Task Qwen3UrlOnlyReadsOneTrustedCompleteWavWithNoAuth()
    {
        var pcm=Pcm(1000);
        using var handler=new BailianTtsSynthesizerTests.Handler(req=>{
            if(req.Method==HttpMethod.Post)return Response(Stop);
            Assert.Equal(HttpMethod.Get,req.Method);Assert.Null(req.Headers.Authorization);
            return new(){Content=new ByteArrayContent(Wav(pcm))};
        });
        using var client=new HttpClient(handler);using var synth=Qwen(client);
        var(data,_)=await Collect(synth);Assert.Equal(pcm,data);Assert.Equal(2,handler.Calls);
    }
}
