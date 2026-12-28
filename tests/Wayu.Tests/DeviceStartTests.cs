using System.IO;
using Wayu;

namespace Wayu.Tests;

public partial class WindowsTests
{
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
        },vault,()=>[new("new","测试麦")],supportFiles:syntheticSupport,
            listPlaybackDevices:()=>[new("old","同名耳机"),new("new-head","同名耳机")],sarUi:true)
        {
            PrepareSession=session=>{started=session;return new();},
            RunSession=(_,_,ct)=>Task.Delay(Timeout.Infinite,ct),
            CaptionKeyHeld=_=>false
        };
        UseOfflineProbes(w);
        try
        {
            w.Mic.SelectedIndex=0;
            w.ListenOutput.SelectedItem=w.ListenOutput.Items.Cast<PlaybackChoice>().Single(x=>x.Id=="new-head");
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
