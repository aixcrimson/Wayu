using System.IO;
using System.Net.Http;

namespace Wayu;

// Count decoded HTTP entity bytes, not HTTP chunk syntax.  SocketsHttpHandler
// itself detects a truncated chunk/reset before returning a clean EOF.
internal sealed class TtsHttpBody : Stream
{
    readonly Stream source;
    readonly long? expected;
    readonly long maximum;
    internal string Framing {get;}
    internal bool Complete {get;private set;}
    internal long Received {get;private set;}

    internal static string ValidateFraming(HttpResponseMessage response)
    {
        if(response.Content.Headers.ContentEncoding.Count!=0)
            throw new HubException("语音内容编码未核验。",reason:"tts_response_type");
        long? length=response.Content.Headers.ContentLength;
        bool chunked=response.Headers.TransferEncodingChunked==true;
        if(response.Headers.TransferEncoding.Any(v=>!string.Equals(v.Value,"chunked",StringComparison.OrdinalIgnoreCase))||
           chunked&&length.HasValue)
            throw new HubException("语音传输长度信息冲突。",reason:"tts_http_truncated");
        if(chunked)return "chunked";
        if(length.HasValue)return "content_length";
        if(response.Version.Major>=2)return "end_stream";
        throw new HubException("语音传输结束方式未核验。",reason:"tts_http_truncated");
    }

    internal TtsHttpBody(HttpResponseMessage response,Stream source,long max)
    {
        Framing=ValidateFraming(response);this.source=source;maximum=max;expected=response.Content.Headers.ContentLength;
        if(expected<0||expected>max)throw new HubException("音频响应过大。",reason:"response_too_large");
    }

    int Count(int n)
    {
        if(n==0){if(expected.HasValue&&Received!=expected.Value)throw new HubException("语音响应不完整。",reason:"tts_http_truncated");Complete=true;return 0;}
        if(n>maximum-Received)throw new HubException("音频响应过大。",reason:"response_too_large");
        Received+=n;
        if(expected.HasValue&&Received>expected.Value)throw new HubException("语音响应长度不符。",reason:"tts_http_truncated");
        return n;
    }
    public override int Read(byte[] buffer,int offset,int count)
    {
        if(count==0)return 0;
        try{return Count(source.Read(buffer,offset,count));}
        catch(IOException){throw new HubException("云端语音传输提前终止。",reason:"tts_http_truncated");}
    }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken ct=default)
    {
        if(buffer.Length==0)return 0;
        try{return Count(await source.ReadAsync(buffer,ct).ConfigureAwait(false));}
        catch(Exception e)when(!ct.IsCancellationRequested&&e is IOException or HttpRequestException){
            throw new HubException("云端语音传输提前终止。",reason:"tts_http_truncated");
        }
    }
    public override Task<int> ReadAsync(byte[] b,int o,int n,CancellationToken ct)=>ReadAsync(b.AsMemory(o,n),ct).AsTask();
    public override bool CanRead=>true;
    public override bool CanSeek=>false;
    public override bool CanWrite=>false;
    public override long Length=>throw new NotSupportedException();
    public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
    public override void Flush()=>throw new NotSupportedException();
    public override long Seek(long o,SeekOrigin s)=>throw new NotSupportedException();
    public override void SetLength(long v)=>throw new NotSupportedException();
    public override void Write(byte[] b,int o,int n)=>throw new NotSupportedException();
    protected override void Dispose(bool disposing){if(disposing)source.Dispose();base.Dispose(disposing);}
}
