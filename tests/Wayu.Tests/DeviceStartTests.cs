using System.IO;
using Wayu;

namespace Wayu.Tests;

public partial class WindowsTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public Task PhysicalDefaultsOnlyChangeDraft(bool playback, bool capture) => ui.RunAsync(_ =>
    {
        var options = new Options { Services = ModelAccounts.Defaults() };
        int writes = 0;
        var w = new MainWindow(options, _ => writes++, new MemoryVault(),
            () => [new("mic", "本人", IsDefault: capture), new("virtual", "虚拟", true, "VB-Audio", true)],
            supportFiles: syntheticSupport, listPlaybackDevices: () =>
                [new("out", "耳机", IsDefault: playback), new("fake", "虚拟", "Virtual Audio", true)], sarUi: true);
        try
        {
            Assert.False(w.SarRouteExpander.IsExpanded);
            Assert.False(w.VoiceOutputBody.IsVisible);
            Assert.Equal(System.Windows.Visibility.Collapsed, w.VoiceOutputBody.Visibility);
            Assert.Equal(playback || capture, w.FillDefaultDevicesButton.Visibility == System.Windows.Visibility.Visible);
            w.SarRouteExpander.IsExpanded = true;
            w.Device.SelectedIndex = 0;
            var route = w.Device.SelectedItem;
            w.SarRouteExpander.IsExpanded = false;
            ClickUi(w.FillDefaultDevicesButton);
            Assert.Equal(playback || capture, w.Feedback.Text.Contains("已填入当前系统设备，点「一键配置」或「开始翻译」后生效。"));
            Assert.Same(route, w.Device.SelectedItem);
            Assert.Equal(playback ? "out" : null, (w.ListenOutput.SelectedItem as PlaybackChoice)?.Id);
            Assert.Equal(capture ? "mic" : null, (w.Mic.SelectedItem as AudioChoice)?.Id);
            Assert.False(w.SarRouteExpander.IsExpanded);
            Assert.Equal(0, writes);
            Assert.Empty(options.Microphone);
            Assert.Empty(options.TeamListenOutput);
            Assert.Null(options.AudioRouting);
            w.Mic.SelectedIndex = 0;
            Assert.False(w.SarRouteExpander.IsExpanded);
            w.TeamVoiceToggle.IsChecked = true;
            ClickUi(w.TeamVoiceToggle);
            Assert.True(w.SarRouteExpander.IsExpanded);
            w.DictationToggle.IsChecked = true;
            ClickUi(w.DictationToggle);
            w.VoiceOutputToggle.IsChecked = true;
            ClickUi(w.VoiceOutputToggle);
            Assert.Equal(System.Windows.Visibility.Visible, w.VoiceOutputBody.Visibility);
            ClickUi(w.ToggleVoiceCardButton);
            Assert.Equal(System.Windows.Visibility.Collapsed, w.VoiceOutputBody.Visibility);
            ClickUi(w.NavModels);
            ClickUi(w.VoiceOutputJump);
            Assert.Equal(System.Windows.Visibility.Visible, w.VoiceOutputBody.Visibility);
        }
        finally { w.Close(); }
    }, 15);

    [Fact]
    public Task ChecklistUsesAppliedRouteWhileDraftIsPending() => ui.RunAsync(_ =>
    {
        var route = new AudioRouting { Mode = SarRouteMode.ReceiveOnly, PhysicalPlayback = "ear" };
        var o = new Options { Services = ModelAccounts.Defaults(), TeamVoiceEnabled = true,
            TeamListenOutput = "ear", AudioRouting = route };
        var vault = new MemoryVault();
        var w = new MainWindow(o, _ => { }, vault, () => [], supportFiles: syntheticSupport,
            listPlaybackDevices: () => [new("ear", "耳机"), new("new", "新耳机", IsDefault: true)], sarUi: true);
        try
        {
            var status = System.Text.Json.JsonSerializer.Deserialize<SarHostStatus>("{}")! with
                { Healthy = true, Route = route, Rx = "rx", CanReceive = true, RxActive = true };
            var applied = AudioSelections.Resolve(o, ["ear", "new"]);
            var parts = new List<string>();
            vault.Reads.Clear();
            w.ShowRouteChecklist(status, applied, 0, parts);
            Assert.Equal(System.Windows.Visibility.Visible, w.SarGameChecklistCard.Visibility);
            Assert.Equal("已有播放流", Assert.Single(parts));
            Assert.Equal(parts[0], w.SarRxState.Text);
            parts.Clear();
            w.ShowRouteChecklist(status with { RxDefaultConflict = true }, applied, 0, parts);
            Assert.Equal("系统默认输出冲突", w.SarRxState.Text);
            Assert.Equal("请将 Windows 默认输出和通信输出改为实体耳机，队友识别将自动恢复", Assert.Single(parts));
            Assert.Equal(System.Windows.Visibility.Collapsed, w.SarDraftHint.Visibility);
            ClickUi(w.FillDefaultDevicesButton);
            w.ShowRouteChecklist(status, applied, 0, []);
            Assert.Equal(System.Windows.Visibility.Visible, w.SarDraftHint.Visibility);
            Assert.Contains("后生效", w.SarDraftHint.Text);
            Assert.Equal("ear", o.TeamListenOutput);
            w.ShowRouteChecklist(status with { Route = route with { PhysicalPlayback = "new" } }, applied, 0, []);
            Assert.Equal(System.Windows.Visibility.Collapsed, w.SarGameChecklistCard.Visibility);
            Assert.Empty(vault.Reads);
        }
        finally { w.Close(); }
    }, 15);

    [Fact]
    public void ChecklistDescribesOnlyObservedSignals()
    {
        var s = System.Text.Json.JsonSerializer.Deserialize<SarHostStatus>("{}")!;
        Assert.Equal("等待游戏语音流", MainWindow.RouteStatus(s, true, 0).Badge);
        Assert.Equal("等待游戏采集", MainWindow.RouteStatus(s, false, 0).Badge);
        s = s with { RxActive = true, TxFlowReady = true };
        Assert.Equal("已有播放流", MainWindow.RouteStatus(s, true, 0).Badge);
        Assert.Equal("虚拟麦克风已打开", MainWindow.RouteStatus(s, false, 0).Badge);
        s = s with { RxAudible = true, TxAudible = true };
        Assert.Equal("已收到声音", MainWindow.RouteStatus(s, true, 0).Badge);
        Assert.Equal("虚拟麦克风有信号", MainWindow.RouteStatus(s, false, 0).Badge);
        s = s with { ListenMuted = true, MicFaulted = true };
        Assert.Equal("已静音", MainWindow.RouteStatus(s, true, 0).Badge);
        Assert.Equal("静音或麦不可用", MainWindow.RouteStatus(s, false, 0).Badge);
        s = s with { RxDefaultConflict = true, TxDefaultConflict = true };
        Assert.Equal("系统默认输出冲突", MainWindow.RouteStatus(s, true, 0).Badge);
        Assert.Equal("系统默认输入冲突", MainWindow.RouteStatus(s, false, 0).Badge);
        Assert.Equal("请将 Windows 默认输出和通信输出改为实体耳机，队友识别将自动恢复", MainWindow.RouteStatus(s, true, 0).Detail);
        Assert.Equal("请将 Windows 默认输入和通信输入改为实体麦克风，发送将自动恢复", MainWindow.RouteStatus(s, false, 0).Detail);
        Assert.Equal(("收听播放失败", "收听设备播放失败，请检查语音收听", "ErrorInk"), MainWindow.RouteStatus(s, true, 1));
    }

    [Fact]
    public void TeamOnlyStartIgnoresPreviousMonitorFailure()
    {
        var route=new AudioRouting{Mode=SarRouteMode.ReceiveOnly,PhysicalPlayback="ear"};
        var config=new Options{TeamVoiceEnabled=true,TextEnabled=false,DictationEnabled=false,
            TeamListenOutput="ear",AudioRouting=route};
        var status=System.Text.Json.JsonSerializer.Deserialize<SarHostStatus>("{}")! with
            {Healthy=true,Route=route,MonitorError=unchecked((int)0x80070057)};
        int error=MainWindow.MatchingMonitor(config,status)?.MonitorError??0;
        Assert.Equal("收听设备播放失败，请检查语音收听",MainWindow.TeamStartNotice(error,true));
        Assert.Null(MainWindow.MatchingMonitor(config,status with{Healthy=false}));
        Assert.Null(MainWindow.MatchingMonitor(config,status with{Route=route with{PhysicalPlayback="old"}}));
        config.TeamListenOutput="new";
        Assert.Null(MainWindow.MatchingMonitor(config,status));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TeamPlaybackFailureExplainsBlockedOrPartialStart(bool blocked)
    {
        Assert.Equal("收听设备播放失败，请检查语音收听",MainWindow.TeamStartNotice(unchecked((int)0x80070057),blocked));
        Assert.DoesNotContain("播放失败",MainWindow.TeamStartNotice(0,blocked));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task StartAppliesDeviceDraftBeforeTakingSessionSnapshot(bool failFirstSave) => ui.RunAsync(_ =>
    {
        var o=new Options{TextEnabled=true,DictationEnabled=true,Microphone="gone",
            LocalSpeechOutput="old",EnglishDeliveryTarget=EnglishDeliveryTarget.Earphones,
            TeamListenOutput="old",AutoCheckUpdates=false,AudioRouting=new(){Mode=SarRouteMode.LocalOnly},
            GameVoiceInputPlan=new(GameDeviceKind.SarTx),GameVoiceOutputPlan=new(GameDeviceKind.SarRx)};
        var vault=new MemoryVault();vault.Values[ModelStore.LegacyTarget]="mock";
        bool reject=failFirstSave;
        Options? persisted=null;
        LiveSession? started=null;
        var w=new MainWindow(o,next=>{
            if(reject&&next.Microphone=="new")throw new IOException();
            persisted=next with{};
        },vault,()=>[new("new","测试麦",IsDefault:true)],supportFiles:syntheticSupport,
            listPlaybackDevices:()=>[new("old","同名耳机"),new("new-head","同名耳机",IsDefault:true)],sarUi:true)
        {
            PrepareSession=session=>{started=session;return new();},
            RunSession=(_,_,ct)=>Task.Delay(Timeout.Infinite,ct),
            CaptionKeyHeld=_=>false
        };
        UseOfflineProbes(w);
        try
        {
            ClickUi(w.FillDefaultDevicesButton);
            w.EnglishDestination.SelectedItem=w.EnglishDestination.Items.Cast<EnglishDeviceChoice>()
                .Single(x=>x.Target==EnglishDeliveryTarget.Both&&x.LocalId=="new-head");
            Assert.Equal("gone",o.Microphone);
            if(reject)
            {
                w.ToggleTranslation();
                WaitUntilStopped(w);
                Assert.Null(started);
                Assert.Equal("gone",o.Microphone);
                Assert.Equal("new",((AudioChoice)w.Mic.SelectedItem).Id);
                reject=false;
            }
            ClickUi(w.StartButton);
            WaitUntilStarted(w);
            Assert.True(started!.ReadsMicrophone);
            Assert.Equal("new",persisted!.Microphone);
            Assert.Equal("new-head",persisted.TeamListenOutput);
            Assert.Equal("new-head",persisted.LocalSpeechOutput);
            Assert.Equal(EnglishDeliveryTarget.Both,persisted.EnglishDeliveryTarget);
            Assert.Equal(SarRouteMode.LocalOnly,persisted.AudioRouting!.Mode);
            StopSession(w);
            w.Device.SelectedItem=w.Device.Items.Cast<GameDeviceChoice>().Single(x=>x.Plan.DeviceId=="old");
            w.GameVoiceInput.SelectedItem=w.GameVoiceInput.Items.Cast<GameDeviceChoice>().Single(x=>x.Plan.DeviceId=="new");
            w.ToggleTranslation();WaitUntilStarted(w);
            Assert.Equal("old",persisted!.GameVoiceOutputPlan!.DeviceId);
            Assert.Equal("new",persisted.GameVoiceInputPlan!.DeviceId);
            StopSession(w);
        }
        finally{w.Close();}
    },15);
}
