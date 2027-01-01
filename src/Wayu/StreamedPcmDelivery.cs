namespace Wayu;

internal sealed class StreamedPcmDelivery(Func<ReadOnlyMemory<byte>,CancellationToken,ValueTask> append,CancellationToken ct)
{
    internal const int MaxPcmBytes = 8 * 1024 * 1024;
    int pending=-1;
    readonly byte[] prefix=new byte[12];
    int prefixLength;
    bool formatChecked;
    internal long Bytes {get;private set;}
    internal async ValueTask Send(byte[] chunk)
    {
        ct.ThrowIfCancellationRequested();
        if(chunk.Length>MaxPcmBytes-Bytes)throw new HubException("音频响应过大。",reason:"response_too_large");
        Bytes+=chunk.Length;
        if(!formatChecked)
        {
            int take=Math.Min(prefix.Length-prefixLength,chunk.Length);
            chunk.AsSpan(0,take).CopyTo(prefix.AsSpan(prefixLength));prefixLength+=take;
            if(prefixLength<prefix.Length)return;
            if(prefix.AsSpan(0,4).SequenceEqual("RIFF"u8)&&prefix.AsSpan(8,4).SequenceEqual("WAVE"u8))throw new HubException("云端未返回约定的 PCM。",reason:"tts_pcm_format");
            formatChecked=true;
            await DeliverAligned(prefix).ConfigureAwait(false);
            chunk=chunk.AsSpan(take).ToArray();
        }
        await DeliverAligned(chunk).ConfigureAwait(false);
    }
    async ValueTask DeliverAligned(byte[] chunk)
    {
        if(pending>=0&&chunk.Length>0){
            await append(new byte[]{(byte)pending,chunk[0]},ct).ConfigureAwait(false);
            pending=-1;
            int count=(chunk.Length-1)&~1;
            if(count>0)await append(chunk.AsMemory(1,count),ct).ConfigureAwait(false);
            if((chunk.Length&1)==0)pending=chunk[^1];
        }else if(chunk.Length>0){
            int count=chunk.Length&~1;
            if(count>0)await append(chunk.AsMemory(0,count),ct).ConfigureAwait(false);
            if((chunk.Length&1)!=0)pending=chunk[^1];
        }
    }
    internal async ValueTask ValidateComplete()
    {
        if(!formatChecked&&prefixLength>0)await DeliverAligned(prefix.AsSpan(0,prefixLength).ToArray()).ConfigureAwait(false);
        if(Bytes==0)throw new HubException("云端返回的音频为空。",reason:"tts_empty");
        if(pending>=0)throw new HubException("云端返回了不完整的音频。",reason:"tts_alignment");
    }
}
