using System.Buffers.Binary;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Wayu;

internal sealed class BailianTtsEndpoint
{
    internal ModelProfile Profile { get; }
    internal Uri BaseUri { get; }
    internal Uri EffectiveRequest { get; }
    internal string Scope => string.Join('\n', "voice_output", "bailian", VoiceTtsCatalog.BailianProtocol,
        Profile.Workspace, BaseUri.AbsoluteUri);
    internal string Target(Guid credential) =>
        $"Wayu/Models/VoiceOutput/{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Scope)))}/{credential:N}";

    internal static ModelProfile DefaultProfile() => new()
    {
        Provider = "bailian", Protocol = VoiceTtsCatalog.BailianProtocol, Model = VoiceTtsCatalog.DefaultCloudModel
    };

    internal BailianTtsEndpoint(ModelProfile profile)
    {
        if (profile.Provider != "bailian" || profile.Protocol != VoiceTtsCatalog.BailianProtocol ||
            !VoiceTtsCatalog.IsValidCloudModel(profile.Model) || Providers.LooksLikeSecret(profile.Workspace ?? "") ||
            !System.Text.RegularExpressions.Regex.IsMatch(profile.Workspace ?? "", @"\A[a-z0-9][a-z0-9-]{0,61}\z"))
            throw new HubException("请检查百炼业务空间 ID 和语音合成模型。");
        BaseUri = new Uri(Providers.BailianBase(profile.Workspace!));
        Profile = profile with { Address = BaseUri.AbsoluteUri, Model = profile.Model.Trim() };
        EffectiveRequest = new Uri(BaseUri, VoiceTtsCatalog.IsAudio31Model(Profile.Model)
            ? "/api/v1/services/audio/tts/SpeechSynthesizer" : "/api/v1/services/aigc/multimodal-generation/generation");
    }

    internal void ValidateCredential(string key)
    {
        Providers.ValidateKey(key);
        if (Providers.ContainsKey(Profile.Workspace, key) || Providers.ContainsKey(Profile.Model, key))
            throw new HubException("请只在密钥栏中填写 API 密钥。");
    }
}

internal sealed class BailianTtsSynthesizer : ICloudSpeechSynthesizer
{
    const int MaxPcmBytes = StreamedPcmDelivery.MaxPcmBytes; // ~174s @ 24kHz 16-bit mono
    const int MaxTextChars = 580;            // 留余量低于百炼 600 字符硬上限

    static readonly HttpClient Shared = new(new SocketsHttpHandler
    {
        EnableMultipleHttp2Connections = true,
        KeepAlivePingDelay = TimeSpan.FromSeconds(30),
        KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
        KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
        AllowAutoRedirect = false, UseCookies = false, UseProxy = true,
        PooledConnectionLifetime = TimeSpan.FromMinutes(8), ConnectTimeout = TimeSpan.FromSeconds(4)
    }) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = MaxPcmBytes + 65536 };

    readonly BailianTtsEndpoint endpoint;
    readonly string key;
    readonly HttpClient? client;

    internal BailianTtsSynthesizer(BailianTtsEndpoint endpoint, string key, HttpClient? client = null)
    {
        this.endpoint = endpoint;
        this.key = key;
        this.client = client;
    }

    public bool IsCloud => true;
    internal BailianTtsEndpoint Endpoint => endpoint;
    public (ModelProfile Profile, string Stamp) ConnectionIdentity =>
        (endpoint.Profile, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
    public void ValidateCredential() => endpoint.ValidateCredential(key);

    // The full-result and progressive paths share exactly one transport parser.
    public async ValueTask<SynthesizedAudio> SynthesizeAsync(string normalizedText, SpeechSynthesisOptions options, CancellationToken ct)
    {
        using var bytes = new MemoryStream(65536);
        await ProduceCoreAsync(normalizedText, options, (block, token) =>
        {
            token.ThrowIfCancellationRequested(); bytes.Write(block.Span); return ValueTask.CompletedTask;
        }, ct).ConfigureAwait(false);
        if (bytes.Length == 0) return new([], VoiceTtsCatalog.SampleRate);
        float[] raw = Pcm16LeToFloats(bytes.GetBuffer().AsSpan(0,(int)bytes.Length));
        return new(AudioPostProcess.TrimAndPolish(raw,VoiceTtsCatalog.SampleRate),VoiceTtsCatalog.SampleRate);
    }

    // Both providers now have one strict payload decoder; default enablement
    // remains separately gated by validated performance and safety.
    public bool SupportsStreaming => VoiceTtsCatalog.IsValidCloudModel(endpoint.Profile.Model);
    public Task<StreamCompletion> ProduceAsync(string normalizedText, SpeechSynthesisOptions options,
        Func<ReadOnlyMemory<byte>,CancellationToken,ValueTask> append, CancellationToken ct) =>
        ProduceCoreAsync(normalizedText,options,append,ct);

    async Task<StreamCompletion> ProduceCoreAsync(string normalizedText, SpeechSynthesisOptions options,
        Func<ReadOnlyMemory<byte>,CancellationToken,ValueTask> append, CancellationToken ct)
    {
        LastUsage = default;
        LastPayload=default;FirstValidPcmMs=-1;
        long started=System.Diagnostics.Stopwatch.GetTimestamp();
        ct.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        ct = timeout.Token;
        ValidateCredential();
        string text = TtsTextNormalizer.Normalize(normalizedText, options.Japan);
        if (text.Length == 0) return new(default,0);
        if (text.Length > MaxTextChars) text = text[..(char.IsHighSurrogate(text[MaxTextChars - 1]) ? MaxTextChars - 1 : MaxTextChars)].TrimEnd();

        bool isAudio31 = VoiceTtsCatalog.IsAudio31Model(endpoint.Profile.Model);
        var voice = VoiceTtsCatalog.ResolveCloudVoice(options.VoiceId, endpoint.Profile.Model, options.Japan);
        float rate = Options.ClampCloudVoiceSpeed(options.SpeedPercent) / 100f;

        object payload = isAudio31
            ? new
            {
                model = endpoint.Profile.Model,
                input = new
                {
                    text,
                    voice = voice.Key,
                    format = "pcm",
                    sample_rate = VoiceTtsCatalog.SampleRate,
                    rate,
                    language_hints = new[] { options.Japan ? "ja" : "en" }
                }
            }
            : new
            {
                model = endpoint.Profile.Model,
                input = new
                {
                    text,
                    voice = voice.Key,
                    language_type = options.Japan ? "Japanese" : "English"
                }
            };

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.EffectiveRequest)
        {
            Content = JsonContent.Create(payload)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Headers.TryAddWithoutValidation("X-DashScope-SSE", "enable");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        var transport = client ?? Shared;
        using var response = await transport.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        LastPayload=TtsPayloadInfo.FromResponse(response);
        if (!response.IsSuccessStatusCode)
            throw await ModelClient.BuildHttpFailureAsync(response, key, ct).ConfigureAwait(false);

        string mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
        var aligned = new StreamedPcmDelivery((block,token)=>{
            if(FirstValidPcmMs<0)FirstValidPcmMs=(long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            return append(block,token);
        },ct);
        ModelUsage usage;
        if(mediaType.Equals("text/event-stream",StringComparison.OrdinalIgnoreCase))
            usage=await ReadSsePcmAsync(response,transport,isAudio31,aligned,ct).ConfigureAwait(false);
        else
        {
            var (pcm, finalUsage)=await ReadJsonOrUrlAudioAsync(response,transport,isAudio31,ct).ConfigureAwait(false);
            await aligned.Send(pcm).ConfigureAwait(false);usage=finalUsage;
        }
        await aligned.ValidateComplete().ConfigureAwait(false);
        LastUsage=usage;
        LastPayload=LastPayload with{DataBytes=aligned.Bytes,Terminal=true,Rate=24000,Channels=1,Bits=16};
        return new(usage,aligned.Bytes);
    }

    public ModelUsage LastUsage { get; private set; }
    public TtsPayloadInfo LastPayload {get;private set;}
    public long FirstValidPcmMs {get;private set;}=-1;

    // Cap the individual SSE line as well as the total audio; do not allocate
    // an unbounded string from an untrusted response without a line break.
    static async IAsyncEnumerable<string> ReadSseLines(Stream stream,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new StreamReader(stream,Encoding.UTF8);
        char[] chars=new char[4096];var line=new StringBuilder();
        const int maxLine=(MaxPcmBytes+2)/3*4+65536;
        int n;
        while((n=await reader.ReadAsync(chars.AsMemory(),ct).ConfigureAwait(false))>0){
            for(int start=0;start<n;){
                int end=Array.IndexOf(chars,'\n',start,n-start);
                int count=end<0?n-start:end-start;
                if(line.Length+count>maxLine)throw new HubException("语音事件过大。",reason:"response_too_large");
                line.Append(chars,start,count);
                if(end<0)break;
                yield return line.ToString().TrimEnd('\r');line.Clear();start=end+1;
            }
        }
        if(line.Length>0)throw new HubException("云端音频事件提前断开。",reason:"invalid_response");
    }

    async Task<ModelUsage> ReadSsePcmAsync(HttpResponseMessage response,HttpClient transport,bool isAudio31,
        StreamedPcmDelivery delivery,CancellationToken ct)
    {
        await using var source=await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var tracked=isAudio31?null:new TtsHttpBody(response,source,12*1024*1024);
        Stream stream=tracked??source;
        ModelUsage usage=default;bool complete=false;string? url=null;
        var wave=isAudio31?null:new WavePcmPayload(WavePayloadContract.Qwen3,delivery,ct);
        bool receivedAudio=false;
        LastPayload=LastPayload with{Envelope=isAudio31?"pcm":"wave",Terminal=false};
        try{
            await foreach(var line in ReadSseLines(stream,ct).ConfigureAwait(false)){
                if(!line.StartsWith("data:",StringComparison.OrdinalIgnoreCase))continue;
                string json=line[5..].Trim();
                if(json=="[DONE]"){
                    if(isAudio31)break;
                    if(!complete)throw new HubException("语音流未确认成功结束。",reason:"tts_stream_missing_stop");
                    continue;
                }
                if(json.Length==0)continue;
                using var doc=JsonDocument.Parse(json);var root=doc.RootElement;ThrowIfDashScopeError(root);
                var sample=ModelUsage.Read(root);if(sample!=default)usage=sample;
                if(!root.TryGetProperty("output",out var output)||output.ValueKind!=JsonValueKind.Object)continue;
                if(output.TryGetProperty("audio",out var audio)&&audio.ValueKind==JsonValueKind.Object){
                    if(audio.TryGetProperty("sample_rate",out var sr)&&(!sr.TryGetInt32(out int hz)||hz!=24000))throw new HubException("音频采样率不符。",reason:"invalid_response");
                    if(audio.TryGetProperty("format",out var fmt)&&fmt.ValueKind==JsonValueKind.String&&fmt.GetString() is string format &&
                       !(isAudio31?format.Equals("pcm",StringComparison.OrdinalIgnoreCase):format.Equals("wav",StringComparison.OrdinalIgnoreCase)||format.Equals("pcm",StringComparison.OrdinalIgnoreCase)))
                        throw new HubException("音频格式不符。",reason:"tts_pcm_format");
                    if(audio.TryGetProperty("data",out var data)&&data.ValueKind==JsonValueKind.String&&data.GetString() is {Length:>0} b64){
                        if(complete)throw new HubException("终态之后仍有音频。",reason:"tts_wave_length");
                        long remaining=wave==null?MaxPcmBytes-delivery.Bytes:MaxPcmBytes+WavePcmPayload.MaxHeaderBytes-wave.WireBytes;
                        if(b64.Length>((remaining+2)/3)*4)throw new HubException("音频响应过大。",reason:"response_too_large");
                        byte[] decoded=Convert.FromBase64String(b64);
                        if(decoded.Length>0)receivedAudio=true;
                        if(wave!=null){
                            try{await wave.Send(decoded).ConfigureAwait(false);}
                            finally{LastPayload=wave.Describe(LastPayload);}
                        }
                        else await delivery.Send(decoded).ConfigureAwait(false);
                    }
                    if(audio.TryGetProperty("url",out var item)&&item.ValueKind==JsonValueKind.String)url=item.GetString();
                }
                if(output.TryGetProperty("finish_reason",out var stop)&&stop.ValueKind==JsonValueKind.String){
                    string? reason=stop.GetString();
                    if(reason=="stop"){
                        if(complete)throw new HubException("重复的语音终态。",reason:"tts_stream_missing_stop");
                        complete=true;
                        LastPayload=LastPayload with{Terminal=true};
                        if(isAudio31)break;
                    }
                    if(reason is not (null or "" or "null" or "stop"))throw new HubException("云端语音合成异常结束。",reason:"invalid_response");
                }
            }
        }catch(Exception ex)when(ex is FormatException or JsonException or InvalidOperationException){
            throw new HubException("云端音频事件格式无效。",reason:"invalid_response");
        }
        catch(IOException)when(!ct.IsCancellationRequested){
            throw new HubException("云端语音传输提前终止。",reason:"tts_http_truncated");
        }
        if(tracked is {Complete:false})throw new HubException("云端语音传输未结束。",reason:"tts_http_truncated");
        if(!complete)
            throw new HubException("云端语音流提前终止。",reason:"tts_stream_missing_stop");
        if(wave!=null&&receivedAudio)await wave.ValidateComplete().ConfigureAwait(false);
        if(!receivedAudio&&Uri.TryCreate(url,UriKind.Absolute,out var uri)&&IsAllowedOssAudioUri(uri,isAudio31))
            await delivery.Send(await DownloadAudioAsync(uri,transport,isAudio31,ct).ConfigureAwait(false)).ConfigureAwait(false);
        return usage;
    }


    async Task<(byte[] Pcm, ModelUsage Usage)> ReadJsonOrUrlAudioAsync(HttpResponseMessage response,HttpClient transport,bool expectRawPcm,CancellationToken ct)
    {
        byte[] bytes=await ReadBoundedBytesAsync(response,expectRawPcm?256*1024:12*1024*1024,ct,verifyFraming:!expectRawPcm).ConfigureAwait(false);
        try{
            using var doc=JsonDocument.Parse(bytes);var root=doc.RootElement;ThrowIfDashScopeError(root);var usage=ModelUsage.Read(root);
            if(root.TryGetProperty("output",out var output)&&output.ValueKind==JsonValueKind.Object&&
                output.TryGetProperty("audio",out var audio)&&audio.ValueKind==JsonValueKind.Object){
                if(!expectRawPcm&&(!output.TryGetProperty("finish_reason",out var stop)||stop.ValueKind!=JsonValueKind.String||stop.GetString()!="stop"))
                    throw new HubException("备用模型完整响应未确认成功结束。",reason:"tts_stream_missing_stop");
                if(audio.TryGetProperty("data",out var data)&&data.ValueKind==JsonValueKind.String&&data.GetString() is {Length:>0} b64){
                    if(b64.Length>((MaxPcmBytes+WavePcmPayload.MaxHeaderBytes+2)/3)*4)throw new HubException("音频响应过大。",reason:"response_too_large");
                    byte[] pcm=Convert.FromBase64String(b64);
                    if(pcm.Length>MaxPcmBytes+WavePcmPayload.MaxHeaderBytes)throw new HubException("音频响应过大。",reason:"response_too_large");
                    if(pcm.Length>=12&&pcm.AsSpan(0,4).SequenceEqual("RIFF"u8)&&pcm.AsSpan(8,4).SequenceEqual("WAVE"u8))
                        pcm=await WavePcmPayload.DecodeComplete(pcm,expectRawPcm?WavePayloadContract.Finite:WavePayloadContract.Qwen3,ct).ConfigureAwait(false);
                    else if(!expectRawPcm)throw new HubException("备用模型音频封装不明。",reason:"tts_wave_header");
                    return (pcm,usage);
                }
                if(audio.TryGetProperty("url",out var url)&&url.ValueKind==JsonValueKind.String&&
                    Uri.TryCreate(url.GetString(),UriKind.Absolute,out var uri)&&IsAllowedOssAudioUri(uri,expectRawPcm))
                    return (await DownloadAudioAsync(uri,transport,expectRawPcm,ct).ConfigureAwait(false),usage);
            }
        }catch(Exception ex)when(ex is FormatException or JsonException or InvalidOperationException){
            throw new HubException("云端音频响应格式无效。",reason:"invalid_response");
        }
        throw new HubException("云端语音接口未返回音频数据。",reason:"invalid_response");
    }
    static async Task<byte[]> DownloadAudioAsync(Uri uri,HttpClient transport,bool expectRawPcm,CancellationToken ct)
    {
        using var dlReq=new HttpRequestMessage(HttpMethod.Get,uri);
        using var dlResp=await transport.SendAsync(dlReq,HttpCompletionOption.ResponseHeadersRead,ct).ConfigureAwait(false);
        dlResp.EnsureSuccessStatusCode();
        byte[] body=await ReadBoundedBytesAsync(dlResp,MaxPcmBytes+WavePcmPayload.MaxHeaderBytes,ct,verifyFraming:!expectRawPcm).ConfigureAwait(false);
        if(body.Length>=44&&body.AsSpan(0,4).SequenceEqual("RIFF"u8)&&body.AsSpan(8,4).SequenceEqual("WAVE"u8))
            return await WavePcmPayload.DecodeComplete(body,expectRawPcm?WavePayloadContract.Finite:WavePayloadContract.Qwen3,ct).ConfigureAwait(false);
        if(expectRawPcm)return body;
        throw new HubException("云端返回的音频格式无效。",reason:"invalid_response");
    }

    static async Task<byte[]> ReadBoundedBytesAsync(HttpResponseMessage response,int maximum,CancellationToken ct,bool verifyFraming=false)
    {
        await using var source=await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var tracked=verifyFraming?new TtsHttpBody(response,source,maximum):null;
        Stream input=tracked??source;
        using var output = new MemoryStream();
        byte[] buffer = new byte[32768];
        while (await input.ReadAsync(buffer, ct).ConfigureAwait(false) is int n && n > 0)
        {
            if (output.Length + n > maximum) throw new HubException("音频响应过大。", reason: "response_too_large");
            output.Write(buffer, 0, n);
        }
        return output.ToArray();
    }

    static bool IsAllowedOssAudioUri(Uri uri,bool preserveMainModel) =>
        uri.IsAbsoluteUri && uri.UserInfo.Length == 0 &&
        (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)&&uri.Port==443 ||
         preserveMainModel&&uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)&&uri.Port==80) &&
        uri.Host.EndsWith(".aliyuncs.com", StringComparison.OrdinalIgnoreCase);

    void ThrowIfDashScopeError(JsonElement root)
    {
        if (root.TryGetProperty("code", out var codeProp) && codeProp.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(codeProp.GetString()))
        {
            string raw = codeProp.GetString()!.Trim();
            string reason = ModelClient.MapErrorCode(raw);
            throw new HubException("云端语音合成失败，请检查模型权限、额度或音色。", reason: reason,
                providerCode: ModelClient.SanitizeProviderCode(raw, key));
        }
    }

    internal static float[] Pcm16LeToFloats(ReadOnlySpan<byte> pcm)
    {
        if (pcm.Length == 0 || pcm.Length % 2 != 0) throw new HubException("无有效语音数据。", reason: "invalid_response");
        int count = pcm.Length / 2;
        var samples = new float[count];
        for (int i = 0; i < count; i++)
            samples[i] = BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(i * 2, 2)) / 32768f;
        return samples;
    }

    internal static float[] DecodePcm16Wav(ReadOnlySpan<byte> wav) =>
        Pcm16LeToFloats(WavePcmPayload.DecodeComplete(wav.ToArray(),WavePayloadContract.Finite,default).GetAwaiter().GetResult());
    public void Dispose() { }
}
