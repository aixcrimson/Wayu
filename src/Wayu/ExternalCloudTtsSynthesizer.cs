using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;

namespace Wayu;

internal sealed partial class ExternalCloudTtsSynthesizer : ICloudSpeechSynthesizer
{
    static readonly HttpClient Shared=new(new SocketsHttpHandler{
        EnableMultipleHttp2Connections = true,
        KeepAlivePingDelay = TimeSpan.FromSeconds(30),
        KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
        KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
        AllowAutoRedirect=false,UseCookies=false,UseProxy=true,
        ConnectTimeout=TimeSpan.FromSeconds(4),PooledConnectionLifetime=TimeSpan.FromMinutes(8)
    }){Timeout=TimeSpan.FromSeconds(15)};
    readonly ExternalVoiceEndpoint endpoint;
    readonly string key;
    readonly HttpClient? http;
    readonly Func<ITtsWebSocket>? socketFactory;
    internal ExternalCloudTtsSynthesizer(ExternalVoiceEndpoint endpoint,string key,HttpClient? http=null,Func<ITtsWebSocket>? socketFactory=null)
    {this.endpoint=endpoint;this.key=key;this.http=http;this.socketFactory=socketFactory;}

    public bool IsCloud=>true;
    public bool SupportsStreaming=>true;
    public (ModelProfile Profile,string Stamp) ConnectionIdentity=>(endpoint.Profile,Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
    public void ValidateCredential()=>endpoint.ValidateCredential(key);
    public ModelUsage LastUsage{get;private set;}
    public TtsPayloadInfo LastPayload{get;private set;}
    public long FirstValidPcmMs{get;private set;}=-1;

    public async ValueTask<SynthesizedAudio> SynthesizeAsync(string normalizedText,SpeechSynthesisOptions options,CancellationToken ct)
    {
        using var storage=new MemoryStream(65536);
        await ProduceAsync(normalizedText,options,(b,token)=>{token.ThrowIfCancellationRequested();storage.Write(b.Span);return ValueTask.CompletedTask;},ct).ConfigureAwait(false);
        if(storage.Length==0)return new([],VoiceTtsCatalog.SampleRate);
        return new(AudioPostProcess.TrimAndPolish(BailianTtsSynthesizer.Pcm16LeToFloats(storage.GetBuffer().AsSpan(0,(int)storage.Length)),VoiceTtsCatalog.SampleRate),VoiceTtsCatalog.SampleRate);
    }

    public async Task<StreamCompletion> ProduceAsync(string normalizedText,SpeechSynthesisOptions options,
        Func<ReadOnlyMemory<byte>,CancellationToken,ValueTask> append,CancellationToken ct)
    {
        LastUsage=default;LastPayload=default;FirstValidPcmMs=-1;
        ct.ThrowIfCancellationRequested();ValidateCredential();
        string text=TtsTextNormalizer.Normalize(normalizedText, options.Japan);
        if(text.Length==0)return new(default,0);
        if(text.Length>580)text=text[..(char.IsHighSurrogate(text[579])?579:580)].TrimEnd();
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(15));ct=timeout.Token;
        long start=Stopwatch.GetTimestamp();
        var delivery=new StreamedPcmDelivery((b,token)=>{
            if(FirstValidPcmMs<0)FirstValidPcmMs=(long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            return append(b,token);
        },ct);
        ModelUsage usage;
        try{
            usage=endpoint.Profile.Provider switch{
                ExternalVoiceEndpoint.SiliconId=>await ProduceSilicon(text,options,delivery,ct).ConfigureAwait(false),
                ExternalVoiceEndpoint.TencentId=>await ProduceTokenHub(text,options,delivery,ct).ConfigureAwait(false),
                ExternalVoiceEndpoint.DeepSeekId=>await ProduceDeepSeek(text,options,delivery,ct).ConfigureAwait(false),
                _=>throw new HubException("未知语音合成厂商。",reason:"tts_backend_unsupported")
            };
            await delivery.ValidateComplete().ConfigureAwait(false);
            LastPayload=LastPayload with{Terminal=true,DataBytes=delivery.Bytes,Rate=VoiceTtsCatalog.SampleRate,Channels=1,Bits=16};
            LastUsage=usage;return new(usage,delivery.Bytes);
        }catch{
            LastPayload=LastPayload with{Terminal=false,DataBytes=delivery.Bytes};throw;
        }
    }

    async Task<ModelUsage> ProduceSilicon(string text,SpeechSynthesisOptions options,StreamedPcmDelivery delivery,CancellationToken ct)
    {
        string voice=options.VoiceId switch{
            "alex" or ExternalVoiceEndpoint.SiliconModel+":alex"=>"alex",
            "anna" or ExternalVoiceEndpoint.SiliconModel+":anna"=>"anna",
            _=>throw new HubException("未知硅基合成音色。",reason:"invalid_parameter")
        };
        using var request=new HttpRequestMessage(HttpMethod.Post,endpoint.Request){
            Content=JsonContent.Create(new{
                model=endpoint.Profile.Model,input=text,voice=endpoint.Profile.Model+":"+voice,
                response_format="pcm",sample_rate=VoiceTtsCatalog.SampleRate,stream=true,speed=Options.ClampCloudVoiceSpeed(options.SpeedPercent)/100d
            })
        };
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",key);
        using var response=await (http??Shared).SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct).ConfigureAwait(false);
        LastPayload=TtsPayloadInfo.FromResponse(response) with{Envelope="pcm",Terminal=false};
        if(!response.IsSuccessStatusCode)throw await ModelClient.BuildHttpFailureAsync(response,key,ct).ConfigureAwait(false);
        string media=response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant()??"";
        if(media is not("audio/pcm" or "audio/x-pcm" or "application/octet-stream"))
            throw new HubException("硅基未返回约定 PCM。",reason:"tts_response_type");
        using var body=new TtsHttpBody(response,await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false),StreamedPcmDelivery.MaxPcmBytes);
        byte[] buffer=new byte[8192];int n;
        while((n=await body.ReadAsync(buffer.AsMemory(),ct).ConfigureAwait(false))>0)
            await delivery.Send(buffer.AsSpan(0,n).ToArray()).ConfigureAwait(false);
        if(!body.Complete)throw new HubException("语音传输未完成。",reason:"tts_http_truncated");
        return default; // endpoint does not report token usage; never estimate it in logs.
    }

    public void Dispose(){}
}
