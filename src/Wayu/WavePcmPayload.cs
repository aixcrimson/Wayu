using System.Buffers.Binary;
using System.IO;

namespace Wayu;

internal enum WavePayloadContract { Finite, Qwen3, SiliconControl }

// A provider-scoped, bounded RIFF/WAVE envelope reader.  The downstream
// StreamedPcmDelivery still owns raw PCM alignment and never sees the header.
internal sealed class WavePcmPayload(WavePayloadContract contract, StreamedPcmDelivery pcm, CancellationToken ct)
{
    internal const int MaxHeaderBytes = 64 * 1024;
    const uint QwenRiff = 0x7FFFFFBF, QwenData = 0x7FFFFF9B;
    const uint SiliconRiff = 0xFFFFFFA6, SiliconData = 0xFFFFFF00;
    enum Phase { Riff, Chunk, Metadata, Data }
    readonly byte[] header = new byte[MaxHeaderBytes];
    readonly byte[] repeated = new byte[44];
    Phase phase;
    int filled, needed=12, chunkAt, repeatLength;
    uint riffSize, dataSize, metadataSize;
    bool formatSeen, placeholder, metadataIsFormat;
    long dataBytes;

    internal int HeaderBytes => phase==Phase.Data?filled:0;
    internal long DataBytes => dataBytes;
    internal bool IsPlaceholder => placeholder;
    internal long WireBytes => filled+dataBytes;
    internal TtsPayloadInfo Describe(TtsPayloadInfo initial) => initial with {
        Envelope="wave",Rate=formatSeen?24000:null,Channels=formatSeen?1:null,Bits=formatSeen?16:null,
        HeaderBytes=HeaderBytes,LengthKind=phase==Phase.Data?(placeholder?"placeholder":"finite"):null,
        RiffDeclared=riffSize>0?riffSize:null,DataDeclared=dataSize>0?dataSize:null,DataBytes=dataBytes
    };

    static HubException HeaderError(string reason="tts_wave_header") =>
        new("云端 WAV 封装与约定不符。",reason:reason);

    static uint U32(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadUInt32LittleEndian(b);
    static ushort U16(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadUInt16LittleEndian(b);
    static bool ValidFormat(ReadOnlySpan<byte> f) => f.Length>=16 &&
        U16(f)==1&&U16(f[2..])==1&&U32(f[4..])==24000&&U32(f[8..])==48000&&U16(f[12..])==2&&U16(f[14..])==16;

    void HeaderTarget(long target)
    {
        if(target>MaxHeaderBytes||target<filled)throw HeaderError();
        needed=(int)target;
    }

    void AdvanceHeader()
    {
        if(phase==Phase.Riff){
            if(!header.AsSpan(0,4).SequenceEqual("RIFF"u8)||!header.AsSpan(8,4).SequenceEqual("WAVE"u8))
                throw HeaderError();
            riffSize=U32(header.AsSpan(4,4));
            if(riffSize<36)throw HeaderError("tts_wave_length");
            chunkAt=12;phase=Phase.Chunk;HeaderTarget(chunkAt+8);return;
        }
        if(phase==Phase.Metadata){
            if(metadataIsFormat){
                if(!ValidFormat(header.AsSpan(chunkAt+8,(int)metadataSize)))throw HeaderError("tts_pcm_format");
                formatSeen=true;
            }
            chunkAt=filled;phase=Phase.Chunk;HeaderTarget((long)chunkAt+8);return;
        }
        var id=header.AsSpan(chunkAt,4);
        uint size=U32(header.AsSpan(chunkAt+4,4));
        if(id.SequenceEqual("data"u8)){
            if(!formatSeen)throw HeaderError();
            dataSize=size;
            long expected=(long)dataSize+filled-8;
            // An explicit provider-specific sentinel, not a heuristic for large
            // values. Only a correct container offset relationship qualifies.
            bool sentinel=contract==WavePayloadContract.Qwen3&&riffSize==QwenRiff&&dataSize==QwenData ||
                contract==WavePayloadContract.SiliconControl&&riffSize==SiliconRiff&&dataSize==SiliconData;
            if(expected!=riffSize)throw HeaderError(sentinel?"tts_wave_placeholder_unknown":"tts_wave_length");
            if(sentinel)placeholder=true;
            else if(dataSize>StreamedPcmDelivery.MaxPcmBytes)throw HeaderError("tts_wave_placeholder_unknown");
            else if(dataSize==0||(dataSize&1)!=0)throw HeaderError("tts_wave_length");
            phase=Phase.Data;
            return;
        }
        metadataIsFormat=id.SequenceEqual("fmt "u8);
        if(metadataIsFormat&&(formatSeen||size<16))throw HeaderError();
        metadataSize=size;
        phase=Phase.Metadata;
        HeaderTarget((long)filled+size+(size&1));
        if(needed==filled)AdvanceHeader(); // finite zero-length ancillary chunk
    }

    internal async ValueTask Send(byte[] chunk)
    {
        ct.ThrowIfCancellationRequested();
        int offset=0;
        while(phase!=Phase.Data&&offset<chunk.Length){
            int take=Math.Min(needed-filled,chunk.Length-offset);
            chunk.AsSpan(offset,take).CopyTo(header.AsSpan(filled));filled+=take;offset+=take;
            if(filled==needed)AdvanceHeader();
        }
        if(phase==Phase.Data&&offset<chunk.Length){
            await SendData(chunk.AsMemory(offset)).ConfigureAwait(false);
        }
    }

    // Only inspect a possible *new* structured envelope at a data event
    // boundary. A partial magic match is preserved, then released as data if
    // it is not a fully coherent WAV header. Do not scan samples for "RIFF".
    static bool PossibleRepeatedPrefix(ReadOnlySpan<byte> b)
    {
        for(int i=0;i<Math.Min(4,b.Length);i++)if(b[i]!="RIFF"u8[i])return false;
        for(int i=8;i<Math.Min(12,b.Length);i++)if(b[i]!="WAVE"u8[i-8])return false;
        for(int i=12;i<Math.Min(16,b.Length);i++)if(b[i]!="fmt "u8[i-12])return false;
        return true;
    }

    static bool CoherentRepeatedHeader(ReadOnlySpan<byte> b)
    {
        if(b.Length<44||!PossibleRepeatedPrefix(b)||U32(b[16..])!=16||!ValidFormat(b[20..36]))return false;
        if(!b.Slice(36,4).SequenceEqual("data"u8))return false;
        uint riff=U32(b[4..]),size=U32(b[40..]);
        return (long)size+36==riff && (size<=StreamedPcmDelivery.MaxPcmBytes&&size>0&&(size&1)==0 ||
            riff==QwenRiff&&size==QwenData);
    }

    async ValueTask SendData(ReadOnlyMemory<byte> data)
    {
        long previous=dataBytes;
        if(data.Length>StreamedPcmDelivery.MaxPcmBytes-previous)throw new HubException("音频响应过大。",reason:"response_too_large");
        dataBytes+=data.Length;
        if(!placeholder&&dataBytes>dataSize)throw HeaderError("tts_wave_length");

        int offset=0;
        if(previous>0&&repeatLength==0&&(previous&1)==0&&data.Span[0]=='R'){
            repeated[0]=(byte)'R';repeatLength=1;offset=1;
        }
        if(repeatLength>0){
            while(offset<data.Length&&repeatLength<repeated.Length){
                repeated[repeatLength++]=data.Span[offset++];
                if(!PossibleRepeatedPrefix(repeated.AsSpan(0,repeatLength)))break;
            }
            if(!PossibleRepeatedPrefix(repeated.AsSpan(0,repeatLength))||repeatLength==repeated.Length){
                if(CoherentRepeatedHeader(repeated.AsSpan(0,repeatLength)))throw HeaderError();
                await pcm.Send(repeated.AsSpan(0,repeatLength).ToArray()).ConfigureAwait(false);
                repeatLength=0;
            }
        }
        if(offset<data.Length)await pcm.Send(data.Span[offset..].ToArray()).ConfigureAwait(false);
    }

    internal async ValueTask ValidateComplete()
    {
        ct.ThrowIfCancellationRequested();
        if(phase!=Phase.Data)throw HeaderError();
        if(dataBytes==0||(dataBytes&1)!=0)throw HeaderError("tts_alignment");
        if(!placeholder&&dataBytes!=dataSize)throw HeaderError("tts_wave_length");
        if(repeatLength>0){
            await pcm.Send(repeated.AsSpan(0,repeatLength).ToArray()).ConfigureAwait(false);
            repeatLength=0;
        }
    }

    internal static async Task<byte[]> DecodeComplete(byte[] body,WavePayloadContract contract,CancellationToken token)
    {
        using var output=new MemoryStream();
        var pcm=new StreamedPcmDelivery((block,ct)=>{ct.ThrowIfCancellationRequested();output.Write(block.Span);return ValueTask.CompletedTask;},token);
        var wave=new WavePcmPayload(contract,pcm,token);
        await wave.Send(body).ConfigureAwait(false);
        await wave.ValidateComplete().ConfigureAwait(false);
        await pcm.ValidateComplete().ConfigureAwait(false);
        return output.ToArray();
    }
}
