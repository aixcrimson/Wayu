using NAudio.Wave;
using NAudio.CoreAudioApi;

namespace Wayu.Tests;

public class VoiceOutputPlayerTests
{
    sealed class Source(int channels):IWaveProvider
    {
        public WaveFormat WaveFormat=>WaveFormat.CreateIeeeFloatWaveFormat(48000,channels);
        public int Reads;
        public int Read(Span<byte> buffer){Reads++;BitConverter.TryWriteBytes(buffer,.25f);return 4;}
    }
    sealed class Player(Action dispose):IDisposable
    {
        public void Dispose()=>dispose();
    }

    [Theory]
    [InlineData(1,"N")]
    [InlineData(2,"NR")]
    [InlineData(3,"NRP")]
    public void RenderTriesNativeThenRawThenPolling(int success,string expected)
    {
        var source=new Source(2);
        string calls="";
        int released=0;
        bool polling=false;
        using var result=RenderSetup.Initialize(source,new WaveFormatExtensible(48000,32,2,3),
            p=>{polling=p;return new Player(()=>released++);},(_,input)=>{
                calls+=polling?"P":input==source?"R":"N";
                if(polling)Assert.NotSame(source,input);
                if(calls.Length<success)throw new CoreAudioException(unchecked((int)0x80070057));
            },default,out bool compat);
        Assert.Equal(expected,calls);
        Assert.Equal(success==3,compat);
        Assert.Equal(success-1,released);
        Assert.Equal(0,source.Reads);
    }

    [Theory]
    [InlineData(0x80070057u,2)]
    [InlineData(0x88890008u,2)]
    [InlineData(0x88890018u,2)]
    [InlineData(0x88890019u,2)]
    [InlineData(0x88890004u,1)]
    [InlineData(0x80070005u,1)]
    public void RenderFailureIsBounded(uint hr,int expected)
    {
        var source=new Source(2);
        int released=0;
        var error=Assert.Throws<CoreAudioException>(()=>RenderSetup.Initialize(source,source.WaveFormat,
            _=>new Player(()=>{released++;throw new InvalidOperationException();}),
            (_,_)=>throw new CoreAudioException((int)hr),default,out _));
        Assert.Equal(expected,released);
        Assert.Equal((int)hr,error.HResult);
        Assert.Equal(expected==2?"render_compat":"render_init",error.Data["renderStage"]);
        Assert.Equal(0,source.Reads);
    }

    [Fact]
    public void CancelSuppressesRenderRetry()
    {
        using var stop=new CancellationTokenSource();
        var source=new Source(2);
        int count=0;
        var error=new CoreAudioException(unchecked((int)0x80070057));
        Assert.Throws<OperationCanceledException>(()=>RenderSetup.Initialize<Player>(source,source.WaveFormat,
            _=>{count++;stop.Cancel();throw error;},(_,_)=>{},stop.Token,out _));
        Assert.Equal(1,count);
        Assert.Equal("render_init",error.Data["renderStage"]);
    }

    [Theory]
    [InlineData(2,3)]
    [InlineData(6,63)]
    [InlineData(8,1599)]
    public void CompatibleMixPreservesMaskAndFloatSamplesOnly(int channels,int mask)
    {
        var source=new Source(channels);
        var native=new WaveFormatExtensible(48000,32,channels,mask);
        Assert.Same(source,RenderSetup.NativeFloat(source,new WaveFormatExtensible(48000,16,channels,mask)));
        Assert.Same(source,RenderSetup.NativeFloat(source,new WaveFormatExtensible(44100,32,channels,mask)));
        Assert.Same(source,RenderSetup.NativeFloat(source,new WaveFormatExtensible(48000,32,1,4)));
        var wrapped=RenderSetup.NativeFloat(source,native);
        Assert.Same(native,wrapped.WaveFormat);
        byte[] data=new byte[4];
        Assert.Equal(4,wrapped.Read(data.AsSpan()));
        Assert.Equal(.25f,BitConverter.ToSingle(data));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(6)]
    public void AdaptsMonoAndEnds(int channels)
    {
        var source = new CancelFadeSampleProvider([.1f, .2f], 24000, 1, default);
        var adapted = VoiceOutputPlayer.AdaptChannels(source, channels);
        float[] buffer = new float[channels * 5];
        Assert.Equal(channels * 2, adapted.Read(buffer));
        Assert.Equal(0, adapted.Read(buffer));
        for (int i = 0; i < channels; ++i)
            Assert.Equal(i < 2 ? .2f : 0f, buffer[channels + i]);
    }

    [Fact]
    public void CancellationFadesTenMilliseconds()
    {
        using var cts = new CancellationTokenSource();
        var source = new CancelFadeSampleProvider(Enumerable.Repeat(.8f, 1000).ToArray(), 24000, 1, cts.Token);
        var buffer = new float[300];
        Assert.Equal(300, source.Read(buffer));
        cts.Cancel();
        Assert.Equal(240, source.Read(buffer));
        Assert.InRange(buffer[119], .399f, .401f);
        Assert.Equal(0, buffer[239]);
        Assert.Equal(0, source.Read(buffer));
    }

    [Fact]
    public async Task AvoidsDuplicateMonitorAndSurvivesMonitorFailure()
    {
        int main = 0, failures = 0;
        var player = new VoiceOutputPlayer((_, id, _, monitor, _) =>
        {
            if (monitor) throw new InvalidOperationException();
            main++;
            return Task.CompletedTask;
        });
        var req = new VoicePlaybackRequest(new([1], 24000), "a", 1, "A", .5f) { MonitorFailed = () => failures++ };
        await player.PlayAsync(req, default);
        Assert.Equal(0, failures);
        await player.PlayAsync(req with { MonitorDeviceId = "b" }, default);
        Assert.Equal(1, failures);
        Assert.Equal(2, main);
    }

    [Fact]
    public void ChecksInPriorityOrder()
    {
        var o = new Options { DictationEnabled = true, TeamVoiceEnabled = true, VoiceOutputBackend = "local", VoiceOutputDevice = "out" };
        VoiceOutputChoice device = new("out", "test", "Virtual Audio", true);
        VoiceOutputChoice monitor = new("m", "test", "VoiceMeeter", true);
        VoiceOutputState Check(TtsModelStatus status = TtsModelStatus.Ready) =>
            VoiceOutputCheck.Evaluate(o, new(status, null, null), [device, monitor], " virtual audio ").State;
        var cloud = o with { VoiceOutputBackend = "bailian", TeamVoiceEnabled = false, GameVoiceKey='T' };
        TtsModelInspection missing = new(TtsModelStatus.Missing, null, null);
        Assert.Equal(VoiceOutputState.CloudNotConfigured, VoiceOutputCheck.Evaluate(cloud, missing, [device], "").State);
        Assert.True(VoiceOutputCheck.Evaluate(cloud, missing, [device], "", true).Passed);
        Assert.Equal(VoiceOutputState.PttKeyConflict, VoiceOutputCheck.Evaluate(cloud with { VoiceOutputEnabled = true, VoiceOutputKey = 'T' }, missing, [device], "", true).State);
        VoiceOutputChoice physical = new("p", "test", "Speaker", false, true);
        Assert.Same(physical, AudioChoice.ResolveMonitorDevice("lost", [monitor, physical]));
        Assert.Same(physical, AudioChoice.ResolveMonitorDevice(null, [physical]));
        Assert.Null(AudioChoice.ResolveMonitorDevice("", [monitor with { IsDefault = true }]));
        Assert.Equal(VoiceOutputState.ModelMissing, Check(TtsModelStatus.Missing));
        Assert.Equal(VoiceOutputState.ModelCorrupted, Check(TtsModelStatus.Corrupted));
        o.VoiceOutputDevice = "";
        Assert.Equal(VoiceOutputState.DeviceMissing, Check());
        o.VoiceOutputDevice = device.Id;
        Assert.Equal(VoiceOutputState.LoopbackWithTeamInput, Check());
        o.TeamVoiceEnabled = false;
        Assert.Equal(VoiceOutputState.Ok, Check());
        device = device with { Adapter = "Virtual Cable" };
        o.TeamVoiceEnabled = true;
        Assert.Equal(VoiceOutputState.Ok, Check());
        device = device with { Muted = true };
        Assert.Equal(VoiceOutputState.DeviceMuted, Check());
        device = device with { Muted = false, Volume = 0 };
        Assert.Equal(VoiceOutputState.DeviceMuted, Check());
        device = device with { Volume = 1 };
        o.TeamListenOutput = "m";
        Assert.Equal(VoiceOutputState.MonitorIsVirtual, Check());
        o.VoiceOutputMonitor = false;
        o.GameVoiceKey = o.PauseKey;
        Assert.Equal(VoiceOutputState.PttKeyConflict, Check());
    }

    [Fact]
    public async Task CancelDoesNotLeaveGateWaitingOnHungDeviceCleanup()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var player = new VoiceOutputPlayer((_, id, _, _, _) =>
        {
            entered.TrySetResult();
            return id == "stuck" ? blocked.Task : Task.CompletedTask;
        });
        using var cts = new CancellationTokenSource();
        var request = new VoicePlaybackRequest(new([1], 24000), "stuck", 1, null, 0);
        try
        {
            var task = player.PlayAsync(request, cts.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(2)));
            await player.PlayAsync(request with { OutputDeviceId = "next" }, default).WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally { blocked.TrySetResult(); }
    }
}
