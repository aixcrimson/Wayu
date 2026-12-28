using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wayu;

public enum GameDeviceKind { Unspecified, SarRx, SarTx, PhysicalPlayback, PhysicalCapture }
public sealed record GameDevicePlan(GameDeviceKind Kind, string DeviceId = "")
{
    internal static readonly GameDevicePlan None = new(GameDeviceKind.Unspecified);
    internal bool Valid(bool output) => Kind switch
    {
        GameDeviceKind.Unspecified => DeviceId == "",
        GameDeviceKind.SarRx => output && DeviceId == "",
        GameDeviceKind.SarTx => !output && DeviceId == "",
        GameDeviceKind.PhysicalPlayback => output && ValidId(DeviceId),
        GameDeviceKind.PhysicalCapture => !output && ValidId(DeviceId),
        _ => false
    };
    internal static bool ValidId(string? id) => SarWire.ValidDeviceId(id);
}

// Tolerant per-field migration: malformed new metadata must not discard the user's old settings.
public sealed class GameDevicePlanConverter : JsonConverter<GameDevicePlan>
{
    public override GameDevicePlan? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        using var doc=JsonDocument.ParseValue(ref reader);
        if(doc.RootElement.ValueKind==JsonValueKind.Null)return null;
        if(doc.RootElement.ValueKind!=JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("Kind",out var k) || k.ValueKind!=JsonValueKind.String ||
            !Enum.TryParse<GameDeviceKind>(k.GetString(),out var kind) || !Enum.IsDefined(kind) || kind.ToString()!=k.GetString())
            return GameDevicePlan.None;
        string id=doc.RootElement.TryGetProperty("DeviceId",out var v)&&v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        var plan=new GameDevicePlan(kind,id);
        return plan.Valid(true)||plan.Valid(false)?plan:GameDevicePlan.None;
    }
    public override void Write(Utf8JsonWriter writer,GameDevicePlan value,JsonSerializerOptions options)
    {
        writer.WriteStartObject();writer.WriteString("Kind",value.Kind.ToString());writer.WriteString("DeviceId",value.DeviceId);writer.WriteEndObject();
    }
}
public enum EnglishDeliveryTarget { Earphones, Game, Both }
public sealed class EnglishTargetConverter : JsonConverter<EnglishDeliveryTarget?>
{
    public override EnglishDeliveryTarget? Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options)
    {
        using var doc=JsonDocument.ParseValue(ref reader);
        if(doc.RootElement.ValueKind==JsonValueKind.Null)return null;
        return doc.RootElement.ValueKind==JsonValueKind.String &&
               Enum.TryParse<EnglishDeliveryTarget>(doc.RootElement.GetString(),out var value)&&Enum.IsDefined(value)&&value.ToString()==doc.RootElement.GetString()
               ?value:EnglishDeliveryTarget.Earphones;
    }
    public override void Write(Utf8JsonWriter writer,EnglishDeliveryTarget? value,JsonSerializerOptions options)
    {if(value.HasValue)writer.WriteStringValue(value.Value.ToString());else writer.WriteNullValue();}
}
public sealed class LocalSpeechVolumeConverter : JsonConverter<int?>
{
    public override int? Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options)
    {
        using var value=JsonDocument.ParseValue(ref reader);
        if(value.RootElement.ValueKind==JsonValueKind.Null)return null;
        return value.RootElement.ValueKind==JsonValueKind.Number&&value.RootElement.TryGetInt32(out var n)?Math.Clamp(n,0,150):60;
    }
    public override void Write(Utf8JsonWriter writer,int? value,JsonSerializerOptions options)
    {if(value.HasValue)writer.WriteNumberValue(value.Value);else writer.WriteNullValue();}
}
public sealed class LocalSpeechOutputConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options)
    {
        using var value=JsonDocument.ParseValue(ref reader);
        if(value.RootElement.ValueKind==JsonValueKind.Null)return null;
        var id=value.RootElement.ValueKind==JsonValueKind.String?value.RootElement.GetString():null;
        return GameDevicePlan.ValidId(id)?id:"";
    }
    public override void Write(Utf8JsonWriter writer,string value,JsonSerializerOptions options)=>writer.WriteStringValue(value);
}

internal sealed record GameDeviceChoice(GameDevicePlan Plan,string Label)
{
    public string FullLabel {get;init;}=Label;
}
internal sealed record EnglishDeviceChoice(EnglishDeliveryTarget Target,string LocalId,string Label)
{
    public string Group=>Target switch{EnglishDeliveryTarget.Game=>"游戏",EnglishDeliveryTarget.Both=>"本机＋游戏",_=>"本机"};
    public string FullLabel {get;init;}=Label;
}
internal sealed record AudioSelections(GameDevicePlan GameOutput,GameDevicePlan GameInput,string Microphone,string ListenOutput,
    EnglishDeliveryTarget Destination,string LocalOutput,int LocalVolume)
{
    internal bool WantsRx=>GameOutput.Kind==GameDeviceKind.SarRx;
    internal bool WantsGame=>Destination is EnglishDeliveryTarget.Game or EnglishDeliveryTarget.Both;
    internal bool WantsLocal=>Destination is EnglishDeliveryTarget.Earphones or EnglishDeliveryTarget.Both;
    internal bool WantsTx=>GameInput.Kind==GameDeviceKind.SarTx;
    internal static AudioSelections Resolve(Options o,IEnumerable<string> physicalPlayback)
    {
        var route=o.AudioRouting is {Valid:true} r?r:null;
        var physical=physicalPlayback.ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool rx=route?.Receive(false)==true,tx=route?.Send(false)==true;
        var output=o.GameVoiceOutputPlan??(rx?new(GameDeviceKind.SarRx):GameDevicePlan.None);
        var input=o.GameVoiceInputPlan??(tx?new(GameDeviceKind.SarTx):GameDevicePlan.None);
        var target=o.EnglishDeliveryTarget??(tx?(o.VoiceOutputMonitor?EnglishDeliveryTarget.Both:EnglishDeliveryTarget.Game):EnglishDeliveryTarget.Earphones);
        if(!Enum.IsDefined(target))target=EnglishDeliveryTarget.Earphones;
        string SuggestedPhysical() => new[]{route?.PhysicalPlayback,o.VoiceOutputDevice,o.TeamListenOutput}
            .FirstOrDefault(id=>id!=null&&physical.Contains(id))??"";
        // Preserve an explicit missing endpoint by ID; blank or invalid is not a system-default request.
        string selected=o.LocalSpeechOutput??SuggestedPhysical();
        return new(output.Valid(true)?output:GameDevicePlan.None,input.Valid(false)?input:GameDevicePlan.None,
            o.Microphone,o.TeamListenOutput,target,GameDevicePlan.ValidId(selected)?selected:"",
            Math.Clamp(o.LocalSpeechVolume??(tx?o.VoiceOutputMonitorVolume:route!=null?o.VoiceOutputVolume:60),0,150));
    }

    internal AudioRouting Prepared(AudioRouting? old,string rxName,string txName,bool japan,bool listenReady)
    {
        // Selection of physical/direct/no game never withdraws a previously approved endpoint.
        var previous=old is {Valid:true}?old:null;
        bool rx=previous?.Receive(false)==true||WantsRx&&listenReady;
        bool tx=previous?.Send(false)==true||!japan&&WantsTx;
        string monitor=listenReady?ListenOutput:previous?.PhysicalPlayback??"";
        return new AudioRouting{Mode=(rx,tx) switch{(true,true)=>SarRouteMode.Both,(true,false)=>SarRouteMode.ReceiveOnly,
            (false,true)=>SarRouteMode.SendOnly,_=>SarRouteMode.LocalOnly},RxName=rxName,TxName=txName,KeepPaused=true,
            PhysicalPlayback=monitor};
    }

    // Prepared intent survives a temporarily disconnected monitor. Actual
    // hardware admits only a verified Rx; independently authorized Tx is safe.
    internal static AudioRouting AvailableHardware(AudioRouting plan,bool japan,bool monitorAvailable)=>
        plan with{Mode=(plan.Receive(japan)&&monitorAvailable,plan.Send(japan)) switch{
            (true,true)=>SarRouteMode.Both,(true,false)=>SarRouteMode.ReceiveOnly,
            (false,true)=>SarRouteMode.SendOnly,_=>SarRouteMode.LocalOnly}};

    internal Options Apply(Options o,AudioRouting? plan)=>o with{
        GameVoiceOutputPlan=GameOutput,GameVoiceInputPlan=GameInput,Microphone=Microphone,
        TeamListenOutput=ListenOutput,EnglishDeliveryTarget=Destination,LocalSpeechOutput=LocalOutput,
        LocalSpeechVolume=LocalVolume,AudioRouting=plan
    };
    internal void CopyApplied(Options destination,Options applied)
    {
        destination.GameVoiceOutputPlan=applied.GameVoiceOutputPlan;destination.GameVoiceInputPlan=applied.GameVoiceInputPlan;
        destination.Microphone=applied.Microphone;destination.TeamListenOutput=applied.TeamListenOutput;
        destination.EnglishDeliveryTarget=applied.EnglishDeliveryTarget;destination.LocalSpeechOutput=applied.LocalSpeechOutput;
        destination.LocalSpeechVolume=applied.LocalSpeechVolume;destination.AudioRouting=applied.AudioRouting;
    }

    // Absence/invalid saved IDs remain in the draft and applied model, not as
    // selectable pseudo-devices. In particular, dropping Unspecified from the
    // UI does not turn the first virtual role into a default selection.
    internal static List<GameDeviceChoice> GameChoices(bool output,bool japan,string virtualName,
        IEnumerable<(string Id,string Label)> physical,string? fullVirtualName=null)
    {
        List<GameDeviceChoice> choices=[];
        if(output||!japan)choices.Add(new(new(output?GameDeviceKind.SarRx:GameDeviceKind.SarTx),virtualName)
            {FullLabel=fullVirtualName??virtualName});
        var kind=output?GameDeviceKind.PhysicalPlayback:GameDeviceKind.PhysicalCapture;
        choices.AddRange(physical.Where(p=>GameDevicePlan.ValidId(p.Id)).DistinctBy(p=>p.Id,StringComparer.OrdinalIgnoreCase)
            .Select(p=>new GameDeviceChoice(new(kind,p.Id),p.Label){FullLabel=p.Label+(output?" · 直接收听":" · 本人原声")}));
        return choices;
    }

    internal static List<EnglishDeviceChoice> EnglishChoices(IEnumerable<(string Id,string Label)> physical,string txName,
        string? fullTxName=null)
    {
        var endpoints=physical.Where(d=>GameDevicePlan.ValidId(d.Id)).DistinctBy(d=>d.Id,StringComparer.OrdinalIgnoreCase).ToArray();
        List<EnglishDeviceChoice> choices=[..endpoints.Select(x=>new EnglishDeviceChoice(EnglishDeliveryTarget.Earphones,x.Id,x.Label))];
        choices.Add(new(EnglishDeliveryTarget.Game,"",txName){FullLabel=fullTxName??txName});
        choices.AddRange(endpoints.Select(x=>new EnglishDeviceChoice(EnglishDeliveryTarget.Both,x.Id,x.Label+" + 游戏")
            {FullLabel=x.Label+" + "+(fullTxName??txName)}));
        return choices;
    }
    internal (bool Team,bool Mic) EnabledInputs(Options o,bool receiveReady,bool microphoneReady) =>
        (o.TeamVoiceEnabled&&WantsRx&&receiveReady,o.NeedsMicrophone&&microphoneReady);
}
