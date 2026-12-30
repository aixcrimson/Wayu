using System.Text.RegularExpressions;

namespace Wayu;

internal sealed record VoiceTtsChoice(string Id, string Label);

internal static class VoiceTtsBackends
{
    internal const string Bailian = "bailian";
    internal const string Local = "local";
    internal const string Silicon = ExternalVoiceEndpoint.SiliconId;
    internal const string Tencent = ExternalVoiceEndpoint.TencentId;
    internal const string DeepSeek=ExternalVoiceEndpoint.DeepSeekId;
    // Real TokenHub protocol and A/B passed. Like the other explicit cloud
    // candidates, selecting it does not enable streaming or import any key.
    // One fixed catalog, in recommendation order. The selected/default backend is separate.
    internal static readonly VoiceTtsChoice[] DisplayChoices = [
        new(Local, "本地轻量模型（免费离线）"),
        new(Bailian, "阿里云百炼（默认）"),
        new(Silicon, "硅基流动（云端候选）"),
        new(Tencent, "腾讯云 TokenHub（云端候选）"),
        new(DeepSeek, "DeepSeek（云端候选）")
    ];
    internal static readonly VoiceTtsChoice[] JapanDisplayChoices = [
        new(Local, "本地轻量模型（仅英语）"),
        new(Bailian, "阿里云百炼（默认）"),
        new(Silicon, "硅基流动（云端候选）"),
        new(Tencent, "腾讯云 TokenHub（云端候选）"),
        new(DeepSeek, "DeepSeek（云端候选）")
    ];
    internal static VoiceTtsChoice[] DisplayChoicesFor(bool japan) => japan ? JapanDisplayChoices : DisplayChoices;
    internal static readonly string[] Choices = DisplayChoices.Select(c => c.Id).ToArray();
    internal static bool Supported(string backend)=>Choices.Contains(backend,StringComparer.Ordinal);
    internal static bool IsExternal(string backend)=>backend is Silicon or Tencent or DeepSeek;
    internal static string Name(string backend)=>backend switch{Bailian=>"阿里云百炼",Silicon=>"硅基流动",Tencent=>"腾讯云 TokenHub",DeepSeek=>"DeepSeek",Local=>"本地轻量模型",_=>"未知厂商"};
    internal static string Normalize(string? value)
    {
        if (string.Equals(value, Local, StringComparison.OrdinalIgnoreCase)) return Local;
        if (string.Equals(value, Bailian, StringComparison.OrdinalIgnoreCase)) return Bailian;
        if (string.Equals(value, Silicon, StringComparison.OrdinalIgnoreCase)) return Silicon;
        if (string.Equals(value, Tencent, StringComparison.OrdinalIgnoreCase)) return Tencent;
        if (string.Equals(value, DeepSeek, StringComparison.OrdinalIgnoreCase)) return DeepSeek;
        return value is { Length: > 0 and <= 64 } &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') &&
            !Providers.LooksLikeSecret(value) ? value : "unsupported";
    }
}

internal sealed record TtsModelFileSpec(
    string RelativePath,
    long Size,
    string Sha256,
    IReadOnlyList<string> MirrorUrls);

internal sealed record VoicePreset(string Id, string Label, string Gender, string Key);

internal static partial class VoiceTtsCatalog
{
    internal const int SampleRate = 24000;
    internal const string BailianProtocol = "bailian-tts";
    internal const string BailianAudio31Tts = "qwen-audio-3.1-tts-flash";
    internal const string BailianQwen3Tts = "qwen3-tts-flash";
    internal const string DefaultCloudModel = BailianAudio31Tts;
    internal static readonly VoiceTtsChoice[] CloudModelChoices = [
        new(BailianAudio31Tts, "qwen-audio-3.1-tts-flash（推荐 · 按 Token 计费更低、支持语速）"),
        new(BailianQwen3Tts, "qwen3-tts-flash（按字符计费）")
    ];
    internal const string DefaultCloudVoiceId = "Andy_v3.1";
    internal static readonly VoicePreset[] SiliconVoices=[
        new("alex","Alex（英文男声）","M","alex"),new("anna","Anna（英文女声）","F","anna")
    ];
    internal static readonly VoicePreset[] SiliconJapanVoices=[
        new("alex","Alex（多语男声）","M","alex"),new("anna","Anna（多语女声）","F","anna")
    ];
    internal static readonly VoicePreset[] TencentVoices=[
        new("English_Trustworth_Man","English Trustworth Man（英文男声）","M","English_Trustworth_Man"),
        new("English_Upbeat_Woman","English Upbeat Woman（英文女声）","F","English_Upbeat_Woman")
    ];
    internal static readonly VoicePreset[] TencentJapanVoices=[
        new("English_Trustworth_Man","English Trustworth Man（多语男声）","M","English_Trustworth_Man"),
        new("English_Upbeat_Woman","English Upbeat Woman（多语女声）","F","English_Upbeat_Woman")
    ];
    internal static readonly VoicePreset[] DeepSeekVoices=[
        new("tide","Tide（英文男声）","M","tide"),new("stella","Stella（英文女声）","F","stella")
    ];
    internal static readonly VoicePreset[] DeepSeekJapanVoices=[
        new("tide","Tide（多语男声）","M","tide"),new("stella","Stella（多语女声）","F","stella")
    ];
    internal static bool IsKnownCloudModel(string? modelId)=>IsValidCloudModel(modelId)||modelId is ExternalVoiceEndpoint.SiliconModel or ExternalVoiceEndpoint.TencentModel or ExternalVoiceEndpoint.DeepSeekModel;
    internal static bool IsKnownBailianVoice(string? voice)=>Audio31CloudVoices.Any(v=>v.Id==voice)||Qwen3CloudVoices.Any(v=>v.Id==voice)||Qwen3JapanCloudVoices.Any(v=>v.Id==voice);
    internal static bool IsKnownVoice(string? voice)=>IsKnownBailianVoice(voice)||
        LocalVoices.Any(v=>v.Id==voice)||SiliconVoices.Any(v=>v.Id==voice)||TencentVoices.Any(v=>v.Id==voice)||DeepSeekVoices.Any(v=>v.Id==voice);

    // qwen-audio-3.1-tts-flash 官方精品音色（华北2 北京地域支持）
    internal static readonly VoicePreset[] Audio31CloudVoices = [
        new("Andy_v3.1",  "Andy（美式男声 · 推荐）", "M", "Andy_v3.1"),
        new("Brian_v3.1", "Brian（沉稳美式男声）",   "M", "Brian_v3.1"),
        new("David_v3.1", "David（饱满美式男声）",   "M", "David_v3.1"),
        new("Abby_v3.1",  "Abby（自然美式女声）",    "F", "Abby_v3.1"),
        new("Ava_v3.1",   "Ava（明快美式女声）",     "F", "Ava_v3.1"),
        new("Emily_v3.1", "Emily（干练英式女声）",   "F", "Emily_v3.1")
    ];
    internal static readonly VoicePreset[] Audio31JapanCloudVoices = [
        new("Andy_v3.1",  "Andy（男声 · 推荐）", "M", "Andy_v3.1"),
        new("Brian_v3.1", "Brian（沉稳男声）",   "M", "Brian_v3.1"),
        new("David_v3.1", "David（饱满男声）",   "M", "David_v3.1"),
        new("Abby_v3.1",  "Abby（自然女声）",    "F", "Abby_v3.1"),
        new("Ava_v3.1",   "Ava（明快女声）",     "F", "Ava_v3.1"),
        new("Emily_v3.1", "Emily（干练女声）",   "F", "Emily_v3.1")
    ];

    // qwen3-tts-flash 兼容备选音色
    internal static readonly VoicePreset[] Qwen3CloudVoices = [
        new("Aiden",    "Aiden（美语男声 · 默认）", "M", "Aiden"),
        new("Jennifer", "Jennifer（美语女声）",     "F", "Jennifer"),
        new("Ethan",    "Ethan（阳光男声）",        "M", "Ethan"),
        new("Ryan",     "Ryan（活力男声）",         "M", "Ryan"),
        new("Cherry",   "Cherry（亲切女声）",       "F", "Cherry"),
        new("Serena",   "Serena（温柔女声）",       "F", "Serena")
    ];
    internal static readonly VoicePreset[] Qwen3JapanCloudVoices = [
        new("Ono Anna", "Ono Anna（日语女声 · 默认）", "F", "Ono Anna"),
        new("Cherry",   "Cherry（多语女声）",          "F", "Cherry"),
        new("Ethan",    "Ethan（多语男声）",           "M", "Ethan"),
        new("Jennifer", "Jennifer（多语女声）",        "F", "Jennifer"),
        new("Ryan",     "Ryan（多语男声）",            "M", "Ryan"),
        new("Serena",   "Serena（多语女声）",          "F", "Serena")
    ];
    internal static string SampleText(bool japan) => japan ? "ミッド2人、B1人" : "Two mid, one B";

    internal const string LocalPackId = "kitten-en-v1";
    internal const string DefaultLocalVoiceId = "Jasper";
    internal const int LocalStyleDim = 256;

    internal static readonly VoicePreset[] LocalVoices = [
        new("Jasper", "Jasper（轻量男声 · 默认）", "M", "expr-voice-2-m"),
        new("Bruno",  "Bruno（低沉男声）",          "M", "expr-voice-3-m"),
        new("Bella",  "Bella（清晰女声）",          "F", "expr-voice-2-f"),
        new("Luna",   "Luna（明快女声）",           "F", "expr-voice-3-f")
    ];

    static readonly string[] KittenMirrors = [
        "https://www.modelscope.cn/models/KittenML/kitten-tts-nano-0.8-fp32/resolve/master/",
        "https://huggingface.co/KittenML/kitten-tts-nano-0.8-fp32/resolve/main/"
    ];

    const string CmuCommit = "0f8072f814306c5ee4fbf992ed853601b12c01f9";
    static readonly string[] CmuMirrors = [
        $"https://cdn.jsdelivr.net/gh/cmusphinx/cmudict@{CmuCommit}/",
        $"https://raw.githubusercontent.com/cmusphinx/cmudict/{CmuCommit}/"
    ];

    internal static readonly TtsModelFileSpec[] LocalFiles = [
        new("kitten_tts_nano_v0_8.onnx", 56_767_095,
            "320564D2615F235DE972CA27A7F39551C94185CFA24CA85B07A29084135F1E5E",
            KittenMirrors.Select(r => r + "kitten_tts_nano_v0_8.onnx").ToArray()),
        new("voices.npz", 3_278_902,
            "8AA7CEE235ABB0739CB51E6559685F65A4DACD95568833D05699B1633F519B3F",
            KittenMirrors.Select(r => r + "voices.npz").ToArray()),
        new("config.json", 688,
            "B66006CCBECCD4DE5FC3C9272059C47F5725DF7215FD889785C03602652FAB64",
            KittenMirrors.Select(r => r + "config.json").ToArray()),
        new("cmudict.dict", 3_618_488,
            "81917843C7F44CE2B094AC63873C2C7A4CF802040792C455BA3CA406891C3D22",
            CmuMirrors.Select(r => r + "cmudict.dict").ToArray())
    ];

    static readonly string[] AllowedHosts = [
        "modelscope.cn", "aliyuncs.com", "huggingface.co", "hf.co",
        "cloudfront.net", "amazonaws.com", "cdn.jsdelivr.net", "raw.githubusercontent.com"
    ];

    [GeneratedRegex(@"\Aqwen-audio-3\.1-tts-flash(-[0-9]{4}-[0-9]{2}-[0-9]{2})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Audio31TtsModelRegex();

    [GeneratedRegex(@"\Aqwen3-tts-flash(-[0-9]{4}-[0-9]{2}-[0-9]{2})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Qwen3TtsModelRegex();

    internal static bool IsAudio31Model(string? id) =>
        !string.IsNullOrWhiteSpace(id) && Audio31TtsModelRegex().IsMatch(id.Trim());

    internal static bool IsQwen3Model(string? id) =>
        !string.IsNullOrWhiteSpace(id) && Qwen3TtsModelRegex().IsMatch(id.Trim());

    internal static bool IsValidCloudModel(string? id) => IsAudio31Model(id) || IsQwen3Model(id);

    internal static bool SupportsCloudSpeed(string? modelId) => IsAudio31Model(modelId)||modelId==ExternalVoiceEndpoint.SiliconModel;

    internal static VoicePreset[] CloudVoicesFor(string? modelId, bool japan = false) =>
        modelId == ExternalVoiceEndpoint.SiliconModel ? (japan ? SiliconJapanVoices : SiliconVoices) :
        modelId == ExternalVoiceEndpoint.TencentModel ? (japan ? TencentJapanVoices : TencentVoices) :
        modelId == ExternalVoiceEndpoint.DeepSeekModel ? (japan ? DeepSeekJapanVoices : DeepSeekVoices) :
        IsQwen3Model(modelId) ? (japan ? Qwen3JapanCloudVoices : Qwen3CloudVoices) :
        (japan ? Audio31JapanCloudVoices : Audio31CloudVoices);

    internal static VoicePreset ResolveCloudVoice(string? id, string? modelId = null, bool japan = false)
    {
        var list = CloudVoicesFor(modelId, japan);
        return list.FirstOrDefault(v => string.Equals(v.Id, id, StringComparison.Ordinal)) ?? list[0];
    }

    internal static VoicePreset ResolveLocalVoice(string? id) =>
        LocalVoices.FirstOrDefault(v => string.Equals(v.Id, id, StringComparison.Ordinal)) ?? LocalVoices[0];

    internal static bool IsCatalogLocked(IReadOnlyList<TtsModelFileSpec> files) =>
        files.Count > 0 && files.All(f =>
            f.Size > 0 && f.Sha256.Length == 64 && f.Sha256.All(Uri.IsHexDigit) && f.MirrorUrls.Count > 0);

    internal static bool IsAllowedDownloadUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri || !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
            uri.UserInfo.Length > 0 || uri.Port != 443) return false;
        string host = uri.Host;
        return AllowedHosts.Any(h =>
            host.Equals(h, StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase));
    }
}
