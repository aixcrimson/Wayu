using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wayu;

public sealed record Region(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool Within(int w, int h) => Width > 0 && Height > 0 && X >= 0 && Y >= 0 && Width <= w - X && Height <= h - Y;
}

public sealed class VoiceSpeedPreferenceConverter : JsonConverter<int?>
{
    public override int? Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options)
    {
        using var doc=JsonDocument.ParseValue(ref reader);
        return doc.RootElement.ValueKind==JsonValueKind.Number&&doc.RootElement.TryGetInt32(out int value)?value:null;
    }
    public override void Write(Utf8JsonWriter writer,int? value,JsonSerializerOptions options)
    {if(value.HasValue)writer.WriteNumberValue(value.Value);else writer.WriteNullValue();}
}

public sealed class GameVoiceKeyConverter : JsonConverter<int?>
{
    public override bool HandleNull=>true;
    public override int? Read(ref Utf8JsonReader reader,Type type,JsonSerializerOptions options)
    {
        using var doc=JsonDocument.ParseValue(ref reader);
        return doc.RootElement.ValueKind==JsonValueKind.Number&&doc.RootElement.TryGetInt32(out int value)&&TalkKey.ValidPtt(value)?value:0;
    }
    public override void Write(Utf8JsonWriter writer,int? value,JsonSerializerOptions options)
    {if(value.HasValue)writer.WriteNumberValue(value.Value);else writer.WriteNullValue();}
}

public sealed record Options : IJsonOnDeserialized
{
    public const string DefaultBackground = "#808080";
    public const int DefaultBackgroundOpacity = 15;
    public const int DefaultHistoryKey = 0x70; // F1
    public const int DefaultLockKey = 0x71; // F2
    public bool AutoCheckUpdates { get; set; } = true;
    public bool SupportCollapsed { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TrayHideNoticeSeen { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LightTheme { get; set; }
    public DateTimeOffset? LastUpdateCheck { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LastLanguageUpdateCheck { get; set; }
    public const int DefaultPauseKey = 0x72; // F3
    public int PauseKey { get; set; } = DefaultPauseKey;
    public const int DefaultAreaKey = 0x73; // F4
    public int AreaKey { get; set; } = DefaultAreaKey;
    public string ChatDisplay { get; set; } = "";
    public int ScreenW { get; set; }
    public int ScreenH { get; set; }
    public Region? Chat { get; set; }
    // The old field is only a rollback preference for the official Tencent address.
    public string Model { get; set => field = value == "hy-mt3-plus" ? value : "hy-mt3-lite"; } = "hy-mt3-lite";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ModelAccounts? Services { get; set; }
    // Remember non-secret per-provider drafts and Credential GUIDs so switching vendors does not lose saved keys.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, ModelProfile>? SavedModels { get; set; }
    public bool JapanMode { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncomingJapanese { get; set; }
    [JsonIgnore] internal bool OutgoingJapanese => JapanMode;
    [JsonIgnore] internal bool ListenJapanese => JapanMode || IncomingJapanese;
    internal string? ProfileNotice { get; set; }
    internal bool ReadsChat => TextEnabled;
    internal string DictationLabel => OutgoingJapanese ? "中译日" : "中译英";
    internal string VoiceOutputLabel => OutgoingJapanese ? "日文语音输出" : "英文语音输出";
    internal string TargetLanguageLabel => OutgoingJapanese ? "日文" : "英文";

    // Preserve the public allocation identifier for rollback to older versions. Never accept a pasted API secret.
    public string BillingKeyId { get; set => field = Providers.IsAllocationKeyId(value) ? value : ""; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(AudioRoutingConverter))]
    public AudioRouting? AudioRouting { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AudioHostBackground { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AudioHostLogin { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SarInstallGuideSeen { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(GameDevicePlanConverter))]
    public GameDevicePlan? GameVoiceOutputPlan { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(GameDevicePlanConverter))]
    public GameDevicePlan? GameVoiceInputPlan { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(EnglishTargetConverter))]
    public EnglishDeliveryTarget? EnglishDeliveryTarget { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(LocalSpeechOutputConverter))]
    public string? LocalSpeechOutput { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(LocalSpeechVolumeConverter))]
    public int? LocalSpeechVolume { get; set; }
    // TeamInput is retained only for rollback. SAR uses the verified Rx endpoint.
    public string TeamInput { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    // Physical playback endpoint for SAR team monitoring.
    public string TeamListenOutput { get; set; } = "";
    public string Microphone { get; set; } = "";
    public bool DictationEnabled { get; set; }
    public int DictationKey { get; set; } = TalkKey.Mouse4;
    public const int DefaultVoiceOutputPttKey = 'V'; // 0x56
    const int LegacyDefaultVoiceSpeedPercent = 120;
    public const int MinVoiceSpeedPercent = 85;
    public const int DefaultLocalVoiceSpeedPercent = 110;
    public const int MaxLocalVoiceSpeedPercent = 150;
    public const int MaxCloudVoiceSpeedPercent = 135;
    internal static int ClampLocalVoiceSpeed(int value)=>Math.Clamp(value,MinVoiceSpeedPercent,MaxLocalVoiceSpeedPercent);
    internal static int ClampCloudVoiceSpeed(int value)=>Math.Clamp(value,MinVoiceSpeedPercent,MaxCloudVoiceSpeedPercent);
    public const int DefaultCloudVoiceSpeedPercent = 110;
    public const int DefaultVoiceOutputVolume = 100;
    public const int DefaultVoiceOutputMonitorVolume = 60;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool VoiceOutputEnabled { get; set; }

    // 0 表示“跟随中译英快捷键”（默认），非 0 为独立快捷键
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int VoiceOutputKey { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string VoiceOutputDevice { get; set; } = "";

    // 合成引擎："bailian"（默认·阿里云百炼云端）或 "local"（本地轻量免费模型）
    public string VoiceOutputBackend
    {
        get;
        set => field = VoiceTtsBackends.Normalize(value);
    } = VoiceTtsBackends.Bailian;

    // 云端百炼 TTS 配置（仅存非密钥元数据与凭据 GUID，密钥独立存入 Windows 凭据管理器）
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ModelProfile? VoiceSynthesis { get; set; }

    // Non-secret metadata only. Each external provider gets its own TTS
    // Credential GUID, voice choice and Windows credential scope.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string,ModelProfile>? ExternalVoiceSynthesis {get;set;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string,string>? ExternalVoiceIds {get;set;}

    // 云端音色（按所选云端模型与模式自动归一化，与本地音色独立保存，切换引擎不互覆盖）
    public string VoiceOutputCloudVoice
    {
        get;
        set => field = VoiceTtsCatalog.IsKnownBailianVoice(value)
            ? value!
            : VoiceTtsCatalog.ResolveCloudVoice(value, VoiceSynthesis?.Model, OutgoingJapanese).Id;
    } = VoiceTtsCatalog.DefaultCloudVoiceId;

    // 本地轻量免费模型英文音色（旧版如 "am_michael" 自动平滑回退为默认 "Jasper"）
    public string VoiceOutputVoice
    {
        get;
        set => field = VoiceTtsCatalog.ResolveLocalVoice(value).Id;
    } = VoiceTtsCatalog.DefaultLocalVoiceId;

    [JsonIgnore]
    internal bool UsesCloudVoiceOutput => VoiceOutputBackend != VoiceTtsBackends.Local;

    [JsonIgnore]
    internal bool HasSupportedVoiceBackend => VoiceTtsBackends.Supported(VoiceOutputBackend);

    [JsonIgnore]
    internal bool HasSupportedVoiceBackendForMode => HasSupportedVoiceBackend && (!OutgoingJapanese || UsesCloudVoiceOutput);

    [JsonIgnore]
    internal string ActiveVoiceOutputModel => !HasSupportedVoiceBackend?"":VoiceOutputBackend switch{
        VoiceTtsBackends.Local=>VoiceTtsCatalog.LocalPackId,
        VoiceTtsBackends.Bailian=>VoiceTtsCatalog.IsValidCloudModel(VoiceSynthesis?.Model)?VoiceSynthesis!.Model:VoiceTtsCatalog.DefaultCloudModel,
        _=>ExternalVoiceEndpoint.DefaultProfile(VoiceOutputBackend).Model
    };

    [JsonIgnore]
    internal string ActiveVoiceOutputVoice => !HasSupportedVoiceBackend?"":VoiceOutputBackend switch{
        VoiceTtsBackends.Local=>VoiceOutputVoice,
        VoiceTtsBackends.Bailian=>VoiceTtsCatalog.ResolveCloudVoice(VoiceOutputCloudVoice,ActiveVoiceOutputModel,OutgoingJapanese).Id,
        _=>VoiceTtsCatalog.ResolveCloudVoice(ExternalVoiceIds?.GetValueOrDefault(VoiceOutputBackend),ActiveVoiceOutputModel,OutgoingJapanese).Id
    };

    [JsonIgnore]
    internal int EffectiveVoiceOutputSpeed => UsesCloudVoiceOutput&&!VoiceTtsCatalog.SupportsCloudSpeed(ActiveVoiceOutputModel)?100:VoiceOutputSpeedPercent;

    internal void SetVoiceOutputPreset(string id)
    {
        if(!HasSupportedVoiceBackend)return;
        if(VoiceOutputBackend==VoiceTtsBackends.Local)VoiceOutputVoice=id;
        else if(VoiceOutputBackend==VoiceTtsBackends.Bailian)VoiceOutputCloudVoice=VoiceTtsCatalog.ResolveCloudVoice(id,ActiveVoiceOutputModel,OutgoingJapanese).Id;
        else{
            var next=ExternalVoiceIds==null?new Dictionary<string,string>(StringComparer.Ordinal):new(ExternalVoiceIds,StringComparer.Ordinal);
            next[VoiceOutputBackend]=VoiceTtsCatalog.ResolveCloudVoice(id,ActiveVoiceOutputModel,OutgoingJapanese).Id;
            ExternalVoiceIds=next;
        }
    }

    // Defaults and user preferences are separate for local/paid synthesis.
    // A legacy saved 120 is indistinguishable from the old inherited default.
    // Deserialize first, then migrate only non-default legacy values; explicit
    // new-domain values always win regardless of JSON member order.
    int? legacyVoiceSpeed;
    [JsonPropertyName("VoiceOutputSpeedPercent")]
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(VoiceSpeedPreferenceConverter))]
    public int? LegacyVoiceSpeed {get=>null;set=>legacyVoiceSpeed=value.HasValue?ClampCloudVoiceSpeed(value.Value):null;}

    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(VoiceSpeedPreferenceConverter))]
    public int? LocalVoiceSpeedPercent {get;set=>field=value.HasValue?ClampLocalVoiceSpeed(value.Value):null;}

    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(VoiceSpeedPreferenceConverter))]
    public int? CloudVoiceSpeedPercent {get;set=>field=value.HasValue?ClampCloudVoiceSpeed(value.Value):null;}

    void IJsonOnDeserialized.OnDeserialized()
    {
        if(legacyVoiceSpeed is int old&&old!=LegacyDefaultVoiceSpeedPercent)
        {
            LocalVoiceSpeedPercent??=old;
            CloudVoiceSpeedPercent??=old;
        }
        legacyVoiceSpeed=null;
        if(GameVoiceKey==null&&legacyAutoPtt)
            GameVoiceKey=legacyGameKey??DefaultVoiceOutputPttKey;
        legacyAutoPtt=false;legacyGameKey=null;
    }

    internal int VoiceOutputSpeedPercent
    {
        get=>UsesCloudVoiceOutput?CloudVoiceSpeedPercent??DefaultCloudVoiceSpeedPercent:LocalVoiceSpeedPercent??DefaultLocalVoiceSpeedPercent;
        set{if(UsesCloudVoiceOutput)CloudVoiceSpeedPercent=value;else LocalVoiceSpeedPercent=value;}
    }
    public int VoiceOutputVolume
    {
        get;
        set => field = Math.Clamp(value, 20, 150);
    } = DefaultVoiceOutputVolume;

    public bool VoiceOutputMonitor { get; set; } = true;

    public int VoiceOutputMonitorVolume
    {
        get;
        set => field = Math.Clamp(value, 0, 100);
    } = DefaultVoiceOutputMonitorVolume;

    // One choice is the authority: manual (0/absent), or the selected key.
    // Legacy fields are read only, migrated after all JSON members are loaded.
    bool legacyAutoPtt;
    int? legacyGameKey;
    [JsonPropertyName("VoiceOutputAutoPtt")]
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? LegacyAutoPtt {get=>null;set=>legacyAutoPtt=value is {ValueKind:JsonValueKind.True};}
    [JsonPropertyName("VoiceOutputPttKey")]
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(GameVoiceKeyConverter))]
    public int? LegacyGameKey {get=>null;set=>legacyGameKey=value;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(GameVoiceKeyConverter))]
    public int? GameVoiceKey {get;set=>field=value.HasValue?(TalkKey.ValidPtt(value.Value)?value.Value:0):null;}

    [JsonIgnore] internal int GamePttKey=>GameVoiceKey??0;
    [JsonIgnore] internal bool AutoGamePtt=>GamePttKey!=0;

    [JsonIgnore]
    internal int EffectiveVoiceOutputKey => TalkKey.Valid(VoiceOutputKey) ? VoiceOutputKey : DictationKey;

    [JsonIgnore]
    internal bool SupportsVoiceOutput => DictationEnabled &&
        TalkKey.Valid(DictationKey) && TalkKey.Valid(EffectiveVoiceOutputKey);

    [JsonIgnore]
    internal bool CanVoiceOutput => VoiceOutputEnabled && SupportsVoiceOutput;
    public bool TextEnabled { get; set; } = true;
    public bool ChatChineseFilter { get; set; } = true;
    public bool TeamVoiceChineseFilter { get; set; } = true;
    public string ChatNickname { get; set; } = "";
    // Keep the existing cable preference. Legacy SelfVoiceEnabled and PushToTalk fields are ignored.
    [JsonPropertyName("CableVoiceEnabled")]
    public bool TeamVoiceEnabled { get; set; }
    internal bool NeedsMicrophone => DictationEnabled;
    public bool Locked { get; set; } = true;
    public int LockKey { get; set; } = DefaultLockKey;
    public bool HistoryEnabled { get; set; } = true;
    public int HistoryKey { get; set; } = DefaultHistoryKey;
    public double Font { get; set; } = 18;
    public string CaptionBackground
    {
        get;
        set => field = value is { Length: 7 } && value[0] == '#' && value.Skip(1).All(Uri.IsHexDigit)
            ? value.ToUpperInvariant() : DefaultBackground;
    } = DefaultBackground;
    // The legacy CaptionOpacity faded the text as well. Start the new background independently.
    public int BackgroundOpacity { get; set => field = Math.Clamp(value, 0, 100); } = DefaultBackgroundOpacity;
    public double? Left { get; set; }
    public double? Top { get; set; }
    internal void CopyCaptionAppearance(Options source)
    {
        Left = source.Left;
        Top = source.Top;
        Locked = source.Locked;
        Font = source.Font;
        CaptionBackground = source.CaptionBackground;
        BackgroundOpacity = source.BackgroundOpacity;
    }
    public bool SizeMatches(int w, int h) => Chat == null || (ScreenW == w && ScreenH == h);
    public Region ChatArea(int w, int h) => Chat ?? ChatPreset(w, h);
    internal static Region ChatPreset(int w, int h)
    {
        // Scale the reference chat box in physical pixels, independent of desktop DPI.
        int X(int pixels) => (int)Math.Round(pixels * (w / 2560d), MidpointRounding.AwayFromZero);
        int Y(int pixels) => (int)Math.Round(pixels * (h / 1440d), MidpointRounding.AwayFromZero);
        return new(X(54), Y(1063), Math.Max(1, X(556)), Math.Max(1, Y(310)));
    }
    public void ResetAreas()
    {
        ChatDisplay = "";
        ScreenW = ScreenH = 0;
        Chat = null;
    }
    public void Apply(Region box, int w, int h, string display = "")
    {
        if (!box.Within(w, h)) throw new ArgumentException();
        ChatDisplay = display;
        ScreenW = w; ScreenH = h;
        Chat = box;
    }
    public static Options Load() => ProfileStore.Local.Open();
    public void Save() => ProfileStore.Local.Save(this);

    internal static Options Decode(string json)
    {
        using var document = JsonDocument.Parse(json);
        return Decode(document.RootElement);
    }

    internal static Options Decode(JsonElement root)
    {
        var options = root.Deserialize<Options>() ?? throw new JsonException();
        // Only an actual pre-upgrade file may consult the legacy credential.
        if (options.Services == null && (root.TryGetProperty(nameof(Services), out _) ||
            !root.TryGetProperty(nameof(Model), out var old) || old.GetString() is not ("hy-mt3-lite" or "hy-mt3-plus")))
            options.Services = ModelAccounts.Defaults();
        return options;
    }

    internal static Options Load(string path)
    {
        try { return Decode(File.ReadAllText(path)); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return new() { Services = ModelAccounts.Defaults() };
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException)
        {
            return new() { Services = ModelAccounts.Defaults() };
        }
    }
}

internal interface IModelVault
{
    string? Read(string target);
    bool Write(string target, string key);
}

internal sealed class Vault : IModelVault
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Credential
    {
        public uint Flags, Type;
        public string Target;
        public nint Comment;
        public long Written;
        public int Size;
        public nint Blob;
        public uint Persist, Count;
        public nint Attributes, Alias;
        public string User;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredRead(string target, uint type, uint flags, out nint data);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredWrite(ref Credential credential, uint flags);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredDelete(string target, uint type, uint flags);
    [DllImport("advapi32.dll")] static extern void CredFree(nint ptr);

    public string? Read(string target)
    {
        if (!CredRead(target, 1, 0, out var data)) return Marshal.GetLastWin32Error() == 1168 ? "" : null;
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(data);
            return Marshal.PtrToStringUni(credential.Blob, credential.Size / 2) ?? "";
        }
        finally { CredFree(data); }
    }
    public bool Write(string target, string key)
    {
        if (key.Length == 0) return CredDelete(target, 1, 0) || Marshal.GetLastWin32Error() == 1168;
        var c = new Credential
        {
            Type = 1,
            Target = target,
            User = "Wayu",
            Persist = 2,
            Size = key.Length * 2,
            Blob = Marshal.StringToCoTaskMemUni(key)
        };
        try { return CredWrite(ref c, 0); }
        finally { Marshal.ZeroFreeCoTaskMemUnicode(c.Blob); }
    }
}
