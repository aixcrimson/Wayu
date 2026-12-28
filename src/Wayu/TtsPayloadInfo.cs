using System.Net.Http;

namespace Wayu;

// Closed diagnostic vocabulary. No response text, signatures, credentials,
// URLs, base64 or arbitrary remote header values enter logs.
internal readonly record struct TtsPayloadInfo(int? Status=null,string? Media=null,string? Framing=null,string? Envelope=null,
    int? Rate=null,int? Channels=null,int? Bits=null,int? HeaderBytes=null,string? LengthKind=null,
    long? RiffDeclared=null,long? DataDeclared=null,long? DataBytes=null,bool? Terminal=null)
{
    internal static TtsPayloadInfo FromResponse(HttpResponseMessage r) => new(
        (int)r.StatusCode,r.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() switch{
            "text/event-stream"=>"sse","application/json"=>"json","audio/wav" or "audio/x-wav"=>"wav",
            "audio/pcm" or "audio/x-pcm"=>"pcm","application/octet-stream"=>"binary",_=>"other"},
        r.Headers.TransferEncodingChunked==true?"chunked":r.Content.Headers.ContentLength.HasValue?"content_length":
            r.Version.Major>=2?"end_stream":"unconfirmed");
    internal string Fields =>
        (Status is int s?$" ttsHttpStatus={s}":"")+
        (Media!=null?$" ttsMedia={Media}":"")+(Framing!=null?$" ttsFraming={Framing}":"")+
        (Envelope!=null?$" ttsEnvelope={Envelope}":"")+(Rate is int r?$" ttsRate={r}":"")+
        (Channels is int c?$" ttsChannels={c}":"")+(Bits is int b?$" ttsBits={b}":"")+
        (HeaderBytes is int h?$" ttsHeaderBytes={h}":"")+(LengthKind!=null?$" ttsLengthKind={LengthKind}":"")+
        (RiffDeclared is long rd?$" ttsRiffDeclared={rd}":"")+
        (DataDeclared is long dd?$" ttsDataDeclared={dd}":"")+
        (DataBytes is long d?$" ttsDataBytes={d}":"")+
        (Terminal is bool t?$" ttsTerminal={t}":"");
}

internal interface ICloudSpeechSynthesizer : IStreamingSpeechSynthesizer
{
    (ModelProfile Profile,string Stamp) ConnectionIdentity {get;}
    void ValidateCredential();
    ModelUsage LastUsage {get;}
    TtsPayloadInfo LastPayload {get;}
    long FirstValidPcmMs {get;}
}
