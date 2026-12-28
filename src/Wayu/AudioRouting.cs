using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wayu;

[JsonConverter(typeof(JsonStringEnumConverter<SarRouteMode>))]
public enum SarRouteMode { Unconfigured, LocalOnly, ReceiveOnly, SendOnly, Both }

// Non-secret user intent, never an assertion that any endpoint actually exists.
public sealed record AudioRouting
{
    public SarRouteMode Mode { get; init; }
    public string RxId { get; init; } = SarWire.RxId;
    public string TxId { get; init; } = SarWire.TxId;
    public string RxName { get; init; } = "瓦语扬声器";
    public string TxName { get; init; } = "瓦语麦克风";
    public int FormatVersion { get; init; } = 1;
    public string PhysicalPlayback { get; init; } = "";
    // Legacy serialized preference, retained for older versions; current
    // prepared endpoints always survive pause until explicit disable/exit.
    public bool KeepPaused { get; init; }

    internal static bool ValidName(string? name) => name is { Length: > 0 and <= 63 } &&
        name == name.Trim() && !name.Any(char.IsControl) &&
        !name.Any(c => char.IsSurrogate(c)) && !name.Contains('\0');

    [JsonIgnore]
    internal bool Valid => FormatVersion == 1 && RxId == SarWire.RxId && TxId == SarWire.TxId &&
        Mode is SarRouteMode.LocalOnly or SarRouteMode.ReceiveOnly or SarRouteMode.SendOnly or SarRouteMode.Both &&
        ValidName(RxName) && ValidName(TxName) && !string.Equals(RxName,TxName,StringComparison.OrdinalIgnoreCase) &&
        (Mode is SarRouteMode.LocalOnly or SarRouteMode.SendOnly || SarWire.ValidDeviceId(PhysicalPlayback));

    internal bool Receive(bool japan) => Valid && Mode is SarRouteMode.ReceiveOnly or SarRouteMode.Both;
    internal bool Send(bool japan) => !japan && Valid && Mode is SarRouteMode.SendOnly or SarRouteMode.Both;

    // Mode is the persisted, previously granted preparation authority, not the
    // current dropdown choice or a claim that hardware is presently online.
    internal static bool ShouldRestore(AudioRouting? saved,bool japan) =>
        saved is {Valid:true} && (saved.Receive(japan)||saved.Send(japan));

    internal AudioRouting WithoutVirtualDevices()=>this with{Mode=SarRouteMode.LocalOnly,KeepPaused=true};
}

// Corrupt new routing metadata is quarantined without discarding old model,
// credential references, hotkeys or captions. Missing property remains null.
public sealed class AudioRoutingConverter : JsonConverter<AudioRouting>
{
    public override AudioRouting? Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options)
    {
        using var doc=JsonDocument.ParseValue(ref reader);
        if(doc.RootElement.ValueKind==JsonValueKind.Null)return null;
        try
        {
            if(doc.RootElement.ValueKind!=JsonValueKind.Object)return new();
            var route=doc.RootElement.Deserialize<AudioRouting>(options);
            return route?.Valid==true?route:new();
        }
        catch(JsonException){return new();}
        catch(NotSupportedException){return new();}
    }
    public override void Write(Utf8JsonWriter writer,AudioRouting value,JsonSerializerOptions options)
        =>JsonSerializer.Serialize(writer,value,options);
}