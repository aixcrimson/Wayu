using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Wayu;

internal sealed record AudioChoice(string Id, string Label, bool Cable = false, string Adapter = "", bool IsDefault = false)
{
    // Use the adapter name as well as endpoint direction. A renamed physical mic must
    // never become eligible for continuous capture just because it is called "CABLE Output".
    internal static bool IsCable(string adapter) =>
        adapter.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) &&
        adapter.Contains("Cable", StringComparison.OrdinalIgnoreCase);

    static string TryReadDefaultId(MMDeviceEnumerator devices, DataFlow flow, Role role, bool excludeCable)
    {
        if (!devices.TryGetDefaultAudioEndpoint(flow, role, out var device) || device == null) return "";
        using (device)
            return excludeCable && IsCable(device.DeviceFriendlyName) ? "" : device.ID;
    }

    public static List<AudioChoice> Devices()
    {
        List<AudioChoice> list = [];
        using var devices = new MMDeviceEnumerator();
        string defaultMic = TryReadDefaultId(devices, DataFlow.Capture, Role.Communications, excludeCable: true);
        if (defaultMic.Length == 0)
            defaultMic = TryReadDefaultId(devices, DataFlow.Capture, Role.Multimedia, excludeCable: true);
        foreach (var device in devices.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            using (device)
            {
                var adapter = device.DeviceFriendlyName;
                if (!SarWindowsIdentity.Physical(device, DataFlow.Capture)) continue;
                bool cable = false;
                list.Add(new(device.ID, device.FriendlyName, cable, adapter,
                    !cable && string.Equals(device.ID, defaultMic, StringComparison.OrdinalIgnoreCase)));
            }
        return list;
    }

   internal static VoiceOutputChoice? ResolveMonitorDevice(
       string? preferredId, IReadOnlyList<VoiceOutputChoice> devices)
   {
       if (!string.IsNullOrEmpty(preferredId))
       {
           var chosen = devices.FirstOrDefault(d => d.Id == preferredId);
           if (chosen != null) return chosen;
       }
       return devices.FirstOrDefault(d => !d.Virtual && !VoiceOutputCheck.IsVirtualAudioAdapter(d.Adapter) && d.IsDefault);
   }

    internal static List<VoiceOutputChoice> VoiceOutputDevices()
    {
        List<VoiceOutputChoice> list = [];
        using var devices = new MMDeviceEnumerator();
        string defaultId = TryReadDefaultId(devices, DataFlow.Render, Role.Multimedia, false);
        foreach (var device in devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            using (device)
            {
                var adapter = device.DeviceFriendlyName;
                if (!SarWindowsIdentity.Physical(device, DataFlow.Render)) continue;
                var item = new VoiceOutputChoice(device.ID, device.FriendlyName, adapter,false,device.ID==defaultId);
                try
                {
                    var volume = device.AudioEndpointVolume;
                    item = item with { Muted = volume.Mute, Volume = volume.MasterVolumeLevelScalar };
                }
                catch { item = item with { Volume = -1 }; }
                list.Add(item);
            }
        return [.. list.OrderByDescending(d => d.Virtual).ThenByDescending(d => !d.Virtual && d.IsDefault)
            .ThenBy(d => d.Label)];
    }

    public static List<PlaybackChoice> PlaybackDevices()
    {
        List<PlaybackChoice> list = [];
        using var devices = new MMDeviceEnumerator();
        string defaultRender = TryReadDefaultId(devices, DataFlow.Render, Role.Multimedia, excludeCable: true);
        if (defaultRender.Length == 0)
            defaultRender = TryReadDefaultId(devices, DataFlow.Render, Role.Communications, excludeCable: true);
        foreach (var device in devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            using (device)
            {
                var adapter = device.DeviceFriendlyName;
                if (!SarWindowsIdentity.Physical(device, DataFlow.Render)) continue;
                list.Add(new(device.ID, device.FriendlyName, adapter,
                    string.Equals(device.ID, defaultRender, StringComparison.OrdinalIgnoreCase)));
            }
        return list;
    }

    public static void OpenSoundRecordingSettings() =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("control.exe", "mmsys.cpl,,1")
        {
            UseShellExecute = true
        });

    public static void OpenMicrophonePrivacySettings() =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:privacy-microphone")
        {
            UseShellExecute = true
        });

    public static string? Validate(Options options, IReadOnlyList<AudioChoice> devices)
    {
        if (options.DictationEnabled && !TalkKey.CanDictate(options))
            return $"请选择有效的{options.DictationLabel}快捷键。";
        if (options.TeamVoiceEnabled && !devices.Any(d => d.Cable && d.Id.Length > 0 && d.Id == options.TeamInput))
            return "请安装 VB-CABLE，刷新设备并选择队友声道 CABLE Output。";
        if (!options.NeedsMicrophone) return null;
        if (options.Microphone == options.TeamInput ||
            !devices.Any(d => !d.Cable && d.Id.Length > 0 && d.Id == options.Microphone))
            return "请选择可用的独立麦克风。";
        return null;
    }
}

internal enum TeamListenState
{
    Unknown,
    Ok,
    MicrophoneAccessDenied,
    CableRenderMissing,
    DefaultRenderIsCable,
    EndpointMuted,
    ListenDisabled,
    TargetIsCable,
    TargetUnavailable,
    MicrophoneUnavailable
}

internal readonly record struct PlaybackEndpoint(
    string Id,
    string Label,
    bool Cable,
    string Adapter = "",
    bool Muted = false,
    float Volume = 1f);

internal readonly record struct TeamListenSnapshot(
    bool Known,
    bool ListenEnabled,
    string ListenTargetId,
    IReadOnlyList<PlaybackEndpoint> ActiveRenderDevices,
    PlaybackEndpoint? DefaultRender,
    PlaybackEndpoint? DefaultComm,
    string MicrophoneAdapter = "",
    bool MicrophoneAccessAllowed = true,
    bool TeamCaptureMuted = false,
    float TeamCaptureVolume = 1f,
    bool MicrophoneAvailable = false,
    bool MicrophoneMuted = false,
    float MicrophoneVolume = 1f);

internal sealed record PlaybackChoice(string Id, string Label, string Adapter = "", bool IsDefault = false);

internal sealed record TeamListenReport(
    TeamListenState State,
    string Badge,
    string Title,
    string Guide,
    string Summary,
    string? LogReason)
{
    public bool Passed => State == TeamListenState.Ok;
    public bool IsWarning => State is not (TeamListenState.Unknown or TeamListenState.Ok);
    public bool CanAutoConfigure => State is TeamListenState.CableRenderMissing
        or TeamListenState.DefaultRenderIsCable
        or TeamListenState.EndpointMuted
        or TeamListenState.ListenDisabled
        or TeamListenState.TargetIsCable
        or TeamListenState.TargetUnavailable;
}

internal static class TeamListenCheck
{
    internal const float MinVolume = 0.01f;
    internal static readonly Guid ListenPropertySet = new("24dbb0fc-9311-4b3d-9cf0-18ff155639d4");
    internal static readonly PropertyKey ListenEnabledKey = new(ListenPropertySet, 1);
    internal static readonly PropertyKey ListenTargetKey = new(ListenPropertySet, 0);

    const string SetupSteps =
        "1. 安装 VB-CABLE 并重启电脑；\n" +
        "2. 游戏里只把「语音聊天输出」改为 CABLE Input（游戏音效留在耳机）；\n" +
        "3. 点右上角「打开声音设置」，在「录制」页双击 CABLE Output →「侦听」→ 勾选「侦听此设备」并选你的耳机 → 点「应用」，再回来点「检测」。";

    static bool IsMutedOrSilent(bool muted, float volume) => muted || volume < MinVolume;
    static bool VolumeKnown(float volume) => volume is >= 0f and <= 1f;

    static TeamListenReport UnknownVolume(string device) => new(
        TeamListenState.Unknown,
        "待确认",
        $"无法读取{device}的音量或静音状态",
        "请点「打开声音设置」，确认设备已启用并检查「级别」，再回来点「刷新设备」和「检测」。",
        $"检测未通过：无法读取{device}的音量或静音状态。",
        null);

    public static TeamListenReport Evaluate(
        string teamInputId,
        bool teamInputAvailable,
        TeamListenSnapshot snapshot,
        bool checkTeam = true,
        bool checkMicrophone = false)
    {
        if (!checkTeam && !checkMicrophone)
            return new(
                TeamListenState.Unknown,
                "待配置",
                "尚未启用语音功能或选择设备",
                "请在主页启用「队友语音」或按键翻译，或在上方选择对应设备后再点「检测」。",
                "检测未通过：尚未启用语音功能或选择设备。",
                null);

        if (snapshot.Known && !snapshot.MicrophoneAccessAllowed)
            return new(
                TeamListenState.MicrophoneAccessDenied,
                "无权限",
                "Windows 禁止桌面应用访问麦克风（队友语音和麦克风都会静默无声）",
                "1. 点下方「打开麦克风权限」进入 Windows 隐私设置\n" +
                "2. 开启「麦克风访问权限」「允许应用访问你的麦克风」以及「允许桌面应用访问你的麦克风」\n" +
                "3. 回到瓦语点「检测」确认",
                "检测未通过：Windows 麦克风隐私权限未开启。",
                "mic_access_denied");

        if (checkMicrophone && snapshot.Known)
        {
            if (!snapshot.MicrophoneAvailable)
                return new(
                    TeamListenState.MicrophoneUnavailable,
                    "待配置",
                    "尚未选择可用的独立麦克风",
                    "请在上方「麦克风」下拉框中选择当前使用的麦克风，或点右上角「刷新设备」后重试。",
                    "检测未通过：尚未选择可用的独立麦克风。",
                    "mic_unavailable");

            if (!VolumeKnown(snapshot.MicrophoneVolume)) return UnknownVolume("所选麦克风");
            if (IsMutedOrSilent(snapshot.MicrophoneMuted, snapshot.MicrophoneVolume))
                return new(
                    TeamListenState.EndpointMuted,
                    "已静音",
                    "所选麦克风当前已静音或音量为 0",
                    "1. 点右上角「打开声音设置」（进入「录制」页）\n" +
                    "2. 双击你的麦克风 → 切到「级别」，取消静音并调高音量 → 点「应用」\n" +
                    "3. 回到瓦语点「检测」确认",
                    "检测未通过：所选麦克风已静音或音量为 0。",
                    "audio_muted");
        }

        if (checkTeam)
        {
            if (!teamInputAvailable || string.IsNullOrEmpty(teamInputId))
                return new(
                    TeamListenState.Unknown,
                    "待配置",
                    "尚未选择可用的 CABLE Output",
                    SetupSteps,
                    "检测未通过：尚未选择可用的 CABLE Output。",
                    null);

            if (!snapshot.Known)
                return new(
                    TeamListenState.Unknown,
                    "待确认",
                    "暂时无法读取 Windows 侦听状态",
                    "请点「刷新设备」，重新确认 CABLE Output 的侦听设置后再点「检测」。\n" +
                    "如需先使用其他功能，请在主页关闭「队友语音」。",
                    "检测未通过：暂时无法读取 Windows 侦听状态。",
                    null);

            var cableRenders = snapshot.ActiveRenderDevices.Where(d => d.Cable).ToList();
            if (cableRenders.Count == 0)
                return new(
                    TeamListenState.CableRenderMissing,
                    "需修复",
                    "未检测到启用的 CABLE Input 播放设备",
                    "这会导致游戏里无法选择 CABLE Input 或队友语音无声：\n" +
                    "1. 点右上角「打开声音设置」→ 切到「播放」页\n" +
                    "2. 在空白处右击勾选「显示禁用的设备」，右击 CABLE Input 选择「启用」\n" +
                    "3. 回到瓦语点「检测」确认",
                    "检测未通过：CABLE Input 播放端被禁用或缺失。",
                    "cable_render_missing");

            if (snapshot.DefaultRender?.Cable == true || snapshot.DefaultComm?.Cable == true)
                return new(
                    TeamListenState.DefaultRenderIsCable,
                    "需修复",
                    "Windows 默认播放设备被 CABLE Input 抢占",
                    "这会导致听不到声音、回环，或把游戏音效混入翻译：\n" +
                    "1. 点右上角「打开声音设置」→ 切到「播放」页\n" +
                    "2. 右击你的耳机 → 设为「默认设备」和「默认通信设备」（只留游戏语音输出选 CABLE Input）\n" +
                    "3. 回到瓦语点「检测」确认",
                    "检测未通过：Windows 默认播放设备当前是 CABLE Input。",
                    "default_render_cable");

            if (!VolumeKnown(snapshot.TeamCaptureVolume)) return UnknownVolume("「CABLE Output」");
            if (IsMutedOrSilent(snapshot.TeamCaptureMuted, snapshot.TeamCaptureVolume))
                return new(
                    TeamListenState.EndpointMuted,
                    "已静音",
                    "队友声道 CABLE Output 当前已静音或音量为 0",
                    "1. 点右上角「打开声音设置」（进入「录制」页）\n" +
                    "2. 双击 CABLE Output → 切到「级别」，取消静音并调高音量（建议 100）→ 点「应用」\n" +
                    "3. 回到瓦语点「检测」确认",
                    "检测未通过：CABLE Output 已静音或音量为 0。",
                    "audio_muted");

            if (!cableRenders.Any(d => VolumeKnown(d.Volume) && !IsMutedOrSilent(d.Muted, d.Volume)))
            {
                if (cableRenders.Any(d => !VolumeKnown(d.Volume))) return UnknownVolume("「CABLE Input」");
                return new(
                    TeamListenState.EndpointMuted,
                    "已静音",
                    "虚拟播放端 CABLE Input 当前已静音或音量为 0",
                    "1. 点右上角「打开声音设置」→ 切到「播放」页\n" +
                    "2. 双击 CABLE Input → 切到「级别」，取消静音并调高音量（建议 100）→ 点「应用」\n" +
                    "3. 回到瓦语点「检测」确认",
                    "检测未通过：CABLE Input 已静音或音量为 0。",
                    "audio_muted");
            }

            if (!snapshot.ListenEnabled)
                return new(
                    TeamListenState.ListenDisabled,
                    "需配置",
                    "使用队友语音前，请开启 Windows「侦听此设备」",
                    "1. 点右上角「打开声音设置」（进入「录制」页）\n" +
                    "2. 双击 CABLE Output → 切到「侦听」→ 勾选「侦听此设备」→ 选择你的耳机 → 点「应用」\n" +
                    "3. 回到这里点「检测」确认。如需先使用其他功能，请在主页关闭「队友语音」。",
                    "检测未通过：请开启 CABLE Output 的「侦听此设备」。",
                    "listen_disabled");

            bool usingDefault = string.IsNullOrEmpty(snapshot.ListenTargetId);
            PlaybackEndpoint effectiveTarget;
            if (usingDefault)
            {
                if (snapshot.DefaultRender is not { } defaultRender)
                    return new(
                        TeamListenState.TargetUnavailable,
                        "需修复",
                        "侦听指向默认播放设备，但当前未检测到可用耳机或扬声器",
                        "1. 点右上角「打开声音设置」→ 确认耳机已连接并启用\n" +
                        "2. 双击 CABLE Output → 切到「侦听」→ 选择你的耳机 → 点「应用」\n" +
                        "3. 回到这里点「检测」确认",
                        "检测未通过：未检测到可用的默认播放设备。",
                        "listen_target_missing");

                if (defaultRender.Cable)
                    return new(
                        TeamListenState.TargetIsCable,
                        "需修复",
                        "侦听目标误选成了 CABLE Input，耳机将听不到队友原声",
                        "1. 点右上角「打开声音设置」→ 双击 CABLE Output → 切到「侦听」\n" +
                        "2. 把「通过此设备播放」改为你的耳机 → 点「应用」\n" +
                        "3. 回到这里点「检测」确认",
                        "检测未通过：CABLE Output 侦听目标指向了 CABLE Input。",
                        "listen_loopback");

                effectiveTarget = defaultRender;
            }
            else
            {
                effectiveTarget = snapshot.ActiveRenderDevices.FirstOrDefault(
                    d => string.Equals(d.Id, snapshot.ListenTargetId, StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrEmpty(effectiveTarget.Id))
                    return new(
                        TeamListenState.TargetUnavailable,
                        "需修复",
                        "侦听指向的耳机已断开或被禁用，会听不到队友原声",
                        "1. 点右上角「打开声音设置」→ 双击 CABLE Output → 切到「侦听」\n" +
                        "2. 把「通过此设备播放」重新选成当前使用的耳机 → 点「应用」\n" +
                        "3. 回到这里点「检测」确认",
                        "检测未通过：CABLE Output 侦听指向的耳机已断开。",
                        "listen_target_missing");

                if (effectiveTarget.Cable)
                    return new(
                        TeamListenState.TargetIsCable,
                        "需修复",
                        "侦听目标误选成了 CABLE Input，耳机将听不到队友原声",
                        "1. 点右上角「打开声音设置」→ 双击 CABLE Output → 切到「侦听」\n" +
                        "2. 把「通过此设备播放」改为你的耳机 → 点「应用」\n" +
                        "3. 回到这里点「检测」确认",
                        "检测未通过：CABLE Output 侦听目标指向了 CABLE Input。",
                        "listen_loopback");
            }

            if (!VolumeKnown(effectiveTarget.Volume)) return UnknownVolume("侦听输出设备");
            if (IsMutedOrSilent(effectiveTarget.Muted, effectiveTarget.Volume))
                return new(
                    TeamListenState.EndpointMuted,
                    "已静音",
                    $"侦听输出的耳机「{effectiveTarget.Label}」当前已静音或音量为 0",
                    $"1. 点右上角「打开声音设置」→ 切到「播放」页\n" +
                    $"2. 双击「{effectiveTarget.Label}」→ 切到「级别」，取消静音并调高音量 → 点「应用」\n" +
                    "3. 回到瓦语点「检测」确认",
                    $"检测未通过：耳机「{effectiveTarget.Label}」已静音或音量为 0。",
                    "audio_muted");

            var targetText = usingDefault ? $"默认播放设备（{effectiveTarget.Label}）" : effectiveTarget.Label;
            return new(
                TeamListenState.Ok,
                "正常",
                $"已开启原声监听 → {targetText}",
                "暂停瓦语时也能听到队友。游戏里只把语音聊天输出选为 CABLE Input；笔记本拔电若听不到，请在侦听页勾选「使用电池供电时继续运行」。",
                $"检测通过：队友原声监听正常 → {targetText}。",
                null);
        }

        if (!snapshot.Known)
            return new(
                TeamListenState.Unknown,
                "待确认",
                "暂时无法读取麦克风状态",
                "请确认已在上方选择可用麦克风，并检查 Windows 麦克风权限和音量。",
                "检测未通过：暂时无法读取麦克风状态。",
                null);

        return new(
            TeamListenState.Ok,
            "正常",
            "麦克风已就绪，录音权限与音量正常",
            "麦克风隐私权限、设备状态与音量检查均已通过。",
            "检测通过：麦克风权限与音量正常。",
            null);
    }

    internal static bool IsMicrophoneAccessAllowed()
    {
        static bool Denied(Microsoft.Win32.RegistryKey root, string subKey)
        {
            using var key = root.OpenSubKey(subKey, writable: false);
            return string.Equals(key?.GetValue("Value") as string, "Deny", StringComparison.OrdinalIgnoreCase);
        }
        const string store = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
        return !Denied(Microsoft.Win32.Registry.LocalMachine, store) &&
               !Denied(Microsoft.Win32.Registry.CurrentUser, store) &&
               !Denied(Microsoft.Win32.Registry.CurrentUser, store + @"\NonPackaged");
    }

}

internal readonly record struct TeamAudioEndpoint(
    string Id,
    string Label,
    bool Cable,
    bool Active,
    bool Muted = false,
    float Volume = 1f);

internal readonly record struct TeamAudioSystemState(
    IReadOnlyList<TeamAudioEndpoint> Captures,
    IReadOnlyList<TeamAudioEndpoint> Renders,
    string DefaultRenderId = "",
    bool DefaultRenderIsCable = false,
    string DefaultCommRenderId = "",
    bool DefaultCommRenderIsCable = false,
    string DefaultCaptureId = "",
    bool DefaultCaptureIsCable = false,
    string DefaultCommCaptureId = "",
    bool DefaultCommCaptureIsCable = false,
    bool ListenEnabled = false,
    string ListenTargetId = "");

internal sealed record TeamAudioSetupResult(
    bool Succeeded,
    string TeamInputId,
    string TargetRenderId,
    IReadOnlyList<string> Actions,
    string Message);

internal interface ITeamAudioSystem
{
    TeamAudioSystemState ReadState(string preferredTeamInputId);
    void EnableEndpoint(string deviceId);
    void SetDefaultEndpoint(string deviceId, bool multimediaAndConsole, bool communications);
    void EnsureAudible(string deviceId, float fallbackVolume);
    void SetListen(string captureDeviceId, string targetRenderId, bool restart);
}

internal static class TeamAudioSetup
{
    public const float CableFallbackVolume = 1.0f;
    public const float HeadsetFallbackVolume = 0.5f;
    public const float MicrophoneFallbackVolume = 0.8f;

    public static string PickPreferredRender(
        IReadOnlyList<PlaybackChoice> renders,
        string savedRenderId,
        string currentListenTargetId,
        string microphoneAdapter,
        string defaultRenderId = "")
    {
        if (renders.Count == 0) return "";
        static bool Match(PlaybackChoice item, string id) =>
            !string.IsNullOrEmpty(id) && string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase);

        if (renders.FirstOrDefault(r => Match(r, savedRenderId)) is { } saved) return saved.Id;
        if (renders.FirstOrDefault(r => Match(r, currentListenTargetId)) is { } listened) return listened.Id;
        string adapter = microphoneAdapter.Trim();
        if (adapter.Length > 0 && renders.FirstOrDefault(r =>
                string.Equals(r.Adapter.Trim(), adapter, StringComparison.OrdinalIgnoreCase)) is { } paired)
            return paired.Id;
        if (renders.FirstOrDefault(r => Match(r, defaultRenderId)) is { } explicitDefault) return explicitDefault.Id;
        if (renders.FirstOrDefault(r => r.IsDefault) is { } systemDefault) return systemDefault.Id;
        return renders.Count == 1 ? renders[0].Id : "";
    }

    static bool NeedsUnmuteOrBoost(TeamAudioEndpoint endpoint) =>
        endpoint.Muted || endpoint.Volume is >= 0f and < TeamListenCheck.MinVolume;

    public static TeamAudioSetupResult Configure(
        ITeamAudioSystem system,
        string preferredTeamInputId,
        string targetRenderId,
        string microphoneId = "")
    {
        var state = system.ReadState(preferredTeamInputId);
        var cableCaptures = state.Captures.Where(c => c.Cable).ToList();
        var cableRenders = state.Renders.Where(r => r.Cable).ToList();
        if (cableCaptures.Count == 0 && cableRenders.Count == 0)
            return new(false, "", targetRenderId, [],
                "未检测到 VB-CABLE。请先安装 VB-CABLE 并重启电脑，再回来点「一键配置」。");
        if (cableCaptures.Count == 0)
            return new(false, "", targetRenderId, [],
                "未检测到队友声道 CABLE Output，请重新安装 VB-CABLE 并重启电脑。");
        if (cableRenders.Count == 0)
            return new(false, "", targetRenderId, [],
                "未检测到虚拟播放端 CABLE Input，请重新安装 VB-CABLE 并重启电脑。");

        var targetRender = state.Renders.FirstOrDefault(r =>
            !r.Cable && r.Active && string.Equals(r.Id, targetRenderId, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(targetRender.Id))
            return new(false, preferredTeamInputId, "", [],
                "请先在「收听耳机」中选择当前使用的耳机或扬声器。");

        var cableCapture = cableCaptures.FirstOrDefault(c =>
            string.Equals(c.Id, preferredTeamInputId, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(cableCapture.Id))
            cableCapture = cableCaptures.FirstOrDefault(c => c.Active);
        if (string.IsNullOrEmpty(cableCapture.Id))
            cableCapture = cableCaptures[0];

        List<string> actions = [];
        bool enabledAny = false;
        if (!cableCapture.Active)
        {
            system.EnableEndpoint(cableCapture.Id);
            actions.Add("启用 CABLE Output");
            enabledAny = true;
        }
        if (!cableRenders.Any(r => r.Active))
        {
            foreach (var disabledRender in cableRenders.Where(r => !r.Active))
                system.EnableEndpoint(disabledRender.Id);
            actions.Add("启用 CABLE Input");
            enabledAny = true;
        }
        if (enabledAny)
        {
            state = system.ReadState(cableCapture.Id);
            cableCapture = state.Captures.FirstOrDefault(c =>
                string.Equals(c.Id, cableCapture.Id, StringComparison.OrdinalIgnoreCase));
            cableRenders = state.Renders.Where(r => r.Cable).ToList();
            targetRender = state.Renders.FirstOrDefault(r =>
                !r.Cable && r.Active && string.Equals(r.Id, targetRenderId, StringComparison.OrdinalIgnoreCase));
            if (!cableCapture.Active || !cableRenders.Any(r => r.Active))
                return new(false, cableCapture.Id, targetRenderId, actions,
                    "已尝试启用 VB-CABLE 设备但尚未上线，请点「刷新设备」后重试，或在系统声音面板手动启用。");
            if (string.IsNullOrEmpty(targetRender.Id))
                return new(false, cableCapture.Id, "", actions,
                    "所选耳机已断开，请重新选择「收听耳机」后再试。");
        }

        if (state.DefaultRenderIsCable || state.DefaultCommRenderIsCable)
        {
            system.SetDefaultEndpoint(targetRender.Id, state.DefaultRenderIsCable, state.DefaultCommRenderIsCable);
            actions.Add("恢复默认播放设备");
        }

        var physicalMics = state.Captures.Where(c => !c.Cable && c.Active).ToList();
        var chosenMic = !string.IsNullOrEmpty(microphoneId)
            ? physicalMics.FirstOrDefault(c => string.Equals(c.Id, microphoneId, StringComparison.OrdinalIgnoreCase))
            : default;
        var restoreMic = !string.IsNullOrEmpty(chosenMic.Id)
            ? chosenMic
            : physicalMics.Count == 1 ? physicalMics[0] : default;
        if (!string.IsNullOrEmpty(restoreMic.Id) && (state.DefaultCaptureIsCable || state.DefaultCommCaptureIsCable))
        {
            system.SetDefaultEndpoint(restoreMic.Id, state.DefaultCaptureIsCable, state.DefaultCommCaptureIsCable);
            actions.Add("恢复默认麦克风");
        }

        if (NeedsUnmuteOrBoost(cableCapture))
        {
            system.EnsureAudible(cableCapture.Id, CableFallbackVolume);
            actions.Add("恢复 CABLE Output 音量");
        }
        bool boostedCableRender = false;
        foreach (var render in cableRenders.Where(r => r.Active))
        {
            if (!NeedsUnmuteOrBoost(render)) continue;
            system.EnsureAudible(render.Id, CableFallbackVolume);
            boostedCableRender = true;
        }
        if (boostedCableRender) actions.Add("恢复 CABLE Input 音量");

        if (NeedsUnmuteOrBoost(targetRender))
        {
            system.EnsureAudible(targetRender.Id, HeadsetFallbackVolume);
            actions.Add("恢复耳机音量");
        }
        if (!string.IsNullOrEmpty(chosenMic.Id) && NeedsUnmuteOrBoost(chosenMic))
        {
            system.EnsureAudible(chosenMic.Id, MicrophoneFallbackVolume);
            actions.Add("恢复麦克风音量");
        }

        bool sameListen = state.ListenEnabled &&
            string.Equals(state.ListenTargetId, targetRender.Id, StringComparison.OrdinalIgnoreCase);
        system.SetListen(cableCapture.Id, targetRender.Id, restart: state.ListenEnabled);
        actions.Add(sameListen ? $"刷新原声监听 → {targetRender.Label}" : $"开启原声监听 → {targetRender.Label}");

        string detail = string.Join("、", actions);
        return new(true, cableCapture.Id, targetRender.Id, actions,
            $"已完成配置（{detail}）。最后请在游戏「语音聊天」里把输出设备选为 CABLE Input。");
    }
}

internal enum Permit { Capture, Released, Invalid, TooLong, Gap }

// Both actions share a microphone. Latch the intent on down, then require all
// enabled keys up before accepting a new recording.
internal sealed class MicrophoneKeys(Options config, Func<int, bool> held, SideButtonState? side = null,
    LogScope log = default, SideButtonState? voiceSide = null)
{
    // Bindings stay fixed for the session. Only the enabled flag changes live.
    readonly int voiceKey = config.SupportsVoiceOutput ? config.EffectiveVoiceOutputKey : 0;
    readonly HashSet<int> enabledKeys = [];
    int activeKey;
    bool armed, first = true, polling;
    SideButtonState.Press? press;
    long endedAt;
    string? via;
    internal bool VoiceOutput { get; private set; }
    internal int Number { get; private set; }
    internal long PressedAt { get; private set; }
    internal string EndFields => $" heldMs={(endedAt == 0 ? Environment.TickCount64 : endedAt) - PressedAt}" +
        (via == null ? "" : $" via={via}");

    public Source? Next(CancellationToken? voiceToken = null)
    {
        if (!config.DictationEnabled) return null;
        bool voice = voiceKey != 0 && (voiceToken is { } vt ? !vt.IsCancellationRequested : config.VoiceOutputEnabled);
        int dict = config.DictationKey;
        int count = 0, key = 0;
        bool polled = false, blocked = first;
        SideButtonState.Press? candidate = null;
        void Read(int code, SideButtonState? state, bool enabled)
        {
            if (code == 0) return;
            if (!enabled) { enabledKeys.Remove(code); return; }
            bool added = enabledKeys.Add(code);
            // Snapshot before polling so a later raw down cannot replace this press.
            var raw = state?.CurrentOrNext;
            bool down = held(code);
            if (!down && raw is not { RawDown: true, State: Permit.Capture }) return;
            blocked |= added;
            count++;
            key = code;
            candidate = raw;
            polled = down;
        }
        Read(dict, side, true);
        if (voiceKey != dict) Read(voiceKey, voiceSide, voice);
        first = false;
        if (count == 0) { armed = true; return null; }
        if (blocked) log.Debug("hotkey.blocked", "source=Dictation reason=held");
        bool accept = armed && !blocked && count == 1;
        armed = false;
        if (!accept) return null;
        activeKey = key;
        VoiceOutput = voice && key == voiceKey;
        press = candidate;
        polling = polled;
        PressedAt = Environment.TickCount64;
        endedAt = 0;
        via = null;
        Number++;
        log.Info("hotkey.down", $"source=Dictation raw={!polling} press={Number}" +
            (config.CanVoiceOutput || voice ? $" voiceOutput={VoiceOutput}" : ""));
        return Source.Dictation;
    }

    public Permit Check()
    {
        bool down = held(activeKey);
        if (press != null)
        {
            var state = press.Check(Environment.TickCount);
            if (state != Permit.Capture) return End(state, state == Permit.Released ? "raw" : press.InvalidReason);
        }
        // Once Windows reports a held key, a release wins even if its matching
        // window message is still queued. Never switch to a newer raw press.
        if (down) polling = true;
        else if (polling || press == null) return End(Permit.Released, "poll");
        return Permit.Capture;
    }

    Permit End(Permit state, string origin)
    {
        if (via == null)
        {
            endedAt = Environment.TickCount64;
            via = origin;
        }
        return state;
    }
}

internal readonly record struct VoiceStats(int Packets, long ReceivedMs, long SilentMs, int VoicedFrames,
    int Segments, int Gaps, int Discarded, Permit? End)
{
    public string Fields => $"packets={Packets} receivedMs={ReceivedMs} silentMs={SilentMs} voicedFrames={VoicedFrames} segments={Segments} gaps={Gaps} discarded={Discarded}";
}

// Both polling and WASAPI callbacks check authorization. The first close is final for this recorder.
internal sealed class VoiceGate
{
    readonly Utterances phrases;
    readonly Func<Permit> permission;
    readonly bool onRelease, waitForStop;
    readonly Func<long> now;
    readonly AudioBuffer? buffer;
    // The gate lock protects permission, counters and the packet ring. Only the
    // consumer and diagnostic snapshots need the separate processing lock.
    readonly object sync = new(), processing;
    internal const int PacketStallMs = 250;
    const int TimestampToleranceMs = 40;
    const long SampleTicks = TimeSpan.TicksPerSecond / 16000;
    long lastPacketAt, expectedQpc, lastPosition;
    long? maxPacketGapMs, releaseGapMs;
    bool closed, awaitingStop, detailed;
    Permit? endReason;
    long receivedSamples, silentSamples, processedSamples;
    int packets, segments, gaps, clockGaps, discarded, discardedOnGap, rejectedSegment;
    readonly long started;
    bool firstGap;
    long firstPacketMs;

    // Real recorders always use the bounded buffer. Direct replay uses the
    // same consumer synchronously with a caller-controlled packet clock.
    public VoiceGate(IVoiceDetector detector, Action<Clip> emit, Func<Permit> permission, bool onRelease = false,
        SegmentCounter? counter = null, int press = 0, long? pressedAt = null, bool detailed = false,
        bool waitForStop = false, Func<long>? clock = null, bool buffered = false, int bufferMs = 256,
        ITeamPauseAdvisor? pauseAdvisor = null, int minTeamSpeechMs = 0)
    {
        this.permission = permission;
        this.onRelease = onRelease;
        this.waitForStop = (waitForStop || buffered) && onRelease;
        this.detailed = detailed;
        now = clock ?? (static () => Environment.TickCount64);
        started = pressedAt ?? now();
        processing = buffered ? new() : sync;
        phrases = new(detector, clip =>
        {
            lock (sync)
            {
                var state = permission();
                bool approved = onRelease ? endReason == Permit.Released && state == Permit.Released
                    : (!closed || endReason == Permit.Released) && state is Permit.Capture or Permit.Released;
                if (!approved)
                {
                    if (onRelease) endReason = Permit.Invalid;
                    rejectedSegment = clip.Segment;
                    discarded++;
                    return;
                }
                segments++;
            }
            emit(clip);
        }, onRelease, counter, press, pauseAdvisor, minTeamSpeechMs) { Detailed = detailed };
        if (buffered) buffer = new(sync, bufferMs, Consume, CheckIdle);
    }

    public VoiceStats Stats => Snapshot.Stats;
    internal bool HasPackets => Volatile.Read(ref packets) > 0;
    internal bool AwaitingStop { get { lock (sync) return awaitingStop; } }
    internal int Gaps => Volatile.Read(ref gaps) + Volatile.Read(ref clockGaps);
    internal int ShortDropped { get { lock (processing) return phrases.ShortDropped; } }
    internal AudioSnapshot Snapshot => ReadStats(false);

    // A progress report can wait for the next tick. Never block the key and
    // recorder control loop on an in-flight detector call just to log levels.
    internal bool TryReadStats(bool finishWindow, out AudioSnapshot snapshot)
    {
        snapshot = default;
        if (!Monitor.TryEnter(processing)) return false;
        try { snapshot = ReadStats(finishWindow); return true; }
        finally { Monitor.Exit(processing); }
    }

    internal AudioSnapshot ReadStats(bool finishWindow)
    {
        lock (processing)
        lock (sync)
        {
            var snapshot = new AudioSnapshot(new(packets, receivedSamples / 16, silentSamples / 16,
                phrases.VoicedFrames, segments, Gaps, discarded + phrases.ClockDrops, endReason), firstGap,
                firstPacketMs, phrases.Levels, discardedOnGap + phrases.ClockDrops, rejectedSegment,
                phrases.Window, maxPacketGapMs, releaseGapMs, buffer?.PeakBufferedMs ?? 0,
                buffer?.Overruns ?? 0, buffer?.DroppedSamples ?? 0);
            if (finishWindow) phrases.Window = default;
            return snapshot;
        }
    }

    void DropBuffer()
    {
        if (phrases.HasSpeech) discarded++;
        phrases.Discard();
    }

    void SetDetail(bool enabled)
    {
        if (enabled == phrases.Detailed) return;
        phrases.Levels.EndRun(false);
        phrases.Window = default;
        phrases.Detailed = enabled;
    }

    void Consume(AudioPacket packet, ReadOnlySpan<short> pcm)
    {
        lock (processing)
        {
            SetDetail(packet.Detailed);
            if (onRelease && packet.StartSample != processedSamples)
                throw new InvalidOperationException("Non-contiguous microphone samples.");
            if (packet.Gap)
            {
                if (phrases.HasSpeech) discardedOnGap++;
                DropBuffer();
            }
            if (pcm.IsEmpty) return;
            phrases.Gate(true);
            phrases.FeedPacket(pcm, packet.Arrived, packet.Position, packet.Qpc);
            processedSamples = packet.StartSample + pcm.Length;
            Volatile.Write(ref clockGaps, phrases.ClockGaps);
        }
    }

    void CheckIdle(long at)
    {
        lock (processing) phrases.PollAt(at);
    }

    public bool Poll(bool? detailed = null)
    {
        lock (sync)
        {
            if (closed) return false;
            buffer?.Check();
            if (detailed is bool enabled) this.detailed = enabled;
            var at = now();
            if (!Allowed(at)) return false;
            if (buffer == null)
            {
                SetDetail(this.detailed);
                CheckIdle(at);
            }
            else if (!onRelease && packets != 0) buffer.Poll(at);
            return true;
        }
    }

    bool Allowed(long at)
    {
        if (closed) return false;
        var state = permission();
        if (onRelease && at - started > Utterances.MaxPressMs)
            state = Permit.TooLong;
        if (onRelease && state == Permit.Released && packets > 0)
        {
            releaseGapMs = at - lastPacketAt;
            if (releaseGapMs >= PacketStallMs) return Interrupt();
        }
        return state == Permit.Capture || Close(state);
    }

    bool Close(Permit state)
    {
        closed = true;
        endReason = state;
        awaitingStop = waitForStop && state == Permit.Released;
        if (buffer != null) buffer.Stop(discard: !awaitingStop);
        else if (!awaitingStop)
        {
            if (state == Permit.Released) phrases.Gate(false);
            else DropBuffer();
        }
        return false;
    }

    bool Interrupt()
    {
        gaps++;
        return Close(Permit.Gap);
    }

    // No new samples after release. Let the consumer finish only the authorized
    // prefix while the device stops. Late flags can still veto the whole press.
    internal void CompleteRelease()
    {
        lock (sync) if (!awaitingStop) return;
        buffer?.Join();
        lock (processing)
        lock (sync)
        {
            if (!awaitingStop) return;
            buffer?.Check();
            awaitingStop = false;
            // No incoming packets can advance receivedSamples after Close.
            if (processedSamples != receivedSamples)
            {
                Interrupt();
                DropBuffer();
            }
            else if (permission() != Permit.Released)
            {
                endReason = Permit.Invalid;
                DropBuffer();
            }
            else phrases.Gate(false);
        }
    }

    bool MissingAudio(long at, long position, long qpc)
    {
        // Shared mode device positions can use a different native sample rate.
        if (position > 0 && position < lastPosition) return true;
        if (expectedQpc > 0 && qpc > 0)
            return Math.Abs(qpc - expectedQpc) > TimestampToleranceMs * TimeSpan.TicksPerMillisecond;
        return at - lastPacketAt >= PacketStallMs;
    }

    public void Samples(ReadOnlySpan<byte> data, AudioClientBufferFlags flags, long devicePosition, long qpc)
    {
        long end = now();
        lock (sync)
        {
            if (closed && !awaitingStop) return;
            bool gap = (flags & AudioClientBufferFlags.DataDiscontinuity) != 0;
            if ((flags & AudioClientBufferFlags.TimestampError) != 0) qpc = devicePosition = 0;
            if (onRelease && packets > 0)
            {
                if (!closed && !data.IsEmpty)
                    maxPacketGapMs = Math.Max(maxPacketGapMs ?? 0, end - lastPacketAt);
                if (gap || MissingAudio(end, devicePosition, qpc))
                {
                    Interrupt();
                    return;
                }
            }
            if (!Allowed(end) || data.IsEmpty) return;
            var pcm = MemoryMarshal.Cast<byte, short>(data);
            if (++packets == 1) firstPacketMs = end - started;
            if (onRelease)
            {
                lastPacketAt = end;
                lastPosition = devicePosition;
                expectedQpc = qpc > 0 ? qpc + pcm.Length * SampleTicks : 0;
            }
            receivedSamples += pcm.Length;
            if (onRelease && receivedSamples > Utterances.MaxPressMs * 16)
            {
                Close(Permit.TooLong);
                return;
            }
            if (gap)
            {
                gaps++;
                if (packets == 1) firstGap = true;
            }
            bool silent = (flags & AudioClientBufferFlags.Silent) != 0;
            if (silent) silentSamples += pcm.Length;
            var packet = new AudioPacket(receivedSamples - pcm.Length, pcm.Length, end, devicePosition, qpc,
                silent, gap, detailed);
            if (buffer == null) Consume(packet, silent ? new short[pcm.Length] : pcm);
            else if (!buffer.Write(packet, pcm, onRelease))
            {
                if (onRelease) Interrupt();
                else if (!gap) gaps++;
            }
        }
    }

    internal void Drain() => buffer?.Drain();

    public void Discard()
    {
        lock (sync)
        {
            closed = true;
            if (awaitingStop) endReason = Permit.Invalid;
            awaitingStop = false;
            buffer?.Stop(discard: true);
        }
        // Never join while holding the lock needed by the consumer to finish.
        buffer?.Join();
        lock (processing) DropBuffer();
    }
}

internal sealed class AudioLane(bool microphone, Options config, IVoiceDetector detector, Action<Clip, DictationRequest?> emit,
    Action<string> warn, LogScope log, IReplyClipboard clipboard,
    Func<SideButtonListener?>? listen = null, Action<DictationRequest, ReplyPhase>? phaseChanged = null,
    Func<CancellationToken>? voiceOutputToken = null, SarHostClient? sar = null) : IDisposable
{
    public void Dispose() => detector.Dispose();

    string Input => microphone ? "microphone" : "sar_rx";
    readonly SegmentCounter counter = new();
    string audioStage = "endpoint";

    internal static string EndReason(Permit? state) => state switch
    {
        Permit.Released => "released",
        Permit.Invalid => "invalid",
        Permit.TooLong => "too_long", Permit.Gap => "gap", _ => "error"
    };

    public async Task RunAsync(CancellationToken ct)
    {
        if (microphone && !config.DictationEnabled) return;
        if (microphone && !TalkKey.CanDictate(config)) throw new InvalidOperationException();
        using var side = microphone && (TalkKey.IsSideButton(config.DictationKey) ||
            config.SupportsVoiceOutput && TalkKey.IsSideButton(config.EffectiveVoiceOutputKey))
            ? listen?.Invoke() : null;
        var keys = microphone ? new MicrophoneKeys(config, TalkKey.Held, side?.ForKey(config.DictationKey), log,
            side?.ForKey(config.EffectiveVoiceOutputKey)) : null;
        if (microphone)
            log.Debug("hotkey.ready", $"source=Dictation raw={side != null}");
        if(microphone&&!config.JapanMode&&config.GameVoiceInputPlan?.Kind==GameDeviceKind.SarTx&&sar!=null)
            sar.SetTranslationGuard(config.DictationKey,config.SupportsVoiceOutput?config.EffectiveVoiceOutputKey:0);
        try
        {
            using var presses = microphone ? new DictationPresses(clipboard, ct) : null;
            while (!ct.IsCancellationRequested)
            {
                if(!microphone&&sar is {CanReceive:false}){await Task.Delay(250,ct);continue;}
                var voiceToken = keys == null ? null : voiceOutputToken?.Invoke();
                var input = keys == null ? Source.Voice : keys.Next(voiceToken);
                if (input == null) { await Task.Delay(10, ct); continue; }
                string trace = $"input={Input} source={input}" + (keys == null ? "" : $" press={keys.Number}");
                audioStage = "endpoint";
                try
                {
                    var request = presses?.Begin(keys!.Number, keys.VoiceOutput, voiceToken.GetValueOrDefault());
                    bool submitted = false;
                    void Submit(Clip clip)
                    {
                        submitted = true;
                        emit(clip, request);
                    }
                    SarHostClient.SpeechReservation? reservation=null;
                    try
                    {
                        if(microphone&&!config.JapanMode&&config.GameVoiceInputPlan?.Kind==GameDeviceKind.SarTx&&sar!=null)reservation=sar.ReserveSpeech();
                        else if(microphone&&!config.JapanMode&&config.GameVoiceInputPlan?.Kind==GameDeviceKind.SarTx&&AudioHostStartup.Running())
                            throw new InvalidOperationException("Background microphone isolation unconfirmed.");
                        using var guardLife=reservation!=null?CancellationTokenSource.CreateLinkedTokenSource(ct,reservation.Token):null;
                        await RecordAsync(guardLife?.Token??ct,keys,request,Submit,trace);
                    }
                    finally
                    {
                        reservation?.Dispose();
                        // Do not collapse an existing header between consecutive recordings.
                        // After the gate closes, a submitted clip owns the status until translation finishes.
                        if (request != null && !submitted) phaseChanged?.Invoke(request, ReplyPhase.Idle);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    log.Error("audio.failed", ex, $"{trace} audioStage={audioStage}{keys?.EndFields}");
                    warn(microphone ? "麦克风不可用，请检查设备和录音权限。" : "瓦语队友接收不可用，请重新检查语音路线。");
                    await Task.Delay(3000, ct);
                }
            }
        }
        finally
        {
            if(microphone&&sar!=null)try{sar.SetTranslationGuard(0);}catch{}
        }
    }

    async Task RecordAsync(CancellationToken ct, MicrophoneKeys? keys, DictationRequest? request, Action<Clip> submit,
        string trace)
    {
        var recorder = new AudioRecorder(RecorderSlot.Microphone);
        if (!microphone && sar == null) throw new InvalidOperationException("SAR receive not configured.");
        Permit Permission() => ct.IsCancellationRequested || recorder.Failed
            ? Permit.Invalid : keys?.Check() ?? Permit.Capture;

        var state = Permission();
        if (state != Permit.Capture)
        {
            string reason = ct.IsCancellationRequested ? "canceled" : EndReason(state);
            log.Info("audio.skipped", $"{trace} reason={reason} audioStage={audioStage}{keys?.EndFields}");
            if (request is { Current: true } && state == Permit.Released)
                warn("麦克风尚未就绪，请等出现“录音中”再说话。");
            return;
        }

        if (request != null) phaseChanged?.Invoke(request, ReplyPhase.Preparing);
        string id = config.Microphone;
        if (microphone && string.IsNullOrEmpty(id)) throw new InvalidOperationException();
        long started = Environment.TickCount64;
        var adaptive = microphone ? null : new TeamPauseAdaptive();
        var gate = new VoiceGate(detector, submit, Permission, request != null, counter, request?.Press ?? 0,
            keys?.PressedAt, log.Detailed, waitForStop: true, buffered: true, pauseAdvisor: adaptive,
            minTeamSpeechMs: microphone ? 0 : Utterances.MinTeamSpeechMs);
        var reports = new AudioReports(log, trace, microphone);

        bool opened = false, ready = false;
        long nextReport = 0;
        void Observe()
        {
            if (!opened)
            {
                opened = true;
                log.Info("audio.open", $"{trace} ms={Environment.TickCount64 - started}");
            }
            if (!ready && request != null && gate.HasPackets)
            {
                ready = true;
                phaseChanged?.Invoke(request, ReplyPhase.Recording);
            }
            reports.Poll(gate);
            if (!log.Detailed) nextReport = 0;
            else if (nextReport == 0) nextReport = Environment.TickCount64 + 5000;
            else if (Environment.TickCount64 >= nextReport && gate.TryReadStats(!microphone, out var detail))
            {
                log.Debug("audio.stats", $"{trace} {detail.Fields(true, !microphone)}{keys?.EndFields}");
                nextReport = Environment.TickCount64 + 5000;
            }
        }
        try {
            if (microphone) await recorder.RunAsync(id, gate, ct, Observe, log);
            else await sar!.FeedSpeechAsync(gate, ct, Observe,log);
        }
        finally
        {
            audioStage = recorder.Stage;
            bool deviceFailed = gate.AwaitingStop || recorder.Failed;
            gate.Discard();
            var snapshot = gate.Snapshot;
            var stats = snapshot.Stats;
            string reason = ct.IsCancellationRequested ? "canceled" : deviceFailed ? "device" :
                EndReason(stats.End);
            reports.Close(snapshot, reason, keys?.EndFields);
            if (adaptive is { HasData: true })
                log.Info("audio.adaptive", $"{trace} {adaptive.SummaryFields} shortDropped={gate.ShortDropped}");
            if (!deviceFailed && request is { Current: true } && stats.Segments == 0)
                warn(stats.End switch
                {
                    Permit.TooLong => $"单次{config.DictationLabel}限 15 秒，请松开后分句重说。",
                    Permit.Gap => "麦克风录音中断，未复制，请重说。",
                    Permit.Released when stats.Packets == 0 => "麦克风尚未就绪，请等出现“录音中”再说话。",
                    Permit.Released => "未检测到人声，未复制。",
                    _ => $"{config.DictationLabel}已取消，未复制。"
                });
        }
    }
}

internal sealed record VoiceOutputChoice(
    string Id,
    string Label,
    string Adapter,
    bool Virtual,
    bool IsDefault = false)
{
    internal bool Muted { get; init; }
    internal float Volume { get; init; } = 1;
    public string DisplayLabel => Virtual ? $"[虚拟声道] {Label}" : Label;
}

internal enum VoiceOutputState
{
    Ok,
    CloudNotConfigured,
    ModelMissing,
    ModelCorrupted,
    DeviceMissing,
    DeviceMuted,
    LoopbackWithTeamInput,
    MonitorIsVirtual,
    PttKeyConflict,
    Unknown
}

internal sealed record VoiceOutputReport(
    VoiceOutputState State,
    string Badge,
    string Title,
    string Guide,
    string Summary,
    string? LogReason)
{
    internal bool Passed => State == VoiceOutputState.Ok;
    internal bool IsWarning => State is not (VoiceOutputState.Ok or VoiceOutputState.Unknown);
}

internal static class VoiceOutputCheck
{
    internal static bool IsVirtualAudioAdapter(string adapter) =>
        AudioChoice.IsCable(adapter) ||
        adapter.Contains("VoiceMeeter", StringComparison.OrdinalIgnoreCase) ||
        adapter.Contains("Virtual Audio", StringComparison.OrdinalIgnoreCase) ||
        adapter.Contains("Virtual Cable", StringComparison.OrdinalIgnoreCase) ||
        adapter.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase);

    internal static bool SameAdapter(string a, string b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) &&
        string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    internal static bool ValidPtt(Options o)=>TalkKey.ValidPtt(o.GamePttKey)&&!ConflictsWithWayuShortcuts(o,o.GamePttKey);
    static bool ConflictsWithWayuShortcuts(Options o, int key)
    {
        bool Global(int shortcut) => (shortcut & 255) == key || shortcut > 255 && key is 0xA2 or 0xA3;
        return key == o.DictationKey || key == o.EffectiveVoiceOutputKey ||
            key == o.LockKey ||
            o.HistoryEnabled && key == o.HistoryKey || Global(o.PauseKey) || Global(o.AreaKey);
    }

    internal static VoiceOutputReport Evaluate(Options o, TtsModelInspection model,
        IReadOnlyList<VoiceOutputChoice> devices, string teamInputAdapter, bool cloudConfigured = false)
    {
        static VoiceOutputReport Block(VoiceOutputState state, string title, string guide, string reason) =>
            new(state, "需处理", title, guide, title + "。" + guide, reason);
        if (!o.HasSupportedVoiceBackend)
            return Block(VoiceOutputState.CloudNotConfigured, "合成方式暂不支持",
                "当前配置中的语音输出后端尚不可用。请明确选择已支持的合成方式；未自动更换厂商。", "tts_backend_unsupported");
        if (o.UsesCloudVoiceOutput && !cloudConfigured)
            return Block(VoiceOutputState.CloudNotConfigured, "未配置合成密钥",
                "请填写所选合成厂商的独立 API 密钥（百炼还需业务空间），或显式导入同厂商配置；也可切换为本地轻量模型。", "tts_key_missing");
        if (!o.UsesCloudVoiceOutput && model.Status is TtsModelStatus.Missing or TtsModelStatus.UnconfiguredCatalog)
            return Block(VoiceOutputState.ModelMissing, "未安装英文语音包", "请下载语音包或离线预置。", "tts_model_missing");
        if (!o.UsesCloudVoiceOutput && model.Status == TtsModelStatus.Corrupted)
            return Block(VoiceOutputState.ModelCorrupted, "语音包校验失败", "请重新下载语音包。", "tts_model_invalid");
        var output = devices.FirstOrDefault(d => d.Id.Length > 0 && d.Id == o.VoiceOutputDevice);
        if (output == null)
            return Block(VoiceOutputState.DeviceMissing, "输出设备不可用", "请刷新并选择已启用的播放设备。", "voice_output_missing");
        if (o.TeamVoiceEnabled && SameAdapter(output.Adapter, teamInputAdapter))
            return Block(VoiceOutputState.LoopbackWithTeamInput, "输出与队友语音共用同一声道", "请选择第二条虚拟声道或关闭队友语音。", "voice_output_loopback");
        if (output.Muted || !(output.Volume >= TeamListenCheck.MinVolume))
            return Block(VoiceOutputState.DeviceMuted, "输出设备静音或音量不可用", "请在系统声音设置中检查音量。", "voice_output_muted");
        var monitor = AudioChoice.ResolveMonitorDevice(o.TeamListenOutput, devices);
        if (o.VoiceOutputMonitor && monitor != null && (monitor.Virtual || IsVirtualAudioAdapter(monitor.Adapter) ||
            o.TeamVoiceEnabled && SameAdapter(monitor.Adapter, teamInputAdapter)))
            return Block(VoiceOutputState.MonitorIsVirtual, "本机监听不能使用虚拟声道", "请将收听耳机设为物理设备。", "monitor_loopback");
        if (o.AutoGamePtt && (!TalkKey.ValidPtt(o.GamePttKey) || ConflictsWithWayuShortcuts(o, o.GamePttKey)))
            return Block(VoiceOutputState.PttKeyConflict, "开麦键与瓦语快捷键冲突", "请设置独立的键盘按键。", "ptt_conflict");
        return new(VoiceOutputState.Ok, "正常", "语音输出已就绪", "可试听当前音色。", "语音输出检测通过。", null);
    }
}
