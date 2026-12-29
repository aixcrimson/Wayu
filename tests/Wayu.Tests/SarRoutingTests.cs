using System.Text.Json;
using Wayu;

namespace Wayu.Tests;

public sealed class SarRoutingTests
{
    [Theory]
    [InlineData(48000,10)]
    [InlineData(44100,50)]
    [InlineData(48000,50)]
    [InlineData(96000,50)]
    public void MonitorWaterLevelRemainsStable(int rate,int ms)
    {
        var queue=new SarRxQueue(19200);
        long generation=0;
        var samples=new SarMonitorSamples(queue,rate,1,()=>generation);
        int target=ms==50?3840:1920;
        if(ms==50)
        {
            samples.SetTargetFrames(target);
            samples.Read(new float[rate/10]);
        }
        var block=new float[rate*ms/1000];
        short[] packet=Enumerable.Repeat((short)8192,240).ToArray();
        for(int i=0;i<target/240;i++)queue.Write(packet,240,1);
        for(int i=0;i<60000/ms;i++)
        {
            samples.Read(block);
            Assert.True(block[0]>0&&block[^1]>0);
            for(int j=0;j<ms/5;j++)queue.Write(packet,240,1);
        }
        Assert.Equal(0,samples.Underflows);
        Assert.Equal(0,queue.Lost);
        Assert.InRange(queue.Depth,target-10,target+10);
        queue.Write(packet,240,1);
        samples.Read(block);
        Assert.True(samples.CorrectionPpm>0);
        generation++;
        samples.Read(block);
        Assert.Equal(0,samples.CorrectionPpm);
        Assert.Equal(0,queue.Depth);
        Assert.All(block,x=>Assert.Equal(0,x));
    }

    [Fact]
    public void OversizedMonitorReadStillStarts()
    {
        var queue=new SarRxQueue(19200);
        var samples=new SarMonitorSamples(queue,48000,1,()=>0);
        queue.Write(Enumerable.Repeat((short)1000,9600).ToArray(),9600,1);
        float[] block=new float[24000];
        samples.Read(block);
        Assert.True(block[0]>0);
    }

    [Fact]
    public void MonitorRejectsStaleResultsAndKeepsPlaybackError()
    {
        var state=new SarAudioHost.MonitorState();
        state.Publish(0,0,true);
        state.Change();
        Assert.False(state.Compat);
        Assert.Equal(0,state.Error);
        var error=new NAudio.CoreAudioApi.CoreAudioException(unchecked((int)0x88890004));
        Assert.Same(error,SarAudioHost.StopError(error));
        Assert.IsType<System.IO.IOException>(SarAudioHost.StopError(null));
        Assert.True(state.Publish(1,error.HResult,false));
        Assert.False(state.Publish(0,0,true));
        Assert.Equal(error.HResult,state.Error);
        Assert.True(state.Publish(1,0,true));
        Assert.False(state.Publish(0,error.HResult,false));
        Assert.True(state.Compat);
        Assert.Equal(0,state.Error);
        Assert.Equal(2,SarAudioHost.UnderflowDelta(2,9));
        Assert.Equal(3,SarAudioHost.UnderflowDelta(8,5));
    }

    [Fact]
    public void MonitorStatusReadsLegacyJsonAndRoundTrips()
    {
        var old=JsonSerializer.Deserialize<SarHostStatus>("{}")!;
        Assert.False(old.MonitorCompat);
        Assert.Equal(0,old.MonitorError);
        var next=old with{MonitorCompat=true,MonitorError=-1};
        Assert.Equal(next,JsonSerializer.Deserialize<SarHostStatus>(JsonSerializer.Serialize(next)));
    }

    [Fact]
    public void LegacyFieldsAreNotRoutingIntent()
    {
        var old=JsonSerializer.Deserialize<Options>("""{"TeamInput":"old-rx","VoiceOutputDevice":"old-tx","CableVoiceEnabled":true}""")!;
        Assert.Null(old.AudioRouting);
        Assert.True(old.TeamVoiceEnabled);
        Assert.Equal("old-rx",old.TeamInput);
        Assert.Equal("old-tx",old.VoiceOutputDevice);
    }

    [Theory]
    [InlineData(SarRouteMode.LocalOnly,false,false,false)]
    [InlineData(SarRouteMode.ReceiveOnly,false,true,false)]
    [InlineData(SarRouteMode.SendOnly,false,false,true)]
    [InlineData(SarRouteMode.Both,false,true,true)]
    [InlineData(SarRouteMode.Both,true,true,false)]
    [InlineData(SarRouteMode.SendOnly,true,false,false)]
    public void JapanMasksTxWithoutChangingSavedIntent(SarRouteMode mode,bool japan,bool rx,bool tx)
    {
        var route=new AudioRouting{Mode=mode,PhysicalPlayback="headset",KeepPaused=true};
        Assert.True(route.Valid);
        Assert.Equal(rx,route.Receive(japan));
        Assert.Equal(tx,route.Send(japan));
        Assert.Equal(mode,route.Mode);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" 瓦语")]
    [InlineData("瓦语\n扬声器")]
    public void InvalidNamesCannotReachDriver(string name)
    {
        Assert.False(new AudioRouting{Mode=SarRouteMode.Both,PhysicalPlayback="headset",RxName=name}.Valid);
    }

    [Fact]
    public void InvalidVersionDirectionOrNameCollisionMustNotBeAccepted()
    {
        var route=new AudioRouting{Mode=SarRouteMode.Both,PhysicalPlayback="headset"};
        Assert.False((route with {FormatVersion=2}).Valid);
        Assert.False((route with {Mode=(SarRouteMode)99}).Valid);
        Assert.False((route with {TxName=route.RxName}).Valid);
        Assert.False((route with {RxName=new string('a',64)}).Valid);
        Assert.False((route with {PhysicalPlayback=""}).Valid);
    }

    [Fact]
    public void RingContractRejectsUnsafeOrOverlappingLayouts()
    {
        var r=new SarWire.Reg(1,0,0,1920,2,2);
        Assert.True(r.Valid);
        Assert.True(r.Wake);
        Assert.Equal(960,r.Advance);
        Assert.False((r with {Pos=1}).Valid);
        Assert.False((r with {Offset=SarWire.AudioArea}).Valid);
        Assert.False((r with {Offset=65536,Length=int.MaxValue}).Valid);
        Assert.False(r.Disjoint(r));
        Assert.True(r.Disjoint(r with {Offset=65536}));
    }

    [Fact]
    public void SendGenerationAndUnexpectedPositionAreNewFlowNotPermission()
    {
        var lane=new SarLaneContinuity();
        var r=new SarWire.Reg(1,0,0,1920,2,2);
        Assert.False(lane.Observe(r));
        lane.Published(r);
        Assert.False(lane.Observe(r with {Pos=960}));
        lane.Published(r with {Pos=960});
        Assert.True(lane.Observe(r with {Gen=3}));
        lane.Published(r with {Gen=3});
        Assert.True(lane.Observe(r with {Gen=3,Pos=0}));
        Assert.True(lane.Observe(r with {Gen=4}));
    }

    [Fact]
    public void BoundedQueuesStayIndependentAndSignalLoss()
    {
        var listen=new SarRxQueue(240);
        var speech=new SarRxQueue(240);
        short[] mono=Enumerable.Range(0,240).Select(i=>(short)i).ToArray();
        Assert.True(listen.Write(mono,240,1));
        Assert.True(speech.Write(mono,240,1));
        short[] read=new short[480];
        Assert.Equal(240,listen.Read(read,240));
        Assert.Equal((short)239,read[^1]);
        Assert.False(speech.Write(mono,240,1));
        Assert.Equal(240L,speech.Lost);
        Assert.True(listen.Write(mono,240,1));
        speech.Discard();
        Assert.Equal(0,speech.Depth);
    }

    [Fact]
    public void SpeechResamplerHasCorrectRateAndRejectsAboveNyquist()
    {
        double Rms(int frequency)
        {
            var filter=new SarSpeechResampler();
            var stereo=Enumerable.Range(0,4800).SelectMany(i=>Enumerable.Repeat((short)(20000*Math.Sin(2*Math.PI*i*frequency/48000)),2)).ToArray();
            var output=new short[1600];
            Assert.Equal(1600,filter.Convert(stereo,output));
            return Math.Sqrt(output.Skip(100).Average(x=>(double)x*x));
        }
        Assert.InRange(Rms(1000),13000,15000);
        Assert.InRange(Rms(12000),0,100);
    }
    [Theory]
    [InlineData("""{"Mode":"unrecognized","PhysicalPlayback":"headset"}""")]
    [InlineData("42")]
    [InlineData("""{"Mode":"Both","PhysicalPlayback":"headset","FormatVersion":99}""")]
    public void InvalidRoutingCannotDestroyOtherSettings(string route)
    {
        var config=JsonSerializer.Deserialize<Options>("{\"TeamInput\":\"legacy\",\"CaptionBackground\":\"#123456\",\"AudioRouting\":"+route+"}")!;
        Assert.Equal("legacy",config.TeamInput);
        Assert.Equal("#123456",config.CaptionBackground);
        Assert.NotNull(config.AudioRouting);
        Assert.False(config.AudioRouting.Valid);
    }

    [Fact]
    public void RoutingRoundTripPreservesIntentWithoutPersistingDriverState()
    {
        var route=new AudioRouting{Mode=SarRouteMode.Both,PhysicalPlayback="headset",RxName="接收线",TxName="发送线",KeepPaused=true};
        var o=new Options{AudioRouting=route,VoiceOutputDevice="old-output",TeamInput="old-input"};
        var bytes=JsonSerializer.Serialize(o);
        Assert.Equal(route,JsonSerializer.Deserialize<Options>(bytes)!.AudioRouting);
        Assert.DoesNotContain("Generation",bytes);
        Assert.DoesNotContain("Handle",bytes);
    }

    [Fact]
    public void TransmitJobDoesNotConsumeBeforeCommitAndNeverRepeatsOldFrames()
    {
        using var canceled=new CancellationTokenSource();
        var job=new SarAudioHost.SendJob(Enumerable.Range(0,300).Select(i=>(short)(i+1)).ToArray(),canceled.Token);
        short[] b=new short[480];
        job.Bind(1);
        job.Fill(b,2);
        Assert.Equal((short)1,b[0]);Assert.Equal((short)240,b[^1]);
        Array.Clear(b);job.Fill(b,2);Assert.Equal((short)1,b[0]);
        Assert.False(job.Commit());
        Assert.True(job.First.Task.IsCompletedSuccessfully);
        Array.Clear(b);job.Fill(b,2);
        Assert.Equal((short)241,b[0]);Assert.Equal((short)300,b[119]);Assert.Equal((short)0,b[120]);
        Assert.False(job.Commit());
        for(int i=0;i<19;i++){Array.Clear(b);job.Fill(b,2);Assert.All(b,x=>Assert.Equal((short)0,x));Assert.False(job.Commit());}
        Assert.True(job.Commit());Assert.True(job.Done.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public void CanceledJobCannotReportSuccessfulEnding()
    {
        using var cts=new CancellationTokenSource();
        var job=new SarAudioHost.SendJob(new short[480],cts.Token);
        job.Bind(1);Assert.False(job.Commit());cts.Cancel();
        Assert.True(job.Commit());Assert.True(job.Done.Task.IsCanceled);
    }
    [Fact]
    public void DefaultChangesOnlyGateAffectedDirectionAndRecoverWithoutRebinding()
    {
        var guard=new SarDefaultGuard();
        var owned=new SarBoundEndpoints("rx","tx");
        string?[] roles=["p1","p2","p3","m1","m2","m3"];
        for(int i=0;i<6;i++)
        {
            roles[i]="new-user-selection";
            guard.Refresh(owned,()=>roles);
            Assert.False(guard.RxBlocked||guard.TxBlocked);
            roles[i]=i<3?"RX":"TX";
            guard.Refresh(owned,()=>roles);
            Assert.Equal(i<3,guard.RxBlocked);
            Assert.Equal(i>=3,guard.TxBlocked);
            roles[i]=null;
            guard.Refresh(owned,()=>roles);
            Assert.False(guard.RxBlocked||guard.TxBlocked);
        }
        guard.Refresh(owned,()=>{guard.Notify(5,"tx",owned);return roles;});
        Assert.True(guard.TxBlocked);
        guard.Refresh(owned,()=>throw new System.IO.IOException());
        Assert.True(guard.RxBlocked&&guard.TxBlocked);
        guard.Refresh(owned,()=>roles);
        Assert.False(guard.RxBlocked||guard.TxBlocked);
    }
}
