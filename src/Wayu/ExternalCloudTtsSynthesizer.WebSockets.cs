using System.IO;
using System.Net.WebSockets;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Wayu;

internal readonly record struct TtsWsPart(WebSocketMessageType Type,byte[] Bytes,bool End);

internal interface ITtsWebSocket : IDisposable
{
    int? HttpStatus {get;}
    Task ConnectAsync(Uri uri,string key,CancellationToken ct);
    ValueTask SendTextAsync(string text,CancellationToken ct);
    ValueTask<TtsWsPart> ReceiveAsync(CancellationToken ct);
    ValueTask CloseAsync(CancellationToken ct);
}

internal sealed class NativeTtsWebSocket : ITtsWebSocket
{
    readonly ClientWebSocket socket=new();
    readonly byte[] receive=new byte[8192];
    public int? HttpStatus=> (int)socket.HttpStatusCode is >0 and <600?(int)socket.HttpStatusCode:null;
    public async Task ConnectAsync(Uri uri,string key,CancellationToken ct)
    {
        if(uri.Scheme!="wss"||uri.Port!=443||uri.UserInfo.Length!=0)throw new HubException("语音连接地址无效。",reason:"tts_backend_unsupported");
        socket.Options.CollectHttpResponseDetails=true;
        socket.Options.Proxy=HttpClient.DefaultProxy;
        socket.Options.SetRequestHeader("Authorization","Bearer "+key);
        await socket.ConnectAsync(uri,ct).ConfigureAwait(false);
    }
    public ValueTask SendTextAsync(string text,CancellationToken ct)=>
        socket.SendAsync(Encoding.UTF8.GetBytes(text).AsMemory(),WebSocketMessageType.Text,true,ct);
    public async ValueTask<TtsWsPart> ReceiveAsync(CancellationToken ct)
    {
        var r=await socket.ReceiveAsync(receive.AsMemory(),ct).ConfigureAwait(false);
        return new(r.MessageType,receive.AsSpan(0,r.Count).ToArray(),r.EndOfMessage);
    }
    public async ValueTask CloseAsync(CancellationToken ct)
    {
        if(socket.State is WebSocketState.Open or WebSocketState.CloseReceived){
            using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);limit.CancelAfter(500);
            try{await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure,"",limit.Token).ConfigureAwait(false);}
            catch(OperationCanceledException)when(!ct.IsCancellationRequested){}
            catch(WebSocketException){}
        }
    }
    public void Dispose()=>socket.Dispose();
}

// One WebSocket session per complete translated sentence. Shared strict control
// framing, bounded JSON and PCM alignment; platform events remain separate.
internal sealed partial class ExternalCloudTtsSynthesizer
{
    static HubException WsError(string reason="tts_stream_missing_stop")=>new("云端语音连接未成功完成。",reason:reason);
    static int Int(JsonElement e,string name)=>e.TryGetProperty(name,out var p)&&p.ValueKind==JsonValueKind.Number&&p.TryGetInt32(out int x)?x:-1;
    static string? Str(JsonElement e,string name)=>e.TryGetProperty(name,out var p)&&p.ValueKind==JsonValueKind.String?p.GetString():null;
    static long? Count(JsonElement e,string name)=>e.TryGetProperty(name,out var p)&&p.ValueKind==JsonValueKind.Number&&p.TryGetInt64(out long x)&&x>=0?x:null;

    static async Task<JsonDocument> ReceiveControl(ITtsWebSocket socket,TtsWsPart first,CancellationToken ct)
    {
        if(first.Type!=WebSocketMessageType.Text)throw WsError("tts_response_type");
        using var bytes=new MemoryStream();var current=first;
        while(true){
            if(current.Type!=WebSocketMessageType.Text||current.Bytes.Length>65536-bytes.Length)throw WsError("tts_response_type");
            bytes.Write(current.Bytes);
            if(current.End)break;
            current=await socket.ReceiveAsync(ct).ConfigureAwait(false);
        }
        try{
            var doc=JsonDocument.Parse(bytes.ToArray());
            if(doc.RootElement.ValueKind!=JsonValueKind.Object){doc.Dispose();throw WsError("invalid_json");}
            return doc;
        }catch(JsonException){throw WsError("invalid_json");}
    }


    // The native WebSocket API exposes an HTTP status, not the JSON error
    // body. The optional body is only for a separately authorized read-only
    // diagnostic; production must never reconnect just to obtain it.
    internal static HubException TokenHubHandshakeFailure(int? status,ReadOnlyMemory<byte> body=default)
    {
        string? code=null;
        if(body.Length is >0 and <=32768)
        {
            try
            {
                using var doc=JsonDocument.Parse(body);
                if(doc.RootElement.ValueKind==JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("error",out var error)&&error.ValueKind==JsonValueKind.Object)
                    code=Str(error,"code");
            }
            catch(JsonException){}
        }
        return TokenHubStatusFailure(status,code);
    }

    static HubException TokenHubStatusFailure(int? status,string? code)
    {
        // Only exact documented status/code pairs can specialize a message
        // or enter the logs. Never echo arbitrary remote values.
        (string reason,string message,string? safeCode)=status switch
        {
            402 when code=="401007"=>("tts_billing_required","腾讯云语音模型没有可用免费额度，请在该模型的控制台开启后付费。","401007"),
            402 when code=="401008"=>("tts_free_quota_exhausted","腾讯云语音模型免费额度已用尽，请在该模型的控制台检查后付费。","401008"),
            402 when code=="403004"=>("tts_account_arrears","腾讯云语音模型因账号欠费被隔离，请在控制台检查余额与服务状态。","403004"),
            402=>("tts_billing_gate","腾讯云语音模型计费条件未满足，请检查该模型的后付费、免费额度和账号服务状态（402）。",null),
            401=>("invalid_credential","腾讯云语音合成鉴权失败，请检查广州 TokenHub API 密钥及启用状态（401）。",code is "401001" or "401002" or "401003" or "401004" or "401005"?code:null),
            403=>("tts_permission_denied","腾讯云语音合成无访问权限，请检查模型授权、账号状态及IP白名单（403）。",code is "403001" or "403002" or "403003" or "403005" or "403006"?code:null),
            400=>("invalid_parameter","腾讯云语音合成参数不受支持，请检查模型与音色（400）。",code is "400001" or "400002" or "400003" or "400004"?code:null),
            404=>("model_not_found","腾讯云语音合成模型或接口不存在，请检查配置（404）。",null),
            429=>("rate_limited","腾讯云语音合成已限流，请稍后手动重试（429）。",code is "429001" or "429002"?code:null),
            _=>("http_error","腾讯云语音连接未成功，请检查网络和服务状态。",null)
        };
        return new HubException(message,status,reason,safeCode);
    }

    // Use only locally constructed static messages, never remote error text.
    internal static string? TokenHubUserFailure(Exception error)=>
        error is HubException hub&&hub.Status is not null?
            TokenHubStatusFailure(hub.Status,hub.ProviderCode).Message:
        error is OperationCanceledException?"腾讯云语音合成请求超时，请检查网络或稍后手动重试。":null;
    async Task ConnectWs(ITtsWebSocket socket,Uri uri,CancellationToken ct)
    {
        try{await socket.ConnectAsync(uri,key,ct).ConfigureAwait(false);}
        catch(WebSocketException){
            LastPayload=LastPayload with{Status=socket.HttpStatus};
            if(endpoint.Profile.Provider==ExternalVoiceEndpoint.TencentId)
                throw TokenHubHandshakeFailure(socket.HttpStatus);
            throw WsError(socket.HttpStatus switch{401=>"invalid_credential",402=>"quota_exceeded",403=>"invalid_credential",429=>"rate_limited",404=>"model_not_found",_=>"http_error"});
        }
        LastPayload=new(Status:socket.HttpStatus??101,Media:"binary",Framing:"websocket",Envelope:"pcm",Terminal:false);
    }

    static async Task DeliverBinary(ITtsWebSocket socket,TtsWsPart first,StreamedPcmDelivery delivery,CancellationToken ct)
    {
        var part=first;
        while(true){
            if(part.Type!=WebSocketMessageType.Binary)throw WsError("tts_response_type");
            await delivery.Send(part.Bytes).ConfigureAwait(false);
            if(part.End)break;
            part=await socket.ReceiveAsync(ct).ConfigureAwait(false);
        }
    }

    static Uri WithQuery(Uri endpoint,string query)
    {
        var builder=new UriBuilder(endpoint){Query=query};
        return builder.Uri;
    }

    async Task<ModelUsage> ProduceTokenHub(string text,SpeechSynthesisOptions options,StreamedPcmDelivery delivery,CancellationToken ct)
    {
        string voice=options.VoiceId is "English_Trustworth_Man" or "English_Upbeat_Woman"?options.VoiceId:
            throw new HubException("未知 TokenHub 音色。",reason:"invalid_parameter");
        var uri=WithQuery(endpoint.Request,"voiceId="+Uri.EscapeDataString(voice)+"&format=pcm&sampleRate=24000&language="+(options.Japan?"ja":"en"));
        using var socket=socketFactory?.Invoke()??new NativeTtsWebSocket();
        await ConnectWs(socket,uri,ct).ConfigureAwait(false);
        try{
            using var handshake=await ReceiveControl(socket,await socket.ReceiveAsync(ct).ConfigureAwait(false),ct).ConfigureAwait(false);
            var root=handshake.RootElement;
            if(Str(root,"NotificationType")!="Handshake"||!root.TryGetProperty("HandshakeResult",out var result)||result.ValueKind!=JsonValueKind.Object||Int(result,"Code")!=0)
                throw WsError("provider_error");
            if(Str(result,"Format")!="pcm"||Int(result,"SampleRate")!=24000)throw WsError("tts_pcm_format");
            string? taskId=Str(root,"TaskId");
            LastPayload=LastPayload with{Rate=24000,Channels=1,Bits=16};
            // One complete sentence, no speculative speed mapping or text append mode.
            await socket.SendTextAsync(JsonSerializer.Serialize(new{Text=text,Final=true}),ct).ConfigureAwait(false);
            while(true){
                var message=await socket.ReceiveAsync(ct).ConfigureAwait(false);
                if(message.Type==WebSocketMessageType.Close)throw WsError();
                if(message.Type==WebSocketMessageType.Binary){await DeliverBinary(socket,message,delivery,ct).ConfigureAwait(false);continue;}
                using var doc=await ReceiveControl(socket,message,ct).ConfigureAwait(false);
                var end=doc.RootElement;
                if(Str(end,"NotificationType")!="ProcessEof"||!end.TryGetProperty("ProcessEofInfo",out var info)||info.ValueKind!=JsonValueKind.Object)
                    throw WsError("tts_response_type");
                var finalId=Str(end,"TaskId");
                if(taskId!=null&&finalId!=null&&taskId!=finalId)throw WsError("tts_stream_missing_stop");
                if(Int(info,"Code")!=0)throw WsError("provider_error");
                var duration=Count(info,"AudioDurationMs");
                if(duration is long m&&Math.Abs(m-delivery.Bytes/48d)>Math.Max(20,m*.02))throw WsError("tts_alignment");
                var usage=new ModelUsage(null,null,Count(info,"TotalTokens")){Characters=Count(info,"Characters")};
                await socket.CloseAsync(ct).ConfigureAwait(false);
                return usage;
            }
        }catch(WebSocketException){throw WsError("tts_stream_missing_stop");}
    }

    async Task<ModelUsage> ProduceDeepSeek(string text,SpeechSynthesisOptions options,StreamedPcmDelivery delivery,CancellationToken ct)
    {
        string voice=options.VoiceId is "tide" or "stella"?options.VoiceId:
            throw new HubException("未知 DeepSeek 音色。",reason:"invalid_parameter");
        var uri=WithQuery(endpoint.Request,"voice_id="+voice+"&format=pcm");
        using var socket=socketFactory?.Invoke()??new NativeTtsWebSocket();
        await ConnectWs(socket,uri,ct).ConfigureAwait(false);
        LastPayload=LastPayload with{Rate=24000,Channels=1,Bits=16};
        try{
            await socket.SendTextAsync(JsonSerializer.Serialize(new{@event="text",text}),ct).ConfigureAwait(false);
            await socket.SendTextAsync("{\"event\":\"finish_text\"}",ct).ConfigureAwait(false);
            while(true){
                var message=await socket.ReceiveAsync(ct).ConfigureAwait(false);
                if(message.Type==WebSocketMessageType.Close)throw WsError();
                if(message.Type==WebSocketMessageType.Binary){await DeliverBinary(socket,message,delivery,ct).ConfigureAwait(false);continue;}
                using var doc=await ReceiveControl(socket,message,ct).ConfigureAwait(false);
                var end=doc.RootElement;
                if(Str(end,"event")!="finish")throw WsError("tts_response_type");
                string? code=Str(end,"code");
                if(code!="success")throw WsError(code switch{"invalid_input"=>"invalid_parameter","content_filter"=>"data_inspection","input_timeout"=>"timeout",_=>"provider_error"});
                await socket.CloseAsync(ct).ConfigureAwait(false);
                return default;
            }
        }catch(WebSocketException){throw WsError("tts_stream_missing_stop");}
    }
}