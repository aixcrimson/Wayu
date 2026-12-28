using System.Security.Cryptography;
using System.Text;

namespace Wayu;

// New cloud TTS profiles use their own credential namespace, independent of
// ASR/MT and the already shipped Bailian TTS profile.
internal sealed class ExternalVoiceEndpoint
{
    internal const string SiliconId="silicon",SiliconModel="FunAudioLLM/CosyVoice2-0.5B";
    internal const string SiliconProtocol="silicon-tts";
    internal const string TencentId="tencent",TencentModel="minimax-speech-2.8-turbo",TencentProtocol="tokenhub-tts";
    internal static readonly Uri TencentRequest=new("wss://tokenhub.tencentmaas.com/v1/wand/ws/"+TencentModel);
    internal const string DeepSeekId="deepseek",DeepSeekModel="deepseek-tts",DeepSeekProtocol="deepseek-tts";
    internal static readonly Uri DeepSeekRequest=new("wss://api.deepseek.com/v1/tools/tts");
    internal static readonly Uri SiliconRequest=new("https://api.siliconflow.cn/v1/audio/speech");

    internal ModelProfile Profile{get;}
    internal Uri Request{get;}
    internal string Scope=>string.Join('\n',"voice_output",Profile.Provider,Profile.Protocol,Profile.Model,Request.AbsoluteUri);
    internal string Target(Guid id)=>$"Wayu/Models/VoiceOutput/{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Scope)))}/{id:N}";

    internal static ModelProfile DefaultProfile(string provider)=>provider switch{
        SiliconId=>new(){Provider=SiliconId,Protocol=SiliconProtocol,Address=Providers.Silicon.Address,Model=SiliconModel},
        TencentId=>new(){Provider=TencentId,Protocol=TencentProtocol,Address=Providers.Tencent.Address,Model=TencentModel},
        DeepSeekId=>new(){Provider=DeepSeekId,Protocol=DeepSeekProtocol,Address=Providers.DeepSeek.Address,Model=DeepSeekModel},
        _=>throw new HubException("未知云端语音合成厂商。",reason:"tts_backend_unsupported")
    };

    internal ExternalVoiceEndpoint(ModelProfile profile)
    {
        var expected=DefaultProfile(profile.Provider);
        if(profile.Protocol!=expected.Protocol||profile.Model!=expected.Model||profile.Address!=expected.Address||
           profile.Workspace!=""||profile.ModelsPath!=""||profile.LocalWithoutKey)
            throw new HubException("请检查独立语音合成配置。",reason:"tts_backend_unsupported");
        Profile=expected with{Credential=profile.Credential};
        Request=profile.Provider switch{SiliconId=>SiliconRequest,TencentId=>TencentRequest,DeepSeekId=>DeepSeekRequest,_=>throw new HubException("未知云端语音合成厂商。")};
    }
    internal void ValidateCredential(string key)
    {
        Providers.ValidateKey(key);
        if(Providers.ContainsKey(Profile.Model,key)||Providers.ContainsKey(Profile.Address,key))
            throw new HubException("请只在密钥栏中填写 API 密钥。",reason:"invalid_credential");
    }
}
