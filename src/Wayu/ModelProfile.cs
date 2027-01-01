using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Wayu;

// No secrets in these records. Keys live in Windows Credential Manager.
public sealed record ModelProfile
{
    public string Provider { get; init; } = "";
    public string Address { get; init; } = "";
    public string Model { get; init; } = "";
    public string Protocol { get; init; } = "";
    public string ModelsPath { get; init; } = "";
    public string Workspace { get; init; } = "";
    public bool LocalWithoutKey { get; init; }
    public bool FreeFallback { get; init; }
    public Guid Credential { get; init; }
    internal bool IsUnconfiguredBailian => Provider == "bailian" && Workspace == "" &&
        Address == "" && Credential == Guid.Empty && !LocalWithoutKey && ModelsPath == "";
}

public sealed record ModelAccounts(ModelProfile Translation, ModelProfile Speech)
{
    internal ModelProfile For(bool voice) => voice ? Speech : Translation;
    internal ModelAccounts Change(bool voice, ModelProfile item) =>
        voice ? this with { Speech = item } : this with { Translation = item };

    internal static ModelAccounts Defaults() =>
        new(Providers.DeepSeek.Preset(false), Providers.Bailian.Preset(true));

    internal static ModelAccounts LegacyTencent(string? legacy = null) =>
        new(Providers.Tencent.Preset(false) with { Model = legacy is "hy-mt3-lite" or "hy-mt3-plus" ? legacy : Providers.Tencent.Text[0] },
            Providers.Tencent.Preset(true));
}

internal sealed record Provider(string Id, string Name, string Address, string[] Text, string[]? Audio = null,
    string TextProtocol = "chat", string AudioProtocol = "hy", bool LocalDefault = false)
{
    public bool Supports(bool voice) => voice ? Audio != null : Text.Length > 0;
    public string[] Models(bool voice) => voice ? Audio ?? [] : Text;
    public ModelProfile Preset(bool voice) => new()
    {
        Provider = Id, Address = Address, Model = Models(voice).FirstOrDefault() ?? "",
        Protocol = voice ? AudioProtocol : TextProtocol, LocalWithoutKey = LocalDefault
    };
}

internal static partial class Providers
{
    internal static string CleanKeyInput(string raw)
    {
        var key = raw.Trim();
        return key.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? key[7..].Trim() : key;
    }

    internal static string CleanBailianWorkspace(string raw)
    {
        var value = raw.Trim().ToLowerInvariant();
        const string suffix = ".cn-beijing.maas.aliyuncs.com";
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
            uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Host.EndsWith(suffix, StringComparison.Ordinal))
            return uri.Host[..^suffix.Length];
        return value;
    }

    public const string HyAsr = "hy-asr-3.0";
    // Display label only. The ASR tool accepts no model or language parameter.
    public const string DeepSeekAsr = "DeepSeek ASR";
    public const string QwenAudioAsr = "qwen-audio-3.1-asr-flash";
    public const string QwenAsr = "qwen3-asr-flash";
    public const string SiliconQwenAsr = "Qwen/Qwen3-ASR-1.7B";
    public const string SiliconSenseVoice = "FunAudioLLM/SenseVoiceSmall";
    public const string SiliconDeepSeek = "deepseek-ai/DeepSeek-V4.1-Flash";
    public const string SiliconHunyuan = "tencent/Hunyuan-MT-7B";
    public const string SiliconId = "silicon";
    public const string SiliconAsrProtocol = "silicon-asr";
    public static readonly Provider Bailian = new("bailian", "阿里云百炼（北京）", "",
        ["qwen-flash", "qwen3.7-flash", "qwen3.8-flash", "qwen-mt-flash"], [QwenAudioAsr, QwenAsr], AudioProtocol: "qwen");
    public static readonly Provider Tencent = new("tencent", "腾讯云 TokenHub（广州）", "https://tokenhub.tencentmaas.com/v1",
        ["hy-mt3-pro", "hy4-flash", "hy-mt3-lite"], [HyAsr], AudioProtocol: "hy");
    public static readonly Provider DeepSeek = new("deepseek", "DeepSeek", "https://api.deepseek.com",
        ["deepseek-flash", "deepseek-v4-pro"], [DeepSeekAsr], AudioProtocol: "deepseek-asr");
    public static readonly Provider Silicon = new(SiliconId, "硅基流动", "https://api.siliconflow.cn/v1",
        [SiliconDeepSeek, SiliconHunyuan], [SiliconQwenAsr, SiliconSenseVoice], AudioProtocol: SiliconAsrProtocol);
    public static readonly Provider Ollama = new("ollama", "Ollama（本地）", "http://127.0.0.1:11434/v1",
        ["qwen2.5:7b", "qwen3:4b", "qwen2.5:3b", "gemma3:4b"], LocalDefault: true);
    public static readonly Provider LmStudio = new("lmstudio", "LM Studio（本地）", "http://127.0.0.1:1234/v1",
        ["qwen2.5-7b-instruct", "qwen3-4b"], LocalDefault: true);
    public static readonly Provider Free = new("free", "免密钥机翻（Bing / Google）", "https://cn.bing.com/translator",
        ["bing-auto", "google-auto"], TextProtocol: "web", LocalDefault: true);
    public static readonly Provider Whisper = new("whisper", "本地离线语音（Whisper）", "local://whisper",
        [], ["base", "small", "tiny", "medium", "large-v3-turbo"], AudioProtocol: "whisper", LocalDefault: true);
    public static readonly Provider[] All = [Bailian, DeepSeek, Tencent, Silicon, Ollama, LmStudio, Free, Whisper];

    public static bool IsSiliconHunyuan(ModelProfile profile) => profile.Provider == SiliconId && profile.Model == SiliconHunyuan;

    // Display only. New presets must be checked for prompt and terminology support before being marked.
    internal static bool IsRecommendedModel(string provider, bool voice, string model) => (provider, voice, model) switch
    {
        ("bailian", true, QwenAudioAsr or QwenAsr) => true,
        // A domain hint or fixed MT template alone doesn't establish support for custom instructions with terms.
        ("bailian", false, "qwen-flash" or "qwen3.7-flash" or "qwen3.8-flash") => true,
        ("deepseek", false, "deepseek-flash" or "deepseek-v4-pro") => true,
        ("tencent", false, "hy4-flash") => true,
        (SiliconId, false, SiliconDeepSeek) => true,
        ("ollama", false, "qwen2.5:7b") => true,
        ("free", false, "bing-auto") => true,
        ("whisper", true, "base") => true,
        _ => false
    };

    public static Provider? Find(string id, bool voice) => All.FirstOrDefault(p => p.Id == id && p.Supports(voice));
    public static readonly Dictionary<string, string> Protocols = new()
    {
        ["chat"] = "Chat Completions", ["web"] = "免密钥网页翻译",
        ["hy"] = "TokenHub 同步识别", ["qwen"] = "千问 ASR",
        ["deepseek-asr"] = "DeepSeek ASR", [SiliconAsrProtocol] = "硅基流动音频转写",
        ["whisper"] = "本地离线 Whisper"
    };
    public static bool VoiceProtocol(string protocol) => protocol is "hy" or "qwen" or "deepseek-asr" or SiliconAsrProtocol or "whisper";
    public static string BailianBase(string workspace) => workspace.Length == 0 ? "" :
        $"https://{workspace}.cn-beijing.maas.aliyuncs.com/compatible-mode/v1";

    [GeneratedRegex(@"\Aak-[0-9]{8}-[0-9a-fA-F]{32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex AllocationKeyIdPattern();

    internal static bool IsAllocationKeyId(string? value) =>
        value is { Length: 44 } && AllocationKeyIdPattern().IsMatch(value);

    internal static bool ContainsKey(string? text, string key) =>
        !string.IsNullOrEmpty(text) && key.Length > 0 &&
        (text == key || key.Length >= 8 && text.Contains(key, StringComparison.Ordinal));

    public static bool LooksLikeSecret(string value) =>
        value.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith("AKID", StringComparison.Ordinal) ||
        value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
        IsAllocationKeyId(value);

    public static bool ValidModel(string? name) => name is { Length: > 0 and <= 200 } &&
        !LooksLikeSecret(name) && !name.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '?' or '#' or '\\' or '@');

    public static void ValidateKey(string key)
    {
        if (key.Length == 0) throw new HubException("请填写此服务的 API 密钥。", reason: "missing_key");
        if (key.Length > 1200 || key.Any(c => c is < '!' or > '~') ||
            key.StartsWith("AKID", StringComparison.Ordinal) || IsAllocationKeyId(key))
            throw new HubException("请填写完整 API 密钥，不能使用 Key ID 或云账号凭据。", reason: "invalid_credential");
    }
}

internal sealed partial record ModelEndpoint(bool Voice, ModelProfile Profile, Uri Request, Uri? Directory)
{
    // Bind credentials to the effective targets, including the model catalog, tenant and protocol.
    // Do not use a caller-supplied credential name, or a case-insensitive URL path comparison.
    public string Scope => string.Join('\n', Voice ? "speech" : "translation", Profile.Provider,
        Profile.Protocol, Profile.Workspace, Request.AbsoluteUri, Directory?.AbsoluteUri ?? "", Profile.LocalWithoutKey.ToString());

    public string Target(Guid credential) =>
        $"Wayu/Models/{(Voice ? "Speech" : "Translation")}/{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Scope)))}/{credential:N}";

    public bool OfficialTencent => Profile.Provider == "tencent" && Profile.Address == Providers.Tencent.Address;
    public bool OfficialDeepSeek => Profile.Provider == "deepseek" && Profile.Address == Providers.DeepSeek.Address;
    public bool OfficialSilicon => Profile.Provider == Providers.SiliconId && Profile.Address == Providers.Silicon.Address;
    public bool OfficialBailian => Profile.Provider == "bailian" && Profile.Workspace.Length > 0 &&
        Profile.Address == Providers.BailianBase(Profile.Workspace);
    public bool IsBailianAudioAsr => Profile.Provider == "bailian" && Voice && IsQwenAudioAsr(Profile.Model);
    // Keep Scope anchored on Request so qwen3-asr-flash and qwen-audio-3.1-asr-flash share the workspace credential.
    public Uri EffectiveRequest => IsBailianAudioAsr
        ? new Uri(Request, "/api/v1/services/aigc/multimodal-generation/generation")
        : Request;

    public void ValidateCredential(string key)
    {
        if (Profile.LocalWithoutKey) return;
        Providers.ValidateKey(key);
        if (Providers.ContainsKey(Profile.Model, key) || Providers.ContainsKey(Profile.Workspace, key) ||
            key.Length >= 8 && (Request.AbsolutePath.Contains(key, StringComparison.Ordinal) ||
                Directory?.AbsolutePath.Contains(key, StringComparison.Ordinal) == true))
            throw new HubException("请只在密钥栏中填写 API 密钥。", reason: "invalid_credential");
    }

    static readonly Dictionary<string, string> Routes = new()
    {
        ["chat"] = "/chat/completions", ["web"] = "/ttranslatev3",
        ["hy"] = "/tenlai/asrproxy/hy/sentence_recognition", ["qwen"] = "/chat/completions",
        ["deepseek-asr"] = "/v1/tools/asr", [Providers.SiliconAsrProtocol] = "/audio/transcriptions",
        ["whisper"] = "/whisper"
    };

    public static bool IsLocal(string? address)
    {
        if (address == null || !address.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            address.Any(c => c <= 32 || c >= 127 || c is '\\' or '@' or '#' or '?' or '%') ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0 || uri.Port == 0)
            return false;
        if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (!System.Net.IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip)) return false;
        if (System.Net.IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
        byte[] b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 192 && b[1] == 168) || (b[0] == 172 && b[1] is >= 16 and <= 31);
    }

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,61}\z")]
    private static partial Regex BailianWorkspacePattern();

    [GeneratedRegex(@"\Aqwen3-asr-flash(-[0-9]{4}-[0-9]{2}-[0-9]{2})?\z")]
    private static partial Regex QwenSyncPattern();

    [GeneratedRegex(@"\Aqwen-audio-3\.1-asr-flash(-[0-9]{4}-[0-9]{2}-[0-9]{2})?\z")]
    private static partial Regex QwenAudioAsrPattern();

    static bool SafePath(string path) => path.Length <= 1024 && path.StartsWith('/') &&
        !path.Contains("//") && path.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '/' or '.' or '~' or ':') &&
        path.Split('/').All(s => s is not ("." or "..") && !Providers.LooksLikeSecret(s));

    public static ModelEndpoint Resolve(ModelProfile profile, bool voice, bool requireModel = true)
    {
        var provider = Providers.Find(profile.Provider, voice) ?? throw new HubException("请选择支持此功能的服务厂商。");
        if (profile.Protocol == null || !Routes.TryGetValue(profile.Protocol, out var route) ||
            Providers.VoiceProtocol(profile.Protocol) != voice ||
            profile.Protocol != (voice ? provider.AudioProtocol : provider.TextProtocol))
            throw new HubException("接口协议与所选服务不匹配。");

        var workspace = profile.Workspace;
        if (workspace == null || workspace.Length > 80 || Providers.LooksLikeSecret(workspace) ||
            (provider.Id switch
            {
                "bailian" => !BailianWorkspacePattern().IsMatch(workspace) ||
                    profile.Address != Providers.BailianBase(workspace),
                _ => workspace.Length > 0
            })) throw new HubException("请检查业务空间 ID。");

        string model = profile.Model?.Trim() ?? "";
        if (provider.Id == "free")
        {
            if (profile.Address != Providers.Free.Address || !profile.LocalWithoutKey || !string.IsNullOrEmpty(profile.ModelsPath))
                throw new HubException("免密钥机翻无需更改服务地址或密钥。");
            if (requireModel && !Providers.ValidModel(model))
                throw new HubException("请选择或填写正确的模型名称。");
            return new(false, profile with { Address = Providers.Free.Address, Model = model }, new Uri(Providers.Free.Address), null);
        }
        if (provider.Id == "whisper")
        {
            if (profile.Address != Providers.Whisper.Address || !profile.LocalWithoutKey || !string.IsNullOrEmpty(profile.ModelsPath))
                throw new HubException("本地离线语音无需更改服务地址或密钥。");
            if (requireModel && !Providers.ValidModel(model))
                throw new HubException("请选择或填写正确的离线语音模型名称。");
            return new(true, profile with { Address = Providers.Whisper.Address, Model = model }, new Uri(Providers.Whisper.Address), null);
        }

        string address = profile.Address ?? "";
        if (address.Length == 0) throw new HubException("请填写 API 地址。");
        bool local = IsLocal(address);
        if (local != profile.LocalWithoutKey || local && provider.Id is not ("ollama" or "lmstudio"))
            throw new HubException("远程服务请使用 HTTPS 并提供 API 密钥。");
        int scheme = address.IndexOf("://", StringComparison.Ordinal);
        int slash = scheme < 0 ? -1 : address.IndexOf('/', scheme + 3);
        if (address.Length > 1024 || address.Any(c => c <= 32 || c >= 127 || c is '\\' or '@' or '#' or '?' or '%') ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            (!local && !address.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            uri.UserInfo.Length > 0 || uri.Port == 0 || Providers.LooksLikeSecret(uri.Host) ||
            slash >= 0 && !SafePath(address[slash..]))
            throw new HubException("请使用完整的 HTTPS 地址，不含账号、密钥、查询参数或片段。");

        if (profile.ModelsPath == null || profile.ModelsPath.Length > 0)
            throw new HubException("当前版本不再支持自定义模型列表路径。");
        if (provider.Id == "deepseek" && voice)
        {
            // The fixed ASR label is never sent as a model ID. Preserve the previous local preset's scope.
            if (model == "ASR（自动语种）") model = Providers.DeepSeekAsr;
            if (requireModel && model != Providers.DeepSeekAsr)
                throw new HubException("DeepSeek 语音识别只支持自动识别语种。");
        }
        else if (requireModel)
        {
            if (!Providers.ValidModel(model)) throw new HubException("请选择或填写正确的模型名称。");
            if (provider.Id == Providers.SiliconId && !provider.Models(voice).Contains(model, StringComparer.Ordinal))
                throw new HubException("请选择硅基流动列表中的模型。");
            if (provider.Id == "tencent" && voice && model != Providers.HyAsr)
                throw new HubException("腾讯云同步识别目前仅支持 hy-asr-3.0。");
            if (provider.Id == "bailian" && voice && !QwenSync(model))
                throw new HubException("请选择同步识别模型 qwen-audio-3.1-asr-flash 或 qwen3-asr-flash。");
        }
        string root = uri.AbsoluteUri.TrimEnd('/');
        if (provider.Id is "ollama" or "lmstudio" && uri.AbsolutePath == "/") root += "/v1";
        if (root.EndsWith(route, StringComparison.Ordinal)) root = root[..^route.Length];
        else if (Routes.Values.Any(r => root.EndsWith(r, StringComparison.OrdinalIgnoreCase)))
            throw new HubException("API 地址与当前协议不匹配，请填写基址。");
        if (root.EndsWith("/v1/v1", StringComparison.OrdinalIgnoreCase))
            throw new HubException("API 地址中重复填写了 /v1。");
        if (profile.Protocol == "deepseek-asr" && root.EndsWith("/v1", StringComparison.Ordinal))
            root = root[..^3];
        if (provider.Id == Providers.SiliconId && root != Providers.Silicon.Address)
            throw new HubException("硅基流动仅支持中国站官方 API 地址。");
        var request = new Uri(root + route);
        // Keep Directory in Scope so existing Bailian and Tencent Credential Manager targets stay identical.
        Uri list = provider.Id == "bailian" ? new Uri(uri, "/api/v1/models") : new Uri(root + "/models");
        if (list.GetLeftPart(UriPartial.Authority) != request.GetLeftPart(UriPartial.Authority))
            throw new HubException("模型列表必须使用相同的服务地址。");
        return new(voice, profile with { Address = root, Model = model }, request, list);
    }

    public static bool IsQwenAudioAsr(string id) => QwenAudioAsrPattern().IsMatch(id);
    public static bool QwenSync(string id) => QwenSyncPattern().IsMatch(id) || IsQwenAudioAsr(id);
}
